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

/// <summary>What one compaction row reads as; the state decides its shape, never a second flag beside it.</summary>
internal enum CompactionRowKind
{
    /// <summary>A compaction still writing its summary: the notice box with the summary streaming inline.</summary>
    Running,

    /// <summary>The newest completed compaction: the divider the transcript's context was cut at.</summary>
    Divider,

    /// <summary>An older completed compaction a later one replaced: a quiet secondary row, no boundary of its own.</summary>
    Superseded,

    /// <summary>A compaction that failed: nothing was compacted.</summary>
    Failed,

    /// <summary>A compaction an interruption settled: nothing was compacted.</summary>
    Interrupted,
}

/// <summary>
/// One compaction row's own content: a boundary divider (collapsed behind the row's own summary), a superseded secondary
/// row, the running/failed notice box, and the spend and summary all of them read from.
/// </summary>
internal sealed class CompactionViewModel : NotifyingObject
{
    private readonly StringBuilder summary = new();
    private string? rendered;
    private bool dirty;
    private TokenUsage? usage;
    private CompactionRowKind kind;
    private bool isExpanded;
    private RelayCommand? toggleCommand;

    public CompactionRowKind Kind => kind;

    /// <summary>The transcript's current boundary: drawn as the divider the context was cut at.</summary>
    public bool IsDivider => kind == CompactionRowKind.Divider;

    /// <summary>A checkpoint a later compaction replaced: one quiet line that still opens its summary.</summary>
    public bool IsSuperseded => kind == CompactionRowKind.Superseded;

    /// <summary>Failed or interrupted: the row has to say nothing was compacted, not that this is a boundary.</summary>
    public bool IsError => kind is CompactionRowKind.Failed or CompactionRowKind.Interrupted;

    /// <summary>Running, failed or interrupted: the notice box shape, with the summary printed inline.</summary>
    public bool IsNotice => kind is CompactionRowKind.Running or CompactionRowKind.Failed or CompactionRowKind.Interrupted;

    /// <summary>
    /// Whether the row holds a completed checkpoint: the divider, or the superseded line it becomes once a later
    /// compaction replaces it.
    /// </summary>
    internal bool IsCompleted => kind is CompactionRowKind.Divider or CompactionRowKind.Superseded;

    /// <summary>
    /// The stored message this checkpoint's retained tail starts at, when it kept one: where the retain boundary goes. Null
    /// for a checkpoint that kept no stored message (a provider-native window).
    /// </summary>
    internal long? KeepSeq { get; private set; }

    public string Title => kind switch
    {
        CompactionRowKind.Divider => CompactionStrings.MarkerTitle(),
        CompactionRowKind.Superseded => CompactionStrings.SupersededTitle(),
        CompactionRowKind.Failed => CompactionStrings.FailedTitle(),
        CompactionRowKind.Interrupted => CompactionStrings.InterruptedTitle(),
        _ => CompactionStrings.RowTitle(),
    };

    public string Summary => rendered ??= summary.ToString();

    /// <summary>
    /// Whether the row has anything to open: a boundary row with an empty summary (a provider-native window carries no
    /// text of its own) shows no chevron and takes no click.
    /// </summary>
    public bool CanExpand => summary.Length > 0;

    /// <summary>The notice box prints its summary under the title; the boundary rows fold it instead.</summary>
    public bool ShowInlineSummary => IsNotice && summary.Length > 0;

    /// <summary>The folded summary panel under the divider or the superseded row, open once the reader asks for it.</summary>
    public bool ShowSummaryPanel => (IsDivider || IsSuperseded) && isExpanded && summary.Length > 0;

    /// <summary>
    /// The panel's meta line: the divider names what is folded and what the compaction spent. The superseded row carries
    /// its spend on the line itself, so its panel is the summary alone.
    /// </summary>
    public bool ShowSummaryMeta => IsDivider && isExpanded;

    public string SummaryHeading => CompactionStrings.SummaryHeading();

    public string UsageText => usage is { } spent && (spent.InputTokens > 0 || spent.OutputTokens > 0)
        ? CompactionStrings.RowUsage(
            SessionInstrumentsViewModel.Scale(spent.InputTokens),
            SessionInstrumentsViewModel.Scale(spent.OutputTokens))
        : string.Empty;

    public bool HasUsage => usage is { } spent && (spent.InputTokens > 0 || spent.OutputTokens > 0);

