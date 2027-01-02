using System.Buffers;
using System.Text.Json;
using Weir.Gateway.Budget;
using Weir.Gateway.Providers;
using Weir.Gateway.Routing;
using Weir.Gateway.Usage;

namespace Weir.Gateway.Endpoints;

/// <summary>The part after the commit: a stream's events on their way to the client (ADR-0007).</summary>
public sealed partial class ChatCompletionHandler
{
    /// <summary>
    /// The last event of an answer that broke off, in the OpenAI error shape. Weir's own text: the provider's could name
    /// the operator's organization.
    /// </summary>
    private static readonly byte[] StreamInterruptedEvent = JsonSerializer.SerializeToUtf8Bytes(
        new OpenAiErrorResponse(new OpenAiError(
            "The answer was interrupted before it was complete.", "api_error", ErrorCode.StreamInterrupted.Value)),
        JsonSerializerOptions.Web);

    private static readonly byte[] DoneEvent = "[DONE]"u8.ToArray();

    /// <summary>How a stream ended, as seen from the loop that forwards it.</summary>
    private enum StreamEndKind
    {
        /// <summary><c>[DONE]</c> arrived.</summary>
        Done,

        /// <summary>The provider, a limit or a time ended it.</summary>
        Broken,

        /// <summary>It took too long because the client reads too slowly; nothing more can be sent to it.</summary>
        ClientTooSlow,

        ClientLeft,
    }

    /// <summary>
    /// Sends the events to the client as they arrive and settles the reservation exactly once, however the stream ends
    /// (ADR-0007, points 6 to 14). A whole answer costs the last usage reported, also when only its <c>[DONE]</c> is
    /// missing. Anything else costs at least the reservation, because the provider may have billed that much (ADR-0003).
    /// The budget and the log row come before the client's last event, <c>[DONE]</c> or an error: a client that has seen
    /// the end can rely on both.
    /// </summary>
    private async Task RelayAsync(
        HttpContext context, Call call, Reservation reservation, RouteTarget target, int statusCode, UpstreamStream stream,
        TokenEstimate estimate, bool wantsUsage)
    {
        var reserved = new BilledTokens(estimate.PromptTokens, estimate.CompletionTokens);
        var answer = new StreamedAnswer(call.Limits.Choices);
        var response = context.Response;
        StreamEnd end;
        try
        {
            response.StatusCode = statusCode;
            response.ContentType = "text/event-stream";
            response.Headers.CacheControl = "no-cache";
            UpstreamResult.WriteWeirHeaders(response, target, call.Attempts);
            end = await ForwardEventsAsync(context, stream, answer, wantsUsage);
        }
        catch (Exception)
        {
            // A bug in Weir; the error handler can only cut the connection, unless nothing was sent yet.
            stream.Dispose();
            await SettleBrokenAsync(InternalError.StatusCode, InternalError.Code);
            throw;
        }

        if (end.Kind != StreamEndKind.Done)
        {
            // Before the settlement, which can take seconds: nobody reads this stream any more.
            stream.Dispose();
        }

        if (end.Kind == StreamEndKind.Done || answer.IsComplete)
        {
            await SettleAnswerAsync(
                call, reservation, target, statusCode, estimate, answer.Usage ?? answer.AtLeast(reserved),
                usageEstimated: answer.Usage is null, answer.FinishReason);
            if (answer.Usage is null)
            {
                metrics.UsageMissing(target);
            }

            await EndAsync(DoneEvent);
            return;
        }

        if (end.Kind == StreamEndKind.ClientLeft)
        {
            await SettleBrokenAsync(ClientClosedRequest, ClientDisconnected);
            return;
        }

        LogStreamBroken(logger, target.Provider, end.Reason);
        await SettleBrokenAsync(statusCode, ErrorCode.StreamInterrupted);
        if (end.ProviderFailed)
        {
            await forwarder.ReportBrokenStreamAsync(target.Provider);
        }

        await EndAsync(StreamInterruptedEvent);

        async Task SettleBrokenAsync(int status, ErrorCode errorCode)
        {
            var billed = answer.AtLeast(reserved);
            await FinishAsync(call, reservation, AttemptDecision.ForAbandoned(requestSent: true), billed, status, errorCode);
            metrics.Settled(target, estimate, billed);
        }

        async Task EndAsync(byte[] lastEvent)
        {
            switch (end.Kind)
            {
                case StreamEndKind.ClientLeft:
                    return;
                case StreamEndKind.ClientTooSlow:
                    // Another event would only wait behind the ones it hasn't taken, and hold the slot.
                    context.Abort();
                    return;
            }

            try
            {
                await WriteEventAsync(response, lastEvent, context.RequestAborted);
            }
            catch (Exception) when (context.RequestAborted.IsCancellationRequested)
            {
                // The client left at the very end; everything is settled and logged.
            }
        }
    }

