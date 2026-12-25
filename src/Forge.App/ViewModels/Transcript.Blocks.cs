using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using Forge.Abstractions;
using Forge.App.Changes.Markdown;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Providers;
using Forge.Core.Providers;
using Forge.Core.Storage;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>The question stub/receipt row at an <c>ask_user_question</c> call's place in the transcript.</summary>
internal sealed class TurnQuestionViewModel(ToolRowViewModel row) : TurnBlockViewModel
{
    public ToolRowViewModel Row { get; } = row;

    public override void RefreshText() => Row.RefreshText();
}

/// <summary>Base of the blocks inside a turn card: reply text, tool rows and notes, in arrival order.</summary>
internal abstract class TurnBlockViewModel : ObservableObject
{
    /// <summary>The card this block belongs to; set when the card adds it. The flat transcript row needs it to find its turn.</summary>
    public TurnCardViewModel? Turn { get; internal set; }

    /// <summary>Re-raises the block's text properties in the current UI language; see <see cref="TranscriptItemViewModel.RefreshText"/>.</summary>
    public virtual void RefreshText()
    {
    }
}

/// <summary>
/// One run of reply text. The text streams into a <see cref="StreamingMarkdown" /> document that commits block boundaries as
/// they close, so a flush hands the view only the new blocks and the unfinished tail instead of re-laying out the whole reply.
/// </summary>
internal sealed class TurnTextViewModel : TurnBlockViewModel
{
    private readonly StreamingMarkdown document = new();
    private LocText placeholder;
    private bool isStreaming = true;

    /// <summary>Raised on the UI thread after <see cref="Append"/> or <see cref="Complete"/> changed the document.</summary>
    public event EventHandler? ContentChanged;

    /// <summary>The incremental document the chat view renders.</summary>
    public StreamingMarkdown Document => document;

    public bool IsStreaming
    {
        get => isStreaming;
        private set => Set(ref isStreaming, value);
    }

    /// <summary>
    /// True for the stretches of reply text that were cut by a later step: they are the turn's narration, shown muted and
    /// clamped. A streaming stretch is the answer until a step cuts it off - the card sets this when it seals the text.
    /// </summary>
    public bool IsIntermediate
    {
        get => isIntermediate;
        internal set
        {
            if (Set(ref isIntermediate, value))
            {
                OnPropertyChanged(nameof(IsFinal));
                OnPropertyChanged(nameof(ToggleLabel));
            }
        }
    }

    private bool isIntermediate;
    private bool isExpanded;
    private bool wasLong;
    private RelayCommand? toggleCommand;

    public bool IsFinal => !isIntermediate;

    /// <summary>A narration longer than this opens clamped with a "show all" toggle; a short one has nothing to clamp.</summary>
    public bool IsLong => document.SourceLength > 240;

