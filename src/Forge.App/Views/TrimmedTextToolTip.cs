using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Forge.App.Views;

/// <summary>
/// Gives every trimmed <see cref="TextBlock"/> a tooltip with its full text: a text that fits shows none, one cut to an
/// ellipsis by a narrow column shows the whole of it on hover. Only tooltips this helper set are touched, so a text with
/// a tooltip of its own keeps it.
/// <para>The content is a block this helper owns and rewrites (<see cref="ToolTipText.Wrap(string?, out TextBlock)"/>), not
/// a plain string: <see cref="ToolTipText"/> dresses every tip as it loads, and the block is what this helper keeps current
/// while the pointer rests on the text. The tip still has to hang on the trimmed text - there is nowhere else to put it -
/// so the opening handler undoing the owner's one-line layout is what makes the whole text readable.</para>
/// </summary>
internal static class TrimmedTextToolTip
{
    private static readonly AttachedProperty<bool> OwnsTipProperty =
        AvaloniaProperty.RegisterAttached<TextBlock, bool>("OwnsTrimmedTip", typeof(TrimmedTextToolTip));

    /// <summary>The tip content this helper parked on a text, so the next change rewrites it instead of building another.</summary>
    private static readonly AttachedProperty<TextBlock?> TipContentProperty =
        AvaloniaProperty.RegisterAttached<TextBlock, TextBlock?>("TrimmedTipContent", typeof(TrimmedTextToolTip));

    private static bool installed;

    /// <summary>Hooks every TextBlock once per process; called while the application initializes.</summary>
    public static void Install()
    {
        if (installed)
        {
            return;
        }

        installed = true;
        Visual.BoundsProperty.Changed.AddClassHandler<TextBlock>(static (text, _) => Update(text));
        TextBlock.TextProperty.Changed.AddClassHandler<TextBlock>(static (text, _) => Update(text));
    }

    /// <summary>True when the text's laid-out lines were cut to an ellipsis.</summary>
    public static bool IsTrimmed(TextBlock text)
    {
        if (text.TextTrimming == TextTrimming.None || string.IsNullOrEmpty(text.Text) || text.Bounds.Width <= 0)
        {
            return false;
        }

        foreach (var line in text.TextLayout.TextLines)
        {
            if (line.HasCollapsed)
            {
                return true;
            }
        }

        return false;
    }

    private static void Update(TextBlock text)
    {
        var owns = text.GetValue(OwnsTipProperty);
        if (!owns && (text.TextTrimming == TextTrimming.None || text.Bounds.Width <= 0 || string.IsNullOrEmpty(text.Text) || ToolTip.GetTip(text) is not null))
        {
            return;
        }

        if (IsTrimmed(text))
        {
            if (text.GetValue(TipContentProperty) is { } content)
            {
                content.Text = text.Text;
                if (!owns)
                {
                    ToolTip.SetTip(text, content);
                }
            }
            else
            {
                ToolTip.SetTip(text, ToolTipText.Wrap(text.Text, out content));
                text.SetValue(TipContentProperty, content);
            }

            if (!owns)
            {
                text.SetValue(OwnsTipProperty, true);
            }
        }
        else if (owns)
        {
            text.ClearValue(ToolTip.TipProperty);
            text.ClearValue(OwnsTipProperty);
        }
    }
}
