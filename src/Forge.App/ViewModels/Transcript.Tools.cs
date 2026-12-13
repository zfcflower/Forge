using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Services;
using Forge.Core.Agents;

namespace Forge.App.ViewModels;

// ToolRowViewModel is split by owner: this file is the row itself (call, status, result text) and the live state a running
// call shares with the resource inspector (wave W8); Transcript.ToolImages.cs holds the result image blocks and thumbnails
// (wave W4).
/// <summary>
/// One tool call: "▸ name · argument summary · ✓" collapsed, full arguments and result when expanded.
/// </summary>
internal sealed partial class ToolRowViewModel(string name, string argumentsJson, string callId = "")
    : TurnBlockViewModel, ICopyableText
{
    private const int SummaryLimit = 160;

    /// <summary>A result past this many lines (or characters) gets the "show all" toggle; a short one never needs it.</summary>
    private const int ExpandableLines = 4;

    /// <summary>The keys a call's own file link is read from.</summary>
    private static readonly string[] PathKeys = ["file_path", "filePath", "path"];

    private string? targetPath;
    private bool argumentsRead;
    private bool isResultExpanded;
    private RelayCommand? toggleResultCommand;
    private RelayCommand? openArtifactCommand;

    /// <summary>The artifact the loop stored this result's full text in; empty when the tool answered within its own size.</summary>
    private string artifactId = string.Empty;

    private LocText result;
    private bool hasResult;
    private bool isError;
    private bool isRunning = true;
    private bool isAwaitingApproval;
    private LiveToolViewModel? live;

    public string Name { get; } = name;

    /// <summary>The provider's id for this call; the card maps a finished result back to its row through it.</summary>
    public string CallId { get; } = callId;

    public string Arguments { get; } = argumentsJson;

    public string ArgumentSummary { get; } = Compact(argumentsJson, SummaryLimit);

    /// <summary>The tool's answer in the current language; null until it returned something.</summary>
    public string? Result => hasResult ? result.Resolve() : null;

    public bool HasResult => hasResult;

    public bool IsError
    {
        get => isError;
        private set => Set(ref isError, value);
    }

    /// <summary>
    /// True while the call itself runs; the timeline draws a running node (accent, filled, pulsing) while it is. A call the
    /// policy asked about is not running yet: it waits on the user, wearing the waiting mark, with no live state attached.
    /// </summary>
    public bool IsRunning => isRunning && !isAwaitingApproval;

    /// <summary>True while the policy asked and the user has not answered yet; the card says so instead of claiming to run.</summary>
    public bool IsAwaitingApproval => isAwaitingApproval;

    /// <summary>
    /// Moves the card into or out of the waiting-for-approval state: true when the call turns out to need the user's answer,
    /// false once the gate lets it through (the session clears it on <c>AgentToolRunning</c>). A call that needs no approval
    /// never enters this state.
    /// </summary>
    internal void SetAwaitingApproval(bool value)
    {
        // Only a live call can be waiting: a row that already has its result (its turn ended while the event trailed behind it)
        // stays closed instead of putting a waiting mark on a finished call.
        if (isAwaitingApproval == value || !isRunning)
        {
            return;
        }

        isAwaitingApproval = value;
        OnPropertyChanged(nameof(IsAwaitingApproval));
        OnPropertyChanged(nameof(IsRunning));
    }


    // ---------------------------------------------------------------- readable header and result

    /// <summary>The file the call works on (a path argument), or null; the row offers to open it.</summary>
    public string? TargetPath
    {
        get
        {
            ReadArguments();
            return targetPath;
        }
    }

    public bool HasTarget => TargetPath is not null;

    private void ReadArguments()
    {
        if (argumentsRead)
        {
            return;
        }

        argumentsRead = true;
        try
        {
            using var document = JsonDocument.Parse(Arguments);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var key in PathKeys)
            {
                if (document.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
                    value.GetString() is { Length: > 0 } path)
                {
                    targetPath = path;
                    break;
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON (a provider that streams something else): the row simply has no path to open.
        }
    }

    /// <summary>The copy button's text: the whole result, not the cut one.</summary>
    public string CopyText => Result ?? string.Empty;

    /// <summary>
    /// A result long enough to be worth a taller view. Never a script's: its drawer lists the calls and the files it changed,
    /// and the returned text scrolls in the output block, so there is nothing for the toggle to lift.
    /// </summary>
    public bool CanExpandResult
    {
        get
        {
            var text = Result;
            if (text is null || IsScript)
            {
                return false;
            }

            if (text.Length > 400)
            {
                return true;
            }

            var lines = 0;
            foreach (var character in text)
            {
                if (character == (char)10 && ++lines >= ExpandableLines)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public bool IsResultExpanded
    {
        get => isResultExpanded;
        set
        {
            if (Set(ref isResultExpanded, value))
            {
                OnPropertyChanged(nameof(ResultMaxHeight));
            }
        }
    }

    /// <summary>
    /// The cap on what a result lays out until the user asks for all of it: one screen's worth at most, so a chatty command
    /// cannot push the rest of the transcript away. "Show all" drops the cap — the viewer then scrolls on its own.
    /// </summary>
    public double ResultMaxHeight => isResultExpanded ? double.PositiveInfinity : 200;

    public RelayCommand ToggleResultCommand => toggleResultCommand ??= new RelayCommand(() => IsResultExpanded = !IsResultExpanded);

    /// <summary>
    /// Whether the row offers the stored full output: the result names an artifact (the loop spilled it) and the shell can open
    /// one. A parsed id that no shell can open draws no entry, the same rule a receipt follows.
    /// </summary>
    public bool HasArtifact => artifactId.Length > 0 && ArtifactOpener.Handler is not null;

    public string OpenArtifactLabel => SessionStrings.TurnToolOpenFullResult;

    public RelayCommand OpenArtifactCommand => openArtifactCommand ??= new RelayCommand(OpenArtifact);

    /// <summary>The stored text is a log, not a report: the preview tab it opens should not render it as markdown.</summary>
    private void OpenArtifact()
    {
        if (artifactId.Length > 0)
        {
            ArtifactOpener.Handler?.Invoke(artifactId, "output.log");
        }
    }

    // ---------------------------------------------------------------- live state of a running call

    /// <summary>
    /// The live state of this call: the streamed output tail and, so far, the elapsed time. Attached once by the session
    /// when the call starts (<see cref="SessionWorkspaceViewModel.TrackTool"/>); null for a call whose start event the
    /// session never saw (a replayed transcript).
    /// </summary>
    internal LiveToolViewModel? Live => live;

    /// <summary>The trimmed tail (the last <c>InspectorLogTailLines</c> lines), empty when nothing streamed yet.</summary>
    public string LiveOutputText => live?.TailText ?? string.Empty;

    /// <summary>Hands the running call's live state to this row; the row mirrors it until the call finishes.</summary>
    internal void AttachLive(LiveToolViewModel activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        if (live is not null)
        {
            return;
        }

        live = activity;
        activity.PropertyChanged += OnLiveChanged;
        RaiseLiveText();
    }

    /// <summary>The entry raises only from the UI thread (its own <see cref="LiveToolViewModel.Tick"/>), so is this.</summary>
    private void OnLiveChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(LiveToolViewModel.IsRunning):
                // The call returned: nothing of the entry changes for this row any more, so the row stops listening.
                if (sender is LiveToolViewModel finished && !finished.IsRunning)
                {
                    finished.PropertyChanged -= OnLiveChanged;
                }

                RaiseLiveText();
                break;
            case nameof(LiveToolViewModel.TailText):
            case nameof(LiveToolViewModel.HasTail):
                RaiseLiveText();
                break;
            case nameof(LiveToolViewModel.InnerCalls):
                OnPropertyChanged(nameof(LiveCalls));
                OnPropertyChanged(nameof(HasLiveCalls));
                break;
        }
    }

    /// <summary>The running script's tool calls so far; empty once it returned (the result's ledger takes over).</summary>
    public IReadOnlyList<ScriptCallRow> LiveCalls => live is { IsRunning: true } running ? running.InnerCalls : [];

    public bool HasLiveCalls => LiveCalls.Count > 0;

    private void RaiseLiveText()
    {
        OnPropertyChanged(nameof(LiveCalls));
        OnPropertyChanged(nameof(HasLiveCalls));
        OnPropertyChanged(nameof(LiveOutputText));
    }

    // ---------------------------------------------------------------- result

    private ScriptReport? report;

    /// <summary>A <c>run_code</c> call: its arguments are the script, so it has no file of its own to open.</summary>
    public bool IsScript => string.Equals(Name, "run_code", StringComparison.Ordinal);

    /// <summary>The result split into the tool's own text and the harness's calls-ledger and changed-files fact blocks.</summary>
    private ScriptReport Report => report ??= ScriptReport.Parse(Result ?? string.Empty);

    /// <summary>
    /// What the tool said, with the harness's own blocks - a script's calls ledger, a command's changed files - taken out: the
    /// drawer lists those on their own, so the output section never repeats them.
    /// </summary>
    public string OutputBody => hasResult && Report.HasBlocks ? Report.Body : Result ?? string.Empty;

    /// <summary>A script's calls that did not succeed, each on its own row with the reason; listed before the rest.</summary>
    public IReadOnlyList<ScriptCallRow> ScriptFailedCalls => Report.Failed;

    /// <summary>A script's successful calls, merged per tool; what they touched is a link when it is a file.</summary>
    public IReadOnlyList<ScriptCallGroup> ScriptCallGroups => Report.Groups;

    public bool HasScriptCalls => IsScript && hasResult && Report.CallsTotal > 0;

    public bool HasUnlistedCalls => Report.Unlisted > 0;

    public string UnlistedCallsText => SessionStrings.TurnScriptUnlisted(TextFormat.Number(Report.Unlisted));

    public IReadOnlyList<ScriptTarget> ReportChanged => Report.ChangedTargets;

    public bool HasReportChanged => hasResult && Report.ChangedTotal > 0;

    private void RaiseReport()
    {
        report = null;
        OnPropertyChanged(nameof(OutputBody));
        OnPropertyChanged(nameof(ScriptFailedCalls));
        OnPropertyChanged(nameof(ScriptCallGroups));
        OnPropertyChanged(nameof(HasScriptCalls));
        OnPropertyChanged(nameof(HasUnlistedCalls));
        OnPropertyChanged(nameof(UnlistedCallsText));
        OnPropertyChanged(nameof(ReportChanged));
        OnPropertyChanged(nameof(HasReportChanged));
    }

    public void Complete(ToolResult toolResult)
    {
        // A delivery speaks with its own line: the tool answers with the dispatch number alone, and the row is where the user
        // matches that number to the session and the message it went to (the receipt opens with the same number).
        var line = toolResult.IsError || !string.Equals(Name, "message_session", StringComparison.Ordinal)
            ? null
            : MentionDelivery.ToolLine(Arguments, toolResult.Content);
        Complete(LocText.Literal(line ?? toolResult.Content), toolResult.IsError);
        CaptureArtifact(toolResult.Content);
        CaptureImages(toolResult.Blocks);
    }

    /// <summary>
    /// Reads the artifact id out of a spilled result. Parsed rather than carried on the event: the transcript rebuilt from
    /// stored messages has the same text and no event, so one parse covers both, and a format drift costs the button - never
    /// the model's own view of the result.
    /// </summary>
    private void CaptureArtifact(string content)
    {
        artifactId = SpillNote.TryParse(content, out var id, out _) ? id : string.Empty;
        OnPropertyChanged(nameof(HasArtifact));
    }

    /// <summary>
    /// Hook for the result's image blocks, implemented in <c>Transcript.ToolImages.cs</c> (wave W4). Without an implementation
    /// the call is compiled away.
    /// </summary>
    partial void CaptureImages(IReadOnlyList<ContentBlock> blocks);

    /// <summary>
    /// Closes the row with a result that is not the tool's own text - the placeholder of a call that never came back - so a
    /// language switch still reaches it.
    /// </summary>
    public void Complete(LocText content, bool isError)
    {
        result = content;
        hasResult = !string.IsNullOrEmpty(content.Resolve());
        // The state moves first, the binding notifications follow: every derived mark reads the new state when the view
        // asks for it. A call completed while it was still waiting (the user refused it) leaves that
        // state too, so no card can keep a waiting mark after its result is in.
        isRunning = false;
        isAwaitingApproval = false;
        IsError = isError;
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsAwaitingApproval));
        OnPropertyChanged(nameof(Result));
        OnPropertyChanged(nameof(CanExpandResult));
        OnPropertyChanged(nameof(HasResult));
        RaiseReport();
        RaiseLiveText();
        RaiseQuestionCard();
    }

    public override void RefreshText()
    {
        OnPropertyChanged(nameof(Result));
        OnPropertyChanged(nameof(OutputBody));
        OnPropertyChanged(nameof(OpenArtifactLabel));
        OnPropertyChanged(nameof(HasResult));
        OnPropertyChanged(nameof(UnlistedCallsText));
        RaiseQuestionCard();
    }

    internal static string Compact(string text, int limit)
    {
        var builder = new StringBuilder(Math.Min(text.Length, limit));
        var pendingSpace = false;
        foreach (var character in text)
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            // The space a run of whitespace owes counts against the cap before the next character is admitted: without
            // it the space and the character together could push the line past the cap before the ellipsis lands.
            if (builder.Length + (pendingSpace ? 1 : 0) >= limit)
            {
                // A cut inside a surrogate pair would end the line on half a character; the orphan half is dropped so
                // the ellipsis renders next to a whole one.
                if (builder.Length > 0 && char.IsHighSurrogate(builder[builder.Length - 1]))
                {
                    builder.Length--;
                }

                builder.Append('…');
                break;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(character);
        }

        return builder.ToString();
    }
}

