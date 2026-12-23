using System.Buffers;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.Core.Storage;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>The few texts the duration bar adds, formatted in the current language.</summary>
internal static class TurnBarText
{
    /// <summary>The word a reasoning segment wears.</summary>
    public static string Thinking => TimelineStrings.TimelineNameThinking;

    public static string Stage(int stage) => TurnStrings.TurnStage(TextFormat.Number(stage));

    public static string Steps(int count) => TurnStrings.TurnSteps(TextFormat.Number(count));

    public static string Stages(int count) => TurnStrings.TurnStages(TextFormat.Number(count));

    public static string Tools(int count) => TurnStrings.TurnTools(TextFormat.Number(count));

    public static string Running(string name, string elapsed) => TurnStrings.TurnRunning(name, elapsed);

    public static string TotalDuration(string elapsed) => TurnStrings.TurnTotalDuration(elapsed);

    public static string ClusterRange(int count, int first, int last) =>
        TurnStrings.TurnClusterRange(TextFormat.Number(count), TextFormat.Number(first), TextFormat.Number(last));

    public static string DonePill => TurnStrings.TurnDonePill;

    public static string FailedPill => TurnStrings.TurnFailedPill;

    public static string StoppedPill => TurnStrings.TurnStoppedPill;

    public static string LimitPill => TurnStrings.TurnLimitPill;

    public static string RunningPill => TurnStrings.TurnRunningPill;

    public static string Cluster => TurnStrings.TurnCluster;

    public static string ExpandAll => TurnStrings.TurnExpandAll;

    public static string CollapseAll => TurnStrings.TurnCollapseAll;

    public static string Narration => TurnStrings.TurnNarration;

    public static string Args => TurnStrings.TurnArgs;

    public static string Output => TurnStrings.TurnOutput;

    public static string Streaming => TurnStrings.TurnStreaming;

    public static string Reasoning => TurnStrings.TurnReasoning;

    public static string Back => TurnStrings.TurnBack;

    public static string Ledger => TurnStrings.TurnLedger;

    public static string Changed => TurnStrings.TurnChangedFiles;
}

/// <summary>
/// One step of a turn as the duration bar draws it: a stretch of the model's reasoning or one tool call, with the moments
/// it started and ended. A step is a fact of the turn (see <see cref="TurnStepRecord"/>); the bar, the drawer and the stored
/// row all read this one object, so widths, tooltip and replay can never disagree.
/// </summary>
internal sealed class TurnStepViewModel : ObservableObject
{
    private readonly StepFamily family;
    private readonly bool excludesWait;
    private TurnBarViewModel? owner;
    private BackgroundJobViewModel? backgroundJob;
    private TurnStepStatus status = TurnStepStatus.Ok;
    private DateTimeOffset endedAt;
    private string? cachedDurationText;
    private string? cachedIndexText;

    private TurnStepViewModel(int index, TurnStepKind kind, string name, string callId, DateTimeOffset startedAt, string? toolKind = null)
    {
        Index = index;
        Kind = kind;
        Name = name;
        CallId = callId;
        ToolKind = toolKind ?? string.Empty;
        StartedAt = startedAt;
        family = kind == TurnStepKind.Thinking ? StepFamily.Thinking : ToolFamilies.Of(name, ToolKind);
        excludesWait = kind == TurnStepKind.Tool && string.Equals(name, Forge.Core.Agents.AskUserTool.Name, StringComparison.Ordinal);
    }

    /// <summary>A reasoning stretch: its text arrives live, and a replayed turn has the duration but not the text.</summary>
    public TurnStepViewModel(int index, TurnThinkingViewModel thinking, DateTimeOffset startedAt)
        : this(index, TurnStepKind.Thinking, string.Empty, string.Empty, startedAt) => Thinking = thinking;

    /// <summary>A tool call: the row keeps its facts and live tail; the drawer reads dropped text back from the store.</summary>
    public TurnStepViewModel(int index, ToolRowViewModel tool, DateTimeOffset startedAt, string? toolKind = null)
        : this(
            index,
            TurnStepKind.Tool,
            tool.Name,
            tool.CallId,
            startedAt,
            string.IsNullOrEmpty(tool.ToolKind) ? toolKind : tool.ToolKind) => Tool = tool;

    /// <summary>Optional provider-reported tool action kind preserved for colour family lookup and replay.</summary>
    public string ToolKind { get; }

    /// <summary>The background job this tool call started; null on a replayed call or before the job event arrives.</summary>
    public BackgroundJobViewModel? BackgroundJob => backgroundJob;

    /// <summary>True for a tool call that asked to run in the background; its segment is fixed-width and opens the job controls.</summary>
    public bool IsBackgroundJob => backgroundJob is not null || Tool is { IsBackgroundToolCall: true };

