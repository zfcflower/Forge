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
    /// <summary>Raised on the UI thread when a job starts, settles or is cleared, so the shell can sync the bottom tab.</summary>
    internal event Action? BackgroundJobsChanged;

    private const int MaxRetainedFinishedBackgroundJobs = 20;

    private void RaiseBackgroundJobsChanged()
    {
        OnPropertyChanged(nameof(HasBackgroundJobs));
        OnPropertyChanged(nameof(RunningBackgroundJobCount));
        OnPropertyChanged(nameof(ShowsSubAgentToggle));
        RaiseBackgroundTaskCounters();
        BackgroundJobsChanged?.Invoke();
        RecheckQuiescence();
    }

    private BackgroundJobViewModel EnsureBackgroundJob(
        string id,
        string kind,
        string description,
        string sessionId,
        string ownerSessionId,
        string? agentId,
        string? callId,
        DateTimeOffset startedAt,
        TimeSpan elapsed,
        BackgroundJobState state,
        string? tail,
        string? body)
    {
        if (backgroundJobsById.TryGetValue(id, out var existing))
        {
            existing.ApplyDescription(description);
            return existing;
        }

        var job = new BackgroundJobViewModel(
            this,
            id,
            kind,
            description,
            sessionId,
            ownerSessionId,
            agentId,
            callId,
            startedAt,
            elapsed,
            state,
            tail,
            body,
            ++backgroundJobSequence);
        backgroundJobsById[id] = job;
        InsertBackgroundJob(job);
        return job;
    }

    /// <summary>
    /// The job list's one ordering rule: running jobs first, the finished ones after them, each group in start order
    /// (<see cref="BackgroundJobViewModel.Sequence"/>, never the list position a previous move left behind). Applied with
    /// moves so the list updates in place and keeps the selected row.
    /// </summary>
    private void OrderBackgroundJobs()
    {
        for (var target = 0; target < backgroundJobs.Count; target++)
        {
            var earliest = target;
            for (var index = target + 1; index < backgroundJobs.Count; index++)
            {
                if (ComesFirst(backgroundJobs[index], backgroundJobs[earliest]))
                {
                    earliest = index;
                }
            }

            if (earliest != target)
            {
                backgroundJobs.Move(earliest, target);
            }
        }
    }

    /// <summary>
    /// Places a new job at its ordered position in one insert, so starting a job never appends it past the finished rows and
    /// moves it back on a second collection notification.
    /// </summary>
    private void InsertBackgroundJob(BackgroundJobViewModel job)
    {
        var index = backgroundJobs.Count;
        while (index > 0 && ComesFirst(job, backgroundJobs[index - 1]))
        {
            index--;
        }

        backgroundJobs.Insert(index, job);
    }

    private static bool ComesFirst(BackgroundJobViewModel left, BackgroundJobViewModel right) =>
        left.IsRunning != right.IsRunning
            ? left.IsRunning
            : left.Sequence < right.Sequence;

    private void SeedBackgroundJobsFromRuntime()
    {
        if (runtime is null)
        {
            return;
        }

        foreach (var snapshot in runtime.TrackedBackgroundJobs())
        {
            var job = EnsureBackgroundJob(
                snapshot.Id,
                snapshot.Kind,
                snapshot.Description,
                snapshot.SessionId,
                snapshot.OwnerSessionId.Length > 0 ? snapshot.OwnerSessionId : SessionId,
                snapshot.AgentId,
                snapshot.CallId,
                snapshot.StartedAt,
                snapshot.Elapsed,
                snapshot.State,
                snapshot.Tail,
                snapshot.Body);
            if (!string.IsNullOrEmpty(snapshot.CallId))
            {
                backgroundJobLinks[(snapshot.AgentId ?? "root", snapshot.CallId)] = job;
                AttachBackgroundJobToStep(job);
            }
        }
    }

    private void StartBackgroundJob(AgentBackgroundJobStarted started)
    {
        if (backgroundJobsClosed)
        {
            return;
        }

        var startedAt = started.StartedAt == default ? DateTimeOffset.UtcNow : started.StartedAt;
        var elapsed = DateTimeOffset.UtcNow - startedAt;
        var job = EnsureBackgroundJob(
            started.JobId,
            started.Kind,
            started.Description,
            started.SessionId,
            started.ResolvedOwnerSessionId,
            started.AgentId,
            started.CallId,
            startedAt,
            elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero,
            BackgroundJobState.Running,
            tail: null,
            body: null);
        if (!string.IsNullOrEmpty(started.CallId))
        {
            backgroundJobLinks[(started.AgentId, started.CallId)] = job;
            AttachBackgroundJobToStep(job);
        }

        RaiseBackgroundJobsChanged();
    }

    private void ProgressBackgroundJob(AgentBackgroundJobProgress progress)
    {
        if (backgroundJobsById.TryGetValue(progress.JobId, out var job))
        {
            job.ApplyProgress(progress.Tail);
        }
    }

    private void FinishBackgroundJob(AgentBackgroundJobFinished finished)
    {
        if (backgroundJobsClosed && !backgroundJobsById.ContainsKey(finished.JobId))
        {
            return;
        }

        var state = finished.State;
        if (finished.IsError && state == BackgroundJobState.Completed)
        {
            state = BackgroundJobState.Error;
        }

        var job = EnsureBackgroundJob(
            finished.JobId,
            finished.Kind,
            finished.Description,
            finished.SessionId,
            finished.ResolvedOwnerSessionId,
            finished.AgentId,
            finished.CallId,
            DateTimeOffset.UtcNow - finished.Elapsed,
            finished.Elapsed,
            state,
            tail: null,
            body: finished.Body);
        job.ApplyFinished(state, finished.Elapsed, finished.Body);
        OrderBackgroundJobs();
        backgroundJobsPanel.NotifyJobStateChanged();
        if (!string.IsNullOrEmpty(finished.CallId))
        {
            backgroundJobLinks[(finished.AgentId, finished.CallId)] = job;
            AttachBackgroundJobToStep(job);
        }

        TrimRetainedBackgroundJobs();
        RaiseBackgroundJobsChanged();
    }

    private void ForgetBackgroundJob(BackgroundJobViewModel job)
    {
        backgroundJobsById.Remove(job.Id);
        if (backgroundJobLinks.Count == 0)
        {
            return;
        }

        List<(string AgentId, string CallId)>? stale = null;
        foreach (var entry in backgroundJobLinks)
        {
            if (ReferenceEquals(entry.Value, job))
            {
                (stale ??= []).Add(entry.Key);
            }
        }

        if (stale is not null)
        {
            foreach (var key in stale)
            {
                backgroundJobLinks.Remove(key);
            }
        }
    }

    private void TrimRetainedBackgroundJobs()
    {
        var finishedCount = 0;
        for (var index = 0; index < backgroundJobs.Count; index++)
        {
            if (backgroundJobs[index].IsFinished)
            {
                finishedCount++;
            }
        }

        if (finishedCount <= MaxRetainedFinishedBackgroundJobs)
        {
            return;
        }

        for (var index = 0; index < backgroundJobs.Count && finishedCount > MaxRetainedFinishedBackgroundJobs;)
        {
            var job = backgroundJobs[index];
            if (!job.IsFinished)
            {
                index++;
                continue;
            }

            backgroundJobs.RemoveAt(index);
            ForgetBackgroundJob(job);
            finishedCount--;
        }
    }

    private void AttachBackgroundJobToStep(BackgroundJobViewModel job)
    {
        if (string.IsNullOrEmpty(job.CallId))
        {
            return;
        }

        if (TranscriptForBackgroundJob(job)?.FindStep(job.CallId) is { } step)
        {
            step.AttachBackgroundJob(job);
        }
    }

    private TranscriptViewModel? TranscriptForBackgroundJob(BackgroundJobViewModel job)
    {
        if (string.Equals(job.SessionId, SessionId, StringComparison.Ordinal)
            || string.Equals(job.AgentId, "root", StringComparison.Ordinal))
        {
            return Transcript;
        }

        foreach (var agent in subAgentById.Values)
        {
            if (MatchesBackgroundJob(agent, job))
            {
                return agent.Transcript;
            }
        }

        foreach (var agent in finished)
        {
            if (MatchesBackgroundJob(agent, job))
            {
                return agent.Transcript;
            }
        }

        foreach (var agent in subAgents)
        {
            if (MatchesBackgroundJob(agent, job))
            {
                return agent.Transcript;
            }
        }

        return null;
    }

    private static bool MatchesBackgroundJob(SubAgentViewModel agent, BackgroundJobViewModel job) =>
        (!string.IsNullOrEmpty(job.AgentId) && string.Equals(agent.AgentId, job.AgentId, StringComparison.Ordinal))
        || (!string.IsNullOrEmpty(job.SessionId) && string.Equals(agent.ChildSessionId, job.SessionId, StringComparison.Ordinal));

    private void LinkBackgroundJobForCall(string agentId, string callId)
    {
        if (callId.Length > 0 && backgroundJobLinks.TryGetValue((agentId, callId), out var job))
        {
            AttachBackgroundJobToStep(job);
        }
    }

    internal void LinkPendingBackgroundJobs()
    {
        foreach (var job in backgroundJobLinks.Values)
        {
            AttachBackgroundJobToStep(job);
        }
    }

    internal void CancelBackgroundJob(BackgroundJobViewModel job)
    {
        if (runtime is not null)
        {
            runtime.CancelBackgroundJob(SessionId, job.Id);
        }
    }

    internal void ClearCompletedBackgroundJobs()
    {
        var removed = false;
        for (var index = backgroundJobs.Count - 1; index >= 0; index--)
        {
            var job = backgroundJobs[index];
            if (!job.IsFinished)
            {
                continue;
            }

            backgroundJobs.RemoveAt(index);
            ForgetBackgroundJob(job);
            removed = true;
        }

        if (removed)
        {
            RaiseBackgroundJobsChanged();
        }
    }
}