/// <summary>
/// One tool call that is running right now: the live state the transcript's tool row and the resource inspector both read.
/// <para>Threading is the whole point of this type. <see cref="RecordTail"/> runs on the tool's own output thread (the
/// producer already throttles to a few snapshots per second) and does nothing but publish the latest snapshot into a
/// volatile field: no lock, no allocation, no notification, so a running command never posts to the dispatcher. Every
/// property change is raised from <see cref="Tick"/> and <see cref="Finish"/> on the UI thread; the tail is trimmed there,
/// and only when the snapshot or the line limit actually changed. A closed inspector costs nothing of its own (no timer, no
/// extra trim); the transcript's own row still refreshes on the session clock, which is what that one tick is for. The
/// entry holds at most the producer's 16 KiB snapshot, and releases it in <see cref="Finish"/>.</para>
/// </summary>
internal sealed class LiveToolViewModel : NotifyingObject
{
    private const int SummaryLimit = 160;

    /// <summary>Written by the producer thread, read by the UI thread: the latest full snapshot, never a fragment.</summary>
    private string tail = string.Empty;

    /// <summary>The line limit and snapshot <see cref="shownTail"/> was last cut from; UI thread only.</summary>
    private int trimmedLines;

    private string trimmedSource = string.Empty;

    /// <summary>The trimmed snapshot the tail block renders; recut in <see cref="Tick"/>, never on the producer thread.</summary>
    private string shownTail = string.Empty;

