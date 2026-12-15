using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Forge.App.Appearance;
using Forge.App.Preferences;

namespace Forge.App.Services;

/// <summary>
/// The colours one Mermaid diagram is painted in, as <c>#RRGGBB</c> strings, plus the two CSS <c>font-family</c> values
/// its text is drawn with: what Mermaider's <c>RenderOptions</c> takes and what <see cref="MermaidSvgColors"/> resolves the
/// SVG's CSS against. Colours are derived from the host's theme tokens so a diagram follows light/dark like every other
/// block, with opaque fallbacks for a host that has no theme resources. The font families are the interface and code
/// chains the rest of the window uses: Mermaider writes its own five-name fallback list into the SVG, which Svg.Skia
/// probes one family at a time for every label.
/// </summary>
internal readonly record struct MermaidPalette(
    string Background,
    string Foreground,
    string Accent,
    string Muted,
    string Surface,
    string Border,
    string Line,
    string Font,
    string MonoFont)
{
    /// <summary>Used when a resource is missing or is not a solid colour; matches the light theme tokens.</summary>
    internal static MermaidPalette Fallback { get; } = new(
        "#FAFAFD", "#202020", "#0063C1", "#63646B", "#F0F0F3", "#E4E5E6", "#63646B",
        CssFamily(FontFamilyChain.Split(AppPreferences.DefaultUiFontFamily)),
        CssFamily(FontFamilyChain.Split(AppPreferences.DefaultCodeFontFamily)));

    /// <summary>
    /// Reads the theme tokens from <paramref name="scope"/> for its current variant. Called when a render starts (and again on
    /// a theme switch), never per frame: resource lookups are cheap but not free, and the palette is part of the cache key.
    /// </summary>
    internal static MermaidPalette FromTheme(StyledElement scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var variant = scope.ActualThemeVariant;
        return new MermaidPalette(
            Read(scope, variant, "WindowBackgroundBrush", Fallback.Background),
            Read(scope, variant, "TextPrimaryBrush", Fallback.Foreground),
            Read(scope, variant, "BrandActionBrush", Fallback.Accent),
            Read(scope, variant, "TextMutedBrush", Fallback.Muted),
            Read(scope, variant, "SurfaceSubtleBrush", Fallback.Surface),
            Read(scope, variant, "BorderBrush", Fallback.Border),
            Read(scope, variant, "TextMutedBrush", Fallback.Line),
            ReadFamily(scope, variant, FontResourceKeys.Ui, Fallback.Font),
            ReadFamily(scope, variant, FontResourceKeys.Mono, Fallback.MonoFont));
    }

    /// <summary>The identity of this palette in the render cache: two themes that map to the same colours and fonts share a picture.</summary>
    internal string CacheKey => string.Concat(Background, ",", Foreground, ",", Accent, ",", Muted, ",", Surface, ",", Border, ",", Line, ",", Font, ",", MonoFont);

    /// <summary>The same colours under the CSS variable names Mermaider writes into the SVG root.</summary>
    internal Dictionary<string, string> Variables() => new(StringComparer.Ordinal)
    {
        ["--bg"] = Background,
        ["--fg"] = Foreground,
        ["--accent"] = Accent,
        ["--muted"] = Muted,
        ["--surface"] = Surface,
        ["--border"] = Border,
        ["--line"] = Line,
    };

    /// <summary>
    /// A font chain as a CSS <c>font-family</c> value: one quoted family per name, a generic keyword left bare (a quoted
    /// <c>'sans-serif'</c> names a family nothing installs). Blank names and Avalonia's <c>$Default</c> placeholder are
    /// skipped, so an unresolved family gives an empty string and the caller keeps its fallback.
    /// </summary>
    internal static string CssFamily(IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var builder = new StringBuilder();
        foreach (var raw in names)
        {
            var name = raw.Trim();
            if (name.Length == 0 || name[0] == '$')
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append(", ");
            }

            if (IsGenericFamily(name))
            {
                builder.Append(name);
                continue;
            }

            builder.Append('\'')
                .Append(name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal))
                .Append('\'');
        }

        return builder.ToString();
    }

    private static bool IsGenericFamily(string name) => name.ToLowerInvariant() is
        "serif" or "sans-serif" or "monospace" or "cursive" or "fantasy" or "system-ui"
        or "ui-serif" or "ui-sans-serif" or "ui-monospace" or "ui-rounded" or "emoji" or "math" or "fangsong";

    private static string ReadFamily(StyledElement scope, ThemeVariant variant, string key, string fallback)
    {
        if (scope.TryFindResource(key, variant, out var value) && value is FontFamily family)
        {
            var css = CssFamily(family.FamilyNames);
            if (css.Length > 0)
            {
                return css;
            }
        }

        return fallback;
    }

    private static string Read(StyledElement scope, ThemeVariant variant, string key, string fallback) =>
        scope.TryFindResource(key, variant, out var value) && value is ISolidColorBrush { Color: var color }
            ? $"#{color.R:X2}{color.G:X2}{color.B:X2}"
            : fallback;
}
