using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Forge.App.Views;

/// <summary>
/// The one place a tooltip's ink, type and text layout are decided, for every tip in the app.
/// <para><b>A tip is not a style scope.</b> Avalonia lays a tip's content out under the control that owns it, so every rule
/// written for that control reaches the tip's text: a tip hung on a <c>Button.tinted</c> took <c>Button.tinted TextBlock</c>'s
/// brand ink and one on a <c>Button.primary</c> took white - both unreadable on the card. Painting the <see cref="ToolTip"/>
/// control does not fix it either: the app's bare <c>TextBlock</c> style (`Resources/Controls.axaml`) outranks inheritance
/// for the text node the presenter builds. A <b>local</b> value outranks every style, so the tip's text carries its ink as a
/// local binding to the card's tokens and no owner's tier can repaint it. That is why ink is decided here and nowhere
/// else.</para>
/// <para><b>Every tip comes through <see cref="Install"/>.</b> Views keep writing what they mean and nothing more -
/// <c>ToolTip.Tip="…"</c> for a line of text, a panel for two - and the tip is dressed as it loads: every text inside it
/// takes the card's ink and the whole of itself. A string tip stays a string, so a tip bound to a view model keeps
/// updating, and a view's own choice of ink does not survive: the card reads the same wherever it opens. Avalonia copies
/// the owner's text layout onto a tip that hangs on a <see cref="TextBlock"/>, so a trimmed one-line owner would otherwise
/// force <c>MaxLines=1</c> and an ellipsis onto the tip and hide most of what it says.</para>
/// <para>A caller that publishes a text a reader can only read here (a tab's task, a gauge's readings, a trimmed text) asks
/// <see cref="Wrap(string?, out TextBlock)"/> for a block and keeps its text current; everything else needs no code.</para>
/// </summary>
internal static class ToolTipText
{
    /// <summary>Width a wrapped tip asks for: inside the tooltip's own cap (Fluent's theme sets <c>MaxWidth</c> = 320).</summary>
    public const double MaxWidth = 300;

    private static bool installed;

    /// <summary>A tip's content, wrapping inside the cap; <paramref name="block"/> is what a caller rewrites later.</summary>
    public static TextBlock Wrap(string? text, out TextBlock block)
    {
        block = new TextBlock { Text = text ?? string.Empty, TextWrapping = TextWrapping.Wrap, MaxWidth = MaxWidth };
        Dress(block);
        return block;
    }

    /// <summary>The same content for a caller that never rewrites it.</summary>
    public static TextBlock Wrap(string? text) => Wrap(text, out _);

    /// <summary>Brings every tooltip to the card's rules; called once while the application initializes.</summary>
    public static void Install()
    {
        if (installed)
        {
            return;
        }

        installed = true;

        // On the tip, not on its owner: the popup is where the text lives, and for a string tip the presenter builds that
        // text from the content - nothing else can reach it. It is in the tree by the time the popup loads, and every open
        // rebuilds it, so this runs on each one.
        ToolTip.LoadedEvent.AddClassHandler<ToolTip>(static (tip, _) => Dress(tip));
    }

    /// <summary>Every text of one tip, wherever the view put it: the presenter's own for a string, the content's nodes.</summary>
    private static void Dress(ToolTip tip)
    {
        foreach (var text in tip.GetVisualDescendants().OfType<TextBlock>())
        {
            Dress(text);
        }
    }

    /// <summary>
    /// The card's ink and type as local values - so no rule for the owner's tier can win - and the whole of the text on as
    /// many lines as it needs, undoing the owner's layout that Avalonia copied onto it: a one-line owner brings its line cap
    /// and its trim, and the tip wraps whatever tier the bare <c>TextBlock</c> style happens to be in.
    /// </summary>
    private static void Dress(TextBlock text)
    {
        text.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("TextPrimaryBrush"));
        text.Bind(TextBlock.FontSizeProperty, new DynamicResourceExtension("FontSizeSm"));
        text.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        text.SetValue(TextBlock.MaxLinesProperty, 0);
        text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.None);
    }
}