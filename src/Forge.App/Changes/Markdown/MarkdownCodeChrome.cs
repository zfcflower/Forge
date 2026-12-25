using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Controls.Documents;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.App.Workbench.Controls;

namespace Forge.App.Changes.Markdown;

/// <summary>
/// The header every fenced code block carries: the fence's info string on the left, an optional action button, and the copy
/// button. Shared by <see cref="MarkdownCodeBlock"/> and the Mermaid block (wave W11), which adds a source/diagram toggle as
/// its action - one owner for the copy affordance and for the language subscription keeps the two headers from drifting.
/// </summary>
internal sealed class MarkdownCodeHeader : Grid
{
    private readonly ICopyableText target;
    private readonly TextBlock label;
    private CopyTextButton? copy;

    /// <summary>The thread this header was attached on; a language notification from another one is not ours.</summary>
    private int attachedThread;

    /// <summary>Styles select by the base type; without this a sealed subclass matches none of the Grid styles.</summary>
    protected override Type StyleKeyOverride => typeof(Grid);

    /// <param name="target">What the copy button reads when pressed.</param>
    /// <param name="action">An extra button placed right of the label; null for a plain code block.</param>
    internal MarkdownCodeHeader(ICopyableText target, Control? action = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        this.target = target;
        Classes.Add("md-code-head");
        ColumnDefinitions = new ColumnDefinitions("*,Auto");

        label = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        label.Classes.Add("md-code-lang");

        Children.Add(label);
        if (action is not null)
        {
            Grid.SetColumn(action, 1);
            Children.Add(action);
        }
    }

    /// <summary>
    /// The block's copy badge, lazily created and positioned by the block that hosts it. It is only put in the tree where
    /// the block has no card around it (see <see cref="SelectableCard.Within"/>) - inside a reply the card's right-click is
    /// the copy affordance.
    /// </summary>
    internal CopyTextButton Copy
    {
        get
        {
            if (copy is not null)
            {
                return copy;
            }

            copy = new CopyTextButton { DataContext = target };
            copy.Classes.Add("corner-copy");
            AutomationProperties.SetAutomationId(copy, "md-code-copy");

            var icon = new FluentIcon { Width = 12, Height = 12 };
            icon.Bind(PathIcon.DataProperty, this.GetResourceObservable("IconCopy"));
            copy.Content = icon;
            LocalizeCopy();
            return copy;
        }
    }

    /// <summary>The fence info string; an empty one hides the label, which is what an unlabeled block shows.</summary>
    internal void SetLabel(string info)
    {
        label.Text = info;
        label.IsVisible = info.Length > 0;
    }

    /// <summary>
    /// Follows the UI language while shown: a reply rendered before a language switch stays on screen. The subscription lives
    /// only while attached, so a header that left the tree is not kept alive by the static event.
    /// </summary>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        attachedThread = Environment.CurrentManagedThreadId;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        if (copy is not null)
        {
            LocalizeCopy();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A header of a window whose session is gone still sits in the subscriber list of the process-wide
        // table; setting its tooltip from another thread would touch this control off the dispatcher that owns it.
        if (Environment.CurrentManagedThreadId == attachedThread && copy is not null)
        {
            LocalizeCopy();
        }
    }

    private void LocalizeCopy()
    {
        if (copy is null)
        {
            return;
        }

        var text = MarkdownStrings.ChangesMarkdownCopyCode;
        ToolTip.SetTip(copy, text);
        AutomationProperties.SetName(copy, text);
    }
}

/// <summary>
/// The body of a fenced code block: the block's text in a horizontally scrolling monospaced view. Shared so the Mermaid
/// block's "show source" state is the same widget as an ordinary code block instead of a second copy of it.
/// </summary>
internal sealed class MarkdownCodeTextView : ScrollViewer
{
    private readonly MarkdownCodeTextBlock text;
    private string value;
    private string language = string.Empty;
    private int version;
    private bool pending;
    private DispatcherTimer? settle;

    /// <summary>How long a streaming block's text must stay unchanged before it is tokenized again.</summary>
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(150);

    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    internal MarkdownCodeTextView(string value = "")
    {
        this.value = value;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        text = new MarkdownCodeTextBlock { Text = value };
        text.Classes.Add("md-code-text");
        // The code font is the user's preference (Appearance > code font, resource FontMono); bind it on the control itself so
        // no style-selector detail can leave the block on the inherited UI font.
        text.Bind(TextBlock.FontFamilyProperty, text.GetResourceObservable("FontMono"));
        text.Bind(TextBlock.FontSizeProperty, text.GetResourceObservable("FontSizeCode"));
        Content = text;
    }

