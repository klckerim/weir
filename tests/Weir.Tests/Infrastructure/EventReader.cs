namespace Weir.Tests.Infrastructure;

/// <summary>Reads the gateway's event stream as a client does: one event at a time, each within a time limit.</summary>
public sealed class EventReader : IAsyncDisposable
{
    private readonly StreamReader _reader;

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

    private Task<string?> ReadLineAsync() =>
        _reader.ReadLineAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(BudgetGateway.WaitLimit);
}
