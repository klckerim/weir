namespace Weir.Tests.Infrastructure;

/// <summary>Reads the gateway's event stream as a client does: one event at a time, each within a time limit.</summary>
public sealed class EventReader : IAsyncDisposable
{
    private readonly StreamReader _reader;
    private string _ahead = string.Empty;

    private EventReader(Stream stream) => _reader = new StreamReader(stream);

    public static async Task<EventReader> OpenAsync(HttpResponseMessage response) =>
        new(await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));

    /// <summary>The next event's data, or null at the end of the stream.</summary>
    public async Task<string?> NextAsync()
    {
        var line = await ReadLineAsync();
        if (line is null)
        {
            return null;
        }

        Assert.StartsWith("data: ", line, StringComparison.Ordinal);
        Assert.Equal(string.Empty, await ReadLineAsync());
        return line["data: ".Length..];
    }

    /// <summary>
    /// Until the first bytes of the next event are here, and leaves the rest unread. With an event larger than what the
    /// connection buffers, the gateway waits for the client from then on.
    /// </summary>
    public async Task WaitForTheNextToBeginAsync()
    {
        var first = new char[1];
        var read = await _reader.ReadAsync(first, TestContext.Current.CancellationToken).AsTask().WaitAsync(BudgetGateway.WaitLimit);
        Assert.Equal(1, read);
        _ahead += first[0];
    }

    /// <summary>Every event up to the end of the stream.</summary>
    public async Task<List<string>> RestAsync()
    {
        var events = new List<string>();
        while (await NextAsync() is { } data)
        {
            events.Add(data);
        }

        return events;
    }

    public ValueTask DisposeAsync()
    {
        _reader.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<string?> ReadLineAsync()
    {
        var line = await _reader.ReadLineAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(BudgetGateway.WaitLimit);
        var ahead = _ahead;
        _ahead = string.Empty;
        return line is null && ahead.Length == 0 ? null : ahead + line;
    }
}
