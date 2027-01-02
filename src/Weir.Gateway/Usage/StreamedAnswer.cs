using Weir.Gateway.Budget;

namespace Weir.Gateway.Usage;

/// <summary>
/// What Weir keeps of a streamed answer while it passes through: numbers, never text (ADR-0007, points 7 to 10).
/// </summary>
/// <param name="choices">How many choices the request asked for (<c>n</c>).</param>
public sealed class StreamedAnswer(long choices)
{
    private readonly HashSet<long> _finished = [];
    private long _outputTokens;

    /// <summary>The last valid usage. Usage is cumulative: the last one counts, and they are never added up.</summary>
    public BilledTokens? Usage { get; private set; }

    public string? FinishReason { get; private set; }

    /// <summary>
    /// Every choice has ended, and a usage came with the last one's end or after it: the answer is whole and its price
    /// final, even if <c>[DONE]</c> never arrives. A usage alone says nothing: Gemini sends one with every chunk.
    /// </summary>
    public bool IsComplete { get; private set; }

    public void Add(StreamChunk chunk)
    {
        Usage = chunk.Usage ?? Usage;
        FinishReason = FinishReasons.Combine(FinishReason, chunk.FinishReason);
        _outputTokens = Saturating.Add(_outputTokens, chunk.OutputTokens);
        foreach (var index in chunk.FinishedChoices ?? [])
        {
            if (index >= 0 && index < choices)
            {
                _finished.Add(index);
            }
        }

        IsComplete |= chunk.Usage is not null && _finished.Count == choices;
    }

    /// <summary>
    /// What an answer without a final usage is billed at: the largest of the reservation, the last usage seen and the
    /// reserved prompt with the output counted so far. The provider may have billed any of them (ADR-0003).
    /// </summary>
    public BilledTokens AtLeast(BilledTokens reserved)
    {
        var billed = reserved with { Output = Math.Max(reserved.Output, _outputTokens) };
        return Usage is { } usage && usage.Total > billed.Total ? usage : billed;
    }
}