    /// <summary>
    /// Forwards every event up to the one that ends the answer, unchanged and in order. Only a chunk that holds nothing
    /// but usage is left out, unless the client asked for it. Two times limit it, both on the app's clock: the wait for
    /// the provider's next event, and the whole stream.
    /// </summary>
    private async Task<StreamEnd> ForwardEventsAsync(
        HttpContext context, UpstreamStream stream, StreamedAnswer answer, bool wantsUsage)
    {
        var aborted = context.RequestAborted;
        var limits = options.Value.Timeouts;
        using var longest = new CancellationTokenSource(limits.StreamMax, timeProvider);
        using var writing = CancellationTokenSource.CreateLinkedTokenSource(aborted, longest.Token);
        // Runs only while Weir waits for the provider; one timer for the whole stream, set again for every event.
        using var idle = new CancellationTokenSource(Timeout.InfiniteTimeSpan, timeProvider);
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(writing.Token, idle.Token);

        // How long the client kept the provider waiting. Above the idle time a break proves nothing against the provider: it
        // may have dropped a connection nobody read, or run out of time because of it. Counted, such a break would let one
        // client open the circuit for everyone.
        var clientHeldUp = TimeSpan.Zero;
        StreamEnd Broken(string reason) =>
            new(StreamEndKind.Broken, reason, ProviderFailed: clientHeldUp <= limits.StreamIdle);

        StreamChunk? next = stream.First;
        while (next is { Kind: StreamChunkKind.Answer } chunk)
        {
            answer.Add(chunk);
            if (longest.IsCancellationRequested)
            {
                // Events that were already here are read without a look at the time; a write would blame the client for it.
                return Broken("longer than its maximum time");
            }

            if (wantsUsage || !chunk.UsageOnly)
            {
                var started = timeProvider.GetTimestamp();
                try
                {
                    await WriteEventAsync(context.Response, chunk.Data, writing.Token);
                    clientHeldUp += timeProvider.GetElapsedTime(started);
                }
                catch (Exception exception) when (
                    longest.IsCancellationRequested && ProviderForwarder.IsTransportFailure(exception))
                {
                    // Whether the client has left since doesn't matter: Kestrel drops the connection itself when a write is
                    // cancelled.
                    return new StreamEnd(StreamEndKind.ClientTooSlow, "longer than its maximum time, waiting for the client");
                }
                catch (Exception exception) when (aborted.IsCancellationRequested || ProviderForwarder.IsTransportFailure(exception))
                {
                    return new StreamEnd(StreamEndKind.ClientLeft);
                }
            }

            try
            {
                idle.CancelAfter(limits.StreamIdle);
                next = await stream.ReadAsync(reading.Token);
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
            }
            catch (Exception) when (aborted.IsCancellationRequested)
            {
                return new StreamEnd(StreamEndKind.ClientLeft);
            }
            catch (SseEventTooLargeException)
            {
                return new StreamEnd(StreamEndKind.Broken, "an event larger than its limit");
            }
            catch (SseStreamTooLargeException)
            {
                return new StreamEnd(StreamEndKind.Broken, "larger than its limit");
            }
            catch (Exception exception) when (ProviderForwarder.IsTransportFailure(exception))
            {
                var reason = longest.IsCancellationRequested ? "longer than its maximum time"
                    : idle.IsCancellationRequested ? "no event within its idle time"
                    : ProviderForwarder.DescribeReadFailure(exception);
                return Broken(reason);
            }
        }

        return next?.Kind switch
        {
            StreamChunkKind.Done => new StreamEnd(StreamEndKind.Done),
            StreamChunkKind.Error => Broken("an error event"),
            null => Broken("it ended without [DONE]"),
            _ => Broken("an event that isn't a JSON object"),
        };
    }

    /// <summary>Sends one event at once; data of several lines gets one <c>data</c> field per line, as it came.</summary>
    private static async Task WriteEventAsync(HttpResponse response, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var writer = response.BodyWriter;
        foreach (var line in data.Span.Split((byte)'\n'))
        {
            writer.Write("data: "u8);
            writer.Write(data.Span[line]);
            writer.Write("\n"u8);
        }

        writer.Write("\n"u8);
        await writer.FlushAsync(cancellationToken);
    }

    /// <param name="Reason">Why it broke, for the log: Weir's own words.</param>
    /// <param name="ProviderFailed">Counts for the provider's circuit breaker (ADR-0007, point 14).</param>
    private readonly record struct StreamEnd(StreamEndKind Kind, string Reason = "", bool ProviderFailed = false);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The stream of {Provider} broke after its first event ({Reason})")]
    private static partial void LogStreamBroken(ILogger logger, string provider, string reason);
}