    /// <summary>Clamped and long enough to be clipped: the fade and the toggle hang off this one answer.</summary>
    public bool IsClamped => IsLong && !isExpanded;

    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (Set(ref isExpanded, value))
            {
                OnPropertyChanged(nameof(ToggleLabel));
                OnPropertyChanged(nameof(ClampMaxHeight));
                OnPropertyChanged(nameof(IsClamped));
            }
        }
    }


    public string ToggleLabel => isExpanded ? TurnBarText.CollapseAll : TurnBarText.ExpandAll;

    /// <summary>The narration's ceiling: three lines while clamped, none once the user asks for all of it.</summary>
    public double ClampMaxHeight => isExpanded ? double.PositiveInfinity : 57;

    /// <summary>The badge above a narration: what this text is, so it is never read as the turn's answer.</summary>
    public string Badge => TurnBarText.Narration;

    /// <summary>How far into the turn this text arrived: the narration's `+3.4s`, set by the card when it opens the block.</summary>
    public TimeSpan Offset { get; init; }

    public string BadgeTime => "+" + TextFormat.Duration(Offset);

    public RelayCommand ToggleCommand => toggleCommand ??= new RelayCommand(() => IsExpanded = !IsExpanded);


    /// <summary>Whether to show the "the model returned no text" placeholder instead of content.</summary>
    public bool HasPlaceholder => !placeholder.IsEmpty;

    /// <summary>The placeholder in the current language; empty unless the reply arrived empty.</summary>
    public string PlaceholderText => placeholder.Resolve();

    /// <summary>The reply's whole text, exactly as it arrived; the placeholder of a reply that never arrived is not text.</summary>
    public string CopyText => document.Source;

    public void Append(string chunk)
    {
        if (chunk.Length == 0)
        {
            return;
        }

        document.Append(chunk);
        var longNow = document.SourceLength > 240;
        if (longNow != wasLong)
        {
            wasLong = longNow;
            OnPropertyChanged(nameof(IsLong));
            OnPropertyChanged(nameof(IsClamped));
        }

        RaiseContentChanged();
    }

    /// <summary>Closes the reply; idempotent, so a text block cut off by a tool row can be sealed and finished alike.</summary>
    public void Complete()
    {
        if (!isStreaming)
        {
            return;
        }

        IsStreaming = false;
        document.Complete();
        if (document.IsEmpty)
        {
            placeholder = SessionStrings.TurnNoTextText();
            OnPropertyChanged(nameof(PlaceholderText));
            OnPropertyChanged(nameof(HasPlaceholder));
        }

        var longNow = document.SourceLength > 240;
        if (longNow != wasLong)
        {
            wasLong = longNow;
            OnPropertyChanged(nameof(IsLong));
            OnPropertyChanged(nameof(IsClamped));
        }

        RaiseContentChanged();
    }

    /// <summary>The turn ended on this text: it is the answer, not narration, and it is closed for good.</summary>
    internal void MarkFinal()
    {
        IsIntermediate = false;
        Complete();
    }

    public override void RefreshText()
    {
        OnPropertyChanged(nameof(PlaceholderText));
        OnPropertyChanged(nameof(ToggleLabel));
    }

    private void RaiseContentChanged() => ContentChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>
/// One stretch of the model's reasoning, in its turn card's own place in the block order. It streams like reply text but
/// carries no Markdown: collapsed (the default) the row shows the first line, opened it shows the whole text, so a long chain
/// of thought never pushes the answer out of sight. The row keeps only the gist once the stored message is known
/// (<see cref="TurnThinkingViewModel.FromStored"/> / <see cref="TurnThinkingViewModel.AttachSource"/>); the drawer reads
/// the text back from the store when the stretch is selected.
/// </summary>
internal sealed class TurnThinkingViewModel : TurnBlockViewModel
{
    private string? raw;
    private StringBuilder? text;
    private string? materialized;
    private string? gist;
    private string? loadedText;
    private TranscriptMessageSource? source;
    private long sourceSeq;
    private int sourceBlock;
    private Task textVerification = Task.CompletedTask;
    private bool isStreaming = true;
    /// <summary>True while the model is still reasoning: the timeline node wears the running state until it stops.</summary>
    public bool IsStreaming
    {
        get => isStreaming;
        private set => Set(ref isStreaming, value);
    }


    /// <summary>
    /// The reasoning as it arrived, with runs of blank lines collapsed to one: providers separate paragraphs with one or two
    /// empty lines, and three or more read as a hole in the block rather than as spacing.
    /// </summary>
    public string Text
    {
        get
        {
            if (loadedText is not null)
            {
                return loadedText;
            }

            if (materialized is not null)
            {
                return materialized;
            }

            if (text is { } buffer)
            {
                materialized = Collapse(buffer.ToString());
                return materialized;
            }

            if (raw is { } value)
            {
                materialized = Collapse(value);
                raw = materialized;
                return materialized;
            }

            return string.Empty;
        }
    }