    /// <summary>Attaches the live job to this step so the fixed segment shows the job's own elapsed time and status.</summary>
    internal void AttachBackgroundJob(BackgroundJobViewModel job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (ReferenceEquals(backgroundJob, job))
        {
            return;
        }

        var wasBackground = IsBackgroundJob;
        if (backgroundJob is not null)
        {
            backgroundJob.PropertyChanged -= OnBackgroundJobChanged;
        }

        backgroundJob = job;
        job.PropertyChanged += OnBackgroundJobChanged;
        OnPropertyChanged(nameof(IsBackgroundJob));
        OnPropertyChanged(nameof(BackgroundJob));
        OnPropertyChanged(nameof(SegmentDuration));
        OnPropertyChanged(nameof(SegmentDurationText));
        OnPropertyChanged(nameof(SegmentDurationStamp));
        OnPropertyChanged(nameof(SegmentIsLive));
        OnPropertyChanged(nameof(SegmentIsError));
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(StateText));
        if (wasBackground != IsBackgroundJob)
        {
            owner?.OnBackgroundFlagChanged(this);
        }
        else
        {
            owner?.OnBackgroundStepChanged(this);
        }
    }

    private void OnBackgroundJobChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(SegmentDuration));
        OnPropertyChanged(nameof(SegmentDurationText));
        OnPropertyChanged(nameof(SegmentDurationStamp));
        OnPropertyChanged(nameof(SegmentIsLive));
        OnPropertyChanged(nameof(SegmentIsError));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(StateText));
        owner?.OnBackgroundStepChanged(this);
    }

    /// <summary>
    /// What the segment label prints: a background job's own elapsed time, or the tool call's duration for every other step.
    /// The step's <see cref="Duration"/> still measures the tool call so the stage total never includes background waiting.
    /// </summary>
    public TimeSpan SegmentDuration => backgroundJob is { } job ? job.Elapsed : Duration;

    public string SegmentDurationText => DurationText;

    public TextFormat.DurationStamp SegmentDurationStamp => TextFormat.DurationStampOf(SegmentDuration);

    /// <summary>True while the fixed segment's visible elapsed time is still moving (its background job, or the call without one).</summary>
    public bool SegmentIsLive => backgroundJob is { } job ? job.IsRunning : IsRunning;

    /// <summary>Whether the segment wears the error edge: a failed background job, or a failed tool call without one.</summary>
    public bool SegmentIsError => backgroundJob is { } job ? job.IsError : IsError;

    internal bool ExcludesWait => excludesWait;

    internal void Attach(TurnBarViewModel bar) => owner = bar;

    /// <summary>1-based position inside the turn, the number the tooltip and the drawer show.</summary>
    public int Index { get; private set; }

    /// <summary>Numbers the step once its bar's steps are final; a replay numbers them after seeding.</summary>
    internal void Renumber(int index)
    {
        if (Index == index)
        {
            return;
        }

        Index = index;
        cachedIndexText = null;
        OnPropertyChanged(nameof(Index));
        OnPropertyChanged(nameof(IndexText));
        OnPropertyChanged(nameof(Title));
    }

    public TurnStepKind Kind { get; }

    /// <summary>The tool's name, or empty for a reasoning stretch (its label is the localized "thinking").</summary>
    public string Name { get; }

    /// <summary>The provider's call id; empty for reasoning. A replay hands the step its row through this id.</summary>
    public string CallId { get; }

    public TurnThinkingViewModel? Thinking { get; }

    public ToolRowViewModel? Tool { get; }

    internal DateTimeOffset StartedAt { get; private set; }

    /// <summary>When the step ended; <see cref="DateTimeOffset.MinValue"/> while it still runs.</summary>
    internal DateTimeOffset EndedAt => endedAt;

    public bool IsRunning => endedAt == default;

    public TurnStepStatus Status => status;

    /// <summary>A step that failed or was refused: never merged into a cluster, so the failure stays clickable.</summary>
    public bool IsError => status is TurnStepStatus.Error or TurnStepStatus.Denied;

    /// <summary>How long the step took, or has taken so far while it runs (<c>ask_user_question</c> excludes user wait time).</summary>
    public TimeSpan Duration => DurationAt(DateTimeOffset.Now);

    internal TimeSpan DurationAt(DateTimeOffset now)
    {
        if (endedAt == default)
        {
            if (excludesWait)
            {
                return TimeSpan.Zero;
            }

            var live = now - StartedAt;
            return live > TimeSpan.Zero ? live : TimeSpan.Zero;
        }

        var duration = endedAt - StartedAt;
        return duration > TimeSpan.Zero ? duration : TimeSpan.Zero;
    }

    public string DurationText => backgroundJob is { } job
        ? job.ElapsedText
        : IsRunning
            ? TextFormat.Duration(Duration)
            : (cachedDurationText ??= TextFormat.Duration(Duration));

    /// <summary>The label the segment, the tooltip and the drawer use: the tool's name, or the word for reasoning.</summary>
    public string Label => Kind == TurnStepKind.Tool ? Name : TurnBarText.Thinking;

    /// <summary>
    /// What the tip's second line and the cluster row print: what this step was asked to do. A tool's is its compacted
    /// arguments; a reasoning stretch has no arguments, so its own first line stands in — an empty cell in the merged list read
    /// as "nothing happened here".
    /// </summary>
    public string Summary => Tool?.ArgumentSummary ?? Thinking?.Gist ?? string.Empty;

    /// <summary>Set by the bar for a cluster's children: opening one shows its body in the same drawer.</summary>
    internal RelayCommand? OpenCommand { get; set; }

    /// <summary>Closes the step; the first close wins, like every other terminal fact of a turn.</summary>
    internal void Close(TurnStepStatus outcome, DateTimeOffset? at = null)
    {
        if (endedAt != default)
        {
            return;
        }

        status = outcome;
        if (excludesWait)
        {
            // Tools that pause on user input must not record user waiting time when closed without an active RunElapsed.
            endedAt = StartedAt;
        }
        else
        {
            var end = at ?? DateTimeOffset.Now;
            endedAt = end > StartedAt ? end : StartedAt;
        }

        cachedDurationText = null;
        owner?.OnStepClosed(this);
        RaiseText();
    }

    /// <summary>Closes a step using an explicit active execution duration measured by the tool itself.</summary>
    internal void Close(TurnStepStatus outcome, TimeSpan runElapsed)
    {
        if (endedAt != default)
        {
            return;
        }

        status = outcome;
        endedAt = StartedAt + (runElapsed > TimeSpan.Zero ? runElapsed : TimeSpan.Zero);
        cachedDurationText = null;
        owner?.OnStepClosed(this);
        RaiseText();
    }

    /// <summary>Restores a stored step's moments: the turn was measured when it ran, not when it is replayed.</summary>
    internal void Replay(DateTimeOffset startedAt, DateTimeOffset endedAt, TurnStepStatus outcome)
    {
        StartedAt = startedAt;
        status = outcome;
        this.endedAt = endedAt > startedAt ? endedAt : startedAt;
        cachedDurationText = null;
        owner?.RecomputeStepStats();
        RaiseText();
    }

    internal void RaiseText()
    {
        OnPropertyChanged(nameof(Duration));
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(SegmentIsError));
    }

    /// <summary>
    /// What kind of step this is, for the bar's colour family and the drawer's dot. A reasoning stretch is its own family;
    /// a tool call takes the family of the tool's catalog group (see <see cref="ToolFamilies"/>). The family never depends on
    /// the outcome: a failure only reddens the segment's edge.
    /// </summary>
    public StepFamily Family => family;

    /// <summary>`#12` for the cluster rows; the drawer's title prints the same number with the label.</summary>
    public string IndexText => cachedIndexText ??= "#" + Index.ToString(CultureInfo.InvariantCulture);

    /// <summary>The tip's first line: <c>#12 bash · 2.4s · 完成</c> — what ran, how long it took and how it ended, on one line.</summary>
    public string Title => "#" + Index.ToString(CultureInfo.InvariantCulture) + " " + Label + " · " + SegmentDurationText + " · " + StateText;

    /// <summary>The tip's second line: what the step was asked to do (see <see cref="Summary"/>).</summary>
    public string Detail => Summary;

    /// <summary>How the step stands: the running word while it runs, otherwise the outcome's own word.</summary>
    public string StateText => backgroundJob is { } job
        ? job.StatusText
        : IsRunning
            ? TurnBarText.RunningPill
            : status switch
            {
                TurnStepStatus.Error => SessionStrings.TurnStatusText(TurnEndStatus.Failed),
                TurnStepStatus.Denied => SessionStrings.TurnStatusText(TurnEndStatus.Stopped),
                _ => SessionStrings.TurnStatusText(TurnEndStatus.Completed),
            };

    internal void RaiseTooltip()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Detail));
    }
}

/// <summary>
/// The line above a turn's process block, on the rail's first row: the round (or just the clock for a sub-agent round), the
/// steps and stages so far, their total time, and the state pill. It is a block of the card like any other, so it moves with
/// the turn and collapses with it; the transcript never draws it as part of a card's chrome.
/// </summary>
internal sealed class TurnMetaViewModel : TurnBlockViewModel
{
    private bool lastIsRunning;
    private TurnEndStatus lastEndStatus;
    private bool initialized;

    public TurnMetaViewModel(TurnCardViewModel card) => Card = card;

    public TurnCardViewModel Card { get; }

    /// <summary>`第 1 轮 · 2 分钟前 · 12:30:48 · 48 步 · 18 段执行 · 4m 43s`.</summary>
    public string Text
    {
        get
        {
            var message = Card.UserMessage;
            var head = message is { HasRound: true } ? message.RoundText + " · " : string.Empty;
            // The gap is a wall-clock distance, not a step's length: it wears the elapsed format ("12 分 00 秒后"), never the
            // bar's three-tier step one, which would print a twelve-minute pause as "720.0s".
            var gap = message is { GapSincePrevious: { } since }
                ? SessionStrings.TurnUserGap(TextFormat.Elapsed(since)) + " · "
                : string.Empty;
            var clock = message is { } at ? at.Time + " · " : string.Empty;
            return head + gap + clock + Card.BarMetaText;
        }
    }

    public bool IsRunning => Card.IsRunning;

    /// <summary>How the turn ended, for the pill's colour family: one of the four is always true.</summary>
    public bool IsCompleted => !IsRunning && Card.EndStatus == TurnEndStatus.Completed;

    public bool IsFailed => !IsRunning && Card.EndStatus == TurnEndStatus.Failed;

    /// <summary>Stopped and out-of-context are one family: both are "it ended before it was done".</summary>
    public bool IsStopped => !IsRunning && Card.EndStatus is TurnEndStatus.Stopped or TurnEndStatus.Limit;

    /// <summary>The pill's word: `执行中`, `已完成`, `失败`, `已停止` or `超限`.</summary>
    public string PillText => Card.IsRunning
        ? TurnBarText.RunningPill
        : Card.EndStatus switch
        {
            TurnEndStatus.Failed => TurnBarText.FailedPill,
            TurnEndStatus.Stopped => TurnBarText.StoppedPill,
            TurnEndStatus.Limit => TurnBarText.LimitPill,
            _ => TurnBarText.DonePill,
        };

    /// <summary>The turn closed: the pill flips and the totals stop moving.</summary>
    internal void Refresh()
    {
        OnPropertyChanged(nameof(Text));
        var running = Card.IsRunning;
        var status = Card.EndStatus;
        if (!initialized || lastIsRunning != running || lastEndStatus != status)
        {
            initialized = true;
            lastIsRunning = running;
            lastEndStatus = status;
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(IsCompleted));
            OnPropertyChanged(nameof(IsFailed));
            OnPropertyChanged(nameof(IsStopped));
            OnPropertyChanged(nameof(PillText));
        }
    }

    public override void RefreshText()
    {
        initialized = false;
        Refresh();
    }
}

/// <summary>One drawn segment: the steps it stands for and how wide it is.</summary>
internal struct TurnBarSlot
{
    public int First;
    public int Count;
    public double Width;
    public bool IsCluster;
}

/// <summary>
/// One duration bar of a turn: the steps between two stretches of reply text. It owns the drawer's selection and the
/// numbers its header prints, and it is a block of the turn card exactly like the text rows are - the transcript inserts,
/// removes and collapses it with the rest of the card's blocks.
/// </summary>
internal sealed class TurnBarViewModel : TurnBlockViewModel
{
    private static readonly ReadOnlyObservableCollection<TurnStepViewModel> EmptyClusterSteps = new([]);
    private readonly List<TurnStepViewModel> steps = [];
    private ObservableCollection<TurnStepViewModel>? clusterSteps;
    private ReadOnlyObservableCollection<TurnStepViewModel>? clusterStepsView;
    private TurnStepViewModel? selected;
    private int slotFirst;
    private int slotCount;
    private bool showingCluster;
    private RelayCommand? closeCommand;
    private RelayCommand? backCommand;

