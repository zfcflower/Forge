using Avalonia.Media;

namespace Forge.App.Appearance;

/// <summary>
/// The stored font preference (a comma separated chain of family names) as a <see cref="FontFamily"/>. A chain is applied in
/// order: the first installed family draws the text and the following ones supply the glyphs it lacks, because
/// <c>FontFamily</c> turns a list of names into a composite family. One place decides what an empty chain means, so the
/// applier, the terminal and the settings preview cannot disagree.
/// </summary>
internal static class FontFamilyChain
{
    /// <summary>What the preference text separates families with, and what the settings tags field joins them with.</summary>
    public const string Separator = ", ";

    /// <summary>
    /// The family a stored chain denotes. An empty chain is <see cref="FontFamily.Default"/>, i.e. the OS default family: the
    /// appearance page's "no family picked" state, and what an old settings file that only carried the key's default once
    /// means. A chain that does not parse still throws, so the caller can keep the previous family.
    /// </summary>
    public static FontFamily Parse(string? chain) =>
        string.IsNullOrWhiteSpace(chain) ? FontFamily.Default : FontFamily.Parse(chain);

    /// <summary>The family names of a chain, in order, without blank segments.</summary>
    public static IReadOnlyList<string> Split(string? chain) =>
        string.IsNullOrWhiteSpace(chain)
            ? []
            : chain.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The preference text for an ordered list of family names; empty for no family at all.</summary>
    public static string Join(IEnumerable<string> names) => string.Join(Separator, names);
}
