using System.Text;
using Weir.Gateway.Usage;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Unit;

/// <summary>What Weir keeps of a streamed answer: whether it is finished and what it costs at least (ADR-0007, points 8 and 10).</summary>
public sealed class StreamedAnswerTests
{
    private static readonly BilledTokens Reserved = new(100, 50);

    [Theory]
    [InlineData("""{"content":"one two three"}""", 3)]
    [InlineData("""{"reasoning":"one two three"}""", 3)]
    [InlineData("""{"reasoning_content":"one two three"}""", 3)]
    [InlineData("""{"reasoning":"one two three","reasoning_content":"one two three"}""", 3)] // the same text under two names
    [InlineData("""{"refusal":"one two three"}""", 3)]
    [InlineData("""{"content":"one two three","reasoning":"one two","refusal":"one"}""", 6)]
    [InlineData("""{"tool_calls":[{"index":0,"id":"c1","function":{"name":"one","arguments":"one two"}},{"function":{"arguments":"one"}}]}""", 4)]
    [InlineData("""{"function_call":{"name":"one","arguments":"one two"}}""", 3)]
    [InlineData("""{"role":"assistant","content":null,"channel":"analysis"}""", 0)]
    [InlineData("""{"content":{"not":"text"},"tool_calls":"none"}""", 0)]
    [InlineData("""{"content":""}""", 0)]
    [InlineData("null", 0)]
    public void Counts_every_text_of_a_chunk(string delta, long tokens)
    {
        Assert.Equal(tokens, Parse($$$"""{"choices":[{"index":0,"delta":{{{delta}}}}]}""").OutputTokens);
    }

    [Fact]
    public void Counts_all_choices_of_a_chunk()
    {
        var chunk = Parse("""{"choices":[{"index":0,"delta":{"content":"one"}},{"index":1,"delta":{"content":"one two"}}]}""");

        Assert.Equal(3, chunk.OutputTokens);
    }

    [Fact]
    public void Text_that_is_not_valid_utf16_counts_its_size()
    {
        // Reading it as a string throws; it must neither end the stream nor be free.
        var chunk = Parse("""{"choices":[{"index":0,"delta":{"content":"\ud800"}}]}""");

        Assert.Equal(StreamChunkKind.Answer, chunk.Kind);
        Assert.Equal(8, chunk.OutputTokens); // "\ud800" with its quotes
    }

    [Fact]
    public void Text_that_is_not_valid_utf8_is_counted_by_its_length()
    {
        // JsonDocument doesn't check the bytes inside a string; reading such a string throws.
        byte[] content = [.. """{"choices":[{"index":0,"delta":{"content":"ab"""u8, 0xFF, .. "\"}}]}"u8];
        byte[] reason = [.. """{"choices":[{"index":0,"delta":{},"finish_reason":"st"""u8, 0xFF, .. "\"}]}"u8];

        Assert.Equal(5, StreamChunk.Parse(content).OutputTokens); // three bytes with their quotes
        Assert.Equal([0L], StreamChunk.Parse(reason).FinishedChoices);
    }

    [Fact]
    public void Bills_the_largest_of_reservation_usage_and_counted_output()
    {
        var answer = new StreamedAnswer(choices: 1);
        Assert.Equal(Reserved, answer.AtLeast(Reserved));

        answer.Add(Chunk("one two three", usage: (10, 20)));
        Assert.Equal(Reserved, answer.AtLeast(Reserved));
        Assert.Equal(new BilledTokens(10, 20), answer.AtLeast(new BilledTokens(1, 1)));

        answer.Add(Chunk("one", usage: (10, 200)));
        Assert.Equal(new BilledTokens(10, 200), answer.AtLeast(Reserved));
    }

    [Fact]
    public void Counted_output_comes_on_top_of_the_reserved_prompt()
    {
        var answer = new StreamedAnswer(choices: 1);
        answer.Add(Chunk("one two three"));
        answer.Add(Chunk("one two"));

        Assert.Equal(new BilledTokens(100, 5), answer.AtLeast(new BilledTokens(100, 4)));
    }

    [Theory]
    [InlineData("\"stop\"", true)]
    [InlineData("\"length\"", true)]
    [InlineData("\"something_new\"", true)] // Weir doesn't know it, but the choice has ended
    [InlineData("\"\"", false)]
    [InlineData("null", false)]
    [InlineData("7", false)]
    public void Any_finish_reason_ends_a_choice(string reason, bool complete)
    {
        var answer = new StreamedAnswer(choices: 1);
        answer.Add(Parse($$$"""{"choices":[{"index":0,"delta":{},"finish_reason":{{{reason}}}}],"usage":{"prompt_tokens":1,"completion_tokens":1}}"""));

        Assert.Equal(complete, answer.IsComplete);
    }

    [Fact]
    public void Usage_may_come_after_the_last_finish_reason()
    {
        var answer = new StreamedAnswer(choices: 1);
        answer.Add(Parse(StreamSamples.Finish(0, withUsage: false)));
        Assert.False(answer.IsComplete);

        answer.Add(Parse(StreamSamples.GroqUsageOnly));
        Assert.True(answer.IsComplete);
    }

    [Fact]
    public void Choices_nobody_asked_for_do_not_finish_the_answer()
    {
        var answer = new StreamedAnswer(choices: 2);
        answer.Add(Parse(StreamSamples.Finish(0, withUsage: true)));
        answer.Add(Parse(StreamSamples.Finish(0, withUsage: true))); // the same one again
        answer.Add(Parse(StreamSamples.Finish(7, withUsage: true)));
        Assert.False(answer.IsComplete);

        answer.Add(Parse(StreamSamples.Finish(1, withUsage: true)));
        Assert.True(answer.IsComplete);
    }

    [Theory]
    [InlineData("""{"error":{"message":"no"}}""", false, StreamChunkKind.Error)]
    [InlineData("""{"message":"no"}""", true, StreamChunkKind.Error)]
    [InlineData("no", true, StreamChunkKind.Error)]
    [InlineData("""{"choices":[],"x_groq":{"id":"1","error":"no"}}""", false, StreamChunkKind.Error)]
    [InlineData("""{"choices":[],"x_groq":{"id":"1","error":null}}""", false, StreamChunkKind.Answer)]
    [InlineData("""{"choices":[],"x_groq":"no"}""", false, StreamChunkKind.Answer)]
    [InlineData("""{"error":null,"choices":[]}""", false, StreamChunkKind.Answer)]
    [InlineData("""{"message":"no"}""", false, StreamChunkKind.Answer)]
    [InlineData("no", false, StreamChunkKind.Unusable)]
    [InlineData("""{"error":{},"error":null}""", false, StreamChunkKind.Unusable)]
    [InlineData("[DONE]", false, StreamChunkKind.Done)]
    public void Tells_an_error_from_an_unusable_event(string data, bool namedError, StreamChunkKind kind)
    {
        Assert.Equal(kind, StreamChunk.Parse(Encoding.UTF8.GetBytes(data), namedError).Kind);
    }

    private static StreamChunk Parse(string data) => StreamChunk.Parse(Encoding.UTF8.GetBytes(data));

    private static StreamChunk Chunk(string text, (long Prompt, long Completion)? usage = null) => Parse(usage is var (prompt, completion)
        ? StreamSamples.WithUsage(text, prompt, completion, prompt + completion)
        : StreamSamples.Content(text));
}
