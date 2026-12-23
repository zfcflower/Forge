using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Services;
using Forge.Core.Agents;
using ZLogger;

namespace Forge.App.ViewModels;

// ToolRowViewModel is split by owner: this file is the row itself (call, status, result text) and the live state a running
// call shares with the resource inspector (wave W8); Transcript.ToolImages.cs holds the result image blocks and thumbnails
// (wave W4). Transcript.Question.cs holds the ask_user_question stub/receipt.
/// <summary>
/// One tool call: "▸ name · argument summary · ✓" collapsed. The row keeps only its facts (summary, path, saved output, images,
/// script ledger rows) - the arguments and result text themselves are dropped once the stored message they live in is known
/// and read back from the store by the drawer on demand (<see cref="TranscriptMessageSource"/>).
/// </summary>
internal sealed partial class ToolRowViewModel(
    string name,
    string argumentsJson,
    string callId = "",
    TranscriptMessageSource? source = null,
    long argumentsSeq = 0,
    string? toolKind = null)
    : TurnBlockViewModel
{
    private const int SummaryLimit = 160;

    /// <summary>Whether this call asked the shell or script tool to run in the background.</summary>
    private readonly bool isBackgroundRequest = IsBackgroundRequest(name, argumentsJson);

    /// <summary>True for a <c>shell</c>/<c>run_code</c> call whose arguments request a background job.</summary>
    public bool IsBackgroundToolCall => isBackgroundRequest;

    /// <summary>The keys a call's own file link is read from.</summary>
    private static readonly string[] PathKeys = ["file_path", "filePath", "path"];

    internal static bool IsBackgroundRequest(string name, string argumentsJson)
    {
        if (name is not ("shell" or "run_code") || string.IsNullOrWhiteSpace(argumentsJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("background", out var background)
                   && background.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The stored arguments JSON until the row drops it; null once dropped (read back by the drawer).</summary>
    private string? inlineArguments = argumentsJson;

    /// <summary>The shown result text until the row drops it; null once dropped (read back by the drawer).</summary>
    private string? inlineResult;

    /// <summary>A synthesized placeholder result (no tool answered: cancelled, no result, denied) - localized, kept inline.</summary>
    private LocText? localizedContent;

    /// <summary>What the drawer loaded for the selected row; populated only while this row is the open drawer's step.</summary>
    private string? loadedArguments;
    private string? loadedResult;
    private string? loadedOutputBody;

    /// <summary>The message_session row line (a small fact): shown instead of the raw result text.</summary>
    private string? mentionLine;

    private string? targetPath;
    private bool argumentsRead;
    private RelayCommand? openSavedOutputCommand;

    /// <summary>The retained file the loop saved this result's full text in; empty when the tool answered within its own size.</summary>
    private string savedOutputPath = string.Empty;

    private bool hasResult;
    private bool hasOutputBody;
    private bool isError;
    private bool isRunning = true;
    private bool isAwaitingApproval;
    private LiveToolViewModel? live;
    private ScriptReport? report;
    private Task argumentsVerification = Task.CompletedTask;
    private Task resultVerification = Task.CompletedTask;
    private bool argumentsVerificationStarted;
    private bool resultVerificationStarted;

    public string Name { get; } = name;

    /// <summary>Optional provider-reported tool action kind (e.g. ACP <c>read</c>, <c>edit</c>, <c>execute</c>).</summary>
    public string ToolKind { get; } = toolKind ?? string.Empty;

    /// <summary>The provider's id for this call; the card maps a finished result back to its row through it.</summary>
    public string CallId { get; } = callId;

    /// <summary>The arguments JSON: inline until dropped, otherwise what the drawer loaded for the selected row.</summary>
    public string Arguments => inlineArguments ?? loadedArguments ?? string.Empty;

    public string ArgumentSummary { get; } = Compact(argumentsJson, SummaryLimit);

    /// <summary>The tool's answer text: inline or loaded; null until it returned something (and null for a dropped, unloaded row).</summary>
    public string? Result => !hasResult
        ? null
        : mentionLine is { } mention
            ? mention
            : localizedContent is { } localized
                ? localized.Resolve()
                : inlineResult ?? loadedResult;

    public bool HasResult => hasResult;

    /// <summary>Whether the drawer's output section has text - a fact computed when the result arrived, so the section does not
    /// appear or hide while the text is being read back from the store.</summary>
    public bool HasOutputBody => hasOutputBody;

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
        if (inlineArguments is not { Length: > 0 } raw || !raw.Contains("path", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(raw);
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

    /// <summary>
    /// Whether the row offers the saved full output: the result names a retained file (the loop saved it) and the shell can
    /// open it.
    /// </summary>
    public bool HasSavedOutput => savedOutputPath.Length > 0 && SavedOutputOpener.Handler is not null;

    public string OpenSavedOutputLabel => SessionStrings.TurnToolOpenFullResult;

    public RelayCommand OpenSavedOutputCommand => openSavedOutputCommand ??= new RelayCommand(OpenSavedOutput);

    private void OpenSavedOutput()
    {
        if (savedOutputPath.Length > 0)
        {
            SavedOutputOpener.Handler?.Invoke(savedOutputPath);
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

    /// <summary>A <c>run_code</c> call: its arguments are the script, so it has no file of its own to open.</summary>
    public bool IsScript => string.Equals(Name, "run_code", StringComparison.Ordinal);

    /// <summary>The result split into the tool's own text and the harness's calls-ledger and changed-files fact blocks.</summary>
    private ScriptReport Report => report ??= ScriptReport.Parse(inlineResult ?? loadedResult ?? string.Empty);

    /// <summary>
    /// What the tool said, with the harness's own blocks - a script's calls ledger, a command's changed files - taken out: the
    /// drawer lists those on their own, so the output section never repeats them.
    /// </summary>
    public string OutputBody => !hasResult
        ? string.Empty
        : mentionLine is { } mention
            ? mention
            : localizedContent is { } localized
                ? localized.Resolve()
                : inlineResult is { } inline
                    ? (Report.HasBlocks ? Report.Body : inline)
                    : loadedOutputBody ?? string.Empty;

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
        OnPropertyChanged(nameof(OutputBody));
        OnPropertyChanged(nameof(ScriptFailedCalls));
        OnPropertyChanged(nameof(ScriptCallGroups));
        OnPropertyChanged(nameof(HasScriptCalls));
        OnPropertyChanged(nameof(HasUnlistedCalls));
        OnPropertyChanged(nameof(UnlistedCallsText));
        OnPropertyChanged(nameof(ReportChanged));
        OnPropertyChanged(nameof(HasReportChanged));
    }

    public void Complete(ToolResult toolResult, long resultSeq = 0)
    {
        ArgumentNullException.ThrowIfNull(toolResult);
        var content = toolResult.Content;
        // A delivery speaks with its own line: the tool answers with the dispatch number alone, and the row is where the user
        // matches that number to the session and the message it went to (the receipt opens with the same number).
        var line = toolResult.IsError || !string.Equals(Name, "message_session", StringComparison.Ordinal)
            ? null
            : inlineArguments is { } arguments
                ? MentionDelivery.ToolLine(arguments, content)
                : mentionLine;
        mentionLine = line;
        if (resultSeq > 0)
        {
            this.resultSeq = resultSeq;
        }

        localizedContent = null;
        CompleteCore(line ?? content, toolResult.IsError, synthesized: false, stored: resultSeq > 0);
        CaptureSavedOutput(content);
        CaptureImages(toolResult.Blocks);
    }

    private long resultSeq;

    /// <summary>
    /// Reads the retained-file path out of a spilled result. Parsed rather than carried on the event: the transcript rebuilt
    /// from stored messages has the same text and no event, so one parse covers both, and a format drift costs the button -
    /// never the model's own view of the result.
    /// </summary>
    private void CaptureSavedOutput(string content)
    {
        savedOutputPath = SpillNote.TryParse(content, out var path, out _) ? path : string.Empty;
        OnPropertyChanged(nameof(HasSavedOutput));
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
        localizedContent = content;
        inlineResult = null;
        CompleteCore(content.Resolve(), isError, synthesized: true, stored: false);
    }

    private void CompleteCore(string shown, bool isError, bool synthesized, bool stored)
    {
        if (!synthesized)
        {
            inlineResult = shown;
        }

        hasResult = !string.IsNullOrEmpty(shown);
        // The state moves first, the binding notifications follow: every derived mark reads the new state when the view
        // asks for it. A call completed while it was still waiting (the user refused it) leaves that
        // state too, so no card can keep a waiting mark after its result is in.
        isRunning = false;
        isAwaitingApproval = false;
        IsError = isError;
        report = null;

        // The result text is dropped once the message it was persisted in is known (precomputed facts stay); the body is
        // parsed up front only when the text carries a harness fact marker - that is the only way a ledger/changed block
        // can exist, and the drawer parses the text again from the store when it loads it.
        var keepsResult = source is null || resultSeq <= 0 || IsAskUser || synthesized;
        var bodyLength = 0;
        if (hasResult)
        {
            if (shown.Contains(HarnessMarkers.FactStart, StringComparison.Ordinal))
            {
                var probe = ScriptReport.Parse(shown);
                bodyLength = probe.HasBlocks ? probe.Body.Length : shown.Length;
                if (keepsResult)
                {
                    report = probe;
                }
            }
            else
            {
                bodyLength = shown.Length;
            }
        }

        hasOutputBody = bodyLength > 0;

        // The arguments JSON is dropped once the message it was persisted in is known; read the path out of it first so the
        // drawer's file link and output language survive the drop. The ask_user_question card parses its arguments again on a language
        // switch, so it keeps them. Text replayed out of the store is dropped at once; a live row lets the store hand the
        // arguments back once before dropping them, so a store that cannot serve them leaves the drawer with the inline text.
        if (source is not null && argumentsSeq > 0 && !IsAskUser)
        {
            ReadArguments();
            if (stored)
            {
                inlineArguments = null;
                OnPropertyChanged(nameof(Arguments));
            }
            else if (!argumentsVerificationStarted && inlineArguments is not null)
            {
                argumentsVerificationStarted = true;
                argumentsVerification = VerifyAndDropArgumentsAsync(argumentsSeq);
            }
        }

        if (!keepsResult)
        {
            DropResultText();
        }

        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsAwaitingApproval));
        OnPropertyChanged(nameof(Result));
        OnPropertyChanged(nameof(HasResult));
        OnPropertyChanged(nameof(HasOutputBody));
        RaiseReport();
        RaiseLiveText();
        RaiseQuestionCard();
    }

    /// <summary>
    /// The tool message carrying this call's result was stored under <paramref name="seq"/>: read the result back once from
    /// the store and drop the inline text only when the store can serve it (the drawer reads it back from there). A missing
    /// message or a store failure keeps the inline text and logs a line, so the drawer is never left empty. A synthesized
    /// placeholder is already localized and never reloaded; a row without a message source keeps its text.
    /// </summary>
    internal void AttachResultSeq(long seq)
    {
        if (seq <= 0 || source is null || IsAskUser || localizedContent is not null)
        {
            return;
        }

        resultSeq = seq;
        if (mentionLine is not null || !hasResult)
        {
            DropResultText();
            return;
        }

        if (resultVerificationStarted || inlineResult is null)
        {
            return;
        }

        resultVerificationStarted = true;
        resultVerification = VerifyAndDropResultAsync(seq);
    }

    /// <summary>The store check that verifies the stored arguments before the inline text is dropped (tests await it).</summary>
    internal Task ArgumentsVerification => argumentsVerification;

    /// <summary>The store check that verifies the stored result before the inline text is dropped (tests await it).</summary>
    internal Task ResultVerification => resultVerification;

    private async Task VerifyAndDropArgumentsAsync(long seq)
    {
        string? loaded;
        try
        {
            loaded = await source!.ReadToolArgumentsAsync(seq, CallId, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception exception) when (IsStoreReadFailure(exception))
        {
            AppLogs.Session.ZLogWarning($"drawer text read failed: {exception.GetType().Name}: {exception.Message}");
            return;
        }

        if (loaded is null)
        {
            AppLogs.Session.ZLogWarning($"drawer text read failed: the arguments of call '{CallId}' were not found at seq {seq}");
            return;
        }

        inlineArguments = null;
        OnPropertyChanged(nameof(Arguments));
    }

    private async Task VerifyAndDropResultAsync(long seq)
    {
        string? stored;
        try
        {
            stored = await source!.ReadToolResultAsync(seq, CallId, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception exception) when (IsStoreReadFailure(exception))
        {
            AppLogs.Session.ZLogWarning($"drawer text read failed: {exception.GetType().Name}: {exception.Message}");
            return;
        }

        if (stored is null)
        {
            AppLogs.Session.ZLogWarning($"drawer text read failed: the result of call '{CallId}' was not found at seq {seq}");
            return;
        }

        DropResultText();
    }

    private static bool IsStoreReadFailure(Exception exception) =>
        exception is IOException or InvalidOperationException or ArgumentException
            or ObjectDisposedException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException;

    private void DropResultText()
    {
        if (inlineResult is null && report is null)
        {
            return;
        }

        inlineResult = null;
        report = null;
        OnPropertyChanged(nameof(Result));
        OnPropertyChanged(nameof(OutputBody));
    }

    /// <summary>Whether the drawer still needs the store for this row's arguments.</summary>
    internal bool NeedsArguments =>
        source is not null && inlineArguments is null && loadedArguments is null && argumentsSeq > 0;

    /// <summary>Whether the drawer still needs the store for this row's result text.</summary>
    internal bool NeedsResult =>
        source is not null && hasResult && mentionLine is null && localizedContent is null && inlineResult is null
        && loadedResult is null && loadedOutputBody is null && resultSeq > 0;

    /// <summary>Whether the drawer needs the store to show this row's arguments or output text.</summary>
    internal bool NeedsDrawerText => NeedsArguments || NeedsResult;

    /// <summary>
    /// Reads the dropped arguments and result of this row from the session store (the drawer calls this for its one selected
    /// step). A message or block that is not found leaves its text unread so a later attempt can still get it; only an empty
    /// result text counts as the tool having said nothing. Store failures propagate.
    /// </summary>
    internal async Task LoadDrawerTextAsync(CancellationToken ct)
    {
        if (source is null)
        {
            return;
        }

        var needsArguments = NeedsArguments;
        var needsResult = NeedsResult;
        if (!needsArguments && !needsResult)
        {
            return;
        }

        var arguments = needsArguments ? await source.ReadToolArgumentsAsync(argumentsSeq, CallId, ct).ConfigureAwait(true) : null;
        var result = needsResult ? await source.ReadToolResultAsync(resultSeq, CallId, ct).ConfigureAwait(true) : null;
        ct.ThrowIfCancellationRequested();

        if (needsArguments && arguments is not null)
        {
            loadedArguments = arguments;
            OnPropertyChanged(nameof(Arguments));
        }

        if (needsResult && result is not null)
        {
            loadedResult = result;
            report = null;
            var parsed = ScriptReport.Parse(loadedResult);
            loadedOutputBody = loadedResult.Length == 0 ? string.Empty : (parsed.HasBlocks ? parsed.Body : loadedResult);
            if (loadedResult.Length > 0)
            {
                report = parsed;
            }

            OnPropertyChanged(nameof(Result));
            OnPropertyChanged(nameof(OutputBody));
            RaiseReport();
        }
    }

    /// <summary>Drops what the drawer loaded for this row (the selection moved or the drawer closed).</summary>
    internal void ReleaseDrawerText()
    {
        if (loadedArguments is null && loadedResult is null && loadedOutputBody is null)
        {
            return;
        }

        loadedArguments = null;
        loadedResult = null;
        loadedOutputBody = null;
        if (inlineResult is null)
        {
            report = null;
        }

        OnPropertyChanged(nameof(Arguments));
        OnPropertyChanged(nameof(Result));
        OnPropertyChanged(nameof(OutputBody));
        RaiseReport();
    }

    public override void RefreshText()
    {
        OnPropertyChanged(nameof(Result));
        OnPropertyChanged(nameof(OutputBody));
        OnPropertyChanged(nameof(OpenSavedOutputLabel));
        OnPropertyChanged(nameof(HasResult));
        OnPropertyChanged(nameof(UnlistedCallsText));
        RaiseQuestionCard();
    }

    internal static string Compact(string text, int limit)
    {
        if (text.Length == 0 || limit <= 0)
        {
            return string.Empty;
        }

        if (text.Length <= limit && !NeedsCompact(text))
        {
            return text;
        }

        Span<char> stack = limit <= 255 ? stackalloc char[256] : default;
        var builder = limit > 255 ? new StringBuilder(Math.Min(text.Length, limit)) : null;
        var length = 0;
        var pendingSpace = false;
        for (var i = 0; i < text.Length; i++)
        {
            var character = text[i];
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = length > 0;
                continue;
            }

            if (length + (pendingSpace ? 1 : 0) >= limit)
            {
                if (length > 0 && char.IsHighSurrogate(builder is null ? stack[length - 1] : builder[length - 1]))
                {
                    length--;
                    if (builder is not null)
                    {
                        builder.Length = length;
                    }
                }

                if (builder is null)
                {
                    stack[length++] = '…';
                }
                else
                {
                    builder.Append('…');
                }

                break;
            }

            if (pendingSpace)
            {
                if (builder is null)
                {
                    stack[length++] = ' ';
                }
                else
                {
                    builder.Append(' ');
                    length++;
                }

                pendingSpace = false;
            }

            if (builder is null)
            {
                stack[length++] = character;
            }
            else
            {
                builder.Append(character);
                length++;
            }
        }

        return builder is null ? new string(stack[..length]) : builder.ToString();
    }

    private static bool NeedsCompact(string text)
    {
        var previousSpace = true;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsWhiteSpace(ch))
            {
                if (ch != ' ' || previousSpace || i == text.Length - 1)
                {
                    return true;
                }

                previousSpace = true;
            }
            else
            {
                previousSpace = false;
            }
        }

        return false;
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
    /// the whole output, so holding the last 16 KiB of it for the rest of the session would be pure waste. The running
    /// script's call list goes with it: the finished result's ledger replaces it (<see cref="ScriptReport"/>).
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
        lock (innerCalls)
        {
            innerCalls.Clear();
        }

        shownInnerCalls = [];
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(TailText));
        OnPropertyChanged(nameof(HasTail));
        OnPropertyChanged(nameof(InnerCalls));
    }
}
