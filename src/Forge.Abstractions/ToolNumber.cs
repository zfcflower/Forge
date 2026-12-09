using System.Globalization;

namespace Forge.Abstractions;

/// <summary>
/// An integer tool argument whose upper bound is a budget rather than a fact: what the caller asked for against what the
/// answer can carry. A budget is clamped, and the tool puts <see cref="Note"/> in front of the model - a value silently
/// reduced to the ceiling is a lie about what actually ran, and that lie is the whole difference between a helpful answer
/// and one the model cannot reason about. A value below the semantic floor (a line number before the first, a negative
/// count) is a malformed call instead, so it never reaches here: each tool refuses it with its own argument error, exactly
/// as it did before, because only the tool knows what its own floor means.
/// <para>The wording lives here so every tool says the same sentence: <c>limit 50000 requested, capped at 20000</c>.</para>
/// </summary>
public readonly record struct ToolNumber(int Value, string? Note)
{
    /// <summary>The one sentence a capped request produces; a tool that already renders it another way must not.</summary>
    public static string CappedText(string name, int requested, int maximum) => string.Concat(
        name,
        " ",
        requested.ToString(CultureInfo.InvariantCulture),
        " requested, capped at ",
        maximum.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// The value that will actually be used, plus the sentence that says so when the request was above the ceiling. A tool
    /// keeps <see cref="Note"/> in the result it returns: dropping it is the silent clamp this type exists to make visible.
    /// </summary>
    public static ToolNumber Capped(string name, int requested, int maximum) =>
        requested > maximum
            ? new ToolNumber(maximum, CappedText(name, requested, maximum))
            : new ToolNumber(requested, null);
}