    private readonly List<ScriptCallRow> innerCalls = [];

    private IReadOnlyList<ScriptCallRow> shownInnerCalls = [];

    private DateTimeOffset clockAt;
    private bool isRunning = true;

    public LiveToolViewModel(ToolCall call, DateTimeOffset startedAt)
    {
        ArgumentNullException.ThrowIfNull(call);
        Name = call.Name;
        ArgumentSummary = ToolRowViewModel.Compact(call.ArgumentsJson, SummaryLimit);
        StartedAt = startedAt;
        clockAt = startedAt;
    }

    public string Name { get; }

    /// <summary>The call's arguments, compacted the same way the transcript's row does it.</summary>
    public string ArgumentSummary { get; }

    public DateTimeOffset StartedAt { get; }

    public bool IsRunning => isRunning;

    /// <summary>How long the call has run so far, re-formatted in the current language on every read.</summary>
    public string ElapsedText => TextFormat.Elapsed(clockAt > StartedAt ? clockAt - StartedAt : TimeSpan.Zero);

    /// <summary>True once the call has streamed anything; the tail block (and its empty hint) hangs off this.</summary>
    public bool HasTail => shownTail.Length > 0;

    /// <summary>The last <c>InspectorLogTailLines</c> lines of that snapshot, cut on the UI thread; empty until output arrives.</summary>
    public string TailText => shownTail;