    /// <summary>Wraps the code to the view's width instead of scrolling it sideways; see <see cref="MarkdownTextView.WrapCode"/>.</summary>
    internal void WrapCode()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        text.TextWrapping = TextWrapping.Wrap;
    }

    /// <summary>The current text; replacing it does not rebuild the view, which is what a streaming block relies on.</summary>
    internal string Text
    {
        get => value;
        set
        {
            if (this.value == value)
            {
                return;
            }

            this.value = value;
            if (text.Inlines is { Count: > 0 } existing)
            {
                existing.Clear();
                text.Inlines = null;
            }

            text.Text = value;
            // A streaming block changes on every flush; tokenizing each time would re-colour the whole block ten times a
            // second. The plain text shows immediately and the colours follow once the text has been still for a moment.
            ScheduleHighlight(settled: false);
        }
    }

    /// <summary>The fence's info string; its first word picks the grammar. An unknown or empty one keeps the text plain.</summary>
    internal void SetLanguage(string info)
    {
        var word = CodeHighlighter.FirstWord(info);
        if (word == language)
        {
            return;
        }

        language = word;
        ScheduleHighlight();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActualThemeVariantChanged += OnThemeChanged;
        ScheduleHighlight();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnThemeChanged;
        settle?.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnThemeChanged(object? sender, EventArgs e) => ScheduleHighlight();

    /// <summary>Coalesces bursts (a streaming block changes every flush) into one tokenization after the layout has settled.</summary>
    private void ScheduleHighlight(bool settled = true)
    {
        version++;
        if (!settled)
        {
            if (language.Length == 0 || TopLevel.GetTopLevel(this) is null)
            {
                return;
            }

            if (settle is null)
            {
                settle = new DispatcherTimer { Interval = SettleDelay };
                settle.Tick += (_, _) =>
                {
                    settle.Stop();
                    ScheduleHighlight();
                };
            }

            settle.Stop();
            settle.Start();
            return;
        }

        settle?.Stop();
        if (pending || language.Length == 0 || TopLevel.GetTopLevel(this) is null)
        {
            return;
        }

        pending = true;
        Dispatcher.UIThread.Post(Highlight, DispatcherPriority.Background);
    }

    private void Highlight()
    {
        pending = false;
        if (language.Length == 0 || TopLevel.GetTopLevel(this) is null)
        {
            return;
        }

        var seen = version;
        var dark = Forge.App.Editing.EditorSettings.Current.IsDarkTheme(ActualThemeVariant == ThemeVariant.Dark);
        var lines = CodeHighlighter.Tokenize(value, language, dark, out var rows);
        if (lines is null || seen != version)
        {
            if (seen == version && text.Inlines is { Count: > 0 } existing)
            {
                existing.Clear();
                text.Inlines = null;
                text.Text = value;
            }

            return;
        }

        // Adjacent tokens with equal (Brush, Style) are coalesced into a single Run, and plain line breaks fold into '\n'.
        var runs = new InlineCollection();
        var plain = new System.Text.StringBuilder();
        IBrush? runBrush = null;
        FontStyle runStyle = FontStyle.Normal;
        var hasRun = false;

        void FlushRun()
        {
            if (!hasRun || plain.Length == 0)
            {
                plain.Clear();
                hasRun = false;
                return;
            }

            if (runBrush is null && runStyle == FontStyle.Normal)
            {
                runs.Add(new Run(plain.ToString()));
            }
            else
            {
                runs.Add(new Run(plain.ToString()) { Foreground = runBrush, FontStyle = runStyle });
            }

            plain.Clear();
            hasRun = false;
        }

        void AppendSpan(ReadOnlySpan<char> text, IBrush? brush, FontStyle style)
        {
            if (text.IsEmpty)
            {
                return;
            }

            if (hasRun && (!ReferenceEquals(runBrush, brush) || runStyle != style))
            {
                FlushRun();
            }

            runBrush = brush;
            runStyle = style;
            hasRun = true;
            plain.Append(text);
        }

        for (var index = 0; index < rows.Length && index < lines.Length; index++)
        {
            if (index > 0)
            {
                AppendSpan("\n", null, FontStyle.Normal);
            }

            var row = rows[index].AsSpan().TrimEnd('\r');
            var at = 0;
            var lineTokens = lines[index];
            for (var t = 0; t < lineTokens.Length; t++)
            {
                var token = lineTokens[t];
                var start = Math.Min(token.Start, row.Length);
                var end = Math.Min(token.End, row.Length);
                if (start > at)
                {
                    AppendSpan(row[at..start], null, FontStyle.Normal);
                }

                if (end > start)
                {
                    AppendSpan(row[start..end], token.Brush, token.Style);
                }

                at = Math.Max(at, end);
            }

            if (at < row.Length)
            {
                AppendSpan(row[at..], null, FontStyle.Normal);
            }
        }

        FlushRun();
        // The runs fold every line break into "\n", so the plain text has to let go: a Text left beside the Inlines (it still
        // carries the "\r\n" a Windows-written JSON argument or tool output arrives with) is what the selection reads its
        // block length from, while the layout paints the runs - a drag then selected a few characters short of the pointer.
        text.Text = null;
        text.Inlines = runs;
    }
}
