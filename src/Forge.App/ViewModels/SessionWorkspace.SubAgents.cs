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
    private SubAgentViewModel? Find(string agentId) =>
        subAgentById.TryGetValue(agentId, out var agent) ? agent : null;

    private void StartSubAgent(AgentSubAgentStarted started)
    {
        // The baseline first: every run differences its own tokens against the counter as it stands here, so a resumed
        // child never re-counts what its earlier runs already reported - on either ledger.
        subAgentRunStart[started.ChildId] = (
            agentUsage.TryGetValue(started.ChildId, out var known) ? known : TokenUsage.Empty,
            liveUsage.TryGetValue(started.ChildId, out var told) ? told : TokenUsage.Empty);

        if (subAgentById.TryGetValue(started.ChildId, out var existing))
        {
            // The same run's start arriving twice: nothing to do. A finished child that starts again is a resume, and it is
            // still on the roster (its tab never left), so the resumed run continues exactly that tab.
            if (!existing.IsFinished)
            {
                return;
            }

            ResumeSubAgent(existing, started, stillDocked: true);
            return;
        }

        if (TakeFinishedSubAgent(started.ChildId, started.ChildSessionId) is { } retired)
        {
            ResumeSubAgent(retired, started, stillDocked: false);
            return;
        }

        var model = string.IsNullOrWhiteSpace(started.Model) || string.Equals(started.Model, "default", StringComparison.Ordinal)
            ? providerModel
            : started.Model;
        var agent = new SubAgentViewModel(
            SessionId,
            started.ChildId,
            started.ChildSessionId,
            started.Kind,
            started.Task,
            model,
            StartSubAgentStop,
            started.AgentId,
            Title,
            openSession,
            instrumentSources,
            started.ProviderId)
        {
            IsAutomation = automationChildIds.TryRemove(started.ChildId, out _),
            Thinking = started.Thinking,
        };
        // The task is a user message - Core persists it as one, so a replayed tab draws it - and the live tab draws it
        // here too: one transcript, the same rows live as replayed.
        agent.Transcript.MessageSource = TranscriptMessageSource.Create(store, started.ChildSessionId);
        AddStartedMessage(agent.Transcript, started);
        subAgentById[started.ChildId] = agent;
        subAgents.Add(agent);
        DrainEarlyDeltas(agent);
        OnPropertyChanged(nameof(HasSubAgents));
        OnPropertyChanged(nameof(ShowsSubAgentToggle));
        RaiseSubAgentCounters();
        SubAgentsChanged?.Invoke();
        OnAgentStateChanged();
        OpenSubAgent(agent);
    }

    /// <summary>
    /// A resumed child (the parent handing the same agent its next task) comes back as the tab it already was: its
    /// transcript, round counter, cumulative usage reading and turn-metric rows all continue - a fresh tab would restart the
    /// rounds and collide (child session, turn 1) with the rows its earlier runs already wrote. <paramref name="stillDocked"/>
    /// tells the two shapes apart: a child still on the roster (its window has not closed) versus one pulled back out of the
    /// history menu.
    /// </summary>
    private static void AddStartedMessage(TranscriptViewModel transcript, AgentSubAgentStarted started)
    {
        if (started.MessageKind == MessageKind.Synthetic
            && SyntheticNotice.TryCreate(started.Task, started.Source, started.Description) is { } notice)
        {
            transcript.AddSyntheticNotice(notice);
            return;
        }

        transcript.AddUserMessage(started.Task, started.At);
    }

    private void ResumeSubAgent(SubAgentViewModel resumed, AgentSubAgentStarted started, bool stillDocked)
    {
        resumed.IsReadOnly = false;
        resumed.MarkResumed();
        resumed.Transcript.MessageSource ??= TranscriptMessageSource.Create(store, resumed.ChildSessionId);
        // The new run was started with its own step (a resumed child may have been handed a different one): the rounds it
        // begins from here name what this run actually runs with.
        resumed.Thinking = started.Thinking;
        // A stored row the run pulls back out of history is a live tab of this app run from here on; its dot in the
        // menu has to say so after the next retire, not the colour of a recorded fate from before this process.
        resumed.MarkLiveThisRun();
        subAgentById[started.ChildId] = resumed;
        if (!stillDocked && !subAgents.Contains(resumed))
        {
            subAgents.Add(resumed);
        }

        AddStartedMessage(resumed.Transcript, started);
        DrainEarlyDeltas(resumed);
        OnPropertyChanged(nameof(HasSubAgents));
        OnPropertyChanged(nameof(ShowsSubAgentToggle));
        RaiseSubAgentCounters();
        SubAgentsChanged?.Invoke();
        OnAgentStateChanged();
        OpenSubAgent(resumed);
        // The menu holds a snapshot of the list, not the list itself, so pulling a tab back out of the history has to be
        // told - or the count still lists a tab that is live again.
        SyncFinishedMenu();
    }

    private void StartSubAgentStop(string agentId) => StopSubAgent(agentId);

    /// <summary>
    /// Opens a sub-agent tab. A live one only pops the region open when the user has not collapsed it for this session;
    /// a history tab was asked for on purpose, and so was a finished child still on the roster (its tree row is the way
    /// back to a run that ended a moment ago), so both open the region regardless.
    /// </summary>
    private void OpenSubAgent(SubAgentViewModel agent)
    {
        if (agent.IsReadOnly || agent.IsFinished || !SubAgentsCollapsed)
        {
            subAgentOpened?.Invoke(agent);
        }
    }

    /// <summary>
    /// Pulls a finished child's tab back out of the finished menu, keeping its transcript and every counter: a resumed run
    /// continues them. A row replayed from the store is keyed by the child session it ran in, a live one by the run id the
    /// host gave it - a child spawned before this tab was loaded is in the menu as the former and resumes as the latter, so
    /// both ids identify it. The finished list is in run-end order and small; a linear scan is the whole cost.
    /// </summary>
    private SubAgentViewModel? TakeFinishedSubAgent(string childId, string childSessionId)
    {
        for (var index = 0; index < finished.Count; index++)
        {
            var stored = finished[index];
            if (string.Equals(stored.AgentId, childId, StringComparison.Ordinal)
                || (childSessionId.Length > 0 && string.Equals(stored.ChildSessionId, childSessionId, StringComparison.Ordinal)))
            {
                finished.RemoveAt(index);
                return stored;
            }
        }

        return null;
    }

    private void FinishSubAgent(AgentSubAgentFinished finishedEvent)
    {
        // One run ends exactly once. The tab still does not assume delivery happened once: a second terminal event for a row
        // that already ended is dropped here instead of being processed - the first pass consumed the run's baseline, so a
        // second one would difference against `default`, and it would overwrite a real ending (its stamp, status, error) with
        // whatever the duplicate claims. `MarkResumed` clears the finished state before a resumed run starts, so a live row
        // never looks ended here.
        if (Find(finishedEvent.AgentId) is not { } agent || agent.IsFinished)
        {
            return;
        }

        // The terminal event carries THIS RUN's usage (a difference Core took before the run began), so the unreported
        // part is what this run's own turns did not already count: the counter's move since the run started. A completed
        // run leaves nothing; one that failed mid-turn still owes its partial spend to the open card and the reading.
        var runStart = subAgentRunStart.TryGetValue(finishedEvent.AgentId, out var baseline) ? baseline : default;
        var reported = agentUsage.TryGetValue(finishedEvent.AgentId, out var counter) ? counter : TokenUsage.Empty;
        var delta = UnreportedRunUsage(finishedEvent.Usage, reported, runStart.Card);
        if (!IsNothing(delta))
        {
            (agent.Transcript.Current ?? (subAgentLastCards.TryGetValue(finishedEvent.AgentId, out var lastCard) ? lastCard : null))
                ?.AddUsage(delta, StopReason.EndTurn);
        }

        // The tab's reading was fed request by request while the run spent; only what no observation delivered is still owed,
        // and that is measured against the reading's own baseline - which can stand ahead of the cards' after an interrupted
        // run, so the two remainders are taken separately.
        NoteLiveRunUsage(finishedEvent.AgentId, finishedEvent.Usage, runStart.Live);
        subAgentRunStart.TryRemove(finishedEvent.AgentId, out _);

        // A failed or stopped run had no completion event, so its turn never reached the count through the per-turn close;
        // the run's own elapsed is that turn's clock (queueing included, which is how the run measured it).
        // The card the run ended on: Finish writes its step list, so the row is recorded only after it, and the card reference
        // has to be taken before the transcript forgets it (EndIsolatedTurn clears Current).
        var finishedCard = agent.Transcript.Current;
        if (finishedCard is { } openCard)
        {
            agent.Instruments.NoteTurnEnded(openCard.Round, finishedEvent.Elapsed);
        }

        agent.Finish(finishedEvent.Status, finishedEvent.Elapsed, finishedEvent.Error, finishedEvent.At);
        if (finishedCard is { } closedCard)
        {
            RecordUncompletedSubAgentMetrics(agent, closedCard, delta, finishedEvent);
        }

        subAgentToolCalls.TryRemove(finishedEvent.AgentId, out _);
        subAgentLastCards.TryRemove(finishedEvent.AgentId, out _);

        FinishToolsOf(finishedEvent.AgentId);
        // The child keeps its tab and stays on the roster until its reuse window closes (Tick retires it): the job just
        // finished is still the best context for the next one of the same kind, so it is not history the moment its report
        // arrives. The usage and stream counters stay too - a resumed run differences its turns against them, so its first
        // turn reports only the new task's tokens and not the whole instance cumulative again.
        SyncFinishedMenu();
        OnPropertyChanged(nameof(HasSubAgents));
        OnPropertyChanged(nameof(ShowsSubAgentToggle));
        RaiseSubAgentCounters();
        SubAgentsChanged?.Invoke();
        OnAgentStateChanged();
    }

    /// <summary>
    /// Takes a finished child off the live roster: its reuse window closed, or the user closed its tab. It moves into the
    /// finished menu (read-only when reopened) and stops appearing on the tree as a live row; the scheduler still holds the
    /// instance for the rest of its own window, so the parent may still hand it the next task - that pulls it back out of
    /// the menu and into the roster (<see cref="StartSubAgent"/>).
    /// </summary>
    public void RetireSubAgent(SubAgentViewModel agent)
    {
        // Only a finished child leaves the roster. Closing the tab of a running one is just closing the tab: tearing it out
        // here would strand the run - its streamed deltas and its finish event look the tab up by id, find nothing, and the
        // child would go on burning tokens as a ghost row that nothing can stop or report.
        if (!agent.IsFinished || finished.Contains(agent) || !subAgents.Remove(agent))
        {
            return;
        }

        subAgentById.TryRemove(agent.AgentId, out _);
        finished.Add(agent);
        var expired = agent.FinishedAt is { } finishedAt
            && Clock.GetUtcNow() - finishedAt >= AgentOptions.DefaultSubAgentReuseWindow;
        RaiseSubAgentRosterChanged();
        if (expired)
        {
            // Past the reuse window the scheduler has dropped the idle instance too: the row only stays as history, so
            // its replayed transcript (and its readings) can go; opening it replays from the store again. Done after the
            // shell closed its tab above so no view draws a cleared transcript.
            agent.UnloadTranscript();
        }
    }

    /// <summary>Announces one roster membership change to the menu, the tree and the counters.</summary>
    private void RaiseSubAgentRosterChanged()
    {
        SyncFinishedMenu();
        OnPropertyChanged(nameof(HasSubAgents));
        OnPropertyChanged(nameof(ShowsSubAgentToggle));
        RaiseSubAgentCounters();
        SubAgentsChanged?.Invoke();
        OnAgentStateChanged();
    }

    /// <summary>The roster's clock: tests move it, the app reads the wall clock.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>
    /// Retires every finished child whose window has closed. Runs on the shell's one-second clock, so a tab that has been
    /// sitting finished for an hour disappears on its own instead of waiting for the next refresh.
    /// </summary>
    private void TickSubAgentRoster()
    {
        var now = Clock.GetUtcNow();
        for (var index = subAgents.Count - 1; index >= 0; index--)
        {
            if (subAgents[index].FinishedAt is { } finishedAt && now - finishedAt >= AgentOptions.DefaultSubAgentReuseWindow)
            {
                RetireSubAgent(subAgents[index]);
            }
        }
    }
}
