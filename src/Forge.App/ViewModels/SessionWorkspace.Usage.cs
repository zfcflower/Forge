using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Data.Common;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Approval;
using Forge.App.Automations;
using Forge.App.Composition;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.Preferences;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Forge.IO;
using Forge.Workspace;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.ViewModels;

internal sealed partial class SessionWorkspaceViewModel
{
    /// <summary>
    /// <see cref="AgentTurnCompleted"/> carries the usage accumulated by that agent instance over all its turns, so the
    /// card gets the difference to the previous turn; a provider that reported nothing leaves the card showing "—".
    /// The same event carries the instance's cumulative streaming time, differenced the same way into the card's
    /// <see cref="TurnCardViewModel.StreamElapsed"/> — the divider's output rate divides by that, never by the wall clock.
    /// <para>The metrics row does not read this difference: it differences two snapshots of the instance counter itself
    /// (the root instance's live counters against <see cref="SessionRuntime.TurnBaseline"/>), so the row and the card agree
    /// but do not depend on the same flush timing, and a failed or stopped turn still records what it spent.</para>
    /// </summary>
    private void AddTurnUsage(AgentTurnCompleted completed)
    {
        var previous = agentUsage.TryGetValue(completed.AgentId, out var stored) ? stored : TokenUsage.Empty;
        agentUsage[completed.AgentId] = completed.Usage;
        var root = string.Equals(completed.AgentId, "root", StringComparison.Ordinal);
        var delta = Since(completed.Usage, previous);

        // The same difference for the streaming time. The counter is kept in step before the "nothing reported" return
        // below, so a later event's difference can never swallow this event's time, and the card is addressed without
        // Card(): a completion whose tokens stayed unknown still streamed, and it must not conjure a turn card just to add
        // a duration. Time only moves forward, so a counter that went backwards contributes nothing.
        var previousStream = agentStream.TryGetValue(completed.AgentId, out var streamed) ? streamed : TimeSpan.Zero;
        agentStream[completed.AgentId] = completed.StreamElapsed;
        if (completed.StreamElapsed > previousStream)
        {
            (root ? turnCard : Find(completed.AgentId)?.Transcript.Current)?.NoteStream(completed.StreamElapsed - previousStream);
        }

        // The readings were fed request by request; this observation closes the gap the requests left (or hands them the
        // whole turn when the provider reported only at its end). Told before the return below, because a turn whose card
        // arithmetic has nothing left can still be the one the strip has not seen.
        NoteLiveUsage(completed.AgentId, completed.Usage);

        // Nothing reported is not the same as zero spent: the strip and the card keep "—", and the metrics row keeps null, so
        // a turn whose only non-zero column is the hour-lived cache write still counts as reported.
        if (IsNothing(delta))
        {
            return;
        }

        // The card holds this turn's own share: the context window and the price belong to the model the composer shows, and
        // a sub-agent's usage stays on its own tab. The root's card is the turn's own card (see turnCard): a Background flush
        // arriving after the next turn began must not misdeliver the tokens.
        if (root)
        {
            // The session's tool set only exists once the first turn built the agent host, so the denominator is refreshed
            // after the turn that created it instead of before.
            Instruments.RefreshCounters();
            turnCard?.AddUsage(delta, completed.Stop);
        }
        else
        {
            Card(completed.AgentId)?.AddUsage(delta, completed.Stop);
        }

        NoteFullCacheRewrite(completed.AgentId, delta);
    }

    /// <summary>
    /// Feeds a reading from one observation of an instance's cumulative counters: the difference to what that reading was
    /// last told. Every model request reports one (<see cref="AgentContextMeasured"/>, then the turn's completion and a run's
    /// remainder), so the numbers move while a turn spends. An observation whose counter is all zeroes — a request nobody
    /// metered — moves nothing and leaves the baseline where it stands.
    /// </summary>
    internal void NoteLiveUsage(string agentId, TokenUsage current)
    {
        // Nothing to tell yet (a child whose tab is not built): the baseline stays where it is, so the whole of the counter is
        // still owed to the reading once it exists instead of being swallowed here.
        if (IsNothing(current) || InstrumentsOf(agentId) is not { } reading)
        {
            return;
        }

        var previous = liveUsage.TryGetValue(agentId, out var seen) ? seen : TokenUsage.Empty;
        // Kept in step before the emptiness check: a rebuilt instance's counter restarts from zero, and the next observation
        // must difference against the new scale rather than repeat the whole of it.
        liveUsage[agentId] = current;
        var delta = Since(current, previous);
        if (IsNothing(delta))
        {
            return;
        }

        reading.AddTurn(agentId, delta);
    }