    /// <summary>
    /// A reasoning stretch rebuilt from a stored message: only its gist and stored position are kept; the text itself is
    /// read back by the drawer when the step is selected (<see cref="LoadDrawerTextAsync"/>).
    /// </summary>
    internal static TurnThinkingViewModel FromStored(string storedText, TranscriptMessageSource messageSource, long seq, int blockIndex)
    {
        return new TurnThinkingViewModel
        {
            source = messageSource,
            sourceSeq = seq,
            sourceBlock = blockIndex,
            gist = FirstLine(storedText.AsSpan()),
        };
    }

    /// <summary>Whether the drawer needs the store to show this stretch's text.</summary>
    internal bool NeedsDrawerText =>
        source is not null && sourceSeq > 0 && loadedText is null && raw is null && text is null && materialized is null;

    /// <summary>The store check that verifies the stored block before the streamed text is dropped (tests await it).</summary>
    internal Task TextVerification => textVerification;

    /// <summary>
    /// Reads the stored block this stretch was written as (the drawer's one selected step). A block that is not found
    /// leaves the text unread rather than settling it empty, so a later attempt can still read it.
    /// </summary>
    internal async Task LoadDrawerTextAsync(CancellationToken ct)
    {
        if (source is null || sourceSeq <= 0)
        {
            return;
        }

        var stored = await source.ReadThinkingAsync(sourceSeq, sourceBlock, ct).ConfigureAwait(true);
        ct.ThrowIfCancellationRequested();
        if (stored is null)
        {
            return;
        }

        loadedText = Collapse(stored);
        OnPropertyChanged(nameof(Text));
    }

    /// <summary>Drops what the drawer loaded for this stretch (the selection moved or the drawer closed).</summary>
    internal void ReleaseDrawerText()
    {
        if (loadedText is null)
        {
            return;
        }

        loadedText = null;
        OnPropertyChanged(nameof(Text));
    }

    /// <summary>
    /// Binds a live stretch to the stored message it became and, once the store hands the block back, drops the text it
    /// streamed keeping only its gist: the drawer reads the text back by the stored position from now on. A missing block or
    /// a store failure keeps the streamed text and logs a line, so the drawer is never left empty.
    /// </summary>
    internal void AttachSource(TranscriptMessageSource messageSource, long seq, int blockIndex)
    {
        if (sourceSeq > 0)
        {
            return;
        }

        source = messageSource;
        sourceSeq = seq;
        sourceBlock = blockIndex;
        gist = ComputeGist();
        textVerification = VerifyAndDropTextAsync(seq, blockIndex);
    }

