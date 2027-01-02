using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Polly;
using Polly.CircuitBreaker;
using Polly.Registry;
using Weir.Gateway.Routing;
using Weir.Gateway.Usage;

namespace Weir.Gateway.Providers;

/// <summary>
/// A provider's response. <see cref="Body"/> is kept as bytes so a 2xx can be returned unchanged; null when it couldn't
/// be read (larger than <c>MaxResponseBodyBytes</c>, or the read failed).
/// </summary>
public sealed record UpstreamResponse(int StatusCode, string? ContentType, RetryConditionHeaderValue? RetryAfter, byte[]? Body);

/// <summary>How one attempt ended, as far as the transport knows.</summary>
public enum AttemptOutcome
{
    /// <summary>A status arrived; see <see cref="AttemptResult.Response"/>.</summary>
    Responded,

    /// <summary>No status: the connection failed or was reset, or the response was unreadable.</summary>
    NoResponse,

    /// <summary>The caller's token fired (the client left or the deadline expired); whatever the transport made of it.</summary>
    Cancelled,

    /// <summary>The provider's circuit is open: no call was made.</summary>
    Skipped,
}

/// <param name="RequestSent">The request body was handed to the transport in full (ADR-0003).</param>
/// <param name="TimedOut">The attempt's own timeout (<c>Weir:Timeouts:AttemptSeconds</c>) fired.</param>
/// <param name="Error">Why there is no response, or why its body couldn't be read; for logs only.</param>
/// <param name="Stream">
/// A streaming call's answer, open from its first usable event on (ADR-0007); the caller disposes it.
/// <see cref="Response"/> has no body then.
/// </param>
/// <param name="StreamFailed">A streaming call's 2xx came to nothing before its first usable event (ADR-0007, point 12).</param>
public sealed record AttemptResult(
    AttemptOutcome Outcome,
    bool RequestSent,
    UpstreamResponse? Response = null,
    bool TimedOut = false,
    Exception? Error = null,
    UpstreamStream? Stream = null,
    bool StreamFailed = false)
{
    /// <summary>
    /// Why a response has no body: its stream failed, its read failed (an <see cref="Error"/>, the attempt timeout
    /// included) or it was too large. Null when there is a body or a stream, or no response.
    /// </summary>
    public ResponseBody? MissingBody => Response is { Body: null } && Stream is null
        ? StreamFailed ? ResponseBody.StreamFailed : Error is null ? ResponseBody.TooLarge : ResponseBody.ReadFailed
        : null;

    /// <summary>
    /// Polly writes an attempt's result into its own log records, so the text must hold nothing of the response
    /// (<see cref="ProviderForwarder.DescribeReadFailure"/>).
    /// </summary>
    public override string ToString() =>
        $"{Outcome}, status {Response?.StatusCode.ToString(CultureInfo.InvariantCulture) ?? "none"}"
        + (Error is null ? string.Empty : $", {ProviderForwarder.DescribeReadFailure(Error)}");
}

/// <summary>
/// One attempt against one target. Created by <see cref="ProviderForwarder.Prepare"/>; knows whether its body was
/// sent, so whoever ends the attempt (even with an exception) can tell whether the provider may have billed.
/// </summary>
public sealed class UpstreamAttempt
{
    internal UpstreamAttempt(RouteTarget target, byte[] body, bool streaming)
    {
        Target = target;
        Streaming = streaming;
        Content = new SentTrackingContent(body);
    }

    public RouteTarget Target { get; }

    /// <summary>A 2xx is expected as an event stream (ADR-0007).</summary>
    public bool Streaming { get; }

    /// <summary>The request body was handed to the transport in full. It doesn't prove the provider received it.</summary>
    public bool RequestSent => Content.Sent;

    internal SentTrackingContent Content { get; }
}

