using System.Text;
using Weir.Gateway.Providers;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Unit;

/// <summary>The event-stream parser (ADR-0007): only <c>data</c> matters, and no event is buffered beyond its limit.</summary>
public sealed class SseReaderTests
{
    private const int Limit = 1_000;
    private const long Unlimited = long.MaxValue;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("data: one\n\ndata: two\n\n")]
    [InlineData("data: one\r\n\r\ndata: two\r\n\r\n")]
    [InlineData("data:one\n\ndata:two\n\n")] // the space after the colon is optional
    [InlineData(": keep-alive\n\ndata: one\n: in between\n\n:\n\ndata: two\n\n")]
    [InlineData("event: message\nid: 7\nretry: 10\ndata: one\n\ndatabase: no\ndata: two\n\n")]
    [InlineData("\n\n\ndata: one\n\n\n\ndata: two\n\n")]
    [InlineData("data:\n\ndata: one\n\ndata\n\ndata: two\n\n")] // an event without data is no event
    [InlineData("data: one\n\ndata: two\n")] // no blank line after the last event
    [InlineData("data: one\n\ndata: two")]
    [InlineData("\uFEFFdata: one\n\ndata: two\n\n")]
    public async Task Reads_the_data_of_every_event(string stream)
    {
        Assert.Equal(["one", "two"], await ReadAsync(stream));
        Assert.Equal(["one", "two"], await ReadAsync(stream, bytesPerRead: 1));
    }

    [Theory]
    [InlineData("event: error\ndata: one\n\n", true)]
    [InlineData("event:error\r\ndata: one\r\n\r\n", true)]
    [InlineData("data: one\nevent: error\n\n", true)]
    [InlineData("data: one\nevent: error", true)]
    [InlineData("event: message\ndata: one\n\n", false)]
    [InlineData("event: error\nevent: message\ndata: one\n\n", false)] // the last one names the event
    [InlineData("event: error\n\ndata: one\n\n", false)] // an event without data is none, and its name goes with it
    [InlineData("events: error\ndata: one\n\n", false)]
    public async Task Says_whether_the_event_is_named_error(string stream, bool isError)
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(stream + (stream.EndsWith("\n\n", StringComparison.Ordinal) ? "data: two\n\n" : "")));
        var reader = new SseReader(source, Limit, Unlimited);

        Assert.NotNull(await reader.ReadAsync(CancellationToken));
        Assert.Equal(isError, reader.IsErrorEvent);
        await reader.ReadAsync(CancellationToken);
        Assert.False(reader.IsErrorEvent); // never kept for the next event
    }

    [Fact]
    public async Task Keeps_everything_after_the_first_space()
    {
        Assert.Equal(["  {\"a\": \"b: c\"} "], await ReadAsync("data:   {\"a\": \"b: c\"} \n\n"));
    }

    [Fact]
    public async Task Joins_several_data_lines_of_one_event()
    {
        Assert.Equal(["{\n\"a\":1}"], await ReadAsync("data: {\r\ndata: \"a\":1}\r\n\r\n"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(7)]
    public async Task Event_split_across_reads_is_put_together(int bytesPerRead)
    {
        // Also inside a UTF-8 character: ç is 2 bytes, 🍵 is 4.
        string[] sent = [StreamSamples.Content("çay 🍵"), StreamSamples.GroqFinish, StreamSamples.Done];

        Assert.Equal(sent, await ReadAsync(ScriptedStream.Events(sent), bytesPerRead));
        Assert.Equal(sent, await ReadAsync(ScriptedStream.Events(sent).ReplaceLineEndings("\r\n"), bytesPerRead));
    }

    [Fact]
    public async Task Many_events_in_one_read_come_out_one_by_one()
    {
        var sent = Enumerable.Range(0, 2_000).Select(i => StreamSamples.Content($"word {i}")).ToList();

        Assert.Equal(sent, await ReadAsync(ScriptedStream.Events([.. sent])));
    }

    [Fact]
    public async Task Empty_stream_has_no_events()
    {
        Assert.Empty(await ReadAsync(string.Empty));
        Assert.Empty(await ReadAsync(": only a comment\n\n"));
    }

    [Theory]
    [InlineData("\n", 1)]
    [InlineData("\n", 16_384)]
    [InlineData("\r\n", 1)]
    [InlineData("\r\n", 16_384)]
    public async Task Event_as_large_as_the_limit_is_read(string lineEnd, int bytesPerRead)
    {
        var data = new string('x', Limit - $"data: {lineEnd}".Length);

        Assert.Equal(
            ["a", data, "b"],
            await ReadAsync(ScriptedStream.Events("a", data, "b").ReplaceLineEndings(lineEnd), bytesPerRead));
        await Assert.ThrowsAsync<SseEventTooLargeException>(
            () => ReadAsync(ScriptedStream.Events(data + "x").ReplaceLineEndings(lineEnd), bytesPerRead));
    }

    [Theory]
    [InlineData("data: ", 1)]
    [InlineData("data: ", 16_384)]
    [InlineData(": a comment that never ends ", 16_384)]
    public async Task Event_over_the_limit_is_refused_without_buffering_more_than_the_limit(string start, int bytesPerRead)
    {
        var source = new ChunkedStream(Encoding.UTF8.GetBytes(start + new string('x', 1_000_000) + "\n\n"), bytesPerRead);
        var reader = new SseReader(source, Limit, Unlimited);

        await Assert.ThrowsAsync<SseEventTooLargeException>(() => reader.ReadAsync(CancellationToken).AsTask());

        // Not more than a whole event with its blank line could take.
        Assert.InRange(source.BytesRead, Limit, Limit + 2);
    }

    [Fact]
    public async Task Many_data_lines_count_together_against_the_limit()
    {
        var source = new ChunkedStream(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("data: xxxx\n", 100_000)) + "\n"), 16_384);
        var reader = new SseReader(source, Limit, Unlimited);

        await Assert.ThrowsAsync<SseEventTooLargeException>(() => reader.ReadAsync(CancellationToken).AsTask());
        Assert.InRange(source.BytesRead, Limit, Limit + 2);
    }

    [Fact]
    public async Task Comments_do_not_add_up_to_the_limit()
    {
        // Keep-alives while a model thinks: each one is dropped as soon as its line is complete.
        var stream = string.Concat(Enumerable.Repeat(": keep-alive\n", 10_000)) + "data: one\n\n";

        Assert.Equal(["one"], await ReadAsync(stream));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(16_384)]
    public async Task Stream_over_its_limit_is_refused_after_every_event_that_fits(int bytesPerRead)
    {
        var fits = ScriptedStream.Events("one", "two");

        // Exactly the limit is a normal end.
        var whole = new SseReader(new ChunkedStream(Encoding.UTF8.GetBytes(fits), bytesPerRead), Limit, fits.Length);
        Assert.Equal("one", await NextAsync(whole));
        Assert.Equal("two", await NextAsync(whole));
        Assert.Null(await NextAsync(whole));

        var source = new ChunkedStream(Encoding.UTF8.GetBytes(fits + ScriptedStream.Events("three", "four")), bytesPerRead);
        var reader = new SseReader(source, Limit, fits.Length);
        Assert.Equal("one", await NextAsync(reader));
        Assert.Equal("two", await NextAsync(reader));
        await Assert.ThrowsAsync<SseStreamTooLargeException>(() => NextAsync(reader));
        Assert.Equal(fits.Length + 1, source.BytesRead); // the one byte that shows there is more
    }

    [Fact]
    public async Task Comments_count_against_the_limit_of_the_stream()
    {
        // No event, so neither the event limit nor the count of events would ever end this one.
        var source = new ChunkedStream(
            Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(": keep-alive\n", 10_000)) + "data: one\n\n"), 16_384);
        var reader = new SseReader(source, Limit, 5_000);

        await Assert.ThrowsAsync<SseStreamTooLargeException>(() => NextAsync(reader));
        Assert.Equal(5_001, source.BytesRead);
    }

    [Fact]
    public async Task Read_failures_reach_the_caller()
    {
        var reader = new SseReader(new BrokenBodyStream(new IOException("reset")), Limit, Unlimited);

        await Assert.ThrowsAsync<IOException>(() => reader.ReadAsync(CancellationToken).AsTask());
    }

    private static async Task<string?> NextAsync(SseReader reader) =>
        await reader.ReadAsync(CancellationToken) is { } data ? Encoding.UTF8.GetString(data.Span) : null;

    private static async Task<List<string>> ReadAsync(string stream, int bytesPerRead = int.MaxValue)
    {
        var reader = new SseReader(new ChunkedStream(Encoding.UTF8.GetBytes(stream), bytesPerRead), Limit, Unlimited);
        var events = new List<string>();
        while (await reader.ReadAsync(CancellationToken) is { } data)
        {
            events.Add(Encoding.UTF8.GetString(data.Span));
        }

        return events;
    }

    /// <summary>Gives out at most <paramref name="bytesPerRead"/> bytes at a time, like a slow connection.</summary>
    private sealed class ChunkedStream(byte[] content, int bytesPerRead) : MemoryStream(content)
    {
        public long BytesRead => Position;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, bytesPerRead)], cancellationToken);
    }
}
