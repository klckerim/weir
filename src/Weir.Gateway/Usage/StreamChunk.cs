using System.Text.Json;

namespace Weir.Gateway.Usage;

public enum StreamChunkKind
{
    /// <summary>A JSON object that isn't an error: a part of the answer.</summary>
    Answer,

    /// <summary><c>[DONE]</c>: the answer is complete.</summary>
    Done,

    /// <summary>
    /// An error object, or no trustworthy JSON object at all. Never forwarded: an error's text can name the operator's
    /// organization (ADR-0007).
    /// </summary>
    Unusable,
}

/// <summary>One event of a streamed answer, as far as Weir looks into it (ADR-0007).</summary>
/// <param name="Data">The event's data as the provider sent it; valid until the next event is read.</param>
/// <param name="UsageOnly">Empty <c>choices</c> and a <c>usage</c> object: nothing in it for a client that didn't ask for usage.</param>
/// <param name="Usage">The usage so far, by SPEC §5.4's rule; null when there is none or it is malformed.</param>
/// <param name="FinishReason">One of <see cref="FinishReasons"/>' values, or null.</param>
public readonly record struct StreamChunk(
    ReadOnlyMemory<byte> Data, StreamChunkKind Kind, bool UsageOnly = false, BilledTokens? Usage = null, string? FinishReason = null)
{
    public static StreamChunk Parse(ReadOnlyMemory<byte> data)
    {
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
            if (root.ValueKind != JsonValueKind.Object
                || (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null))
            {
                return new StreamChunk(data, StreamChunkKind.Unusable);
            }

            var usageOnly = root.TryGetProperty("choices", out var choices)
                && choices.ValueKind == JsonValueKind.Array
                && choices.GetArrayLength() == 0
                && root.TryGetProperty("usage", out var usage)
                && usage.ValueKind == JsonValueKind.Object;
            return new StreamChunk(
                data, StreamChunkKind.Answer, usageOnly, ProviderUsage.Read(root), FinishReasons.Read(root));
        }
    }
}
