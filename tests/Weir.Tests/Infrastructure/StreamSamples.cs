using System.Text.Json;

namespace Weir.Tests.Infrastructure;

/// <summary>
/// Requests and chunks for the streaming tests. The chunks have the shapes measured on 2027-01-02 (docs/pricing-sources.md,
/// ADR-0007); only the texts are made up.
/// </summary>
public static class StreamSamples
{
    public const string Done = "[DONE]";

    /// <summary>A client that doesn't ask for usage.</summary>
    public const string Request = """{"model":"fast","messages":[{"role":"user","content":"hi"}],"stream":true}""";

    /// <summary>A client that does.</summary>
    public const string RequestWithUsage =
        """{"model":"fast","messages":[{"role":"user","content":"hi"}],"stream":true,"stream_options":{"include_usage":true}}""";

    /// <summary>Groq: 106 prompt + 1,713 completion, the same numbers three times in two chunks.</summary>
    public const long GroqTotal = 1_819;

    public const string GroqThinking =
        """{"id":"chatcmpl-g","object":"chat.completion.chunk","choices":[{"index":0,"delta":{"reasoning":"Let me think","channel":"analysis"},"logprobs":null,"finish_reason":null}]}""";

    public const string GroqFinish =
        """{"id":"chatcmpl-g","object":"chat.completion.chunk","choices":[{"index":0,"delta":{},"logprobs":null,"finish_reason":"stop"}],"x_groq":{"id":"req_1","usage":{"prompt_tokens":106,"completion_tokens":1713,"total_tokens":1819}},"usage":{"prompt_tokens":106,"completion_tokens":1713,"total_tokens":1819}}""";

    public const string GroqUsageOnly =
        """{"id":"chatcmpl-g","object":"chat.completion.chunk","choices":[],"usage":{"prompt_tokens":106,"completion_tokens":1713,"total_tokens":1819}}""";

    public static string[] Groq => [GroqThinking, Content("Hello"), Content(" there"), GroqFinish, GroqUsageOnly, Done];

    /// <summary>Gemini: usage grows on every chunk; thinking shows only in <c>total_tokens</c>.</summary>
    public const long GeminiTotal = 1_153;

    public static string[] Gemini =>
    [
        WithUsage("Hel", prompt: 38, completion: 1, total: 1_088),
        WithUsage("lo", prompt: 38, completion: 30, total: 1_117),
        WithUsage(" there", prompt: 38, completion: 66, total: 1_153, finishReason: "stop"),
        Done,
    ];

    /// <summary>A chunk with text and no usage.</summary>
    public static string Content(string text) =>
        $$$"""{"id":"chatcmpl-g","object":"chat.completion.chunk","choices":[{"index":0,"delta":{"content":{{{JsonSerializer.Serialize(text)}}}},"finish_reason":null}]}""";

    /// <summary>A provider's error in the middle of a stream; its text names the operator's organization.</summary>
    public const string Error = """{"error":{"message":"Rate limit reached in organization org_secret","code":"rate_limit_exceeded"}}""";

    /// <summary>Groq's other place for it: why it stopped a stream early (<c>XGroq.error</c> in its SDK), on an ordinary chunk.</summary>
    public const string GroqError =
        """{"id":"chatcmpl-g","object":"chat.completion.chunk","choices":[],"x_groq":{"id":"req_1","error":"Rate limit reached in organization org_secret"}}""";

    /// <summary>A choice's last chunk, with or without usage (106 prompt + 1,713 completion, like Groq's).</summary>
    public static string Finish(int index, bool withUsage) =>
        $$$"""{"choices":[{"index":{{{index}}},"delta":{},"finish_reason":"stop"}]{{{(withUsage ? ",\"usage\":{\"prompt_tokens\":106,\"completion_tokens\":1713,\"total_tokens\":1819}" : "")}}}}""";

    /// <summary>A request with more members, e.g. <c>"n":2</c>.</summary>
    public static string RequestWith(string members) =>
        $$$"""{"model":"fast","messages":[{"role":"user","content":"hi"}],"stream":true,{{{members}}}}""";

    /// <summary>A chunk with text and the usage so far.</summary>
    public static string WithUsage(string text, long prompt, long completion, long total, string? finishReason = null) =>
        $$$"""{"choices":[{"delta":{"content":{{{JsonSerializer.Serialize(text)}}},"role":"assistant"},"finish_reason":{{{JsonSerializer.Serialize(finishReason)}}},"index":0}],"object":"chat.completion.chunk","usage":{"completion_tokens":{{{completion}}},"prompt_tokens":{{{prompt}}},"total_tokens":{{{total}}}}}""";
}