    private int layoutVersion;
    private int toolCount;
    private long closedDurationTicks;
    private int runningSteps;
    private int runningTickingSteps;
    private string? stageName;
    private int stageNameCount;
    private int stageNameFirstIndex = int.MaxValue;
    private string? cachedHeaderText;
    private (int Stage, int Steps, int Tools, string StageName, TextFormat.DurationStamp Elapsed) header;
    private (TurnStepViewModel? Active, TextFormat.DurationStamp Elapsed, bool Working) liveKey;
    private string cachedLiveText = string.Empty;
    private int lastNotifiedStepCount;
    private int lastNotifiedToolCount;
    private bool lastNotifiedIsCurrent;
    private string lastNotifiedStageName = string.Empty;
    private TurnStepViewModel? lastNotifiedActive;
    private bool lastNotifiedIsRunning;

    public TurnBarViewModel(TurnCardViewModel card, int stage)
    {
        Card = card;
        Stage = stage;
        lastNotifiedIsRunning = card.IsRunning;
        lastNotifiedIsCurrent = IsCurrent;
    }

    internal event Action? VisualInvalidated;

    internal int LayoutVersion => layoutVersion;

    internal bool HasTickingStep => runningTickingSteps > 0;

    public TurnCardViewModel Card { get; }

    /// <summary>Which bar of the turn this is: the stage number the header prints.</summary>
    public int Stage { get; internal set; }

    public IReadOnlyList<TurnStepViewModel> Steps => steps;

    /// <summary>The turn's last bar: the one whose header carries what the turn is doing right now.</summary>
    public bool IsLast => ReferenceEquals(Card.LastBar, this);

    /// <summary>
    /// Whether this stage is the one the reader is on: the stage that is still running, or the one whose drawer is open. It is the
    /// node that breathes on the rail - every stage has one, and every stage wears the same colour.
    /// </summary>
    public bool IsCurrent => (IsLast && Card.IsRunning && !Card.IsStopping) || HasDrawer;

    /// <summary>The drawer's content while a segment is open, null while it is closed: the slot's template builds on demand.</summary>
    public object? DrawerBody => HasDrawer ? this : null;

    internal void Add(TurnStepViewModel step)
    {
        step.Attach(this);
        var insertedIndex = steps.Count;
        steps.Add(step);
        layoutVersion++;

        if (step.Kind == TurnStepKind.Tool)
        {
            toolCount++;
            UpdateStageNameForAddedTool(step.Name, insertedIndex);
        }
        else if (toolCount == 0 && stageName is null)
        {
            stageName = TurnBarText.Thinking;
        }

        if (step.IsRunning)
        {
            runningSteps++;
            if (!step.ExcludesWait)
            {
                runningTickingSteps++;
            }
        }
        else
        {
            closedDurationTicks += step.Duration.Ticks;
        }

        RaiseHeader();
        VisualInvalidated?.Invoke();
    }

    private void UpdateStageNameForAddedTool(string name, int insertedIndex)
    {
        if (stageNameCount == 0)
        {
            stageName = name;
            stageNameCount = 1;
            stageNameFirstIndex = insertedIndex;
            return;
        }

        if (string.Equals(name, stageName, StringComparison.Ordinal))
        {
            stageNameCount++;
            return;
        }

        var count = 0;
        var first = int.MaxValue;
        for (var index = 0; index < steps.Count; index++)
        {
            var candidate = steps[index];
            if (candidate.Kind == TurnStepKind.Tool && string.Equals(candidate.Name, name, StringComparison.Ordinal))
            {
                if (count == 0)
                {
                    first = index;
                }

                count++;
            }
        }

        if (count > stageNameCount || (count == stageNameCount && first < stageNameFirstIndex))
        {
            stageName = name;
            stageNameCount = count;
            stageNameFirstIndex = first;
        }
    }

    internal void OnStepClosed(TurnStepViewModel step)
    {
        if (runningSteps > 0)
        {
            runningSteps--;
        }

        if (!step.ExcludesWait && runningTickingSteps > 0)
        {
            runningTickingSteps--;
        }

        closedDurationTicks += step.Duration.Ticks;
        layoutVersion++;
        VisualInvalidated?.Invoke();
    }

    /// <summary>A step became (or stopped being) a fixed-width background segment: the bar's layout must be recomputed.</summary>
    internal void OnBackgroundFlagChanged(TurnStepViewModel step)
    {
        layoutVersion++;
        OnBackgroundStepChanged(step);
        RaiseHeader();
    }

    /// <summary>A linked background job moved (progress, elapsed tick, settled): repaint its segment and the drawer if open.</summary>
    internal void OnBackgroundStepChanged(TurnStepViewModel step)
    {
        if (ReferenceEquals(selected, step))
        {
            RaiseDrawer();
        }

        VisualInvalidated?.Invoke();
    }

    internal void RecomputeStepStats()
    {
        toolCount = 0;
        closedDurationTicks = 0;
        runningSteps = 0;
        runningTickingSteps = 0;
        for (var index = 0; index < steps.Count; index++)
        {
            var step = steps[index];
            if (step.Kind == TurnStepKind.Tool)
            {
                toolCount++;
            }

            if (step.IsRunning)
            {
                runningSteps++;
                if (!step.ExcludesWait)
                {
                    runningTickingSteps++;
                }
            }
            else
            {
                closedDurationTicks += step.Duration.Ticks;
            }
        }

        layoutVersion++;
        VisualInvalidated?.Invoke();
    }

    /// <summary>Takes another bar's steps when a replay re-cut the turn and two adjacent bars are really one stage.</summary>
    internal void Absorb(TurnBarViewModel other)
    {
        foreach (var step in other.steps)
        {
            step.OpenCommand = null;
            step.Attach(this);
            steps.Add(step);
        }

        if (other.replayThinking is { } moved)
        {
            (replayThinking ??= []).AddRange(moved);
            other.replayThinking = null;
        }

        other.steps.Clear();
        other.RecomputeStepStats();
        stageName = null;
        stageNameCount = 0;
        stageNameFirstIndex = int.MaxValue;
        RecomputeStepStats();
        RaiseHeader();
    }

    internal void ClearSteps()
    {
        steps.Clear();
        header = default;
        cachedHeaderText = null;
        liveKey = default;
        cachedLiveText = string.Empty;
        stageName = null;
        stageNameCount = 0;
        stageNameFirstIndex = int.MaxValue;
        toolCount = 0;
        closedDurationTicks = 0;
        runningSteps = 0;
        runningTickingSteps = 0;
        layoutVersion++;
        clusterSteps?.Clear();
        selected = null;
        slotCount = 0;
        showingCluster = false;
        RaiseHeader();
        RaiseDrawer();
    }

    /// <summary>
    /// A reasoning view this bar drew while a replay was reading the stored messages, kept until the stored steps claim it:
    /// <c>steps_json</c> carries the lengths and segments but never the words, and the message store carries the words.
    /// </summary>
    private List<TurnThinkingViewModel>? replayThinking;

    /// <summary>Replay only: the reasoning this bar drew, in the order the messages gave it.</summary>
    internal IReadOnlyList<TurnThinkingViewModel>? ReplayThinking => replayThinking;

    /// <summary>Releases replay-only thinking references once stored steps have claimed them.</summary>
    internal void ClearReplayThinking() => replayThinking = null;

    /// <summary>Replay only: keeps the reasoning the messages produced so the stored steps can take it back.</summary>
    internal void KeepReplayThinking(TurnThinkingViewModel thinking) => (replayThinking ??= []).Add(thinking);

    public int StepCount => steps.Count;

    public TimeSpan Elapsed
    {
        get
        {
            if (runningTickingSteps == 0)
            {
                return TimeSpan.FromTicks(closedDurationTicks);
            }

            var now = DateTimeOffset.Now;
            var total = closedDurationTicks;
            for (var index = 0; index < steps.Count; index++)
            {
                var step = steps[index];
                if (step.IsRunning && !step.ExcludesWait)
                {
                    total += step.DurationAt(now).Ticks;
                }
            }

            return TimeSpan.FromTicks(total);
        }
    }

    public bool IsRunning => Card.IsRunning;

    /// <summary>The step still running, if the bar's last one is: the header names it and the segment pulses.</summary>
    public TurnStepViewModel? Active => steps.Count > 0 && steps[^1].IsRunning ? steps[^1] : null;

