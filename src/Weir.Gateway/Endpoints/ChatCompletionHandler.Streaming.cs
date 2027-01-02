using System.Buffers;
using Weir.Gateway.Budget;
using Weir.Gateway.Providers;
using Weir.Gateway.Routing;
using Weir.Gateway.Usage;

namespace Weir.Gateway.Endpoints;

/// <summary>The part after the commit: a stream's events on their way to the client (ADR-0007).</summary>
public sealed partial class ChatCompletionHandler
{
    /// <summary>
    /// Sends the events to the client as they arrive and settles the reservation exactly once, however the stream ends:
    /// at the last usage reported when <c>[DONE]</c> arrives, before the client sees it; at the reservation when it
    /// doesn't, because the provider may have billed anything up to that (ADR-0003). The client then gets no
    /// <c>[DONE]</c>.
    /// </summary>
    private async Task RelayAsync(
        HttpContext context, Call call, Reservation reservation, RouteTarget target, int statusCode, UpstreamStream stream,
        TokenEstimate estimate, bool wantsUsage)
    {
        var estimated = new BilledTokens(estimate.PromptTokens, estimate.CompletionTokens);
        var response = context.Response;
        StreamEnd end;
        try
        {
            response.StatusCode = statusCode;
            response.ContentType = "text/event-stream";
            response.Headers.CacheControl = "no-cache";
            UpstreamResult.WriteWeirHeaders(response, target, call.Attempts);
            end = await ForwardEventsAsync(response, stream, wantsUsage, context.RequestAborted);
        }
        catch (Exception exception)
        {
            // Before the settlement, which can take seconds: nobody reads this stream any more.
            stream.Dispose();
            if (context.RequestAborted.IsCancellationRequested)
            {
                await SettleBrokenAsync(ClientClosedRequest, ClientDisconnected);
                return;
            }

            if (exception is SseEventTooLargeException)
            {
                LogStreamBroken(logger, target.Provider, "an event larger than its limit");
                await SettleBrokenAsync(statusCode, ErrorCode.UpstreamInvalidResponse);
                return;
            }

            if (ProviderForwarder.IsTransportFailure(exception))
            {
                LogStreamBroken(logger, target.Provider, ProviderForwarder.DescribeReadFailure(exception));
                await SettleBrokenAsync(statusCode, ErrorCode.UpstreamUnavailable);
                return;
            }

            // A bug in Weir; the error handler can only cut the connection, unless nothing was sent yet.
            await SettleBrokenAsync(InternalError.StatusCode, InternalError.Code);
            throw;
        }

        if (end.Kind != StreamChunkKind.Done)
        {
            LogStreamBroken(logger, target.Provider, end.Kind is null ? "it ended without [DONE]" : "an error or unusable event");
            stream.Dispose();
            await SettleBrokenAsync(
                statusCode, end.Kind is null ? ErrorCode.UpstreamUnavailable : ErrorCode.UpstreamInvalidResponse);
            return;
        }

        // First the budget and the log row, then [DONE]: a client that has seen the end can rely on both.
        await SettleAnswerAsync(call, reservation, target, statusCode, estimate, end.Usage, end.FinishReason);
        try
        {
            await WriteEventAsync(response, "[DONE]"u8.ToArray(), context.RequestAborted);
        }
        catch (Exception) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client left with the whole answer; it is settled and logged.
        }

        Task SettleBrokenAsync(int status, ErrorCode errorCode) => FinishAsync(
            call, reservation, AttemptDecision.ForAbandoned(requestSent: true), estimated, status, errorCode);
    }

    /// <summary>
    /// Forwards every event up to the one that ends the answer, unchanged and in order. Only a chunk that holds nothing
    /// but usage is left out, unless the client asked for it.
    /// </summary>
    private static async Task<StreamEnd> ForwardEventsAsync(
        HttpResponse response, UpstreamStream stream, bool wantsUsage, CancellationToken aborted)
    {
        BilledTokens? usage = null;
        string? finishReason = null;
        StreamChunk? next = stream.First;
        while (next is { Kind: StreamChunkKind.Answer } chunk)
        {
            // Usage is cumulative: the last valid one counts, and they are never added up.
            usage = chunk.Usage ?? usage;
            finishReason = FinishReasons.Combine(finishReason, chunk.FinishReason);
            if (wantsUsage || !chunk.UsageOnly)
            {
                await WriteEventAsync(response, chunk.Data, aborted);
            }

            next = await stream.ReadAsync(aborted);
        }

        return new StreamEnd(next?.Kind, usage, finishReason);
    }

    /// <summary>Sends one event at once; data of several lines gets one <c>data</c> field per line, as it came.</summary>
    private static async Task WriteEventAsync(HttpResponse response, ReadOnlyMemory<byte> data, CancellationToken aborted)
    {
        var writer = response.BodyWriter;
        foreach (var line in data.Span.Split((byte)'\n'))
        {
            writer.Write("data: "u8);
            writer.Write(data.Span[line]);
            writer.Write("\n"u8);
        }

        writer.Write("\n"u8);
        await writer.FlushAsync(aborted);
    }

    /// <param name="Kind">What ended the answer: <c>[DONE]</c>, something unusable, or null for the end of the stream.</param>
    private readonly record struct StreamEnd(StreamChunkKind? Kind, BilledTokens? Usage, string? FinishReason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The stream of {Provider} broke after its first event ({Reason}); settling the reservation")]
    private static partial void LogStreamBroken(ILogger logger, string provider, string reason);
}
