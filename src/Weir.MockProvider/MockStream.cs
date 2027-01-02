using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Weir.MockProvider;

/// <summary>
/// The answer to <c>stream: true</c>: server-sent events in OpenAI's shape, one word per event (SPEC §5.8). In
/// <c>stream_break</c> and <c>stream_silence</c> it stops halfway, for trying what the gateway does then.
/// </summary>
internal sealed class MockStream(string model, bool withUsage, MockMode mode, TimeProvider clock, IOptions<MockProviderOptions> options)
    : IResult
{
    private const int PromptTokens = 10;

    // Long enough to press Stop, or to watch it break: about six seconds with the default pause.
    private static readonly string[] Words =
        """
        This is a mock completion that arrives word by word. It is deterministic, costs nothing and says nothing of
        interest. It is only long enough to see that a chat client shows an answer while it is still being written, to
        press Stop in the middle, and to find out what happens when the provider drops the connection or goes silent
        before the answer is complete.
        """.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries);

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        var response = httpContext.Response;
        var aborted = httpContext.RequestAborted;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        for (var i = 0; i < Words.Length; i++)
        {
            if (i == Words.Length / 2)
            {
                if (mode == MockMode.StreamBreak)
                {
                    httpContext.Abort();
                    return;
                }

                if (mode == MockMode.StreamSilence)
                {
                    // Ends when the caller gives up, like `hang`.
                    await Task.Delay(Timeout.InfiniteTimeSpan, clock, aborted);
                }
            }

            if (i > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(options.Value.StreamEventSeconds), clock, aborted);
            }

            await SendAsync(Chunk([new { Index = 0, Delta = new { Content = i == 0 ? Words[i] : ' ' + Words[i] }, FinishReason = (string?)null }]));
        }

        await SendAsync(Chunk([new { Index = 0, Delta = new { }, FinishReason = "stop" }]));
        if (withUsage)
        {
            await SendAsync(Chunk([], new MockUsage(PromptTokens, Words.Length, PromptTokens + Words.Length)));
        }

        await SendAsync("[DONE]");

        string Chunk(object[] choices, MockUsage? usage = null) => JsonSerializer.Serialize(
            new
            {
                Id = "chatcmpl-mock",
                Object = "chat.completion.chunk",
                Created = clock.GetUtcNow().ToUnixTimeSeconds(),
                Model = model,
                Choices = choices,
                Usage = usage,
            },
            SnakeCase);

        async Task SendAsync(string data)
        {
            await response.WriteAsync($"data: {data}\n\n", aborted);
            await response.Body.FlushAsync(aborted);
        }
    }

    private static readonly JsonSerializerOptions SnakeCase = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
}