    public bool HasLiveText => LiveText.Length > 0;

    /// <summary>
    /// What the stage mostly did: the word for reasoning when it ran nothing but thoughts, otherwise the tool that appears most
    /// often (the first one on a tie). There is no semantic stage name anywhere in the stream - this is the honest one-line
    /// answer the header can give without inventing one.
    /// </summary>
    public string StageName
    {
        get
        {
            if (stageName is not null)
            {
                return stageName;
            }

            if (steps.Count == 0)
            {
                return string.Empty;
            }

            if (toolCount == 0)
            {
                return stageName = TurnBarText.Thinking;
            }

            string? best = null;
            var bestCount = 0;
            var bestFirst = int.MaxValue;
            for (var index = 0; index < steps.Count; index++)
            {
                var step = steps[index];
                if (step.Kind != TurnStepKind.Tool)
                {
                    continue;
                }

                var seenBefore = false;
                for (var prev = 0; prev < index; prev++)
                {
                    if (steps[prev].Kind == TurnStepKind.Tool && string.Equals(steps[prev].Name, step.Name, StringComparison.Ordinal))
                    {
                        seenBefore = true;
                        break;
                    }
                }

                if (seenBefore)
                {
                    continue;
                }

                var count = 1;
                for (var next = index + 1; next < steps.Count; next++)
                {
                    if (steps[next].Kind == TurnStepKind.Tool && string.Equals(steps[next].Name, step.Name, StringComparison.Ordinal))
                    {
                        count++;
                    }
                }

                if (count > bestCount || (count == bestCount && index < bestFirst))
                {
                    best = step.Name;
                    bestCount = count;
                    bestFirst = index;
                }
            }

            stageNameCount = bestCount;
            stageNameFirstIndex = bestFirst;
            return stageName = best ?? TurnBarText.Thinking;
        }
    }

    public string HeaderText
    {
        get
        {
            var elapsed = Elapsed;
            var stamp = TextFormat.DurationStampOf(elapsed);
            var currentStageName = StageName;
            var key = (Stage, steps.Count, toolCount, currentStageName, stamp);
            if (cachedHeaderText is not null && key == header)
            {
                return cachedHeaderText;
            }

            header = key;
            return cachedHeaderText = FormatHeader(Stage, currentStageName, steps.Count, toolCount, elapsed);
        }
    }

    private static string FormatHeader(int stage, string currentStageName, int stepCount, int tools, TimeSpan elapsed) =>
        TurnBarText.Stage(stage)
        + " · " + currentStageName
        + " · " + TurnBarText.Steps(stepCount)
        + " · " + TurnBarText.Tools(tools)
        + " · " + TextFormat.Duration(elapsed);

    /// <summary>
    /// How many tool calls this stage ran: the "工具 N" the stage header prints. Maintained incrementally on step updates.
    /// </summary>
    public int ToolCount => toolCount;

    /// <summary>
    /// The bar's top-right state: `运行中 · bash 2.4s` while one of its steps runs, `思考中…` when the turn waits on the model and
    /// this is its last bar, and empty otherwise. This is the one place a turn's live state is written - a running turn adds no
    /// separate "working" row of its own.
    /// </summary>
    public string LiveText
    {
        get
        {
            var active = Card.IsStopping ? null : Active;
            var activeDuration = active?.Duration ?? TimeSpan.Zero;
            var activeStamp = active is not null ? TextFormat.DurationStampOf(activeDuration) : default;
            var working = active is null && Card.IsWorking && ReferenceEquals(Card.LastBar, this);
            var key = (active, activeStamp, working);
            if (key != liveKey)
            {
                liveKey = key;
                cachedLiveText = active is not null
                    ? TurnBarText.Running(active.Label, TextFormat.Duration(activeDuration))
                    : working
                        ? SessionStrings.TurnWorking
                        : string.Empty;
            }

            return cachedLiveText;
        }
    }

    // ------------------------------------------------------------------ drawer

    public TurnStepViewModel? Selected => selected;

    public bool HasDrawer => selected is not null;

    /// <summary>
    /// Whether the drawer is showing a merged run's list. It is a state of its own rather than "the selection is the slot's
    /// first step": a merged run's first child is that same first step, so the old test could never open it - clicking row one
    /// of the list kept the list.
    /// </summary>
    public bool IsCluster => showingCluster && selected is not null;

    public bool IsSingleTool => !IsCluster && selected is { Kind: TurnStepKind.Tool };

    public bool IsSingleThinking => !IsCluster && selected is { Kind: TurnStepKind.Thinking };

    public ReadOnlyObservableCollection<TurnStepViewModel> ClusterSteps => clusterStepsView ?? EmptyClusterSteps;

    /// <summary>
    /// The first step of the slot the open drawer belongs to, or null when no drawer is open. The bar paints that slot as
    /// current — the drawer's title names it, and a segment that stays at its resting opacity while the panel below it describes
    /// it is the one thing the reader cannot find.
    /// </summary>
    public int SelectionFirst => selected is null ? -1 : slotFirst;

    /// <summary>How many steps the open slot stands for; 0 when no drawer is open.</summary>
    public int SelectionCount => selected is null ? 0 : slotCount;

