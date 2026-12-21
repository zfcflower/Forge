namespace Forge.Abstractions;

/// <summary>
/// What one model costs, in US dollars per one million tokens. Cache-read and cache-write are the two cheaper (or, for
/// writes, more expensive) cache paths providers bill separately; both are zero for models that do not bill them.
/// </summary>
public sealed record ModelPricing(double Input, double Output, double CacheRead, double CacheWrite)
{
    /// <summary>Every path at zero: a local or self-hosted model that costs nothing per token.</summary>
    public static ModelPricing None { get; } = new(0, 0, 0, 0);
}

/// <summary>
/// Which kinds of content a model accepts as input, as a bit set. A model that reports nothing leaves this unknown instead
/// of <see cref="None"/>, because "accepts no input" is not a state a chat model is ever in.
/// </summary>
[Flags]
public enum ModelInputs
{
    None = 0,
    Text = 1,
    Image = 2,
    Pdf = 4,
    Audio = 8,
    Video = 16,
}

/// <summary>
/// What one model can do beyond costing money: the content it takes as input, the reasoning steps it accepts and whether
/// its route carries chronological system updates natively. Every half may be unknown (<c>null</c>), because a catalog may
/// list one capability without the others.
/// </summary>
/// <param name="Inputs">The accepted input kinds, or <c>null</c> when the source said nothing about them.</param>
/// <param name="ReasoningSteps">
/// The reasoning steps the model accepts, ascending and always starting with <see cref="ThinkingEffort.Off"/>; <c>null</c>
/// means the source said nothing, which is not the same as "this model cannot think" (that is <c>[Off]</c>).
/// </param>
public sealed record ModelCapabilities(ModelInputs? Inputs, IReadOnlyList<ThinkingEffort>? ReasoningSteps)
{
    /// <summary>Nothing is known: neither the input kinds nor anything about reasoning or system updates.</summary>
    public static ModelCapabilities Unknown { get; } = new(null, null);

    /// <summary>
    /// Whether the model reasons at all, when a source said so without listing steps (a catalog entry often carries
    /// <c>reasoning: true</c> plus an on/off toggle). <c>null</c> is unknown; it is not the same as "does not reason".
    /// </summary>
    public bool? Reasoning { get; init; }

    /// <summary>
    /// Whether this Chat Completions route accepts a chronological <c>system</c> role message mid-conversation, the way
    /// OpenCode's catalog <c>capabilities.systemUpdates</c> declares it. <c>null</c> or <c>false</c> keeps the wrapped
    /// user-text fallback; Anthropic, Responses and Gemini routes decide native placement by their own protocol.
    /// </summary>
    public bool? SystemUpdates { get; init; }

    /// <summary>At least one half carries a value.</summary>
    public bool IsKnown => Inputs is not null || ReasoningSteps is not null || Reasoning is not null || SystemUpdates is not null;

    /// <summary>
    /// Field-wise merge, in the same direction as <see cref="ModelMetadata.With"/>: every field <paramref name="other"/>
    /// knows replaces the one here, every unknown field of <paramref name="other"/> leaves this value in place.
    /// </summary>
    public ModelCapabilities With(ModelCapabilities? other)
    {
        if (other is null || !other.IsKnown)
        {
            return this;
        }

        return new ModelCapabilities(other.Inputs ?? Inputs, other.ReasoningSteps ?? ReasoningSteps)
        {
            Reasoning = other.Reasoning ?? Reasoning,
            SystemUpdates = other.SystemUpdates ?? SystemUpdates,
        };
    }

    public bool Equals(ModelCapabilities? other) =>
        other is not null
        && Inputs == other.Inputs
        && Reasoning == other.Reasoning
        && SystemUpdates == other.SystemUpdates
        && StepsEqual(ReasoningSteps, other.ReasoningSteps);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Inputs);
        hash.Add(Reasoning);
        hash.Add(SystemUpdates);
        if (ReasoningSteps is not null)
        {
            hash.Add(ReasoningSteps.Count);
            for (var index = 0; index < ReasoningSteps.Count; index++)
            {
                hash.Add(ReasoningSteps[index]);
            }
        }

        return hash.ToHashCode();
    }

    private static bool StepsEqual(IReadOnlyList<ThinkingEffort>? left, IReadOnlyList<ThinkingEffort>? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null || left.Count != right.Count)
        {
            return false;
        }

        for (var index = 0; index < left.Count; index++)
        {
            if (left[index] != right[index])
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Everything the shell knows about one model: how large its context window is, how much one reply may spend, what it costs
/// and what it accepts. Every half may be unknown (<c>null</c>), and a provider that reports nothing leaves it unknown; the
/// session instrumentation then shows the token counts it does have instead of inventing a percentage or a price.
/// </summary>
/// <param name="MaxOutputTokens">
/// The largest single reply the model accepts, which is also the output reserve compaction must leave free. <c>null</c> when
/// no source named one.
/// </param>
/// <param name="InputLimit">
/// The largest prompt the model accepts (<c>models.dev</c> <c>limit.input</c>), when it states one separately from the
/// context window. <c>null</c> when no source named one.
/// </param>
public sealed record ModelMetadata(int? ContextWindow, ModelPricing? Pricing, int? MaxOutputTokens = null, int? InputLimit = null)
{
    /// <summary>Nothing is known: no window, no reply limit, no prices, no capabilities.</summary>
    public static ModelMetadata Unknown { get; } = new(null, null);

    /// <summary>What the model accepts, when any source described it.</summary>
    public ModelCapabilities? Capabilities { get; init; }

    /// <summary>
    /// True when this model's provider route is configured to compact natively instead of writing a text summary.
    /// </summary>
    public bool? NativeCompaction { get; init; }

    /// <summary>At least one half carries a value; a fully unknown metadata is never worth showing.</summary>
    public bool IsKnown =>
        ContextWindow is > 0 || Pricing is not null || MaxOutputTokens is > 0 || InputLimit is > 0 || Capabilities is { IsKnown: true } || NativeCompaction is not null;

    /// <summary>
    /// Field-wise merge: every field <paramref name="other"/> knows replaces the one here, every unknown field of
    /// <paramref name="other"/> leaves this value in place. Resolving metadata is a chain of these merges, ordered from
    /// the weakest source to the strongest, so the last merge wins wherever it speaks.
    /// </summary>
    public ModelMetadata With(ModelMetadata? other)
    {
        if (other is null || !other.IsKnown)
        {
            return this;
        }

        var capabilities = Capabilities is null
            ? other.Capabilities
            : other.Capabilities is null
                ? Capabilities
                : Capabilities.With(other.Capabilities);

        return new ModelMetadata(
            other.ContextWindow is > 0 ? other.ContextWindow : ContextWindow,
            other.Pricing ?? Pricing,
            other.MaxOutputTokens is > 0 ? other.MaxOutputTokens : MaxOutputTokens,
            other.InputLimit is > 0 ? other.InputLimit : InputLimit)
        {
            Capabilities = capabilities?.IsKnown == true ? capabilities : null,
            NativeCompaction = other.NativeCompaction ?? NativeCompaction,
        };
    }
}