/// <summary>Sends chat-completion attempts (ADR-0001).</summary>
public sealed class ProviderForwarder(
    IHttpClientFactory clientFactory,
    IOptions<GatewayOptions> options,
    TimeProvider timeProvider,
    ResiliencePipelineProvider<string> pipelines,
    ProviderCircuits circuits)
{
    private const string EventStream = "text/event-stream";

    // The registry builds a pipeline twice when two first calls arrive together, and the second build throws: a circuit's
    // state provider can't be shared. Lazy builds each one once.
    private readonly ConcurrentDictionary<string, Lazy<ResiliencePipeline<AttemptResult>>> _pipelines =
        new(StringComparer.OrdinalIgnoreCase);

    // The default encoder escapes HTML-sensitive and non-ASCII characters as \uXXXX: up to 6 bytes for 1, so a 4 MiB
    // body of '<' became a 24 MiB upstream payload. The body is JSON for an API, never HTML, so nothing needs escaping
    // beyond what JSON itself requires (SPEC §12).
    private static readonly JsonSerializerOptions UpstreamJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Rewrites <c>model</c> to the target's model id and serializes the body for one attempt.</summary>
    /// <param name="streaming">The body has <c>stream: true</c>.</param>
    public UpstreamAttempt Prepare(RouteTarget target, JsonObject body, bool streaming = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(body);
        body["model"] = target.Model;
        return new UpstreamAttempt(target, Serialize(body), streaming);
    }

    /// <summary>The bytes an attempt sends: compact JSON, non-ASCII text as raw UTF-8.</summary>
    public static byte[] Serialize(JsonObject body) => JsonSerializer.SerializeToUtf8Bytes(body, UpstreamJson);

    /// <summary>
    /// Posts the attempt to <c>chat/completions</c> with the provider's key; only allow-listed headers are sent
    /// (ADR-0001). The status is read before the body, and the body is read up to <c>MaxResponseBodyBytes</c> and no
    /// further (SPEC §5.1). The whole call runs under the attempt timeout (<c>Weir:Timeouts:AttemptSeconds</c>): a
    /// timeout before the status is a failure without a response, a timeout while reading the body leaves the response
    /// without one. Transport failures, timeouts and cancellation come back as a result, never as an exception: an
    /// exception means a bug in Weir.
    /// <para>
    /// A streaming call that answers 2xx returns at its first usable event instead, with the rest still to come
    /// (<see cref="AttemptResult.Stream"/>): until then the attempt timeout applies, afterwards no longer (ADR-0007).
    /// </para>
    /// </summary>
    /// <remarks>
    /// Runs inside the provider's circuit breaker: while it is open the call is skipped (<see cref="AttemptOutcome.Skipped"/>).
    /// </remarks>
    /// <param name="cancellationToken">The caller's: the client left or the overall deadline expired.</param>
    public async Task<AttemptResult> SendAsync(UpstreamAttempt attempt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        var pipeline = PipelineOf(attempt.Target.Provider);
        try
        {
            return await pipeline.ExecuteAsync(
                async (state, token) => await state.Forwarder.SendOnceAsync(state.Attempt, token),
                (Forwarder: this, Attempt: attempt),
                cancellationToken);
        }
        catch (BrokenCircuitException)
        {
            // Includes a manually isolated circuit.
            return new AttemptResult(AttemptOutcome.Skipped, RequestSent: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The token was already cancelled when the pipeline started: Polly throws without calling the attempt.
            return new AttemptResult(AttemptOutcome.Cancelled, attempt.RequestSent);
        }
    }

    /// <summary>
    /// A failure for the provider's circuit breaker, by SPEC §5.5's table: no response, or a status the table marks.
    /// The client leaving or the deadline expiring is not the provider's failure.
    /// </summary>
    public static bool IsBreakerFailure(AttemptResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Outcome switch
        {
            AttemptOutcome.NoResponse => AttemptDecision.ForNoResponse(result.RequestSent).BreakerFailure,
            // A body's shape never decides a breaker failure; only whether and how it is missing.
            AttemptOutcome.Responded => AttemptDecision.ForResponse(
                result.Response!.StatusCode, result.MissingBody ?? ResponseBody.Other).BreakerFailure,
            _ => false,
        };
    }

    /// <summary>
    /// Counts a stream that the provider broke after its first event as one more failure: the attempt itself was judged,
    /// as a success, when that event arrived (ADR-0007, point 14). Only while the circuit is closed: after its break time
    /// the report would take the place of the call that tries the provider again, and keep a healthy one out.
    /// </summary>
    public async Task ReportBrokenStreamAsync(string provider)
    {
        if (!circuits.IsClosed(provider))
        {
            return;
        }

        var broken = new AttemptResult(AttemptOutcome.NoResponse, RequestSent: true);
        try
        {
            await PipelineOf(provider)
                .ExecuteAsync(static (result, _) => ValueTask.FromResult(result), broken, CancellationToken.None);
        }
        catch (BrokenCircuitException)
        {
            // Opened in the meantime: nothing to add.
        }
    }

    private ResiliencePipeline<AttemptResult> PipelineOf(string provider) =>
        _pipelines.GetOrAdd(
            provider,
            name => new Lazy<ResiliencePipeline<AttemptResult>>(
                () => pipelines.GetPipeline<AttemptResult>(ProviderClients.PipelineKey(name)))).Value;

    private async Task<AttemptResult> SendOnceAsync(UpstreamAttempt attempt, CancellationToken cancellationToken)
    {
        var target = attempt.Target;
        using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions") { Content = attempt.Content };
        var apiKey = options.Value.Providers[target.Provider].ApiKey;
        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        var client = clientFactory.CreateClient(attempt.Streaming
            ? ProviderClients.StreamClientName(target.Provider)
            : ProviderClients.ClientName(target.Provider));
        using var timeout = new CancellationTokenSource(options.Value.Timeouts.Attempt, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // Whatever HttpClient made of the cancellation (OperationCanceledException, IOException…).
            return new AttemptResult(AttemptOutcome.Cancelled, attempt.RequestSent);
        }
        catch (Exception exception) when (IsTransportFailure(exception))
        {
            return new AttemptResult(
                AttemptOutcome.NoResponse, attempt.RequestSent, TimedOut: timeout.IsCancellationRequested, Error: exception);
        }

        if (attempt.Streaming && response.IsSuccessStatusCode)
        {
            return await OpenStreamAsync(attempt, response, timeout.Token, linked.Token, cancellationToken);
        }

        using (response)
        {
            byte[]? body = null;
            Exception? error = null;
            try
            {
                body = await ReadCappedAsync(response.Content, options.Value.MaxResponseBodyBytes, linked.Token);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                return new AttemptResult(AttemptOutcome.Cancelled, attempt.RequestSent);
            }
            catch (Exception exception) when (IsTransportFailure(exception))
            {
                // The status arrived, so the attempt is classified by it; there is just no body to use (SPEC §5.1).
                error = exception;
            }

            var upstream = new UpstreamResponse(
                (int)response.StatusCode, response.Content.Headers.ContentType?.ToString(), response.Headers.RetryAfter, body);
            return new AttemptResult(
                AttemptOutcome.Responded, attempt.RequestSent, upstream, TimedOut: timeout.IsCancellationRequested, Error: error);
        }
    }

    /// <summary>
    /// Waits for the first event of a 2xx. Usable means a JSON object that isn't an error. An error, <c>[DONE]</c>, the end
    /// of the stream, a reset or the attempt timeout instead is a failed stream; anything else is a broken answer, like a
    /// 2xx body that isn't a JSON object. Takes over <paramref name="response"/>.
    /// </summary>
    private async Task<AttemptResult> OpenStreamAsync(
        UpstreamAttempt attempt,
        HttpResponseMessage response,
        CancellationToken timeout,
        CancellationToken linked,
        CancellationToken cancellationToken)
    {
        UpstreamStream? opened = null;
        // Empty: a body, but not an answer. Null: none that could be read.
        byte[]? body = [];
        Exception? error = null;
        var failed = false;
        try
        {
            if (string.Equals(response.Content.Headers.ContentType?.MediaType, EventStream, StringComparison.OrdinalIgnoreCase))
            {
                var events = new SseReader(
                    await response.Content.ReadAsStreamAsync(linked), options.Value.MaxStreamEventBytes, options.Value.MaxStreamBytes);
                var first = await UpstreamStream.ReadChunkAsync(events, linked);
                if (first is { Kind: StreamChunkKind.Answer } answer)
                {
                    opened = new UpstreamStream(response, events, answer);
                    body = null;
                }
                else if (first?.Kind != StreamChunkKind.Unusable)
                {
                    failed = true;
                    body = null;
                }
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            return new AttemptResult(AttemptOutcome.Cancelled, attempt.RequestSent);
        }
        catch (Exception exception) when (exception is SseEventTooLargeException or SseStreamTooLargeException)
        {
            body = null;
        }
        catch (Exception exception) when (IsTransportFailure(exception))
        {
            failed = true;
            body = null;
            error = exception;
        }
        finally
        {
            if (opened is null)
            {
                response.Dispose();
            }
        }

        var upstream = new UpstreamResponse(
            (int)response.StatusCode, response.Content.Headers.ContentType?.ToString(), response.Headers.RetryAfter, body);
        return new AttemptResult(
            AttemptOutcome.Responded,
            attempt.RequestSent,
            upstream,
            TimedOut: error is not null && timeout.IsCancellationRequested,
            Error: error,
            Stream: opened,
            StreamFailed: failed);
    }

    /// <summary>The body, or null when it is larger than <paramref name="limit"/>; never buffers more than limit + 1 bytes.</summary>
    private static async Task<byte[]?> ReadCappedAsync(HttpContent content, long limit, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > limit)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// A failed call or read for the log: its kind, never its message. .NET quotes an invalid status line, header or chunk
    /// header in the message: the provider's text, and with broken framing the answer's (CLAUDE.md: never log either).
    /// </summary>
    internal static string DescribeReadFailure(Exception exception) => exception switch
    {
        HttpIOException io => $"{nameof(HttpIOException)}: {io.HttpRequestError}",
        HttpRequestException request => $"{nameof(HttpRequestException)}: {request.HttpRequestError}",
        _ => exception.GetType().Name,
    };

    /// <summary>
    /// Connection errors, resets, corrupt (e.g. bad gzip) responses, and cancellations that didn't come from the
    /// caller (the attempt timeout): the provider or the network failed, not Weir.
    /// </summary>
    internal static bool IsTransportFailure(Exception exception) =>
        exception is HttpRequestException or IOException or InvalidDataException or OperationCanceledException;
}

/// <summary>
/// The request body, recording when it was handed to the transport in full: the line ADR-0003 draws between "the
/// provider can't have billed" and "it may have".
/// </summary>
internal sealed class SentTrackingContent : HttpContent
{
    private static readonly MediaTypeHeaderValue Json = new("application/json");

    private readonly byte[] _body;
    private volatile bool _sent;

    public SentTrackingContent(byte[] body)
    {
        _body = body;
        Headers.ContentType = Json;
    }

    public bool Sent => _sent;

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(_body, cancellationToken);
        _sent = true;
    }

    protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        stream.Write(_body);
        _sent = true;
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _body.Length;
        return true;
    }
}