    /// <summary>
    /// Whether the slot spanning <c>[first, first + count)</c> is the one the open drawer belongs to. The slot is found by
    /// the step inside it, not by the shape it had when the drawer opened: a step landing or a running one growing re-cuts
    /// the bar under the open drawer, and the segment the panel describes has to stay the segment the reader sees.
    /// </summary>
    internal bool SelectionCovers(int first, int count)
    {
        if (selected is null)
        {
            return false;
        }

        var end = Math.Min(first + count, steps.Count);
        for (var index = first; index < end; index++)
        {
            if (ReferenceEquals(steps[index], selected))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>`#12`, or `聚合块` when the selection is a merged run.</summary>
    public string DrawerIndex => selected is null
        ? string.Empty
        : IsCluster
            ? TurnBarText.Cluster
            : "#" + selected.Index.ToString(CultureInfo.InvariantCulture);

    /// <summary>Whether the selected step is a live background job: its drawer shows the job status, output and cancel action.</summary>
    public bool IsBackgroundJob => selected?.BackgroundJob is not null;

    /// <summary>True while the drawer's selected step is not a background job: the ordinary output block applies.</summary>
    public bool HasToolOutput => HasOutput && !IsBackgroundJob;

    public BackgroundJobViewModel? BackgroundJob => selected?.BackgroundJob;

    public string BackgroundJobSectionLabel => Loc.Instance["session.backgroundJobs.section"];

    public string BackgroundJobStatusText => selected?.BackgroundJob?.StatusText ?? selected?.StateText ?? string.Empty;

    public string BackgroundJobOutputLabel => selected?.BackgroundJob?.OutputLabel ?? Loc.Instance["session.backgroundJobs.output.result"];

    public string BackgroundJobOutput => selected?.BackgroundJob?.OutputText ?? string.Empty;

    public bool HasBackgroundJobOutput => BackgroundJobOutput.Length > 0;

    public string BackgroundJobEmptyText => Loc.Instance["session.backgroundJobs.output.empty"];

    public bool CanCancelBackgroundJob => selected?.BackgroundJob is { IsRunning: true };

    public RelayCommand? CancelBackgroundJobCommand => selected?.BackgroundJob?.CancelCommand;

    public string CancelBackgroundJobLabel => Loc.Instance["session.backgroundJobs.cancel"];

    /// <summary>The step's name on the drawer's title line: the tool, the word for reasoning, or the run's span.</summary>
    public string DrawerName => selected is null
        ? string.Empty
        : IsCluster
            ? TurnBarText.ClusterRange(slotCount, slotFirst + 1, slotFirst + slotCount)
            : selected.Label;

    public string ArgumentsLabel => TurnBarText.Args;

    public string ReasoningLabel => TurnBarText.Reasoning;

    /// <summary>`实时流式输出` while the call runs, `执行结果` once it answered.</summary>
    public string OutputLabel => Selected is { IsRunning: true } ? TurnBarText.Streaming : TurnBarText.Output;

    /// <summary>
    /// The call's arguments as the drawer draws them: a script's own source (its `code` argument) when the call was
    /// <c>run_code</c>, its JSON otherwise. Pretty-printed, because a drawer's job is to be read rather than re-parsed.
    /// </summary>
    public string ArgumentsCode => Arguments().Text;

    /// <summary>The grammar the arguments are drawn in: <c>cs</c> for a script, <c>json</c> for any other call, empty for none.</summary>
    public string ArgumentsLanguage => Arguments().Language;

    private (string Text, string Language) drawnArguments;
    private string drawnArgumentsSource = string.Empty;
    private bool drawnArgumentsScript;

    /// <summary>
    /// Cached against the text it was drawn from: the drawer re-reads its bindings while a running call streams, and parsing
    /// the same argument JSON ten times a second would be work nobody sees.
    /// </summary>
    private (string Text, string Language) Arguments()
    {
        var raw = Selected?.Tool?.Arguments ?? string.Empty;
        var script = Selected?.Tool is { IsScript: true };
        if (string.Equals(raw, drawnArgumentsSource, StringComparison.Ordinal) && script == drawnArgumentsScript)
        {
            return drawnArguments;
        }

        drawnArgumentsSource = raw;
        drawnArgumentsScript = script;
        drawnArguments = DrawArguments(raw, script);
        return drawnArguments;
    }

    /// <summary>A script's arguments are the program it ran; every other tool's are a parameter object.</summary>
    private static (string Text, string Language) DrawArguments(string raw, bool script)
    {
        if (raw.Length == 0)
        {
            return (string.Empty, string.Empty);
        }

        if (script)
        {
            try
            {
                using var document = JsonDocument.Parse(raw);
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("code", out var code)
                    && code.ValueKind == JsonValueKind.String
                    && code.GetString() is { Length: > 0 } program)
                {
                    return (program, "cs");
                }
            }
            catch (JsonException)
            {
                // Not the shape this build writes: fall through to the plain JSON, which is the honest rendering of it.
            }
        }

        return (Pretty(raw), "json");
    }

    /// <summary>
    /// The same JSON with newlines and indentation; unreadable text is drawn as it arrived rather than dropped. Written out
    /// through <see cref="Utf8JsonWriter"/> rather than the serializer: the App is AOT-published, and the element's own
    /// writer needs no reflection.
    /// </summary>
    private static string Pretty(string raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            using var buffer = new MemoryStream(raw.Length * 2);
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
            {
                Indented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }))
            {
                document.RootElement.WriteTo(writer);
            }

            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (JsonException)
        {
            return raw;
        }
    }

    /// <summary>
    /// The grammar of the answer: a <c>read</c> call answers with the file's own text, so its suffix names the language; every
    /// other tool answers with prose of its own making (a search hit, a command's log), which no grammar describes. Empty
    /// means "draw it as plain text".
    /// </summary>
    public string OutputLanguage => Selected?.Tool is { Name: "read", TargetPath: { Length: > 0 } path }
        ? Path.GetExtension(path).TrimStart('.')
        : string.Empty;

    /// <summary>
    /// The live tail of a running call, or what the tool itself said once it returned; empty when neither exists yet. A
    /// finished result's harness blocks (a script's calls ledger, a command's changed files) sit in their own sections of the
    /// drawer, so the output never prints them twice.
    /// </summary>
    public string OutputText => Selected?.Tool is { } tool
        ? tool.IsRunning ? tool.LiveOutputText : tool.OutputBody
        : string.Empty;

    /// <summary>Whether the output section exists: a fact from the result, so the section stays put while its text is read back
    /// from the store; a running call asks whether a tail has streamed yet.</summary>
    public bool HasOutput => Selected?.Tool is { } tool
        ? tool.IsRunning ? tool.LiveOutputText.Length > 0 : tool.HasOutputBody
        : false;

    /// <summary>The connection failed or was refused: the output block wears the danger edge.</summary>
    public bool IsFailedStep => Selected is { } step
        && (step.BackgroundJob is { } job ? job.IsError : step.IsError);

    public bool IsCompletedStep => Selected is { IsRunning: false } && !IsFailedStep
        && (Selected.BackgroundJob is null || Selected.BackgroundJob.IsFinished);

    public bool IsRunningStep => Selected is { } step
        && (step.IsRunning || step.BackgroundJob is { IsRunning: true });

    /// <summary>A replayed ask_user_question call draws its question receipt in place of arguments and output.</summary>
    public bool IsQuestion => Selected?.Tool is { IsQuestionCard: true };

    public bool HasImages => Selected?.Tool is { Images.Count: > 0 };

    public string BackLabel => TurnBarText.Back;

    /// <summary>Re-reads the running call's live tail: the drawer's own clock calls this while a running step is open.</summary>
    internal void RefreshLiveOutput() => Selected?.Tool?.Live?.RefreshNow();

    /// <summary>A finished script's parsed call list, its merged groups and the files it changed: the drawer's ledger section.</summary>
    public bool HasScriptCalls => Selected?.Tool is { HasScriptCalls: true };

    public IReadOnlyList<ScriptCallRow> FailedCalls => Selected?.Tool?.ScriptFailedCalls ?? [];

    public IReadOnlyList<ScriptCallGroup> CallGroups => Selected?.Tool?.ScriptCallGroups ?? [];

    public bool HasUnlistedCalls => Selected?.Tool is { HasUnlistedCalls: true };

    public string UnlistedText => Selected?.Tool?.UnlistedCallsText ?? string.Empty;

    public bool HasChangedFiles => Selected?.Tool is { HasReportChanged: true };

    public IReadOnlyList<ScriptTarget> ChangedFiles => Selected?.Tool?.ReportChanged ?? [];

    public string LedgerLabel => TurnBarText.Ledger;

    public string ChangedLabel => TurnBarText.Changed;

    public string DrawerMeta
    {
        get
        {
            if (selected is null)
            {
                return string.Empty;
            }

            if (!IsCluster)
            {
                return selected.SegmentDurationText;
            }

            var total = TimeSpan.Zero;
            if (clusterSteps is not null)
            {
                for (var i = 0; i < clusterSteps.Count; i++)
                {
                    total += clusterSteps[i].Duration;
                }
            }

            return TurnBarText.ClusterRange(slotCount, slotFirst + 1, slotFirst + slotCount)
                + " · " + TurnBarText.TotalDuration(TextFormat.Duration(total));
        }
    }

    public string DrawerStatus => selected is not { } step
        ? string.Empty
        : IsCluster
            ? TurnBarText.Cluster
            : step.BackgroundJob is { } job
                ? job.StatusText
                : step.IsRunning
                    ? TurnBarText.RunningPill
                    : step.IsError ? SessionStrings.TurnStatusText(TurnEndStatus.Failed) : SessionStrings.TurnStatusText(TurnEndStatus.Completed);

    public bool CanGoBack => slotCount > 1 && selected is not null && !IsCluster;

    public RelayCommand CloseCommand => closeCommand ??= new RelayCommand(Close);

    public RelayCommand BackCommand => backCommand ??= new RelayCommand(BackToCluster);

    /// <summary>
    /// The bar's one click: the clicked slot's first step and how many it stands for. Clicking the open slot again closes
    /// the drawer, any other slot turns it to itself; both only re-read the selection, no row is rebuilt.
    /// </summary>
    internal void Select(int firstStep, int count)
    {
        // Clicking the slot's own first step closes it; a cluster child is a different selection, and clicking the cluster
        // again takes the reader back to its list instead of hiding the whole panel.
        if (slotCount == count && slotFirst == firstStep && selected is not null && ReferenceEquals(selected, steps[slotFirst]))
        {
            Close();
            return;
        }

        slotFirst = Math.Clamp(firstStep, 0, Math.Max(0, steps.Count - 1));
        slotCount = Math.Clamp(count, 1, Math.Max(1, steps.Count - slotFirst));
        LeaveSelection();
        selected = steps[slotFirst];
        showingCluster = slotCount > 1;
        FillCluster();

        // One panel in the whole transcript: opening a segment anywhere closes the drawer another segment left open, so the
        // reader never has to find two of them or guess which one a second click belongs to.
        Card.Owner?.CloseDrawers(except: this);
        RaiseDrawer();
        StartTextLoad();
    }

    /// <summary>Opens one child of the open cluster in the same drawer; the cluster stays the way back.</summary>
    internal void OpenChild(TurnStepViewModel step)
    {
        LeaveSelection();
        selected = step;
        showingCluster = false;
        RaiseDrawer();
        StartTextLoad();
    }

    /// <summary>Returns from a cluster child to its list.</summary>
    internal void BackToCluster()
    {
        if (slotCount > 1 && slotFirst < steps.Count)
        {
            LeaveSelection();
            selected = steps[slotFirst];
            showingCluster = true;
            FillCluster();
        }

        RaiseDrawer();
    }

    internal void Close()
    {
        LeaveSelection();
        selected = null;
        slotCount = 0;
        showingCluster = false;
        clusterSteps?.Clear();
        RaiseDrawer();
    }

    /// <summary>Closes the drawer only when one is open; the one-panel rule closes every other bar on every click.</summary>
    internal void CloseIfOpen()
    {
        if (selected is not null)
        {
            Close();
        }
    }

    private void FillCluster()
    {
        if (slotCount <= 1)
        {
            clusterSteps?.Clear();
            return;
        }

        var created = clusterSteps is null;
        var list = clusterSteps ??= [];
        list.Clear();
        clusterStepsView ??= new ReadOnlyObservableCollection<TurnStepViewModel>(list);
        for (var offset = 0; offset < slotCount && slotFirst + offset < steps.Count; offset++)
        {
            var step = steps[slotFirst + offset];
            step.OpenCommand ??= new RelayCommand(() => OpenChild(step));
            list.Add(step);
        }

        if (created)
        {
            OnPropertyChanged(nameof(ClusterSteps));
        }
    }

    /// <summary>
    /// The row whose own changes the drawer forwards. The drawer's texts are the bar's (they differ from the row's only while a
    /// call runs), so without this a tail that streams - or a result that lands while the drawer is open - would only appear
    /// after the reader clicked another segment.
    /// </summary>
    private ToolRowViewModel? hooked;

    /// <summary>The thinking stretch of the selection, hooked like the tool so a streamed stretch's text being dropped after the
    /// message persisted starts a stored read instead of leaving the drawer blank.</summary>
    private TurnThinkingViewModel? hookedThinking;

    /// <summary>The row whose stored text the drawer asked for (loading or settled); a selection change resets it.</summary>
    private TurnStepViewModel? textLoadStep;
    private DrawerTextNeeds textLoadTried;
    private CancellationTokenSource? textLoad;
    private int textLoadVersion;
    private bool leavingSelection;

    /// <summary>The pieces of store text the drawer reads for one step: a field dropped while a read runs counts as a new
    /// need and starts a read of its own.</summary>
    [Flags]
    private enum DrawerTextNeeds
    {
        None = 0,
        Arguments = 1,
        Result = 2,
        Thinking = 4,
    }

    /// <summary>The store read the open drawer started, for a caller that must await its text (a live card's test); null
    /// when the selection started none.</summary>
    internal Task? TextLoad { get; private set; }

    private void HookSelectedTool()
    {
        var tool = selected?.Tool;
        if (ReferenceEquals(tool, hooked))
        {
            // The thinking side is hooked below; the tool side has nothing to do when the row did not move.
        }
        else
        {
            if (hooked is { } previous)
            {
                previous.PropertyChanged -= OnSelectedToolChanged;
            }

            hooked = tool;
            if (tool is not null)
            {
                tool.PropertyChanged += OnSelectedToolChanged;
            }
        }

        var thinking = selected?.Thinking;
        if (ReferenceEquals(thinking, hookedThinking))
        {
            return;
        }

        if (hookedThinking is { } previousThinking)
        {
            previousThinking.PropertyChanged -= OnSelectedThinkingChanged;
        }

        hookedThinking = thinking;
        if (thinking is not null)
        {
            thinking.PropertyChanged += OnSelectedThinkingChanged;
        }
    }

    private void OnSelectedThinkingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (leavingSelection)
        {
            return;
        }

        if (string.Equals(e.PropertyName, nameof(TurnThinkingViewModel.Text), StringComparison.Ordinal))
        {
            StartTextLoad();
        }
    }

    /// <summary>
    /// Releases the previous selection's loaded text and cancels its store read before <see cref="selected"/> moves (or the
    /// drawer closes): the drawer keeps only one step's text, and what the drawer was showing must go with the selection.
    /// </summary>
    private void LeaveSelection()
    {
        leavingSelection = true;
        try
        {
            CancelTextLoad();
            if (selected is { } previous)
            {
                previous.Tool?.ReleaseDrawerText();
                previous.Thinking?.ReleaseDrawerText();
            }

            textLoadStep = null;
            textLoadTried = DrawerTextNeeds.None;
            TextLoad = null;
            drawnArguments = default;
            drawnArgumentsSource = string.Empty;
        }
        finally
        {
            leavingSelection = false;
        }
    }

    private void CancelTextLoad()
    {
        var running = textLoad;
        textLoad = null;
        textLoadVersion++;
        running?.Cancel();
    }

    /// <summary>
    /// Starts reading the selected step's dropped text from the session store. Each piece of text is asked for once per
    /// selection: a field dropped while an earlier read runs counts as a new need, while a read that found nothing stays
    /// tried until the drawer is reopened or the text changes again. A streaming live stretch has its text inline and starts
    /// none until the message persists and the text is dropped.
    /// </summary>
    private void StartTextLoad()
    {
        if (leavingSelection || IsCluster || selected is not { } step || textLoad is not null)
        {
            return;
        }

        var needs = NeedsOf(step);
        if (needs == DrawerTextNeeds.None)
        {
            return;
        }

        if (!ReferenceEquals(textLoadStep, step))
        {
            textLoadStep = step;
            textLoadTried = DrawerTextNeeds.None;
        }

        if ((needs & ~textLoadTried) == DrawerTextNeeds.None)
        {
            return;
        }

        textLoadTried |= needs;
        var cts = new CancellationTokenSource();
        textLoad = cts;
        var version = ++textLoadVersion;
        TextLoad = RunTextLoadAsync(step, step.Tool, step.Thinking, needs, cts, version);
    }

    private static DrawerTextNeeds NeedsOf(TurnStepViewModel step)
    {
        var needs = DrawerTextNeeds.None;
        if (step.Tool is { NeedsArguments: true })
        {
            needs |= DrawerTextNeeds.Arguments;
        }

        if (step.Tool is { NeedsResult: true })
        {
            needs |= DrawerTextNeeds.Result;
        }

        if (step.Thinking is { NeedsDrawerText: true })
        {
            needs |= DrawerTextNeeds.Thinking;
        }

        return needs;
    }

    private async Task RunTextLoadAsync(
        TurnStepViewModel step,
        ToolRowViewModel? tool,
        TurnThinkingViewModel? thinking,
        DrawerTextNeeds needs,
        CancellationTokenSource cts,
        int version)
    {
        try
        {
            if (tool is not null && (needs & (DrawerTextNeeds.Arguments | DrawerTextNeeds.Result)) != DrawerTextNeeds.None)
            {
                await tool.LoadDrawerTextAsync(cts.Token).ConfigureAwait(true);
            }

            if (thinking is not null && (needs & DrawerTextNeeds.Thinking) != DrawerTextNeeds.None)
            {
                await thinking.LoadDrawerTextAsync(cts.Token).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ArgumentException
            or ObjectDisposedException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (version == textLoadVersion)
            {
                AppLogs.Session.ZLogWarning($"drawer text read failed: {exception.GetType().Name}: {exception.Message}");
            }
        }
        finally
        {
            cts.Dispose();
            if (version == textLoadVersion)
            {
                textLoad = null;
                // A piece this read could not settle (a failed or missing store read) goes back to unasked: the text stays
                // unloaded and the next trigger - or reopening the drawer - tries again instead of settling on empty.
                var unsettled = NeedsOf(step) & needs;
                if (unsettled != DrawerTextNeeds.None)
                {
                    textLoadTried &= ~unsettled;
                }

                RaiseDrawer();
                // Text still inline when the read started can be dropped while it runs (the message persists): those needs
                // appeared after this read's snapshot and need a read of their own now.
                if (selected is { } current && ReferenceEquals(current, step) && (NeedsOf(current) & ~needs) != DrawerTextNeeds.None)
                {
                    StartTextLoad();
                }
            }
        }
    }

    private void OnSelectedToolChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (leavingSelection)
        {
            return;
        }

        if (string.Equals(e.PropertyName, nameof(ToolRowViewModel.LiveOutputText), StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(OutputText));
            OnPropertyChanged(nameof(HasOutput));
            return;
        }

        if (string.Equals(e.PropertyName, nameof(ToolRowViewModel.LiveCalls), StringComparison.Ordinal)
            || string.Equals(e.PropertyName, nameof(ToolRowViewModel.HasLiveCalls), StringComparison.Ordinal))
        {
            return;
        }

        StartTextLoad();
        RaiseDrawer();
    }

    /// <summary>Re-reads the drawer after a selection, a child or a cluster changed.</summary>
    internal void RaiseDrawer()
    {
        HookSelectedTool();
        VisualInvalidated?.Invoke();
        OnPropertyChanged(nameof(Selected));
        OnPropertyChanged(nameof(HasDrawer));
        // The stage's node on the rail breathes while its drawer is open.
        OnPropertyChanged(nameof(IsCurrent));
        OnPropertyChanged(nameof(DrawerBody));
        OnPropertyChanged(nameof(IsCluster));
        OnPropertyChanged(nameof(IsSingleTool));
        OnPropertyChanged(nameof(IsSingleThinking));
        OnPropertyChanged(nameof(ClusterSteps));
        OnPropertyChanged(nameof(DrawerIndex));
        OnPropertyChanged(nameof(DrawerName));
        OnPropertyChanged(nameof(DrawerMeta));
        OnPropertyChanged(nameof(OutputLabel));
        OnPropertyChanged(nameof(ArgumentsCode));
        OnPropertyChanged(nameof(ArgumentsLanguage));
        OnPropertyChanged(nameof(OutputLanguage));
        OnPropertyChanged(nameof(OutputText));
        OnPropertyChanged(nameof(HasOutput));
        OnPropertyChanged(nameof(IsFailedStep));
        OnPropertyChanged(nameof(IsCompletedStep));
        OnPropertyChanged(nameof(IsRunningStep));
        OnPropertyChanged(nameof(IsQuestion));
        OnPropertyChanged(nameof(HasImages));
        OnPropertyChanged(nameof(IsBackgroundJob));
        OnPropertyChanged(nameof(HasToolOutput));
        OnPropertyChanged(nameof(BackgroundJob));
        OnPropertyChanged(nameof(BackgroundJobSectionLabel));
        OnPropertyChanged(nameof(BackgroundJobStatusText));
        OnPropertyChanged(nameof(BackgroundJobOutputLabel));
        OnPropertyChanged(nameof(BackgroundJobOutput));
        OnPropertyChanged(nameof(HasBackgroundJobOutput));
        OnPropertyChanged(nameof(BackgroundJobEmptyText));
        OnPropertyChanged(nameof(CanCancelBackgroundJob));
        OnPropertyChanged(nameof(CancelBackgroundJobCommand));
        OnPropertyChanged(nameof(CancelBackgroundJobLabel));
        OnPropertyChanged(nameof(HasScriptCalls));
        OnPropertyChanged(nameof(FailedCalls));
        OnPropertyChanged(nameof(CallGroups));
        OnPropertyChanged(nameof(HasUnlistedCalls));
        OnPropertyChanged(nameof(UnlistedText));
        OnPropertyChanged(nameof(HasChangedFiles));
        OnPropertyChanged(nameof(ChangedFiles));
        OnPropertyChanged(nameof(DrawerStatus));
        OnPropertyChanged(nameof(CanGoBack));
    }

    /// <summary>Re-reads the header while the turn runs or a step closed; only notifies properties whose value moved.</summary>
    internal void RaiseHeader()
    {
        var count = steps.Count;
        if (count != lastNotifiedStepCount)
        {
            lastNotifiedStepCount = count;
            OnPropertyChanged(nameof(StepCount));
        }

        if (toolCount != lastNotifiedToolCount)
        {
            lastNotifiedToolCount = toolCount;
            OnPropertyChanged(nameof(ToolCount));
        }

        var current = IsCurrent;
        if (current != lastNotifiedIsCurrent)
        {
            lastNotifiedIsCurrent = current;
            OnPropertyChanged(nameof(IsCurrent));
        }

        var active = Active;
        if (!ReferenceEquals(active, lastNotifiedActive))
        {
            lastNotifiedActive = active;
            OnPropertyChanged(nameof(Active));
        }

        var running = IsRunning;
        if (running != lastNotifiedIsRunning)
        {
            lastNotifiedIsRunning = running;
            OnPropertyChanged(nameof(IsRunning));
        }

        var currentStageName = StageName;
        if (!string.Equals(currentStageName, lastNotifiedStageName, StringComparison.Ordinal))
        {
            lastNotifiedStageName = currentStageName;
            OnPropertyChanged(nameof(StageName));
        }

        var elapsed = Elapsed;
        var elapsedStamp = TextFormat.DurationStampOf(elapsed);
        var nextHeader = (Stage, count, toolCount, currentStageName, elapsedStamp);
        if (nextHeader != header || cachedHeaderText is null)
        {
            header = nextHeader;
            cachedHeaderText = FormatHeader(Stage, currentStageName, count, toolCount, elapsed);
            OnPropertyChanged(nameof(Elapsed));
            OnPropertyChanged(nameof(HeaderText));
        }

        var activeDuration = active?.Duration ?? TimeSpan.Zero;
        var activeStamp = active is not null ? TextFormat.DurationStampOf(activeDuration) : default;
        var working = active is null && Card.IsWorking && ReferenceEquals(Card.LastBar, this);
        var nextLive = (active, activeStamp, working);
        if (nextLive != liveKey)
        {
            var hadLive = cachedLiveText.Length > 0;
            liveKey = nextLive;
            cachedLiveText = active is not null
                ? TurnBarText.Running(active.Label, TextFormat.Duration(activeDuration))
                : working
                    ? SessionStrings.TurnWorking
                    : string.Empty;
            OnPropertyChanged(nameof(LiveText));
            if ((cachedLiveText.Length > 0) != hadLive)
            {
                OnPropertyChanged(nameof(HasLiveText));
            }
        }
    }

    public override void RefreshText()
    {
        // A language switch rewrites the line even when nothing about it moved.
        header = default;
        cachedHeaderText = null;
        liveKey = default;
        if (toolCount == 0)
        {
            stageName = null;
        }

        RaiseHeader();
        foreach (var step in steps)
        {
            step.RaiseTooltip();
            step.RaiseText();
        }

        VisualInvalidated?.Invoke();
    }

    /// <summary>
    /// The steps to persist with the turn's metrics, as milliseconds from the card's start: the durations nothing in the
    /// message stream can reconstruct, keyed by call id so a replay hands each step its own row back, and tagged with this
    /// bar's stage so the replay puts every step back in the segment it was drawn in.
    /// </summary>
    internal void AppendRecords(DateTimeOffset turnStartedAt, List<TurnStepRecord> into)
    {
        foreach (var step in steps)
        {
            var start = ToMilliseconds(step.StartedAt, turnStartedAt);
            var endAt = step.IsRunning ? step.StartedAt + step.Duration : step.EndedAt;
            var end = ToMilliseconds(endAt, turnStartedAt);
            into.Add(new TurnStepRecord(
                step.Kind,
                step.Name,
                step.CallId,
                start,
                Math.Max(start, end),
                step.Status,
                Stage,
                step.ToolKind));
        }
    }

    private static int ToMilliseconds(DateTimeOffset at, DateTimeOffset origin)
    {
        var value = (at - origin).TotalMilliseconds;
        return value <= 0 ? 0 : value >= int.MaxValue ? int.MaxValue : (int)value;
    }
}

