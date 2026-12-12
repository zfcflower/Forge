using System.Globalization;

namespace Forge.Abstractions;

/// <summary>
/// An integer tool argument whose upper bound is a budget rather than a fact: what the caller asked for against what the
/// answer can carry. A budget is clamped, and the tool puts <see cref="Note"/> in front of the model - a value silently
/// reduced to the ceiling is a lie about what actually ran, and that lie is the whole difference between a helpful answer
/// and one the model cannot reason about. A value below the semantic floor (a line number before the first, a negative
/// count) is a malformed call instead, so it never reaches here: each tool refuses it with its own argument error, exactly
/// as it did before, because only the tool knows what its own floor means.
/// <para>The other end is a budget too: a character budget under the smallest answer worth returning is <em>raised</em> to that
/// floor and says so (<c>totalChars 500 requested · raised to 1000</c>) instead of failing the call, because refusing a value
/// the tool can simply lift costs the model a whole turn for nothing.</para>
/// <para>The wording lives here so every tool says the same sentence: <c>limit 50000 requested · capped at 20000</c>, one part
/// of a fact marker (<see cref="HarnessMarkers.FactJoin"/>) rather than a line of its own syntax.</para>
/// </summary>
public readonly record struct ToolNumber(int Value, string? Note)
{
    /// <summary>The one sentence a capped request produces; a tool that already renders it another way must not.</summary>
    public static string CappedText(string name, int requested, int maximum) => string.Concat(
        name,
        " ",
        requested.ToString(CultureInfo.InvariantCulture),
        " requested · capped at ",
        maximum.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// The value that will actually be used, plus the sentence that says so when the request was above the ceiling. A tool
    /// keeps <see cref="Note"/> in the result it returns: dropping it is the silent clamp this type exists to make visible.
    /// </summary>
    public static ToolNumber Capped(string name, int requested, int maximum) =>
        requested > maximum
            ? new ToolNumber(maximum, CappedText(name, requested, maximum))
            : new ToolNumber(requested, null);

    /// <summary>The sentence a raised floor produces; the mirror of <see cref="CappedText"/>.</summary>
    private static string RaisedText(string name, int requested, int minimum) => string.Concat(
        name,
        " ",
        requested.ToString(CultureInfo.InvariantCulture),
        " requested · raised to ",
        minimum.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// A value held between two <em>budgets</em>: raised to <paramref name="minimum"/> when the request is under it, capped at
    /// <paramref name="maximum"/> when it is over it, with the sentence that says which happened. Both ends are lifted by the
    /// tool itself, so neither is a reason to fail the call - a floor here is never a semantic bound (a line number before the
    /// first line stays an argument error, because only the tool knows which of the two a bound is).
    /// </summary>
    public static ToolNumber Bounded(string name, int requested, int minimum, int maximum) =>
        requested < minimum
            ? new ToolNumber(minimum, RaisedText(name, requested, minimum))
            : requested > maximum
                ? new ToolNumber(maximum, CappedText(name, requested, maximum))
                : new ToolNumber(requested, null);
}
