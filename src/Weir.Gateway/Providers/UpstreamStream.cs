using Weir.Gateway.Usage;

namespace Weir.Gateway.Providers;

/// <summary>
/// A provider's answer that is still arriving (ADR-0007). It exists only once its first usable event is there, so the
/// client can be answered. Disposing it ends the upstream call.
/// </summary>
public sealed class UpstreamStream : IDisposable
{
    private readonly HttpResponseMessage _response;
    private readonly SseReader _events;

    internal UpstreamStream(HttpResponseMessage response, SseReader events, StreamChunk first)
    {
        _response = response;
        _events = events;
        First = first;
    }

    /// <summary>The first usable event; valid until <see cref="ReadAsync"/> is called.</summary>
    public StreamChunk First { get; }

    /// <summary>
    /// The next event, or null when the provider closed the stream. Neither the attempt timeout nor the overall deadline
    /// applies any more; the caller's token carries the stream's own limits.
    /// </summary>
    /// <exception cref="SseEventTooLargeException">An event is larger than <c>Weir:MaxStreamEventBytes</c>.</exception>
    /// <exception cref="SseStreamTooLargeException">The stream is larger than <c>Weir:MaxStreamBytes</c>.</exception>
    public async ValueTask<StreamChunk?> ReadAsync(CancellationToken cancellationToken) =>
        await ReadChunkAsync(_events, cancellationToken);

    internal static async ValueTask<StreamChunk?> ReadChunkAsync(SseReader events, CancellationToken cancellationToken) =>
        await events.ReadAsync(cancellationToken) is { } data ? StreamChunk.Parse(data, events.IsErrorEvent) : null;

    public void Dispose() => _response.Dispose();
}