    /// <summary>
    /// The readings' share of a run's terminal event: the run's own total (a per-run difference Core took) minus what the
    /// readings were already told since the run began, measured against their own baseline. A run whose requests all
    /// reported owes nothing; one that stopped between a request's spend and its measurement hands over the remainder.
    /// </summary>
    private void NoteLiveRunUsage(string agentId, TokenUsage runUsage, TokenUsage runStart)
    {
        if (InstrumentsOf(agentId) is not { } reading)
        {
            return;
        }

        var seen = liveUsage.TryGetValue(agentId, out var told) ? told : TokenUsage.Empty;
        var delta = UnreportedRunUsage(runUsage, seen, runStart);
        if (IsNothing(delta))
        {
            return;
        }

        liveUsage[agentId] = seen + delta;
        reading.AddTurn(agentId, delta);
    }

    /// <summary>The part of <paramref name="current"/> that <paramref name="previous"/> did not already have, per column.
    /// A counter that moved backwards (a rebuilt instance) contributes nothing.</summary>
    private static TokenUsage Since(TokenUsage current, TokenUsage previous) => new(
        Math.Max(0, current.InputTokens - previous.InputTokens),
        Math.Max(0, current.OutputTokens - previous.OutputTokens),
        Math.Max(0, current.CacheReadTokens - previous.CacheReadTokens),
        Math.Max(0, current.CacheWriteTokens - previous.CacheWriteTokens),
        Math.Max(0, current.CacheWrite1hTokens - previous.CacheWrite1hTokens));

    /// <summary>True when a usage reading carries nothing reported at all; every column counts, the hour-lived write included.</summary>
    private static bool IsNothing(TokenUsage usage) =>
        usage.InputTokens == 0 && usage.OutputTokens == 0 && usage.CacheReadTokens == 0 && usage.CacheWriteTokens == 0
        && usage.CacheWrite1hTokens == 0;

    /// <summary>
    /// Closes a live sub-agent's turn where the root's turn closes: the card keeps its own divider, its elapsed is the turn's
    /// own wall clock (from the completion event, slot-acquire to finish), and one metrics row is recorded under the child's
    /// session id - the row a reopened tab replays its elapsed, rate, status and model from, the same table the root's turns
    /// use. A turn that showed nothing on screen leaves no card to close; its run-end Finish still ends the transcript.
    /// </summary>
    private void CloseSubAgentTurn(AgentTurnCompleted completed, TokenUsage turnStartUsage, TimeSpan turnStartStream)
    {
        if (string.Equals(completed.AgentId, "root", StringComparison.Ordinal) || Find(completed.AgentId) is not { } agent)
        {
            return;
        }

        var card = agent.Transcript.Current;
        agent.Transcript.EndIsolatedTurn(completed.EndedAt - completed.StartedAt, null);
        if (card is null)
        {
            return;
        }

        subAgentLastCards[agent.AgentId] = card;
        agent.Instruments.NoteTurnEnded(card.Round, completed.EndedAt - completed.StartedAt);
        // Consumed here whether or not a row is written: a recorder that is not listening must not let one turn's calls
        // pile onto the next turn's first row.
        var tools = subAgentToolCalls.TryRemove(agent.AgentId, out var calls) ? calls : 0;
        if (metricsRecorder is { Enabled: true } recorder)
        {
            try
            {
                recorder.Record(TurnMetricsRowFactory.BuildForOutcome(
                    agent.ChildSessionId,
                    card.Round,
                    completed.StartedAt,
                    completed.EndedAt,
                    completed.Stop == StopReason.MaxTokens ? TurnMetricStatus.Limit : TurnMetricStatus.Completed,
                    error: null,
                    completed.Usage,
                    turnStartUsage,
                    completed.StreamElapsed,
                    turnStartStream,
                    tools,
                    agent.ProviderId,
                    agent.Model.Length == 0 ? null : agent.Model,
                    agent.Thinking,
                    lastSeq: completed.LastSeq is 0 ? null : completed.LastSeq,
                    stepsJson: card.StepsJson));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The writer promises never to throw; this belt stays for the same reason the root's does.
                AppLogs.Usage.ZLogWarning($"sub-agent turn metrics row not queued: {exception.GetType().Name}: {exception.Message}");
            }
        }
    }