/// <summary>
/// The bar's geometry as a pure function of the steps' durations, their state and the width available: square-root shares of
/// the step durations (with clusters weighted by the square root of their combined duration so many tiny steps do not bloat),
/// narrow neighbours merged into a cluster, then minimums enforced via exact floor water-filling so free segments stay
/// proportional to their square-root weight. A running turn recomputes it every frame (the active step grows, the others
/// shrink by the same total), so it stack-allocates for typical bars, pools larger scratch buffers, and knows nothing about
/// Avalonia - the tests drive it directly.
/// </summary>
internal static class TurnBarLayout
{
    /// <summary>Space between two segments.</summary>
    public const double Gap = 1;

    /// <summary>A non-error step narrower than this is merged with its narrow neighbours.</summary>
    public const double MergeBelow = 6;

    /// <summary>A cluster is never narrower than this, so it stays a usable target.</summary>
    public const double ClusterMin = 16;

    /// <summary>A failed or refused step keeps at least this width and is never merged.</summary>
    public const double ErrorMin = 9;

    /// <summary>The running step keeps a width a thumb can find.</summary>
    public const double ActiveMin = 18;

    /// <summary>
    /// Width of a background job's segment: fixed so its label (tool name and job elapsed) stays readable and the job never
    /// changes how wide the other time-proportional segments are.
    /// </summary>
    public const double FixedWidth = 104;

