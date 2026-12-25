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

/// <summary>
/// How a turn ended, for the round-end divider: a completed turn shows its tokens and rate, any other outcome shows
/// its status with the tokens as unknown. Mirrors <see cref="Forge.Core.Storage.TurnMetricStatus"/> for the values the
/// transcript itself can tell apart; the metrics table is the authority, the card only seeds from it on replay.
/// </summary>
internal enum TurnEndStatus
{
    Completed,
    Stopped,
    Failed,
    Limit,
}

/// <summary>
/// One agent turn: a light card whose header carries "第 N 轮 · 时间 · 耗时 · 输入/输出 token" and whose body is the tree of
/// reply text and tool rows. A token side the provider never reported is shown as "—".
/// </summary>
internal sealed class TurnCardViewModel : TranscriptItemViewModel
{
    private readonly DateTimeOffset startedAt;
    private Dictionary<string, ToolRowViewModel>? toolRows;

    /// <summary>
    /// The rows whose call has answered, by call id, so a result the harness amends finds its row - also after the card
    /// finished, because the amend rides the frame coalescer and can land behind the turn's end. The card holds these rows anyway.
    /// </summary>
    private Dictionary<string, ToolRowViewModel>? finishedRows;
    private readonly ObservableCollection<TurnBlockViewModel> blocks = [];
    private TurnTextViewModel? openText;
    private TurnThinkingViewModel? openThinking;
    private TurnStepViewModel? openThinkingStep;
    private TurnBarViewModel? openBar;
    private readonly List<TurnBarViewModel> bars = [];
    private readonly List<TurnStepViewModel> steps = [];
    private Dictionary<string, TurnStepViewModel>? toolSteps;
    private Dictionary<string, TurnBarViewModel>? callBars;

    /// <summary>Live reasoning stretches since the last stored assistant message: the card binds them to their stored positions
    /// when <c>AgentAssistantPersisted</c> reports the message's seq (see <see cref="AttachAssistantPersisted"/>).</summary>
    private List<TurnThinkingViewModel>? unboundThinking;

    /// <summary>
    /// Where each stored message's blocks begin, by the message's stored seq: a compaction's retain boundary is drawn above
    /// the block that opens the message its retained tail starts at. The block is kept by reference, not by index, because a
    /// replayed card merges its bars after the replay (see <c>CollapseReplayBars</c>) and an index would drift with them. A
    /// live card records the opening block when the message is persisted
    /// (see <see cref="AttachAssistantPersisted"/>) or, for a tool-only message, when its call opens a bar
    /// (see <see cref="AddTool"/>); a replayed card records it when the message is replayed
    /// (see <see cref="NoteAssistantMessage"/>).
    /// </summary>
    private Dictionary<long, TurnBlockViewModel>? messageStarts;

    /// <summary>
    /// The first block the live assistant message now streaming produced (reply text, or the bar its reasoning opened):
    /// the retain boundary for that message lands above it once the message is stored
    /// (see <see cref="AttachAssistantPersisted"/>).
    /// </summary>
    private TurnBlockViewModel? liveMessageStart;

    /// <summary>
    /// Whether this card is being built from stored messages: each bar then keeps the reasoning view its message produced and
    /// the stored steps claim them back, so a segment gets its own words instead of an empty step. A live card never tracks them.
    /// </summary>
    internal bool IsReplay { get; set; }

    /// <summary>
    /// This turn's steps as the stored row records them (see <see cref="TurnStepsJson"/>): filled at the turn's end, empty
    /// for a turn that ran no step at all. The metrics recorder reads it; nothing else does.
    /// </summary>
    internal string StepsJson { get; private set; } = string.Empty;
    private TurnFootnoteViewModel? footnoteRow;
    private TurnDividerViewModel? dividerRow;
    private TurnWorkingViewModel? workingRow;
    private TurnMetaViewModel? metaRow;
    private LocText footnote;
    private TimeSpan? lastElapsed;
    private bool isExpanded = true;
    private bool isRunning = true;
    private bool isStopping;
    private int inputTokens;
    private int outputTokens;
    private int cacheReadTokens;
    private int cacheWriteTokens;
    private int cacheWrite1hTokens;
    private StopReason stop = StopReason.EndTurn;
    private bool sawUsage;

    /// <summary>
    /// How long the model spent streaming this turn's answers: the sum of the agent's stream-time differences since the
    /// turn began (see <see cref="NoteStream"/>), or the row's <c>stream_ms</c> for a replayed turn. It is the divider's
    /// output-rate denominator; the wall clock (<see cref="Elapsed"/>) stays the "耗时" segment. Zero means the turn
    /// streamed nothing — a fact, never an unknown.
    /// </summary>
    internal TimeSpan StreamElapsed { get; private set; }

    /// <summary>Every tool call this card saw start, including a late result whose call row never opened.</summary>
    private int toolCallsTotal;

    /// <summary>A replayed tool count from <c>turn_metrics</c>, used only while the replay itself saw no tool call.</summary>
    private int? seededToolCalls;

    /// <summary>The provider and model the metrics table recorded for this turn; live turns never know them.</summary>
    private string? providerName;
    private string? modelName;

    /// <summary>The reasoning step the turn ran with: stamped at the turn's start, or seeded from its metrics row.</summary>
    private ThinkingEffort? effort;

    /// <summary>The failure text the metrics table recorded; the tooltip shows it when the turn left no footnote.</summary>
    private string? seededError;

    public TurnCardViewModel(int round, DateTimeOffset startedAt)
    {
        Round = round;
        this.startedAt = startedAt;
        Blocks = new ReadOnlyObservableCollection<TurnBlockViewModel>(blocks);
    }

    public int Round { get; internal set; }

    /// <summary>When the turn began (live) or when its user message was stored (replay).</summary>
    internal DateTimeOffset StartedAt => startedAt;

    public ReadOnlyObservableCollection<TurnBlockViewModel> Blocks { get; }

    public string? Footnote => footnote.IsEmpty ? null : footnote.Resolve();

    public bool HasFootnote => !footnote.IsEmpty;

