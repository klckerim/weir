using System.Runtime.InteropServices;
using System.Text.Json;
using Weir.Gateway.Budget;

namespace Weir.Gateway.Usage;

public enum StreamChunkKind
{
    /// <summary>A JSON object that isn't an error: a part of the answer.</summary>
    Answer,

    /// <summary><c>[DONE]</c>: the answer is complete.</summary>
    Done,

    /// <summary>
    /// The provider reports an error instead of (more of) an answer. Never forwarded: its text can name the operator's
    /// organization (ADR-0007).
    /// </summary>
    Error,

    /// <summary>No trustworthy JSON object. Never forwarded either.</summary>
    Unusable,
}

/// <summary>One event of a streamed answer, as far as Weir looks into it (ADR-0007).</summary>
/// <param name="Data">The event's data as the provider sent it; valid until the next event is read.</param>
/// <param name="UsageOnly">Empty <c>choices</c> and a <c>usage</c> object: nothing in it for a client that didn't ask for usage.</param>
/// <param name="Usage">The usage so far, by SPEC §5.4's rule; null when there is none or it is malformed.</param>
/// <param name="FinishReason">One of <see cref="FinishReasons"/>' values, or null.</param>
/// <param name="FinishedChoices">The index of every choice that ends with this chunk, for whatever reason; null for none.</param>
/// <param name="OutputTokens">The tokens of the text in this chunk, counted by Weir. Hidden thinking isn't in it.</param>
public readonly record struct StreamChunk(
    ReadOnlyMemory<byte> Data,
    StreamChunkKind Kind,
    bool UsageOnly = false,
    BilledTokens? Usage = null,
    string? FinishReason = null,
    IReadOnlyList<long>? FinishedChoices = null,
    long OutputTokens = 0)
{
    /// <param name="isErrorEvent">The event is named <c>error</c>: then it is one, whatever its data looks like.</param>
    public static StreamChunk Parse(ReadOnlyMemory<byte> data, bool isErrorEvent = false)
    {
        if (isErrorEvent)
        {
            return new StreamChunk(data, StreamChunkKind.Error);
        }

        if (data.Span.Trim(" \t\r\n"u8).SequenceEqual("[DONE]"u8))
        {
            return new StreamChunk(data, StreamChunkKind.Done);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(data, ProviderUsage.Strict);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Not JSON, or an object with a duplicate or unreadable key, which could hide an error or a smaller usage.
            return new StreamChunk(data, StreamChunkKind.Unusable);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new StreamChunk(data, StreamChunkKind.Unusable);
            }

            if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
            {
                return new StreamChunk(data, StreamChunkKind.Error);
            }

            var usageOnly = false;
            List<long>? finished = null;
            long tokens = 0;
            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array)
            {
                usageOnly = choices.GetArrayLength() == 0
                    && root.TryGetProperty("usage", out var usage)
                    && usage.ValueKind == JsonValueKind.Object;
                foreach (var choice in choices.EnumerateArray())
                {
                    if (choice.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (IsFinished(choice) && TryReadIndex(choice, out var index))
                    {
                        (finished ??= []).Add(index);
                    }

                    if (TryGetObject(choice, "delta", out var delta))
                    {
                        tokens = Saturating.Add(tokens, CountDelta(delta));
                    }
                }
            }

            return new StreamChunk(
                data, StreamChunkKind.Answer, usageOnly, ProviderUsage.Read(root), FinishReasons.Read(root), finished, tokens);
        }
    }

    /// <summary>Any text counts, not only the reasons Weir knows: whatever it says, the choice has ended.</summary>
    private static bool IsFinished(JsonElement choice) =>
        choice.TryGetProperty("finish_reason", out var reason)
        && reason.ValueKind == JsonValueKind.String
        && JsonMarshal.GetRawUtf8Value(reason).Length > "\"\"".Length;

    /// <summary>A choice without an index is the first one: a provider may leave it out when there is only one.</summary>
    private static bool TryReadIndex(JsonElement choice, out long index)
    {
        index = 0;
        return !choice.TryGetProperty("index", out var value)
            || (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out index));
    }

    private static long CountDelta(JsonElement delta)
    {
        var tokens = CountText(delta, "content")
            // Two names for the same text; a provider that sends both bills it once.
            + Math.Max(CountText(delta, "reasoning"), CountText(delta, "reasoning_content"))
            + CountText(delta, "refusal")
            + CountFunction(delta, "function_call");
        if (delta.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
        {
            foreach (var call in calls.EnumerateArray())
            {
                if (call.ValueKind == JsonValueKind.Object)
                {
                    tokens += CountFunction(call, "function");
                }
            }
        }

        return tokens;
    }

    private static long CountFunction(JsonElement parent, string name) =>
        TryGetObject(parent, name, out var function) ? CountText(function, "name") + CountText(function, "arguments") : 0;

    private static long CountText(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return 0;
        }

        try
        {
            return TokenEstimator.CountOutput(value.GetString()!);
        }
        catch (InvalidOperationException)
        {
            // An unpaired surrogate escape ("\ud800") or a byte that isn't UTF-8: not text, but not free either.
            return JsonMarshal.GetRawUtf8Value(value).Length;
        }
    }

    private static bool TryGetObject(JsonElement parent, string name, out JsonElement value) =>
        parent.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object;
}