    /// <summary>
    /// The live card's share of a turn that ended without an <c>AgentTurnCompleted</c>: the usage and stream time the turn's own
    /// counter moved since its baseline. Called only for a failed or stopped turn, where no completion event will add them;
    /// a rebuilt instance's counter is not comparable to the baseline and contributes nothing (the row says unknown).
    /// </summary>
    private void NoteUncompletedTurnUsage(SessionRuntime live)
    {
        if (Transcript.Current is not { } card)
        {
            return;
        }

        var end = live.ReadRootCounters();
        var baseline = live.TurnBaseline;
        if (!ReferenceEquals(end.Instance, baseline.Instance))
        {
            return;
        }

        var delta = Since(end.Usage, baseline.Usage);
        if (!IsNothing(delta))
        {
            card.AddUsage(delta, StopReason.EndTurn);
        }

        var stream = end.Stream - baseline.Stream;
        if (stream > TimeSpan.Zero)
        {
            card.NoteStream(stream);
        }
    }

    /// <summary>
    /// One metrics row for a child run that failed or was stopped mid-turn: it has no <c>AgentTurnCompleted</c>, so without
    /// this the tokens it burned before dying never reach the table the cost panel and the averages read. The usage is
    /// <c>turnUsage</c> — the part of the run this turn spent (the run remainder the card was just handed), never the whole
    /// run: a follow-up run can already have written a row for an earlier completed turn, and counting the run total again
    /// would bill that turn twice. A run that reported nothing stays unknown. The row names the run's last persisted position,
    /// the key a reopened transcript pairs it with its card by; a completed run already wrote its row through
    /// <c>CloseSubAgentTurn</c> and is skipped here.
    /// </summary>
    private void RecordUncompletedSubAgentMetrics(
        SubAgentViewModel agent,
        TurnCardViewModel card,
        TokenUsage turnUsage,
        AgentSubAgentFinished finished)
    {
        if (finished.Status == SubAgentStatus.Completed || metricsRecorder is not { Enabled: true } recorder)
        {
            return;
        }

        var tools = subAgentToolCalls.TryGetValue(agent.AgentId, out var calls) ? calls : 0;
        // The card is created on the UI thread and may be late; a start after the end would make the row's duration negative
        // and `SessionTurnHistory.From` would drop it. Fall back to the run's own elapsed start in that case.
        var startedAt = card.StartedAt <= finished.At ? card.StartedAt : finished.At - finished.Elapsed;
        try
        {
            recorder.Record(TurnMetricsRowFactory.BuildForOutcome(
                agent.ChildSessionId,
                card.Round,
                startedAt,
                finished.At,
                finished.Status == SubAgentStatus.Stopped ? TurnMetricStatus.Stopped : TurnMetricStatus.Failed,
                finished.Error,
                turnUsage,
                TokenUsage.Empty,
                TimeSpan.Zero,
                TimeSpan.Zero,
                tools,
                agent.ProviderId,
                agent.Model.Length == 0 ? null : agent.Model,
                agent.Thinking,
                lastSeq: finished.LastSeq is > 0 ? finished.LastSeq : null,
                stepsJson: card.StepsJson));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The writer promises never to throw; the row is never worth the ending that carries it.
            AppLogs.Usage.ZLogWarning($"uncompleted sub-agent turn metrics row not queued: {exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>
    /// The model the turn about to start runs on: the automation agent's own model when it overrides the chip for this one
    /// turn, else the composer's pick. A definition that pins no provider keeps the composer's, which is where the host routes
    /// an unpinned model.
    /// </summary>
    private ModelSettings TurnModel()
    {
        if (automationModel is not { } actual)
        {
            return Composer.SelectedModel;
        }

        return actual.ProviderId is { Length: > 0 }
            ? actual
            : actual with { ProviderId = Composer.ProviderId is { Length: > 0 } chosen ? chosen : null };
    }

    /// <summary>
    /// Hands the turn's metrics to the app's background writer: one struct channel write, synchronous, and the only cost the
    /// turn end pays for its own metrics. The provider and the model are the composer's current choice by reference (the same
    /// ones the turn card and the strip price with); the error text is the one the footnote already shows; the two stream
    /// snapshots are field reads, so the stream duration costs the turn end one subtraction; and the row's seq is the root
    /// instance's own last persisted position, read under the same lock the counters are — the exact key a reopened
    /// transcript pairs this row by.
    /// </summary>
    private void RecordTurnMetrics(int turn, LocText? error)
    {
        if (metricsRecorder is not { Enabled: true } recorder)
        {
            return;
        }

        try
        {
            // The reading the turn is measured against is the one its own run sampled: the instance the runtime resolved
            // for this turn, before it wrote anything. A pre-turn reading of the view's is not a substitute - on the first
            // turn of a runtime there is no instance yet, and after a rebuild it is another one, so every such row lost its
            // position and its divider read "—" on every replay. The identity proof stays for the difference: an instance
            // rebuilt mid-turn starts from zero, so the old reading means nothing against it.
            var end = runtime?.ReadRootCounters() ?? RootCounters.None;
            var baseline = runtime?.TurnBaseline ?? RootCounters.None;
            var same = ReferenceEquals(end.Instance, baseline.Instance);
            var start = same ? baseline : RootCounters.None;
            recorder.Record(TurnMetricsRowFactory.Build(
                SessionId,
                turn,
                turnStartedAt,
                DateTimeOffset.UtcNow,
                error,
                turnRootFailure,
                // Both snapshots or neither: a rebuilt instance's counter restarts from zero, and subtracting the old
                // reading from the new counter would invent a turn that never spent that much. The row then reads unknown.
                same ? end.Usage : TokenUsage.Empty,
                same ? start.Usage : TokenUsage.Empty,
                end.Stream,
                start.Stream,
                turnToolCalls,
                turnModel.ProviderId is { Length: > 0 } provider ? provider : null,
                turnModel.Model is { Length: > 0 } model ? model : null,
                turnModel.Thinking,
                TurnMetricsRowFactory.TurnLastSeq(end.LastSeq, start.LastSeq, same),
                Transcript.Current?.StepsJson));
            LogTurnToolUsage(turn);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The writer promises never to throw, but a row is never worth a turn: this is the belt to that suspender.
            AppLogs.Usage.ZLogWarning($"turn metrics row not queued: {exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>
    /// One line per root turn with the three numbers that answer "did the shaping help, and is codemode used": how many
    /// tool calls, how many of them were scripts, and how many characters of result text they put into the conversation. It
    /// is a log line rather than a <c>turn_metrics</c> column on purpose: the columns need a schema migration and the
    /// contract around them, and the number is useful today without either. <c>scripts</c> is also the adoption signal the
    /// CodeMode question was missing — a ratio, not a total. The retrieval tail (<c>history_reads</c>/<c>search_reads</c>) is
    /// the other half of the spill numbers: <c>history_reads</c>/<c>search_reads</c> say how often the model had to go find
    /// context at all.
    /// </summary>
    private void LogTurnToolUsage(int turn) =>
        AppLogs.Usage.ZLogInformation(
            $"turn tools session={SessionId} turn={turn} calls={turnToolCalls} "
            + $"scripts={Volatile.Read(ref turnScriptCalls)} inner_calls={Volatile.Read(ref turnInnerCalls)} result_bytes={Interlocked.Read(ref turnResultBytes)} "
            + $"spills={Volatile.Read(ref turnSpillCalls)} spilled_bytes={Interlocked.Read(ref turnSpilledBytes)} "
            + $"history_reads={Volatile.Read(ref turnHistoryReads)} search_reads={Volatile.Read(ref turnSearchReads)}");

    /// <summary>
    /// Counts one retrieval call of the root agent. Counted on the event thread, from the finished event's call: a call the
    /// tool refused reached a finished event too, and no other counter in this line asks whether the answer was good.
    /// </summary>
    private void NoteRetrievalCall(ToolCall call)
    {
        if (string.Equals(call.Name, Core.Agents.SessionReadTool.Name, StringComparison.Ordinal))
        {
            Interlocked.Increment(ref turnHistoryReads);
        }
        else if (string.Equals(call.Name, Core.Agents.SessionSearchTool.Name, StringComparison.Ordinal))
        {
            Interlocked.Increment(ref turnSearchReads);
        }
    }

    /// <summary>Adds one executed call (top-level or inside a <c>run_code</c> script) to the session's by-name tally.</summary>
    private void CountToolCall(string name)
    {
        if (name.Length > 0)
        {
            toolCallsByName.AddOrUpdate(name, 1, static (_, count) => count + 1);
        }
    }

    /// <summary>The calls counted for one tool: the stored tally seeded at load plus live calls since.</summary>
    internal int ToolCallCount(string name) => toolCallsByName.GetValueOrDefault(name);

    /// <summary>
    /// Seeds <see cref="toolCallsByName"/> from the session's stored tally, so a reopened session reports what it did instead
    /// of zero until it calls something again. Live increments that arrive while the tally is being read are preserved
    /// atomically: the merge adds only the calls counted after the read started on top of the stored figure. Best effort - a
    /// read failure leaves the counts at what this tab has seen, and the window still shows sizes.
    /// </summary>
    private async Task LoadToolCallCountsAsync(CancellationToken ct)
    {
        if (store is null)
        {
            return;
        }

        try
        {
            var before = toolCallsByName.ToDictionary(
                static pair => pair.Key,
                static pair => pair.Value,
                StringComparer.Ordinal);
            foreach (var entry in await store.ToolCallsAsync(SessionId, ct).ConfigureAwait(true))
            {
                var baseline = before.TryGetValue(entry.Name, out var was) ? was : 0;
                toolCallsByName.AddOrUpdate(
                    entry.Name,
                    entry.Calls,
                    (_, current) => entry.Calls + Math.Max(0, current - baseline));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AppLogs.Session.ZLogWarning($"tool call counts skipped: {exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>The UTF-8 bytes of text a tool result carried into the conversation, without flattening images into
    /// placeholders first: this runs on the event thread for every finished call.</summary>
    private static int ResultBytes(ToolResult result)
    {
        var bytes = 0;
        foreach (var block in result.Blocks)
        {
            if (block is TextBlock text)
            {
                bytes += OutputText.ByteCount(text.Text);
            }
        }

        return bytes;
    }

    /// <summary>
    /// The expensive shape, in one place: the root agent's turn wrote cache and read none of it back. A sub-agent's own spend and the
    /// session's first turn (which has nothing to read yet) do not count.
    /// </summary>
    internal static bool CountsAsFullRewrite(string agentId, TokenUsage delta) =>
        string.Equals(agentId, "root", StringComparison.Ordinal)
        && delta.CacheWriteTokens > 0
        && delta.CacheReadTokens == 0;

    /// <summary>
    /// Watches for the expensive shape: a turn that wrote the whole prefix and read nothing from the cache. When that happens three
    /// times inside an hour the user is told once, with the number of tokens involved — a full rewrite costs 1.25× (five minutes) or
    /// 2× (an hour) the input price, and after the auto lifetime was added it usually means the prefix changed, not the lifetime.
    /// </summary>
    private void NoteFullCacheRewrite(string agentId, TokenUsage delta)
    {
        if (!CountsAsFullRewrite(agentId, delta) || cacheRewriteNotified || turnNumber <= 1)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        cacheRewrites.RemoveAll(at => now - at.At > TimeSpan.FromHours(1));
        cacheRewrites.Add((now, delta.CacheWriteTokens));
        if (cacheRewrites.Count < CacheRewriteNoticeThreshold)
        {
            return;
        }

        cacheRewriteNotified = true;
        var written = cacheRewrites.Sum(entry => entry.Tokens);
        notifications?.Notify(
            NotificationLevel.Info,
            SessionStrings.TurnCacheRewriteTitleText(),
            SessionStrings.CacheRewriteBody(written),
            "cache-rewrite:" + SessionId);
    }
}