    private async Task VerifyAndDropTextAsync(long seq, int blockIndex)
    {
        string? stored;
        try
        {
            stored = await source!.ReadThinkingAsync(seq, blockIndex, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ArgumentException
            or ObjectDisposedException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Session.ZLogWarning($"drawer text read failed: {exception.GetType().Name}: {exception.Message}");
            return;
        }

        if (stored is null)
        {
            AppLogs.Session.ZLogWarning($"drawer text read failed: the thinking block {blockIndex} was not found at seq {seq}");
            return;
        }

        raw = null;
        text = null;
        materialized = null;
        OnPropertyChanged(nameof(Text));
    }

    private static string Collapse(string raw)
    {
        if (raw.IndexOf("\n\n", StringComparison.Ordinal) < 0)
        {
            return raw;
        }

        // One line break between paragraphs: the text block's own line height (1.6x the font size) is the spacing, so a
        // literal blank line would double it and read as a hole in the block.
        var builder = new StringBuilder(raw.Length);
        var newlines = 0;
        foreach (var character in raw)
        {
            if (character == '\n')
            {
                if (++newlines <= 1)
                {
                    builder.Append(character);
                }

                continue;
            }

            newlines = 0;
            builder.Append(character);
        }

        return builder.ToString();
    }

    public void Append(string chunk)
    {
        if (chunk.Length == 0)
        {
            return;
        }

        if (text is null && raw is null)
        {
            raw = chunk;
        }
        else
        {
            if (text is null)
            {
                text = new StringBuilder(raw!.Length + chunk.Length);
                text.Append(raw);
                raw = null;
            }

            text.Append(chunk);
        }

        materialized = null;
        OnPropertyChanged(nameof(Text));
    }

    /// <summary>
    /// The reasoning's first line, capped: what a list row can say about a reasoning step without materializing the whole text.
    /// Only the head of the buffer is read, so a step still streaming costs one small copy, and an already-read stretch reuses
    /// the string it materialized.
    /// </summary>
    internal string Gist => gist ?? ComputeGist();

    private string ComputeGist()
    {
        if (materialized is { } whole)
        {
            return FirstLine(whole.AsSpan());
        }

        var head = raw is { } value
            ? value.AsSpan(0, Math.Min(value.Length, GistScan))
            : text is { } buffer ? buffer.ToString(0, Math.Min(buffer.Length, GistScan)).AsSpan() : [];

        // A scan that ended mid-line cannot tell whether the line goes on: the cap is what marks it as cut.
        var cut = head.Length == GistScan && head.IndexOfAny('\r', '\n') < 0;
        var line = FirstLine(head);
        return cut ? line + "…" : line;
    }

    /// <summary>How much of a reasoning stretch the one-line gist reads; a row shows ~120 characters at 11px in the drawer.</summary>
    private const int GistScan = 240;

    /// <summary>The first non-empty line of <paramref name="text"/>, trimmed and capped for a list row.</summary>
    private static string FirstLine(ReadOnlySpan<char> text)
    {
        var remaining = text.TrimStart();
        while (!remaining.IsEmpty)
        {
            var end = remaining.IndexOfAny('\r', '\n');
            var line = end < 0 ? remaining : remaining[..end];
            if (!line.IsWhiteSpace())
            {
                var trimmed = line.Trim();
                return trimmed.Length <= GistLimit ? trimmed.ToString() : string.Concat(trimmed[..GistLimit], "…");
            }

            if (end < 0)
            {
                break;
            }

            remaining = remaining[(end + 1)..].TrimStart();
        }

        return string.Empty;
    }

    /// <summary>How much of that line the row keeps; the rest is the drawer's job.</summary>
    private const int GistLimit = 120;

    /// <summary>Closes the reasoning stretch; idempotent, like the reply text it precedes.</summary>
    public void Complete()
    {
        if (text is { } buffer)
        {
            raw = buffer.ToString();
            text = null;
        }

        if (isStreaming)
        {
            IsStreaming = false;
        }
    }

}

/// <summary>A note inside a turn card, such as a redirected or stopped sub-agent.</summary>
internal sealed class TurnNoticeViewModel(
    LocText text,
    bool isError,
    TimelineNodeKind kind = TimelineNodeKind.Notice,
    bool fromUser = false,
    string? fullText = null)
    : TurnBlockViewModel
{
    /// <summary>The note in the current language, resolved when the note is rendered.</summary>
    public string Text => text.Resolve();

    public bool IsError { get; } = isError;

    /// <summary>Which timeline node the note wears; a denied approval is <see cref="TimelineNodeKind.Approval"/>.</summary>
    public TimelineNodeKind Kind { get; } = kind;

    /// <summary>
    /// The note carries the user's own words (a delivered interjection): it reads at body size in the primary colour, like the
    /// message bubble it stands for, instead of the muted caption every other note uses.
    /// </summary>
    public bool FromUser { get; } = fromUser;

    /// <summary>
    /// The whole words the note stands for, uncapped. A delivered interjection's line on the card is capped, and once
    /// the chip has left the strip this hover is the only place the thousands of characters another session handed
    /// back stay readable. Every note but a text-bearing interjection leaves it null, and a null tip draws no tooltip.
    /// </summary>
    public string? FullText => fullText;

    public override void RefreshText() => OnPropertyChanged(nameof(Text));
}