    public const byte FlagError = 1;
    public const byte FlagActive = 2;

    /// <summary>A fixed-width segment (a background tool job): excluded from duration weighting and never clustered.</summary>
    public const byte FlagFixed = 4;

    /// <summary>Stack scratch cutoff for weighted-slot water-filling; larger bars rent pooled buffers instead.</summary>
    private const int StackLimit = 64;

    /// <summary>
    /// Lays out one bar. <paramref name="durations"/> and <paramref name="flags"/> are parallel and index the bar's steps;
    /// <paramref name="slots"/> is written from index 0 and may end up holding fewer entries than there are steps (narrow
    /// neighbours share one). Returns how many slots were written; their widths plus the gaps between them add up to
    /// <paramref name="width"/>, so a bar never overflows its container.
    /// <para>A running turn calls this once per repaint (33 ms), so it reads the caller's buffers, writes <paramref name="slots"/>,
    /// and allocates nothing on the managed heap (stackalloc up to <see cref="StackLimit"/> weighted slots, <see cref="ArrayPool{T}.Shared"/>
    /// beyond that).</para>
    /// </summary>
    public static int Compute(
        ReadOnlySpan<double> durations,
        ReadOnlySpan<byte> flags,
        double width,
        Span<TurnBarSlot> slots)
    {
        var count = Math.Min(durations.Length, flags.Length);
        if (count == 0 || slots.Length == 0)
        {
            return 0;
        }

        var total = 0d;
        var fixedCount = 0;
        for (var index = 0; index < count; index++)
        {
            if ((flags[index] & FlagFixed) != 0)
            {
                fixedCount++;
                continue;
            }

            total += Weight(durations[index]);
        }

        var usable = Math.Max(0, width - Gap * (count - 1) - fixedCount * FixedWidth);
        var natural = total > 0 ? usable / total : 0;

        var slotCount = 0;
        var open = -1;
        for (var index = 0; index < count; index++)
        {
            var isFixed = (flags[index] & FlagFixed) != 0;
            var isExempt = isFixed || (flags[index] & (FlagError | FlagActive)) != 0;
            var tooNarrow = !isFixed && Weight(durations[index]) * natural < MergeBelow;
            if (!isExempt && tooNarrow)
            {
                if (open < 0)
                {
                    if (slotCount >= slots.Length)
                    {
                        break;
                    }

                    open = slotCount++;
                    slots[open] = new TurnBarSlot { First = index };
                }

                slots[open].Count++;
                continue;
            }

            if (slotCount >= slots.Length)
            {
                break;
            }

            open = -1;
            slots[slotCount++] = new TurnBarSlot { First = index, Count = 1 };
        }

        var totalAvailable = Math.Max(0, width - Gap * (slotCount - 1));
        var fixedSlotCount = 0;
        var weightedSlotCount = 0;
        var weightedFloorTotal = 0d;
        for (var slot = 0; slot < slotCount; slot++)
        {
            ref var geometry = ref slots[slot];
            if (geometry.Count == 1 && (flags[geometry.First] & FlagFixed) != 0)
            {
                fixedSlotCount++;
                continue;
            }

            weightedSlotCount++;
            weightedFloorTotal += Floor(geometry, flags);
        }

        // A fixed segment keeps its full width while the bar has room for it beside the minimums the timed steps need: a
        // background job never takes a timed step below its floor. A bar with no timed step at all is a stage of background
        // jobs alone, and they share the width instead of leaving the rest of the bar empty.
        var fixedWidth = FixedWidth;
        if (fixedSlotCount > 0)
        {
            if (weightedSlotCount == 0)
            {
                fixedWidth = totalAvailable / fixedSlotCount;
            }
            else
            {
                var room = Math.Max(0, totalAvailable - weightedFloorTotal);
                if (fixedSlotCount * FixedWidth > room)
                {
                    fixedWidth = room / fixedSlotCount;
                }
            }
        }

        if (weightedSlotCount == 0)
        {
            for (var slot = 0; slot < slotCount; slot++)
            {
                slots[slot].Width = fixedWidth;
                slots[slot].IsCluster = false;
            }

            return slotCount;
        }

        // When fixed background slots are squeezed to zero width they are not painted, so their gaps are returned to the
        // visible timed slots instead of leaving double gaps across the bar.
        var weightedAvailable = fixedSlotCount > 0 && fixedWidth <= 0
            ? Math.Max(0, width - Gap * (weightedSlotCount - 1))
            : Math.Max(0, totalAvailable - (fixedSlotCount * fixedWidth));
        var activeSlots = slots[..slotCount];
        if (weightedSlotCount <= StackLimit)
        {
            Span<double> scratch = stackalloc double[weightedSlotCount * 2];
            AssignWeightedWidths(
                durations,
                flags,
                activeSlots,
                weightedSlotCount,
                weightedAvailable,
                fixedWidth,
                scratch[..weightedSlotCount],
                scratch[weightedSlotCount..]);
        }
        else
        {
            var pooled = ArrayPool<double>.Shared.Rent(weightedSlotCount * 2);
            try
            {
                var scratch = pooled.AsSpan(0, weightedSlotCount * 2);
                AssignWeightedWidths(
                    durations,
                    flags,
                    activeSlots,
                    weightedSlotCount,
                    weightedAvailable,
                    fixedWidth,
                    scratch[..weightedSlotCount],
                    scratch[weightedSlotCount..]);
            }
            finally
            {
                ArrayPool<double>.Shared.Return(pooled);
            }
        }

        return slotCount;
    }