    /// <summary>Whether a boundary row's summary is open; a notice row has nothing to fold.</summary>
    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (Set(ref isExpanded, value))
            {
                OnPropertyChanged(nameof(ShowSummaryPanel));
                OnPropertyChanged(nameof(ShowSummaryMeta));
            }
        }
    }

    public RelayCommand ToggleCommand => toggleCommand ??= new RelayCommand(() => IsExpanded = !IsExpanded);

    /// <summary>
    /// Buffers one streamed delta; the owner flushes a batch once per UI frame so a binding reading
    /// <see cref="Summary"/> does not copy the whole text for every delta.
    /// </summary>
    internal void Append(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        summary.Append(text);
        dirty = true;
    }

    /// <summary>Raises the summary properties for the deltas buffered since the previous flush.</summary>
    internal void Flush()
    {
        if (!dirty)
        {
            return;
        }

        dirty = false;
        rendered = null;
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(ShowInlineSummary));
        OnPropertyChanged(nameof(CanExpand));
    }

    /// <summary>
    /// Settles the row on the summary it wrote: the transcript's boundary divider, or (with <paramref name="superseded"/>)
    /// the quiet row of a checkpoint a later compaction replaced. Both open folded.
    /// </summary>
    internal void Complete(string text, TokenUsage? spent, bool superseded, long? keepSeq)
    {
        summary.Clear();
        summary.Append(text);
        usage = spent;
        KeepSeq = keepSeq;
        kind = superseded ? CompactionRowKind.Superseded : CompactionRowKind.Divider;
        isExpanded = false;
        dirty = false;
        rendered = null;
        NotifyAll();
    }

    /// <summary>Demotes a boundary the moment a newer compaction replaces it: the same row, now a superseded one.</summary>
    internal void MarkSuperseded()
    {
        if (kind != CompactionRowKind.Divider)
        {
            return;
        }

        kind = CompactionRowKind.Superseded;
        isExpanded = false;
        NotifyAll();
    }

    /// <summary>
    /// Promotes a superseded line back to the boundary: the compaction that replaced it left the transcript again (a revert
    /// cut it away), so this row is the newest checkpoint once more.
    /// </summary>
    internal void MarkDivider()
    {
        if (kind != CompactionRowKind.Superseded)
        {
            return;
        }

        kind = CompactionRowKind.Divider;
        NotifyAll();
    }

    internal void Fail(string error, TokenUsage? spent, bool interrupted)
    {
        summary.Clear();
        summary.Append(error);
        usage = spent;
        kind = interrupted ? CompactionRowKind.Interrupted : CompactionRowKind.Failed;
        isExpanded = false;
        dirty = false;
        rendered = null;
        NotifyAll();
    }

    internal void RefreshText()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(UsageText));
        OnPropertyChanged(nameof(SummaryHeading));
    }

    private void NotifyAll()
    {
        OnPropertyChanged(nameof(Kind));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(CanExpand));
        OnPropertyChanged(nameof(ShowInlineSummary));
        OnPropertyChanged(nameof(ShowSummaryPanel));
        OnPropertyChanged(nameof(ShowSummaryMeta));
        OnPropertyChanged(nameof(UsageText));
        OnPropertyChanged(nameof(HasUsage));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(IsDivider));
        OnPropertyChanged(nameof(IsSuperseded));
        OnPropertyChanged(nameof(IsNotice));
        OnPropertyChanged(nameof(IsExpanded));
    }
}

/// <summary>A standalone compaction row between turns.</summary>
internal sealed class CompactionItemViewModel(CompactionViewModel content) : TranscriptItemViewModel
{
    public CompactionViewModel Content { get; } = content;

    public override void RefreshText() => Content.RefreshText();
}

/// <summary>A compaction row inside the running turn card, before the request it made room for.</summary>
internal sealed class TurnCompactionViewModel(CompactionViewModel content) : TurnBlockViewModel
{
    public CompactionViewModel Content { get; } = content;

    public override void RefreshText() => Content.RefreshText();
}

/// <summary>
/// The retain boundary as a turn of its own: the row above the stored message a compaction's retained tail starts at, so
/// the transcript says from where down the history is still sent. It carries no state of its own.
/// </summary>
internal sealed class KeepBoundaryItemViewModel : TranscriptItemViewModel
{
    public string Text => CompactionStrings.KeepBoundary();

    public override void RefreshText() => OnPropertyChanged(nameof(Text));
}

/// <summary>The same retain boundary as a block inside the turn card whose message opens the retained tail.</summary>
internal sealed class TurnKeepBoundaryViewModel : TurnBlockViewModel
{
    public string Text => CompactionStrings.KeepBoundary();

    public override void RefreshText() => OnPropertyChanged(nameof(Text));
}