    /// <summary>Tool's output thread: publish the newest snapshot. Dropping an intermediate one is free - it is a snapshot.</summary>
    public void RecordTail(string snapshot) => Volatile.Write(ref tail, snapshot ?? string.Empty);

    /// <summary>One tool call the running script made has ended; any thread. Shown on the next refresh, like the tail.</summary>
    public void RecordInnerCall(InnerToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        lock (innerCalls)
        {
            innerCalls.Add(ScriptCallRow.From(call));
        }
    }

    /// <summary>The script's tool calls so far, in the order they ended; UI thread.</summary>
    public IReadOnlyList<ScriptCallRow> InnerCalls => shownInnerCalls;

    /// <summary>
    /// UI thread: re-cut the tail with the line limit the session clock last used. The drawer calls this from its own 100 ms
    /// clock while a running call is open, so the output follows the tool instead of the turn's one-second tick.
    /// </summary>
    public void RefreshNow()
    {
        if (isRunning && trimmedLines > 0)
        {
            RefreshTail(trimmedLines);
        }
    }

    /// <summary>
    /// UI thread, once per session clock tick: refresh the elapsed reading and then the tail. The elapsed reading belongs to
    /// the clock alone - the inspector's own interval re-cuts the tail and never touches it, so "how often the list refreshes"
    /// means the output, not a duration that would jump 0.1 s four times a second.
    /// </summary>
    public void Tick(int maxLines, DateTimeOffset now)
    {
        if (!isRunning)
        {
            return;
        }

        clockAt = now > StartedAt ? now : StartedAt;
        OnPropertyChanged(nameof(ElapsedText));
        RefreshTail(maxLines);
    }