    private static void AssignWeightedWidths(
        ReadOnlySpan<double> durations,
        ReadOnlySpan<byte> flags,
        Span<TurnBarSlot> slots,
        int weightedSlotCount,
        double weightedAvailable,
        double fixedWidth,
        Span<double> weights,
        Span<double> floors)
    {
        var sumWeights = 0d;
        var sumFloors = 0d;
        var wi = 0;
        for (var slot = 0; slot < slots.Length; slot++)
        {
            ref var geometry = ref slots[slot];
            if (geometry.Count == 1 && (flags[geometry.First] & FlagFixed) != 0)
            {
                geometry.Width = fixedWidth;
                geometry.IsCluster = false;
                continue;
            }

            geometry.IsCluster = geometry.Count > 1;
            var weight = SlotWeight(durations, geometry.First, geometry.Count);
            var floor = Floor(geometry, flags);
            weights[wi] = weight;
            floors[wi] = floor;
            sumWeights += weight;
            sumFloors += floor;
            wi++;
        }

        // At exact equality (sumFloors == weightedAvailable) scale is 1.0, so every timed step keeps its exact floor;
        // at weightedAvailable == 0 scale is 0.0, assigning 0 to every timed slot.
        if (sumFloors >= weightedAvailable)
        {
            var scale = sumFloors > 0 ? weightedAvailable / sumFloors : 0d;
            wi = 0;
            for (var slot = 0; slot < slots.Length; slot++)
            {
                if (slots[slot].Count == 1 && (flags[slots[slot].First] & FlagFixed) != 0)
                {
                    continue;
                }

                slots[slot].Width = floors[wi++] * scale;
            }

            return;
        }

        // Single-sided floor water-filling: lambda decreases monotonically until every active slot stays strictly above its floor.
        var lambda = weightedAvailable / sumWeights;
        for (var iter = 0; iter < weightedSlotCount; iter++)
        {
            var fixedSum = 0d;
            var activeWeight = 0d;
            for (var i = 0; i < weightedSlotCount; i++)
            {
                var floor = floors[i];
                var weight = weights[i];
                if (lambda * weight <= floor)
                {
                    fixedSum += floor;
                }
                else
                {
                    activeWeight += weight;
                }
            }

            var totalWidth = fixedSum + (lambda * activeWeight);
            if (totalWidth - weightedAvailable <= 1e-9 || activeWeight <= 0)
            {
                break;
            }

            var next = (weightedAvailable - fixedSum) / activeWeight;
            if (next >= lambda)
            {
                break;
            }

            lambda = next;
        }

        wi = 0;
        for (var slot = 0; slot < slots.Length; slot++)
        {
            ref var geometry = ref slots[slot];
            if (geometry.Count == 1 && (flags[geometry.First] & FlagFixed) != 0)
            {
                continue;
            }

            var share = lambda * weights[wi];
            geometry.Width = share > floors[wi] ? share : floors[wi];
            wi++;
        }
    }

    /// <summary>A step's share of the width: the square root of its duration, floored at 0.5 ms so tiny steps still take room.</summary>
    private static double Weight(double durationMs) => Math.Sqrt(durationMs > 0.5 ? durationMs : 0.5);

    /// <summary>
    /// A slot's weight: for a merged cluster, the square root of its combined duration rather than the sum of member square
    /// roots, so twenty tiny steps stay compact instead of inflating by subadditivity.
    /// </summary>
    private static double SlotWeight(ReadOnlySpan<double> durations, int first, int count)
    {
        if (count == 1)
        {
            return Weight(durations[first]);
        }

        var durationSum = 0d;
        for (var offset = first; offset < first + count; offset++)
        {
            var duration = durations[offset];
            durationSum += duration > 0.5 ? duration : 0.5;
        }

        return Math.Sqrt(durationSum);
    }

    /// <summary>The narrowest a slot may be drawn: a merged run stays a target, a failure stays clickable, a running step stays findable.</summary>
    private static double Floor(TurnBarSlot slot, ReadOnlySpan<byte> flags)
    {
        if (slot.Count > 1)
        {
            return ClusterMin;
        }

        var flag = flags[slot.First];
        return (flag & FlagError) != 0 ? ErrorMin : (flag & FlagActive) != 0 ? ActiveMin : MergeBelow;
    }
}