    /// <summary>Main-session turns are always expanded; a sub-agent folds every turn but the newest, from its round-end row.</summary>
    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (Set(ref isExpanded, value))
            {
                Owner?.ExpandedChanged(this);
            }
        }
    }

    /// <summary>The transcript whose round list shows this card; it keeps the card's block rows in step.</summary>
    internal TranscriptViewModel? Owner { get; set; }

    /// <summary>The round container that hosts this turn's rows, set by the transcript when the turn begins.</summary>
    internal TranscriptRoundViewModel? Host { get; set; }

    /// <summary>The row after the card's blocks that shows the footnote; created on first use.</summary>
    internal TurnFootnoteViewModel FootnoteRow => footnoteRow ??= new TurnFootnoteViewModel(this);

    /// <summary>The "what happens next" row of a running turn; created on first use.</summary>
    internal TurnWorkingViewModel WorkingRow => workingRow ??= new TurnWorkingViewModel(this);

    /// <summary>Whether Stop was pressed and the turn has not confirmed its end yet: its working row and live line are gone.</summary>
    internal bool IsStopping => isStopping;

    /// <summary>
    /// Whether the turn is running but has nothing in flight to show. The working row speaks then: it is the difference
    /// between "the agent is thinking" and "the case is closed", which an empty transcript would otherwise leave to the clock.
    /// </summary>
    public bool IsWorking => isRunning && !isStopping && !IsProducing;

    /// <summary>Stop was pressed: the working row and the live line leave in the same frame.</summary>
    internal void MarkStopping()
    {
        if (isStopping || !isRunning)
        {
            return;
        }

        isStopping = true;
        metaRow?.Refresh();
        NotifyWorking();
    }

    /// <summary>A stop the server did not confirm puts the running turn back on screen.</summary>
    internal void ClearStopping()
    {
        if (!isStopping)
        {
            return;
        }

        isStopping = false;
        metaRow?.Refresh();
        NotifyWorking();
    }

    /// <summary>The last bar the turn opened, or null: the one whose header carries what the turn is doing right now.</summary>
    internal TurnBarViewModel? LastBar => bars.Count > 0 ? bars[^1] : null;

    /// <summary>Whether the process block already has a card to carry the running state.</summary>
    internal bool HasBars => bars.Count > 0;

    /// <summary>Something is streaming or a tool is running: the turn's own content already says what it is doing.</summary>
    private bool IsProducing
    {
        get
        {
            if (openText is { IsStreaming: true } || openThinking is { IsStreaming: true })
            {
                return true;
            }

            foreach (var bar in bars)
            {
                if (bar.Active is not null)
                {
                    return true;
                }
            }

            return false;
        }
    }

    private void NotifyWorking()
    {
        // What the turn is doing belongs on its last bar's header, not in a row of its own (see TurnBarViewModel.LiveText).
        LastBar?.RaiseHeader();
        Owner?.WorkingChanged(this);
    }

    /// <summary>The user message that opened this turn, set by the transcript when the turn begins.</summary>
    internal UserMessageViewModel? UserMessage { get; set; }

    /// <summary>
    /// What the user sent to open this turn (text and attachments), kept so a failed turn can be replayed unchanged.
    /// Set by the session that starts the turn; a replayed or sub-agent turn has none and is never offered a retry.
    /// </summary>
    internal ComposerPrompt? Prompt { get; set; }

    /// <summary>
    /// Whether this turn may be replayed as-is: it failed and ran no tool call, so replaying it cannot repeat a side effect.
    /// A turn that already ran one is never offered — `shell`, `write` or a `git push` would happen twice — and a stopped or
    /// token-limited turn is no failure to retry. Reply text or reasoning already streamed does not block it: a stream that
    /// dies mid-answer was never persisted, which is exactly the shape worth re-sending. The live half (is the session
    /// writable and quiet, is a resume already waiting) belongs to the owning session and is asked through
    /// <see cref="TranscriptViewModel.CanRetry"/>.
    /// </summary>
    internal bool CanRetry =>
        Prompt is not null &&
        EndStatus == TurnEndStatus.Failed &&
        toolCallsTotal == 0 &&
        Owner?.CanRetry(this) == true;

    /// <summary>Replays this turn through the owning session's own turn entry point; see <see cref="TranscriptViewModel.RetryTurn"/>.</summary>
    internal Task RetryAsync() => Owner?.RetryAsync(this) ?? Task.CompletedTask;

    /// <summary>
    /// Whether this turn may be <em>continued</em> instead of replayed: it failed after it had already run a tool, so replaying
    /// the prompt would repeat side effects while leaving the work undone is the only alternative. It sends a continue
    /// instruction into the same session — history, tool results and all — through the ordinary turn path, which is what a user
    /// does by hand; <see cref="CanRetry"/> stays the cheaper replay for the shape where nothing happened yet, and the two are
    /// never offered together. The live half is the session's, asked through <see cref="TranscriptViewModel.CanResume"/>.
    /// </summary>
    internal bool CanResume =>
        Prompt is not null &&
        EndStatus == TurnEndStatus.Failed &&
        toolCallsTotal > 0 &&
        Owner?.CanResume(this) == true;

    /// <summary>Continues this turn through the owning session's own turn entry point; see <see cref="TranscriptViewModel.ResumeTurn"/>.</summary>
    internal Task ResumeAsync() => Owner?.ResumeAsync(this) ?? Task.CompletedTask;

    /// <summary>Lets the live half of <see cref="CanRetry"/> and <see cref="CanResume"/> change without a new footnote.</summary>
    internal void RefreshRetry() => footnoteRow?.RefreshRetry();

    /// <summary>
    /// How this turn ended. Live turns derive it from the footnote and the stop reason when they finish; replayed turns
    /// start as completed (a replayed finish carries no outcome) and are corrected from <c>turn_metrics</c>.
    /// </summary>
    internal TurnEndStatus EndStatus { get; private set; } = TurnEndStatus.Completed;

    /// <summary>The row after the footnote that closes the turn with its metrics; created on first use.</summary>
    internal TurnDividerViewModel DividerRow => dividerRow ??= new TurnDividerViewModel(this);

    /// <summary>Lets an already-built divider row re-read the fold state, without building one that does not exist yet.</summary>
    internal void NotifyExpanded() => dividerRow?.RefreshExpanded();

    /// <summary>The divider only exists once the turn is over; a running turn shows no metrics.</summary>
    internal bool HasDivider => !IsRunning;

    /// <summary>
    /// The card's own tool-call count: one per call, whatever order its start and its result arrived in (see <see
    /// cref="AddTool"/>), which is the count the metrics table records. A replay that recorded no call but has a metrics row
    /// falls back to that row's count.
    /// </summary>
    internal int ToolCount => toolCallsTotal > 0 ? toolCallsTotal : seededToolCalls ?? 0;

    /// <summary>How many bars the turn drew: the segments count the first bar's meta line prints.</summary>
    internal int BarCount => bars.Count;

    /// <summary>How many steps the turn ran, thinking and tools alike.</summary>
    internal int StepCount => steps.Count;

    /// <summary>`43 步 · 3 段执行 · 工具 9 · 1m 05s`: the line above the turn's first bar. The time is the round's own wall
    /// clock, not the sum of its steps: a round also spends time queueing, waiting for approvals and streaming between steps,
    /// and the reader asking how long the round took is answered by the clock the round itself ran on. The tool count used to
    /// ride the round-end rule; it is a fact about the round, so it stands with the round's other numbers.</summary>
    internal string BarMetaText => TurnBarText.Steps(StepCount)
        + " · " + TurnBarText.Stages(BarCount)
        + " · " + TurnBarText.Tools(ToolCount)
        + " · " + (TurnClock is { } clock ? TextFormat.Duration(clock) : TextFormat.None);

    /// <summary>The provider and model that ran the turn: the composer's choice stamped when the turn began, or what the
    /// metrics table recorded for a replayed one. Null when neither source knew.</summary>
    internal string? ModelName => modelName;

    /// <summary>The provider half of the same reference; the sub-agent's replayed instruments read both back from the
    /// turn's stored metrics row.</summary>
    internal string? ProviderName => providerName;

    /// <summary>The reasoning step the turn ran with; null for a turn nobody recorded one for.</summary>
    internal ThinkingEffort? Effort => effort;

    /// <summary>
    /// The turn's model in the standard form every divider uses — <c>provider/model:effort</c>, the provider and the step
    /// omitted when they are unknown — and null when nothing named the model at all.
    /// </summary>
    internal string? ModelLabel => modelName is { Length: > 0 }
        ? TurnDividerText.ModelLabel(providerName, modelName, effort)
        : null;

    /// <summary>Stamps the live turn's model on the card, at the turn's start, so the divider line and tooltip can show it.</summary>
    internal void NoteModel(string? provider, string? model, ThinkingEffort? level = null)
    {
        if (string.IsNullOrEmpty(provider) && string.IsNullOrEmpty(model))
        {
            return;
        }

        providerName = provider;
        modelName = model;
        effort = level;
        dividerRow?.RefreshText();
        Owner?.RoundHeaderChanged();
    }

    /// <summary>Adds what one <c>AgentTurnCompleted</c> streamed since the previous one (the event carries the instance's
    /// cumulative time) and lets the divider re-read its line: only this moves, so only this needs a refresh. No
    /// allocation, and a non-positive difference is ignored because a counter that went backwards streamed nothing.</summary>
    internal void NoteStream(TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.Zero)
        {
            return;
        }

        StreamElapsed += elapsed;
        dividerRow?.RefreshText();
    }

    /// <summary>
    /// The standard model reference (<c>provider/model:effort</c>), or "—" when nothing knew it. The round-end rule and its hover
    /// stopped printing it; the one place that still does is a sub-agent's turn header above its task bubble.
    /// </summary>
    internal string DividerModelText => ModelLabel ?? TextFormat.None;

    /// <summary>
    /// What the round-end rule appends to its tokens: <c> · $0.0123 · R 3,222 · RC 97.0%</c>. The letters are the strip's own
    /// (<c>session.strip.usage.cacheRead</c> / <c>session.strip.usage.cache</c>), so the composer's readout and this rule shorten
    /// the same numbers the same way; the price carries no letter there either, and a side nobody knows is left out rather than
    /// printed as a zero.
    /// </summary>
    internal string DividerSpendText
    {
        get
        {
            if (ReportedUsage is not { } usage)
            {
                return string.Empty;
            }

            var parts = new StringBuilder();
            if (Owner?.ResolveCost?.Invoke(usage, providerName, modelName) is { Length: > 0 } cost)
            {
                Append(cost);
            }

            Append(InstrumentsStrings.SessionStripUsageCacheRead(TextFormat.Number(usage.CacheReadTokens)));
            Append(InstrumentsStrings.SessionStripUsageCache(
                (SessionUsageMath.CacheHitRatio(usage) * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%"));
            return parts.ToString();

            void Append(string part) => parts.Append(" · ").Append(part);
        }
    }

    /// <summary>The user-visible text of the footnote, for the divider's status line; null when the turn went through.</summary>
    internal string? ErrorSummary => footnote.IsEmpty ? seededError : footnote.Resolve();

    /// <summary>
    /// This turn's token snapshot, all five columns — or null when it must read as unknown: a turn the provider said nothing
    /// about. A stopped or failed turn still shows what it spent before it ended: the spend is real, the cost panel prices it,
    /// and a session that burned millions of tokens into a failure must not read as free.
    /// </summary>
    internal TokenUsage? ReportedUsage =>
        sawUsage
            ? new TokenUsage(inputTokens, outputTokens, cacheReadTokens, cacheWriteTokens, cacheWrite1hTokens)
            : null;

    public bool IsRunning
    {
        get => isRunning;
        private set => Set(ref isRunning, value);
    }

    public bool HasUsage => sawUsage;

    public TokenUsage Usage => new(inputTokens, outputTokens, cacheReadTokens, cacheWriteTokens, cacheWrite1hTokens);

    /// <summary>
    /// Seeds what a stored conversation cannot reconstruct (wall clock, stream time, outcome, identity) from the turn's
    /// metrics row. Only fills what the replay did not already measure: a measured elapsed time and a counted tool call stay.
    /// The outcome always follows the table — a replayed finish carries no outcome of its own.
    /// <para>The row never renumbers the card it is paired with: a page's round numbers are one sequence, and taking a row's
    /// number card by card is what made two neighbouring rounds read the same "第 N 轮" when the table skipped a turn or
    /// repeated one. What the rows correct is where the page's sequence starts, once for the whole page (see
    /// <see cref="TranscriptViewModel.ShiftRoundNumbers"/>).</para>
    /// </summary>
    internal void SeedReplayMetrics(TurnMetric metric)
    {
        ArgumentNullException.ThrowIfNull(metric);

        var duration = metric.EndedAt - metric.StartedAt;
        if (lastElapsed is null && duration >= TimeSpan.Zero)
        {
            lastElapsed = duration;
            OnPropertyChanged(nameof(Elapsed));
        }

        if (toolCallsTotal == 0 && metric.ToolCalls is { } tools && tools >= 0)
        {
            seededToolCalls = tools;
        }

        // The stream time is a seed, not a difference: a replayed card measured none of its own, so the row's total is
        // assigned rather than added (a live card is never seeded — its time arrives through NoteStream). Assigning keeps
        // the seed idempotent if the history is loaded twice, like the other two seeds above. <c>stream_ms</c> is never
        // null, so this happens unconditionally: a replayed turn that streamed nothing reads zero, which the rate turns
        // into "—" instead of falling back to the wall clock.
        StreamElapsed = metric.StreamElapsed;

        EndStatus = metric.Status switch
        {
            TurnMetricStatus.Completed => TurnEndStatus.Completed,
            TurnMetricStatus.Stopped => TurnEndStatus.Stopped,
            TurnMetricStatus.Limit => TurnEndStatus.Limit,
            _ => TurnEndStatus.Failed,
        };

        // A failed or stopped turn has no completion message to replay its spend from; when the messages carried none, the
        // metrics row is the only record of it. A completed turn keeps the message-derived usage it already replayed.
        if (!sawUsage
            && EndStatus != TurnEndStatus.Completed
            && (metric.InputTokens is not null || metric.OutputTokens is not null
                || metric.CacheReadTokens is not null || metric.CacheWriteTokens is not null || metric.CacheWrite1hTokens is not null))
        {
            AddUsage(
                new TokenUsage(
                    metric.InputTokens ?? 0,
                    metric.OutputTokens ?? 0,
                    metric.CacheReadTokens ?? 0,
                    metric.CacheWriteTokens ?? 0,
                    metric.CacheWrite1hTokens ?? 0),
                StopReason.EndTurn);
        }
        providerName ??= metric.Provider;
        modelName ??= metric.Model;
        effort ??= metric.Effort;
        seededError ??= metric.Error;
        SeedReplaySteps(metric.StepsJson);
        dividerRow?.RefreshText();
        Owner?.RoundHeaderChanged();
    }

    /// <summary>
    /// Rebuilds the turn's bars from the step list its metrics row stored. The replay built one bar per run of tool calls
    /// with the moments it saw (the page has no live clock), so the stored lengths replace them here: a tool step keeps the
    /// row its own message produced, and a reasoning step takes back the view the replay built from its stored text. Each
    /// stored step names the segment it sat in, so a turn that reasoned, spoke and then reasoned again comes back with both
    /// stretches in the segments they were drawn in — the order the messages alone imply would put the first one after
    /// the narration. A row from before the segment key keeps the bars the replay built and the order they imply.
    /// </summary>
    private void SeedReplaySteps(string? json)
    {
        var records = TurnStepsJson.Decode(json);
        if (records.Count == 0)
        {
            return;
        }

        if (bars.Count == 0)
        {
            // A turn that ran nothing but reasoning: the replay created no bar at all (only tool calls open one), so the
            // stored steps get their bar here rather than being dropped.
            OpenBar();
        }

        foreach (var bar in bars)
        {
            bar.ClearSteps();
        }

        var staged = HasStages(records);
        var plan = staged ? PlanByStage(records) : PlanBySequence(records);

        // A row from before the segment key places its steps the way the messages imply, which is not always the bar the replay
        // drew the reasoning in - the words still belong to the step, so they are claimed in the replay's own order.
        var views = staged ? null : new List<TurnThinkingViewModel>();
        if (views is not null)
        {
            foreach (var bar in bars)
            {
                if (bar.ReplayThinking is { } own)
                {
                    views.AddRange(own);
                }
            }
        }

        var claimed = 0;
        foreach (var bar in bars)
        {
            if (plan.TryGetValue(bar, out var group))
            {
                SeedBar(bar, group, views ?? bar.ReplayThinking ?? [], ref claimed);
                claimed = 0;
            }

            bar.ClearReplayThinking();
        }

        // The bars nothing landed in are what the replay cut and the live turn did not: CollapseReplayBars drops them, merges
        // the ones that touched and re-issues the stage numbers.
        CollapseReplayBars();

        // The live turn's numbers no longer fit: segments merged and empty ones are gone, so the card re-issues them.
        var index = 0;
        var stage = 0;
        foreach (var bar in bars)
        {
            bar.Stage = ++stage;
            foreach (var step in bar.Steps)
            {
                step.Renumber(++index);
            }

            bar.RaiseHeader();
        }
    }

    /// <summary>Whether the row told us which segment each step sat in, or predates that key.</summary>
    private static bool HasStages(IReadOnlyList<TurnStepRecord> records)
    {
        foreach (var record in records)
        {
            if (record.Stage > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A stored step belongs to the segment its row names: records are grouped by that number and each bar takes the group of
    /// the segment it was drawn in. A group whose first call the page still carries pins its bar exactly; a group with no call
    /// left (a segment of nothing but reasoning) takes the next bar no other group claimed, which is where the replay put it.
    /// </summary>
    private Dictionary<TurnBarViewModel, List<TurnStepRecord>> PlanByStage(IReadOnlyList<TurnStepRecord> records)
    {
        var groups = new List<(int Stage, List<TurnStepRecord> Records)>();
        var byStage = new Dictionary<int, List<TurnStepRecord>>();
        foreach (var record in records)
        {
            if (!byStage.TryGetValue(record.Stage, out var group))
            {
                byStage[record.Stage] = group = [];
                groups.Add((record.Stage, group));
            }

            group.Add(record);
        }

        // Groups follow the order the steps were stored in, which is the order the live turn drew them.
        groups.Sort((left, right) => left.Stage.CompareTo(right.Stage));
        var plan = new Dictionary<TurnBarViewModel, List<TurnStepRecord>>(bars.Count, ReferenceEqualityComparer.Instance);
        var next = 0;
        foreach (var (_, group) in groups)
        {
            var bar = BarOfKnownCall(group);
            if (bar is null || plan.ContainsKey(bar))
            {
                while (next < bars.Count && plan.ContainsKey(bars[next]))
                {
                    next++;
                }

                bar = next < bars.Count ? bars[next] : null;
            }

            if (bar is not null)
            {
                plan[bar] = group;
            }
        }

        return plan;
    }

    /// <summary>The bar a stored call was drawn in, when the page still carries a row for it.</summary>
    private TurnBarViewModel? BarOfKnownCall(IReadOnlyList<TurnStepRecord> group)
    {
        if (callBars is null)
        {
            return null;
        }

        foreach (var record in group)
        {
            if (record.Kind == TurnStepKind.Tool && callBars.TryGetValue(record.CallId, out var bar))
            {
                return bar;
            }
        }

        return null;
    }

    /// <summary>
    /// The fallback for a row written before the segment key existed: the segments are re-derived from the messages, so a step
    /// joins the bar of the next call it precedes — the one the replay drew it in before it knew better. A reasoning step that
    /// follows every call of the turn stays in the last one's bar.
    /// </summary>
    private Dictionary<TurnBarViewModel, List<TurnStepRecord>> PlanBySequence(IReadOnlyList<TurnStepRecord> records)
    {
        var plan = new Dictionary<TurnBarViewModel, List<TurnStepRecord>>(bars.Count, ReferenceEqualityComparer.Instance);
        List<TurnStepRecord>? pending = null;
        TurnBarViewModel? current = null;
        foreach (var record in records)
        {
            if (record.Kind != TurnStepKind.Tool)
            {
                (pending ??= []).Add(record);
                continue;
            }

            // A call whose row the replay never built (a dropped message) still holds its place: it joins the bar its own
            // start would have opened, and the reasoning before it must not be dropped with it.
            var bar = callBars is not null && callBars.TryGetValue(record.CallId, out var known) ? known : current ?? bars[0];
            if (bar is null)
            {
                continue;
            }

            current = bar;
            if (pending is not null)
            {
                Group(plan, bar).AddRange(pending);
                pending = null;
            }

            Group(plan, bar).Add(record);
        }

        if (current is not null && pending is not null)
        {
            Group(plan, current).AddRange(pending);
        }

        return plan;
    }

    private static List<TurnStepRecord> Group(Dictionary<TurnBarViewModel, List<TurnStepRecord>> plan, TurnBarViewModel bar)
    {
        if (!plan.TryGetValue(bar, out var group))
        {
            plan[bar] = group = [];
        }

        return group;
    }

    /// <summary>
    /// Puts one segment's stored steps on its bar, in the stored order. A reasoning step takes back the view the replay built
    /// for it when that view is still unclaimed - its text came from the message store, not from <c>steps_json</c> - and gets an
    /// empty one only when the segment has more reasoning than the page showed.
    /// </summary>
    private void SeedBar(
        TurnBarViewModel bar,
        List<TurnStepRecord> group,
        IReadOnlyList<TurnThinkingViewModel> views,
        ref int claimed)
    {
        foreach (var record in group)
        {
            if (record.Kind == TurnStepKind.Tool)
            {
                if (finishedRows is not null && finishedRows.TryGetValue(record.CallId, out var row))
                {
                    bar.Add(ReplayStep(new TurnStepViewModel(0, row, startedAt, record.ToolKind), record));
                }

                continue;
            }

            var view = claimed < views.Count ? views[claimed] : new TurnThinkingViewModel();
            claimed++;
            bar.Add(ReplayStep(new TurnStepViewModel(0, view, startedAt), record));
        }
    }

    private TurnStepViewModel ReplayStep(TurnStepViewModel step, TurnStepRecord record)
    {
        step.Replay(
            startedAt + TimeSpan.FromMilliseconds(record.StartMs),
            startedAt + TimeSpan.FromMilliseconds(record.EndMs),
            record.Status);
        return step;
    }

    /// <summary>
    /// Puts the replayed bars back in the shape the live turn had. A replay has no step events to cut stages with: it walks the
    /// stored messages, where one assistant message carries its reasoning, its text and its calls in that order, so a turn that
    /// drew one bar live can come back as several - including bars no stored step ends up in. Empty bars are dropped and two
    /// bars that touch (nothing between them but each other) become one stage again; the stage numbers are then re-issued.
    /// </summary>
    internal void CollapseReplayBars()
    {
        var changed = false;

        // A bar with no step left has no card of its own in the live turn either.
        for (var index = bars.Count - 1; index >= 0; index--)
        {
            if (bars[index].Steps.Count == 0)
            {
                RepointMessageStarts(bars[index], null);
                blocks.Remove(bars[index]);
                bars.RemoveAt(index);
                changed = true;
            }
        }

        // Two adjacent bars are one stage: the replay cut them at a text that the stored order placed before both.
        for (var index = blocks.Count - 2; index >= 0; index--)
        {
            if (blocks[index] is TurnBarViewModel left && blocks[index + 1] is TurnBarViewModel right)
            {
                left.Absorb(right);
                blocks.RemoveAt(index + 1);
                RepointMessageStarts(right, left);
                changed = true;
            }
        }

        // The list only ever held the bars that survived the two passes above.
        bars.RemoveAll(bar => !blocks.Contains(bar));
        if (changed)
        {
            // The rows the replay already inserted no longer match the card's blocks: put them back in place.
            Owner?.BlocksRebuilt(this);
        }
    }

    /// <summary>
    /// The replay merged or dropped a bar after the message anchors were recorded: an anchor that named it moves to the bar
    /// that absorbed it, and one whose bar left the card is forgotten (a message with no block of its own draws no retain
    /// boundary rather than one placed on a guess).
    /// </summary>
    private void RepointMessageStarts(TurnBlockViewModel from, TurnBlockViewModel? to)
    {
        if (messageStarts is null)
        {
            return;
        }

        List<long>? moved = null;
        foreach (var (seq, block) in messageStarts)
        {
            if (ReferenceEquals(block, from))
            {
                (moved ??= []).Add(seq);
            }
        }

        if (moved is null)
        {
            return;
        }

        foreach (var seq in moved)
        {
            if (to is null)
            {
                messageStarts.Remove(seq);
            }
            else
            {
                messageStarts[seq] = to;
            }
        }
    }

    /// <summary>
    /// The five lines the row hides behind its hover: the outcome with the wall clock, the tokens with the cost, the caches
    /// with the hit rate, and the model with its provider — everything the line itself leaves out, kept off the row so the
    /// round closes on one wavy rule instead of a second printed line that a narrow window would truncate.
    /// </summary>
    internal string BuildDividerTooltip()
    {
        var usage = ReportedUsage;
        var cost = usage is { } priced ? Owner?.ResolveCost?.Invoke(priced, providerName, modelName) : null;
        var statusText = SessionStrings.TurnStatusText(EndStatus);
        // The clock is not repeated here: the round's own statistics row above the process block is the one place
        // that reads it, and both came from the same field, so the hover printed the same number twice.
        return string.Join(
            "\n",
            SessionStrings.TurnDividerTipState(string.IsNullOrEmpty(ErrorSummary) ? statusText : statusText + " · " + ErrorSummary),
            SessionStrings.TurnDividerTipUsage(                TextFormat.Number(usage?.InputTokens),                 TextFormat.Number(usage?.OutputTokens),                 string.IsNullOrEmpty(cost) ? TextFormat.None : cost),
            SessionStrings.TurnDividerTipCacheRead(                TextFormat.Number(usage?.CacheReadTokens),                 usage is { } measured
                    ? (SessionUsageMath.CacheHitRatio(measured) * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%"
                    : TextFormat.None),
            SessionStrings.TurnDividerTipCacheWrite(                TextFormat.Number(usage?.CacheWriteTokens),                 TextFormat.Number(usage?.CacheWrite1hTokens)));
    }

    /// <summary>The meta line is the card's own, not the first stored message's: the live message starts after it.</summary>
    internal void AddMetaRow()
    {
        metaRow = new TurnMetaViewModel(this);
        AddBlock(metaRow);
    }

    /// <summary>
    /// Records the first block the replayed assistant message stored under <paramref name="seq"/> produced, when it
    /// produced one: the message's blocks begin at index <paramref name="first"/> in the card's list.
    /// </summary>
    internal void NoteAssistantMessage(long seq, int first)
    {
        if (first >= 0 && first < blocks.Count)
        {
            (messageStarts ??= [])[seq] = blocks[first];
        }
    }

    /// <summary>The block index the stored message <paramref name="seq"/> begins at, or -1 when this card produced none for it.</summary>
    internal int BlockStartOfMessage(long seq) =>
        messageStarts is { } starts && starts.TryGetValue(seq, out var block) ? blocks.IndexOf(block) : -1;

    /// <summary>
    /// Puts a block into the middle of the card's blocks (the retain boundary lands above an older message, not at the
    /// end); the card's rows follow it in place.
    /// </summary>
    internal void InsertBlock(int index, TurnBlockViewModel block)
    {
        block.Turn = this;
        blocks.Insert(Math.Clamp(index, 0, blocks.Count), block);
        Owner?.BlockInserted(this, block);
    }

    /// <summary>Takes a block out again: only the retain boundary leaves this way, when a newer compaction replaces it.</summary>
    internal void RemoveBlock(TurnBlockViewModel block)
    {
        if (!blocks.Remove(block))
        {
            return;
        }

        block.Turn = null;
        Owner?.BlockRemoved(this, block);
    }

    private void AddBlock(TurnBlockViewModel block)
    {
        block.Turn = this;
        blocks.Add(block);
        Owner?.BlockAdded(this, block);
    }

    /// <param name="at">
    /// When the first chunk of this text was produced, on the producer's clock; null falls back to the UI thread's now. The
    /// step boundaries of a turn are facts of the agent, not of the later Background flush that draws them.
    /// </param>
    public void AppendText(string chunk, DateTimeOffset? at = null)
    {
        SealThinking(at);
        SealBar();
        if (openText is null || !openText.IsStreaming)
        {
            openText = new TurnTextViewModel
            {
                Offset = (at ?? DateTimeOffset.Now) - startedAt,
            };
            AddBlock(openText);
            if (!IsReplay)
            {
                liveMessageStart ??= openText;
            }
        }

        openText.Append(chunk);
        NotifyWorking();
    }

    /// <summary>
    /// Merges one chunk of the model's reasoning into the open thinking row, opening one (after sealing the reply text) when
    /// this is a new stretch. Reasoning and reply alternate in arrival order, so both share <see cref="Blocks"/>
    /// rather than a list of their own.
    /// </summary>
    public void AppendThinking(string chunk, DateTimeOffset? at = null)
    {
        if (openThinking is null)
        {
            // A new reasoning stretch closes the reply text it interrupted but stays in the bar it lands in: only text and
            // notes cut a stage, so a think-tool-think run is one bar instead of one bar per step.
            SealText();
            openThinking = new TurnThinkingViewModel();
            if (Owner?.MessageSource is not null && !IsReplay)
            {
                (unboundThinking ??= []).Add(openThinking);
            }
            var opened = openBar is null;
            var bar = OpenBar();
            if (opened && !IsReplay)
            {
                // The bar a reasoning stretch opens is the first block a reasoning-led message produces, so a retain
                // boundary for that message lands above it.
                liveMessageStart ??= bar;
            }

            if (IsReplay)
            {
                // A reopened turn rebuilds its steps from the metrics row a moment later; that row carries no reasoning
                // text (only messages do), so the view built here from the stored message is what its segment must get back.
                bar.KeepReplayThinking(openThinking);
            }

            var step = new TurnStepViewModel(steps.Count + 1, openThinking, at ?? DateTimeOffset.Now);
            steps.Add(step);
            bar.Add(step);
            openThinkingStep = step;
            metaRow?.Refresh();
        }

        openThinking.Append(chunk);
        NotifyWorking();
    }

    /// <summary>
    /// Replays one stored reasoning block: with a message source the view keeps only its gist and stored position (the
    /// drawer reads the text back by seq); without one it is built the live way and keeps its text.
    /// </summary>
    internal void AppendThinkingStored(string text, DateTimeOffset? at, long seq, int blockIndex)
    {
        if (Owner?.MessageSource is not { } source)
        {
            AppendThinking(text, at);
            return;
        }

        if (openThinking is not null)
        {
            // A second stored stretch without anything between would merge into the first live view; keep the stored
            // position of each instead (one segment per stored block).
            SealThinking(at);
        }

        SealText();
        openThinking = TurnThinkingViewModel.FromStored(text, source, seq, blockIndex);
        var bar = OpenBar();
        if (IsReplay)
        {
            bar.KeepReplayThinking(openThinking);
        }

        var step = new TurnStepViewModel(steps.Count + 1, openThinking, at ?? DateTimeOffset.Now);
        steps.Add(step);
        bar.Add(step);
        openThinkingStep = step;
        metaRow?.Refresh();
        NotifyWorking();
    }

    /// <summary>
    /// The assistant message of this card was stored under <paramref name="seq"/>: bind the live reasoning stretches it
    /// carried to their stored positions (when the counts line up - a merged or split live stretch stays inline) and let them
    /// drop the streamed text.
    /// </summary>
    internal void AttachAssistantPersisted(long seq, int thinkingBlocks)
    {
        // The first block the message streamed (its reply text, or the bar its reasoning opened) is where a retain
        // boundary for this message lands. A message whose first block is a tool call's bar has none yet: that bar arrives
        // with the call's own start event, which trails the store write (see AddTool).
        if (liveMessageStart is { } start)
        {
            (messageStarts ??= []).TryAdd(seq, start);
        }

        liveMessageStart = null;

        if (Owner?.MessageSource is not { } source)
        {
            unboundThinking?.Clear();
            return;
        }

        if (unboundThinking is not null && unboundThinking.Count == thinkingBlocks)
        {
            for (var index = 0; index < thinkingBlocks; index++)
            {
                unboundThinking[index].AttachSource(source, seq, index);
            }
        }

        unboundThinking?.Clear();
    }

    /// <summary>
    /// The attempt that was streaming is abandoned (the provider refused it and it is being sent again): what it streamed is
    /// not the message that will be stored, so the next stored message anchors at its own first block instead.
    /// </summary>
    internal void AbandonLiveMessage() => liveMessageStart = null;

    /// <summary>
    /// The tool message of this batch was stored under <paramref name="seq"/>: the row whose call it carried can drop its
    /// inline result text (the drawer reads it back from the store).
    /// </summary>
    internal void AttachToolPersisted(string callId, long seq)
    {
        ToolRowViewModel? row = null;
        if ((finishedRows is not null && finishedRows.TryGetValue(callId, out row))
            || (toolRows is not null && toolRows.TryGetValue(callId, out row)))
        {
            row.AttachResultSeq(seq);
        }
    }

    /// <summary>The bar the next step joins: consecutive steps share one bar until something else takes the line.</summary>
    private TurnBarViewModel OpenBar()
    {
        if (openBar is null)
        {
            var previous = bars.Count > 0 ? bars[^1] : null;
            openBar = new TurnBarViewModel(this, bars.Count + 1);
            bars.Add(openBar);
            AddBlock(openBar);
            metaRow?.Refresh();
            // The stage that just ended is no longer the turn's last bar: its header drops the turn's live line and its node on
            // the rail stops breathing.
            previous?.RaiseHeader();
        }

        return openBar;
    }

    /// <summary>Adds a running tool call's row and hands it back: the session attaches the live state (wave W8).</summary>
    public ToolRowViewModel AddTool(ToolCall call, DateTimeOffset? at = null, long messageSeq = 0)
    {
        // A result can overtake the call's own start event: CompleteTool already showed that row, and adding a second one here
        // would show one call twice - the live card is where the user counts them, and the turn's tool count would say two.
        if (finishedRows is not null && finishedRows.TryGetValue(call.Id, out var settled))
        {
            return settled;
        }

        SealText();
        SealThinking(at);
        var row = new ToolRowViewModel(call.Name, call.ArgumentsJson, call.Id, Owner?.MessageSource, messageSeq, call.ToolKind);
        (toolRows ??= new Dictionary<string, ToolRowViewModel>(StringComparer.Ordinal))[call.Id] = row;
        toolCallsTotal++;
        var stub = AddQuestionBlock(row);

        // Consecutive calls share one bar until a reply or a note takes the line; a call that arrives after one starts a new bar.
        var bar = OpenBar();
        if (messageSeq > 0)
        {
            // The first block this call produced in the message's name: the question stub when an ask_user_question opened
            // one, else the bar the call joined or opened. A message whose first block joins a block that is already open
            // (a later tool-only message sharing the bar) has no block of its own — the shared block is the closest row its
            // retain boundary can sit above, and it must not be dropped. A live message with reply text or reasoning was
            // already anchored when it was stored (<see cref="AttachAssistantPersisted"/>), so this adds nothing for it.
            (messageStarts ??= []).TryAdd(messageSeq, (TurnBlockViewModel?)stub ?? bar);
        }

        if (IsReplay)
        {
            (callBars ??= new Dictionary<string, TurnBarViewModel>(StringComparer.Ordinal))[call.Id] = bar;
        }

        var step = new TurnStepViewModel(steps.Count + 1, row, at ?? DateTimeOffset.Now);
        steps.Add(step);
        bar.Add(step);
        (toolSteps ??= new Dictionary<string, TurnStepViewModel>(StringComparer.Ordinal))[call.Id] = step;
        metaRow?.Refresh();
        if (!IsRunning)
        {
            // The turn was already closed when this call arrived: a start event can trail the end of its own turn (the coalescer
            // runs at Background, the turn's continuation does not), and nothing else would ever close the row - so it is closed
            // the same way Finish closes the rows it finds.
            row.Complete(SessionStrings.TurnNoToolResultText(), isError: true);
            step.Close(TurnStepStatus.Error);
        }

        NotifyWorking();
        return row;
    }

    /// <summary>
    /// Places the question stub/receipt at the call's place in the transcript (ThinkRail), while the live form is docked
    /// above the composer. The block seals whatever process bar was open so later tools start their own bar after it, and
    /// it is added once per row whichever event (start or result) created the row first. Answers the stub it added, or
    /// null when this call needs none (a different tool, or a stub this card already holds for the same call).
    /// </summary>
    private TurnQuestionViewModel? AddQuestionBlock(ToolRowViewModel row)
    {
        if (!string.Equals(row.Name, Forge.Core.Agents.AskUserTool.Name, StringComparison.Ordinal)
            || blocks.OfType<TurnQuestionViewModel>().Any(block => ReferenceEquals(block.Row, row)))
        {
            return null;
        }

        SealText();
        SealThinking();
        SealBar();
        var block = new TurnQuestionViewModel(row);
        AddBlock(block);
        return block;
    }

    /// <summary>Closes the step a call owns; the row's own outcome decides a finished call, an explicit one overrides it.</summary>
    private void CloseStep(string callId, TurnStepStatus? outcome = null, DateTimeOffset? at = null, TimeSpan? measured = null)
    {
        if (toolSteps is null || !toolSteps.Remove(callId, out var step))
        {
            return;
        }

        var resolvedOutcome = outcome ?? (step.Tool?.IsError == true ? TurnStepStatus.Error : TurnStepStatus.Ok);
        if (measured is TimeSpan elapsed)
        {
            step.Close(resolvedOutcome, elapsed);
        }
        else
        {
            step.Close(resolvedOutcome, at);
        }

        openBar?.RaiseHeader();
        metaRow?.Refresh();
    }

    public void CompleteTool(ToolCall call, ToolResult result, DateTimeOffset? at = null, long resultSeq = 0)
    {
        if (toolRows is not null && toolRows.Remove(call.Id, out var row))
        {
            row.Complete(result, resultSeq);
            (finishedRows ??= new Dictionary<string, ToolRowViewModel>(StringComparer.Ordinal))[call.Id] = row;
            CloseStep(call.Id, at: at, measured: result.RunElapsed);
            NotifyWorking();
            return;
        }

        // A result whose call the card never opened (a replayed tool message without its call block): it still counts, and it
        // joins the bar its start would have opened so the call is never invisible.
        toolCallsTotal++;
        var late = new ToolRowViewModel(call.Name, call.ArgumentsJson, call.Id, Owner?.MessageSource, toolKind: call.ToolKind);
        late.Complete(result, resultSeq);
        (finishedRows ??= new Dictionary<string, ToolRowViewModel>(StringComparer.Ordinal))[call.Id] = late;
        AddQuestionBlock(late);
        var lateBar = OpenBar();
        var lateStep = new TurnStepViewModel(steps.Count + 1, late, at ?? DateTimeOffset.Now);
        steps.Add(lateStep);
        lateBar.Add(lateStep);
        var lateOutcome = late.IsError ? TurnStepStatus.Error : TurnStepStatus.Ok;
        if (result.RunElapsed is TimeSpan elapsed)
        {
            lateStep.Close(lateOutcome, elapsed);
        }
        else
        {
            lateStep.Close(lateOutcome, at);
        }

        lateBar.RaiseHeader();
        // The round's own line counts tool calls now, and this one was added without the start that normally refreshes it.
        metaRow?.Refresh();
    }

    /// <summary>
    /// Shows the result the harness amended after the call answered (the no-progress nudge), on the row that already holds it,
    /// so the live card reads what the stored one - and the model - does. Nothing is counted again.
    /// </summary>
    public void AmendTool(ToolCall call, ToolResult result)
    {
        if (finishedRows is not null && finishedRows.TryGetValue(call.Id, out var row))
        {
            row.Complete(result);
        }
    }

    /// <summary>The row a call still owns on this card, or null: a call that was waiting on the user is handed the same row.</summary>
    internal ToolRowViewModel? RowOf(string callId) =>
        toolRows is not null && toolRows.TryGetValue(callId, out var row) ? row : null;

    /// <summary>The step of one tool call on this card, including a settled call whose row already left the live map.</summary>
    internal TurnStepViewModel? FindStep(string callId)
    {
        if (string.IsNullOrEmpty(callId))
        {
            return null;
        }

        for (var index = steps.Count - 1; index >= 0; index--)
        {
            if (string.Equals(steps[index].CallId, callId, StringComparison.Ordinal))
            {
                return steps[index];
            }
        }

        return null;
    }

    /// <summary>
    /// Closes a call the user refused on its own card: a replayed transcript shows the denial as that call's ✗ with the reason,
    /// so the live one does too instead of adding a second line about the same call. A refusal whose call this card never
    /// opened (a replayed transcript, a withdrawn turn) still gets the notice.
    /// </summary>
    public void DenyTool(ToolCall call, LocText reason, DateTimeOffset? at = null)
    {
        if (toolRows is not null && toolRows.Remove(call.Id, out var row))
        {
            row.Complete(reason, isError: true);
            CloseStep(call.Id, TurnStepStatus.Denied, at);
            NotifyWorking();
            return;
        }

        AddNotice(reason, isError: true, kind: TimelineNodeKind.Approval);
    }

    public TurnNoticeViewModel AddNotice(
        LocText text,
        bool isError = false,
        TimelineNodeKind kind = TimelineNodeKind.Notice,
        bool fromUser = false,
        string? fullText = null)
    {
        SealText();
        SealThinking();
        SealBar();
        var block = new TurnNoticeViewModel(text, isError, kind, fromUser, fullText);
        AddBlock(block);
        return block;
    }

    /// <summary>Adds one synthetic completion notice to the card's blocks, shown like OpenCode's notice row.</summary>
    internal TurnSyntheticNoticeViewModel AddSyntheticNotice(SyntheticNoticeContent content)
    {
        SealText();
        SealThinking();
        SealBar();
        var block = new TurnSyntheticNoticeViewModel(content);
        AddBlock(block);
        return block;
    }

    /// <summary>Adds a compaction row to the turn's blocks, sealing any open narration before it.</summary>
    internal TurnCompactionViewModel AddCompaction(CompactionViewModel content)
    {
        SealText();
        SealThinking();
        SealBar();
        var block = new TurnCompactionViewModel(content);
        AddBlock(block);
        return block;
    }

    /// <summary>
    /// Closes the open reply text before a tool row or a note takes over: a sealed block no longer streams, so it shows its
    /// copy button and its rendering stops being provisional.
    /// </summary>
    private void SealBar() => openBar = null;

    private void SealText()
    {
        if (openText is { } text)
        {
            // A later step cut this stretch off: it was narration, not the turn's answer.
            text.IsIntermediate = true;
            text.Complete();
        }

        openText = null;
        NotifyWorking();
    }

    /// <summary>Closes the open reasoning stretch once the answer starts, or once another block takes over.</summary>
    private void SealThinking(DateTimeOffset? at = null)
    {
        openThinking?.Complete();
        openThinking = null;
        if (openThinkingStep is { } step)
        {
            step.Close(TurnStepStatus.Ok, at);
            openThinkingStep = null;
            openBar?.RaiseHeader();
            metaRow?.Refresh();
        }

        NotifyWorking();
    }

    public void AddUsage(TokenUsage usage, StopReason stopReason)
    {
        inputTokens += usage.InputTokens;
        outputTokens += usage.OutputTokens;
        cacheReadTokens += usage.CacheReadTokens;
        cacheWriteTokens += usage.CacheWriteTokens;
        cacheWrite1hTokens += usage.CacheWrite1hTokens;
        stop = stopReason;
        sawUsage = true;
        OnPropertyChanged(nameof(HasUsage));

        // The usage can land after Finish (the Background flush may trail the turn's Normal-priority continuation), and
        // the divider must not keep showing "—" until some later refresh.
        dividerRow?.RefreshText();
    }

    /// <summary>Closes the turn; called on success, failure and cancellation alike.</summary>
    /// <param name="at">
    /// When the turn ended, on the clock the caller streams: a replay ends a page at its last stored message instead of at
    /// the reader's now, so a call whose result fell outside the page keeps a length inside its own turn.
    /// </param>
    /// <param name="replayed">
    /// True when a stored page is the one being closed: a call left without a result is then unknown (the window simply did
    /// not carry it), not a failure the user should see red.
    /// </param>
    public void Finish(TimeSpan? elapsed, LocText? error, DateTimeOffset? at = null, bool replayed = false)
    {
        openText?.MarkFinal();
        openText = null;
        SealThinking(at);
        isStopping = false;
        lastElapsed = elapsed;
        IsRunning = false;
        footnote = error ?? default;
        EndStatus = footnote.IsEmpty
            ? stop == StopReason.MaxTokens ? TurnEndStatus.Limit : TurnEndStatus.Completed
            : footnote.Equals(SessionStrings.SessionStoppedText()) ? TurnEndStatus.Stopped : TurnEndStatus.Failed;
        if (EndStatus != TurnEndStatus.Failed)
        {
            // Prompt (including multi-megabyte attachments) is only needed to retry/resume a failed current turn.
            Prompt = null;
        }
        OnPropertyChanged(nameof(Footnote));
        OnPropertyChanged(nameof(HasFootnote));
        Owner?.FootnoteChanged(this);
        Owner?.DividerChanged(this);
        RefreshRetry();
        Owner?.RoundHeaderChanged();
        NotifyWorking();
        if (toolRows is not null)
        {
            foreach (var (callId, row) in toolRows)
            {
                // A call still waiting for the user has no result either: the turn it belonged to is over, so it is closed with
                // the same "no result" the running ones get rather than keeping a waiting mark on a finished turn. A replayed
                // page that ended before the call's result is a different thing: the call is not known to have failed.
                if (row.IsRunning || row.IsAwaitingApproval)
                {
                    row.Complete(SessionStrings.TurnNoToolResultText(), isError: !replayed);
                    CloseStep(callId, replayed ? TurnStepStatus.Ok : TurnStepStatus.Error, at);
                }
            }

            toolRows.Clear();
            toolRows = null;
        }

        toolSteps = null;
        callBars = null;
        unboundThinking = null;
        // A step still open at the end is closed on the caller's clock: a replay closes at its page's last message.
        foreach (var step in steps)
        {
            if (step.IsRunning)
            {
                step.Close(replayed ? TurnStepStatus.Ok : TurnStepStatus.Error, at);
            }
        }

        openBar = null;
        foreach (var bar in bars)
        {
            bar.RaiseHeader();
        }

        metaRow?.Refresh();

        // What the row stores: the steps' lengths and outcomes, keyed by call so a replay hands each one its row back.
        if (bars.Count > 0)
        {
            var records = new List<TurnStepRecord>(steps.Count);
            foreach (var bar in bars)
            {
                bar.AppendRecords(startedAt, records);
            }

            StepsJson = TurnStepsJson.Encode(records);
        }
    }

    /// <summary>Elapsed time the card shows, or null when it was replayed from the store and never measured.</summary>
    public TimeSpan? Elapsed => isRunning ? null : lastElapsed;

    /// <summary>
    /// The round's own wall clock, read by the model line above its task bubble: how long it has been running while it runs
    /// (counted from the moment the card began, the same <c>Now</c> the session's one-second clock hands every row), or the
    /// time the round took once it ended - the round-end row's "耗时", so the two rows of a round never disagree. Null while
    /// nothing measured it: a replayed round whose metrics row is missing.
    /// </summary>
    internal TimeSpan? TurnClock
    {
        get
        {
            if (!isRunning)
            {
                return lastElapsed;
            }

            if (startedAt == default)
            {
                return null;
            }

            var live = DateTimeOffset.Now - startedAt;
            return live > TimeSpan.Zero ? live : TimeSpan.Zero;
        }
    }

    /// <summary>The one-second clock of a running round: a finished round stops re-reading its frozen numbers.</summary>
    internal void TickTurnClock()
    {
        if (!isRunning)
        {
            return;
        }

        // Every live number of the round moves on this beat: the meta line's steps, stages and wall clock, and the last bar's
        // own clock (its steps and its time). Each drops the notification when its printed text did not change.
        metaRow?.Refresh();
        LastBar?.RaiseHeader();
        Owner?.RoundHeaderChanged();
    }

    /// <summary>Closes every open segment drawer of this turn except <paramref name="except"/>.</summary>
    internal void CloseDrawers(TurnBarViewModel? except)
    {
        foreach (var bar in bars)
        {
            if (!ReferenceEquals(bar, except))
            {
                bar.CloseIfOpen();
            }
        }
    }

    public override void RefreshText()
    {
        OnPropertyChanged(nameof(Footnote));
        OnPropertyChanged(nameof(HasFootnote));
        footnoteRow?.RefreshText();
        dividerRow?.RefreshText();
        metaRow?.Refresh();
        foreach (var block in blocks)
        {
            block.RefreshText();
        }
    }
}

/// <summary>The closing row of a turn that failed or was stopped: its footnote, as a row of its own in the flat transcript.</summary>
/// <summary>
/// The transient row of a running turn that has nothing else to show: what the agent is about to do. It lives while
/// <see cref="TurnCardViewModel.IsWorking"/> is true, and leaves the transcript the moment output, reasoning or a tool call
/// takes over, or the turn ends.
/// </summary>
internal sealed class TurnWorkingViewModel(TurnCardViewModel card) : TranscriptItemViewModel
{
    public TurnCardViewModel Card { get; } = card;

    public string Text => SessionStrings.TurnWorking;

    public override void RefreshText() => OnPropertyChanged(nameof(Text));
}

internal sealed class TurnFootnoteViewModel(TurnCardViewModel card) : TranscriptItemViewModel
{
    private AsyncRelayCommand? retryCommand;
    private AsyncRelayCommand? resumeCommand;

    public TurnCardViewModel Card { get; } = card;

    public string? Text => Card.Footnote;

    /// <summary>Whether the footnote shows the retry button beside its text.</summary>
    public bool CanRetry => Card.CanRetry;

    /// <summary>Whether it shows the continue button instead: the turn failed after running a tool, so a replay is off the table.</summary>
    public bool CanResume => Card.CanResume;

    /// <summary>
    /// Re-runs the failed turn. The command disables itself while it runs, and the session's runner reports its own
    /// failures (the turn is exactly the place a failure is already shown), so nothing escapes to the dispatcher.
    /// </summary>
    public AsyncRelayCommand RetryCommand =>
        retryCommand ??= new AsyncRelayCommand(_ => Card.RetryAsync(), () => Card.CanRetry);

    /// <summary>Continues the failed turn from where it stopped; same failure handling as <see cref="RetryCommand"/>.</summary>
    public AsyncRelayCommand ResumeCommand =>
        resumeCommand ??= new AsyncRelayCommand(_ => Card.ResumeAsync(), () => Card.CanResume);

    internal void RefreshRetry()
    {
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(CanResume));
        retryCommand?.NotifyCanExecuteChanged();
        resumeCommand?.NotifyCanExecuteChanged();
    }

    public override void RefreshText()
    {
        OnPropertyChanged(nameof(Text));
        RefreshRetry();
    }
}

/// <summary>
/// The metrics line that closes every finished turn, on its own row after the footnote: a horizontal rule with the turn's
/// numbers in the middle. It survives a collapsed turn (it is not one of the card's blocks but the turn's closing row, like
/// the footnote), and it only ever exists for a finished turn — a running turn shows no metrics.
/// </summary>
internal sealed class TurnDividerViewModel(TurnCardViewModel card) : TranscriptItemViewModel
{
    private string? cachedLine;
    private RelayCommand? toggleCommand;

    public TurnCardViewModel Card { get; } = card;

    /// <summary>The line in the middle of the rule, derived on every refresh so a language switch re-renders it.</summary>
    public string Line => cachedLine ??= TurnDividerText.Line(
        Card.EndStatus,
        Card.ReportedUsage?.InputTokens,
        Card.ReportedUsage?.OutputTokens,
        Card.StreamElapsed) + Card.DividerSpendText;

    /// <summary>True for a turn that did not complete: the gutter node wears the failing state.</summary>
    public bool HasFailed => Card.EndStatus != TurnEndStatus.Completed;

    /// <summary>Everything the row leaves out, shown on hover: the outcome and the full token, cache, cost and model breakdown.</summary>
    public string Tooltip => Card.BuildDividerTooltip();

    /// <summary>
    /// The row is also the turn's fold handle, but only where a transcript folds older turns (a sub-agent's); a main-session
    /// turn is always whole and draws no chevron.
    /// </summary>
    public bool CanCollapse => Card.Owner?.CollapseOlderTurns == true;

    /// <summary>Whether the turn's blocks are in the list; the chevron turns with it.</summary>
    public bool IsExpanded => Card.IsExpanded;

    /// <summary>The chevron's screen-reader name, which is also the only place the action is spelled out.</summary>
    public string ToggleName => Card.IsExpanded ? SessionStrings.TurnCollapse : SessionStrings.TurnExpand;

    /// <summary>Folds or unfolds the turn this rule closes; its blocks come and go above it.</summary>
    public RelayCommand ToggleCommand => toggleCommand ??= new RelayCommand(() => Card.IsExpanded = !Card.IsExpanded);

    internal void RefreshExpanded()
    {
        OnPropertyChanged(nameof(IsExpanded));
        OnPropertyChanged(nameof(ToggleName));
    }

    public override void RefreshText()
    {
        cachedLine = null;
        OnPropertyChanged(nameof(Line));
        OnPropertyChanged(nameof(HasFailed));
        OnPropertyChanged(nameof(Tooltip));
        OnPropertyChanged(nameof(CanCollapse));
        RefreshExpanded();
    }
}

/// <summary>
/// The round-end divider's texts as pure functions of the turn's numbers, so the rules (a rate only when both sides are
/// known, unknown tokens as "—" never zero, a failed turn's status line) are assertable without a view.
/// <para>The output rate divides by the model's streaming time, never by the turn's wall clock: the wall clock also counts
/// queueing, approvals, tool runs and git snapshots, which would make a fast answer look slow whenever a tool ran slow.
/// The wall clock still times the turn itself (the "耗时" segment).</para>
/// </summary>
internal static class TurnDividerText
{
    /// <summary>
    /// Output tokens over the turn's streaming seconds. Null unless both sides are known: an unknown output count has no
    /// rate, and a zero denominator would divide by zero — it reads "—" like any other unknown, and is deliberately not
    /// replaced by the wall clock (a missing stream time is an adapter defect, not something to paper over at display time).
    /// </summary>
    public static double? OutputRate(int? outputTokens, TimeSpan streamElapsed) =>
        outputTokens is { } output && streamElapsed > TimeSpan.Zero
            ? output / streamElapsed.TotalSeconds
            : null;

    /// <summary><c>54 tok/s</c>: whole numbers stay whole, small rates keep one decimal.</summary>
    public static string FormatRate(double rate) =>
        (rate >= 100
            ? rate.ToString("0", CultureInfo.InvariantCulture)
            : rate.ToString("0.#", CultureInfo.InvariantCulture)) + " tok/s";

    /// <summary>A cost that stays readable at both ends, the strip's own tiers: <c>$0.0041</c>, <c>$1.23</c>.</summary>
    public static string FormatCost(double value) => value switch
    {
        >= 10 => "$" + value.ToString("0.0", CultureInfo.InvariantCulture),
        >= 1 => "$" + value.ToString("0.00", CultureInfo.InvariantCulture),
        >= 0.01 => "$" + value.ToString("0.000", CultureInfo.InvariantCulture),
        _ => "$" + value.ToString("0.0000", CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// The turn's model in the standard form the divider line and its tooltip both print:
    /// <c>provider/model:effort</c>. The provider and the step are each omitted when that half is unknown, so a row from before
    /// the step was recorded reads as the plain reference it always did; an unknown model reads <c>—</c>, never a made-up
    /// combination.
    /// </summary>
    public static string ModelLabel(string? provider, string? model, ThinkingEffort? effort)
    {
        if (model is not { Length: > 0 } name)
        {
            return TextFormat.None;
        }

        var reference = provider is { Length: > 0 } source ? source + "/" + name : name;
        return effort is { } step ? reference + ":" + ThinkingEfforts.Name(step) : reference;
    }

    /// <summary>
    /// The line in the middle of the rule: the turn's tokens and the rate they streamed at. Its clock and its tool count are not
    /// repeated here — they belong to the round's own statistics row and each stage's header, which are the one place a reader
    /// looks for "how long / how many" — and neither is the model: it names the turn, it is not a reading of it. A completed
    /// turn reads both sides (unknown reads "—"); any other outcome keeps its status word, with the tokens unknown — a failure's
    /// partial usage is not its usage. The rate reads from <paramref name="streamElapsed"/>.
    /// </summary>
    public static string Line(
        TurnEndStatus status,
        int? inputTokens,
        int? outputTokens,
        TimeSpan streamElapsed) =>
        status != TurnEndStatus.Completed
            ? SessionStrings.TurnDividerFailed(
                SessionStrings.TurnStatusText(status),
                TextFormat.Number(inputTokens),
                TextFormat.Number(outputTokens))
            : SessionStrings.TurnDivider(
                TextFormat.Number(inputTokens),
                TextFormat.Number(outputTokens),
                OutputRate(outputTokens, streamElapsed) is { } known ? FormatRate(known) : TextFormat.None);

}