    /// <summary>
    /// UI thread: re-cut the tail when the snapshot or <paramref name="maxLines"/> changed. <paramref name="maxLines"/> is the
    /// live <c>AppPreferences.InspectorLogTailLines</c>, so a settings change lands on the next read without touching the
    /// entries. Called by <see cref="Tick"/> (the session clock) and by <see cref="RefreshNow"/> (the drawer's own clock).
    /// </summary>
    public void RefreshTail(int maxLines)
    {
        if (!isRunning)
        {
            return;
        }

        lock (innerCalls)
        {
            if (innerCalls.Count != shownInnerCalls.Count)
            {
                shownInnerCalls = [.. innerCalls];
                OnPropertyChanged(nameof(InnerCalls));
            }
        }

        var snapshot = Volatile.Read(ref tail);
        if (maxLines == trimmedLines && ReferenceEquals(snapshot, trimmedSource))
        {
            return;
        }

        trimmedSource = snapshot;
        trimmedLines = maxLines;
        // The producer caps a snapshot at 16 KiB, so the inspector only ever cuts lines: maxChars is the whole snapshot,
        // and Keep returns the very same string when the snapshot already fits.
        shownTail = snapshot.Length == 0
            ? string.Empty
            : TextTail.Keep(snapshot, Math.Max(1, maxLines), snapshot.Length);
        OnPropertyChanged(nameof(TailText));
        OnPropertyChanged(nameof(HasTail));
    }

    /// <summary>
    /// UI thread: the call returned (or its turn ended); the live tail goes away, and the snapshot is released - a finished
    /// row keeps the entry for good (its transcript outlives the call), and the result already carries
    /// the whole output, so holding the last 16 KiB of it for the rest of the session would be pure waste.
    /// </summary>
    public void Finish()
    {
        if (!isRunning)
        {
            return;
        }

        isRunning = false;
        Volatile.Write(ref tail, string.Empty);
        trimmedSource = string.Empty;
        trimmedLines = 0;
        shownTail = string.Empty;
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(TailText));
        OnPropertyChanged(nameof(HasTail));
    }
}