using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Forge.IO.Tools;
using Forge.RunCodeHost;
using Forge.Logging;

using Forge.App.Localization;

namespace Forge.App.Backend;

/// <summary>
/// Startup continuation (<c>run_claims</c>): a durable claim whose owner process is gone is the work the previous process
/// was doing when it went away - no matter whether the app was closed or crashed. The sweep takes such a claim over
/// atomically, and resumes the work it names the way the running work would have continued: a turn gets one synthetic
/// "continue" message as its next task, a sub-agent run is handed a "continue" task through its own scheduler (so its
/// report still reaches its parent), and a background job runs the same tool arguments again.
/// <para>A claim found while its owner is still alive (another Forge instance, or a second backend of this process) is
/// left alone. A session that was archived or deleted has nothing to continue, so its claim is dropped.</para>
/// </summary>
internal sealed partial class ForgeBackendService
{
    /// <summary>How many restarts may resume the same work before the automatic continuation is given up.</summary>
    internal const int MaxRunResumeAttempts = 10;

    /// <summary>The model-visible instruction a resumed turn continues with (English like every other harness prompt).</summary>
    internal const string ResumeContinuationText =
        "The previous run was interrupted because the application closed or crashed. Continue the work from where it stopped. "
        + "Re-check what was already done before repeating any action.";

    /// <summary>
    /// Reads the durable run claims and resumes the work left unfinished. Runs on startup before the first session snapshot;
    /// a failure on one claim is logged and never stops the others.
    /// </summary>
    private async Task ResumeInterruptedRunsAsync()
    {
        IReadOnlyList<RunClaim> claims;
        try
        {
            claims = await _sessions.ListRunClaimsAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("resume", $"durable run claims could not be read on startup: {exception.Message}", exception);
            return;
        }

        foreach (var claim in claims)
        {
            try
            {
                await ResumeRunClaimAsync(claim).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn(
                    "resume",
                    $"run claim {claim.Kind} of session '{claim.Scope}' could not be resumed: {exception.Message}",
                    exception);
            }
        }
    }

    private async Task ResumeRunClaimAsync(RunClaim claim)
    {
        if (claim.Owner.IsAlive())
        {
            // The process that wrote the claim is still there: its work is running, or it is another Forge instance.
            return;
        }

        switch (claim.Kind)
        {
            case RunClaimKind.Turn:
                await ResumeTurnClaimAsync(claim).ConfigureAwait(false);
                break;
            case RunClaimKind.SubAgent:
                await ResumeSubAgentClaimAsync(claim).ConfigureAwait(false);
                break;
            case RunClaimKind.Job:
                await ResumeJobClaimAsync(claim).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>Resumes one session's interrupted turn: one synthetic "continue" message handed to the session as its next task.</summary>
    private async Task ResumeTurnClaimAsync(RunClaim claim)
    {
        var sessionId = claim.Scope;
        var session = await _sessions.GetSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
        if (session is not { Status: SessionStatus.Active })
        {
            // Archived, deleted or gone: nothing to continue, and the claim goes with the work it named.
            await _sessions.ReleaseTurnRunAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        if (HasActiveTurn(sessionId) || HasLiveWork(sessionId))
        {
            return;
        }

        if (claim.ResumeAttempts >= MaxRunResumeAttempts)
        {
            // Given up: one visible line says so, and the claim is released so a later startup does not try again.
            if (!await _sessions.TakeRunClaimAsync(claim, CancellationToken.None).ConfigureAwait(false))
            {
                return;
            }

            await AppendResumeNoticeAsync(sessionId, Loc.Instance.Format("session.resume.gaveUp", MaxRunResumeAttempts))
                .ConfigureAwait(false);
            await _sessions.ReleaseTurnRunAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        if (SessionMessagesEndpoint is not { } endpoint)
        {
            // A backend with no window has nothing that can run a turn: the claim stays for the next start that has one.
            return;
        }

        if (!await _sessions.TakeRunClaimAsync(claim, CancellationToken.None).ConfigureAwait(false))
        {
            return;
        }

        var delivered = await endpoint.DeliverReceiptAsync(
                sessionId,
                ChatMessage.Synthetic(ResumeContinuationText, source: SyntheticSources.Resume),
                fromSessionId: null)
            .ConfigureAwait(false);
        if (!delivered)
        {
            // The window did not keep the continuation at all: leave the claim for a later startup that can.
            return;
        }

        if (!HasActiveTurn(sessionId) && !endpoint.IsBusy(sessionId))
        {
            // The message was only kept in the session's history because nothing could run a turn now; the claim has
            // done its job and must not append the same continuation again on every later startup.
            await ReleaseClaimAsync(claim).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Resumes one interrupted sub-agent run: the same child conversation continues with one "continue" task through the
    /// scheduler, so the child's report still goes to its parent the way a spawn's would.
    /// </summary>
    private async Task ResumeSubAgentClaimAsync(RunClaim claim)
    {
        var childSessionId = claim.Scope;
        var child = await _sessions.GetSessionAsync(childSessionId, CancellationToken.None).ConfigureAwait(false);
        if (child is not { Status: SessionStatus.Active } || string.IsNullOrEmpty(child.ParentSessionId))
        {
            await ReleaseClaimAsync(claim).ConfigureAwait(false);
            return;
        }

        // The tree's top session owns the host whose scheduler runs the child.
        var root = await FindOwningRootAsync(child).ConfigureAwait(false);
        if (root is not { Status: SessionStatus.Active })
        {
            await ReleaseClaimAsync(claim).ConfigureAwait(false);
            return;
        }

        var childState = await _sessions.FindSubAgentStateAsync(root.Id, childSessionId, CancellationToken.None)
            .ConfigureAwait(false);
        if (childState is null)
        {
            await ReleaseClaimAsync(claim).ConfigureAwait(false);
            return;
        }

        if (string.Equals(childState.State.Kind, BuiltInAgents.Reviewer.Name, StringComparison.OrdinalIgnoreCase))
        {
            // A reviewer is a read-only one-shot child the review pipeline owns: resuming it as a bare "continue" task would
            // bypass the pipeline's report shaping and record no verdict. Close the interrupted state instead so the next
            // startup does not see it as unfinished work; the step stays unreviewed and can be reviewed again on demand.
            if (!await _sessions.TakeRunClaimAsync(claim, CancellationToken.None).ConfigureAwait(false))
            {
                return;
            }

            try
            {
                await _sessions.SaveSubAgentStateAsync(
                        new SubAgentState(
                            childSessionId,
                            childState.State.AgentId,
                            childState.State.Kind,
                            childState.State.Model,
                            DateTimeOffset.UtcNow)
                        {
                            Reusable = false,
                            Task = childState.State.Task,
                        },
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                await ReleaseClaimAsync(claim).ConfigureAwait(false);
                throw;
            }

            ForgeLog.Warn("resume", $"interrupted review '{childState.State.AgentId}' was not resumed; its step must be reviewed again");
            return;
        }

        // The report answers the parent's own agent: "root" for a direct child, the parent child's id one level down.
        var parentAgentId = "root";
        if (!string.Equals(child.ParentSessionId, root.Id, StringComparison.Ordinal))
        {
            var parentState = await _sessions.FindSubAgentStateAsync(root.Id, child.ParentSessionId, CancellationToken.None)
                .ConfigureAwait(false);
            if (parentState is null)
            {
                await ReleaseClaimAsync(claim).ConfigureAwait(false);
                return;
            }

            parentAgentId = parentState.State.AgentId;
        }

        if (claim.ResumeAttempts >= MaxRunResumeAttempts)
        {
            if (!await _sessions.TakeRunClaimAsync(claim, CancellationToken.None).ConfigureAwait(false))
            {
                return;
            }

            await AppendResumeNoticeAsync(
                    childSessionId,
                    Loc.Instance.Format("session.resume.subAgentGaveUp", MaxRunResumeAttempts, childState.State.AgentId))
                .ConfigureAwait(false);
            await ReleaseClaimAsync(claim).ConfigureAwait(false);
            return;
        }

        var acquired = await AcquireResumeHostAsync(root).ConfigureAwait(false);
        if (acquired is not { } entry)
        {
            // No configured model to build the session's host with: the claim stays for the next start that has one.
            return;
        }

        if (!await _sessions.TakeRunClaimAsync(claim, CancellationToken.None).ConfigureAwait(false))
        {
            entry.Lease?.Dispose();
            return;
        }

        var context = new ToolContext(root.Id, ResolveSessionWorkingDirectory(root))
        {
            OwnerSessionId = root.Id,
        };
        var lease = entry.Lease;
        try
        {
            var spawn = await entry.Host.SubAgents.StartBackgroundAsync(
                    childState.State.Kind,
                    ResumeContinuationText,
                    resumeId: childState.State.AgentId,
                    context,
                    NullAgentEventSink.Instance,
                    parentAgentId,
                    model: null,
                    reuse: false,
                    shapeReport: null,
                    onCompleted: () => lease?.Dispose(),
                    allowAutoReuse: false,
                    ct: CancellationToken.None)
                .ConfigureAwait(false);

            if (spawn.Refusal is { } refusal)
            {
                lease?.Dispose();
                ForgeLog.Warn("resume", $"sub-agent '{childState.State.AgentId}' was not resumed: {refusal.Text}");
                await AppendResumeNoticeAsync(
                        childSessionId,
                        Loc.Instance.Format(
                            "session.resume.subAgentGaveUp",
                            claim.ResumeAttempts + 1,
                            childState.State.AgentId))
                    .ConfigureAwait(false);
                await ReleaseClaimAsync(claim).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            lease?.Dispose();
            ForgeLog.Warn(
                "resume",
                $"sub-agent '{childState.State.AgentId}' could not be resumed: {exception.Message}",
                exception);
        }
    }

    /// <summary>
    /// Resumes one interrupted background job: the same tool runs again with the arguments and directory the job was
    /// started with, so its receipt answers the same tool call in the transcript.
    /// </summary>
    private async Task ResumeJobClaimAsync(RunClaim claim)
    {
        var records = await _sessions.ListBackgroundJobsAsync(claim.Scope, CancellationToken.None).ConfigureAwait(false);
        var record = records.FirstOrDefault(row => string.Equals(row.Id, claim.Target, StringComparison.Ordinal));
        if (record is null)
        {
            await ReleaseClaimAsync(claim).ConfigureAwait(false);
            return;
        }

        var session = await _sessions.GetSessionAsync(record.SessionId, CancellationToken.None).ConfigureAwait(false);
        var owner = await _sessions.GetSessionAsync(record.OwnerSessionId, CancellationToken.None).ConfigureAwait(false);
        if (session is not { Status: SessionStatus.Active } || owner is not { Status: SessionStatus.Active })
        {
            // The session the job belongs to is gone or archived: the row and its claim leave with it.
            await _sessions.RemoveBackgroundJobAsync(record, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(record.ArgumentsJson) || string.IsNullOrWhiteSpace(record.WorkingDirectory))
        {
            // A row written before the relaunch inputs were stored: releasing the claim leaves it to the ordinary
            // "cancelled because the app restarted" receipt the session gets when it is next opened.
            await ReleaseClaimAsync(claim).ConfigureAwait(false);
            return;
        }

        if (claim.ResumeAttempts >= MaxRunResumeAttempts)
        {
            if (!await _sessions.TakeRunClaimAsync(claim, CancellationToken.None).ConfigureAwait(false))
            {
                return;
            }

            await AppendResumeNoticeAsync(
                    record.SessionId,
                    Loc.Instance.Format("session.resume.jobGaveUp", MaxRunResumeAttempts))
                .ConfigureAwait(false);
            await _sessions.RemoveBackgroundJobAsync(record, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        var acquired = await AcquireResumeHostAsync(owner).ConfigureAwait(false);
        if (acquired is not { } entry)
        {
            return;
        }

        // The host is only needed for the call that starts the job: a running job keeps the session's host alive through
        // HasLiveWork (the tracker's outstanding job), so the lease goes back as soon as the call returns.
        try
        {
            var toolName = record.Kind == BackgroundJobKinds.Shell ? ShellTool.Name : RunCodeTool.Name;
            if (!entry.Host.Tools.TryGet(toolName, out var tool))
            {
                await ReleaseClaimAsync(claim).ConfigureAwait(false);
                return;
            }

            if (!await _sessions.TakeRunClaimAsync(claim, CancellationToken.None).ConfigureAwait(false))
            {
                return;
            }

            var before = (await _sessions.ListRunClaimsAsync(CancellationToken.None).ConfigureAwait(false))
                .Where(row => row.Kind == RunClaimKind.Job && string.Equals(row.Scope, record.OwnerSessionId, StringComparison.Ordinal))
                .Select(static row => row.Target)
                .ToHashSet(StringComparer.Ordinal);

            // The old row leaves before the tool runs, so the relaunched job's fresh row never collides with it and the old
            // claim goes with it.
            await _sessions.RemoveBackgroundJobAsync(record, CancellationToken.None).ConfigureAwait(false);
            var context = new ToolContext(record.SessionId, record.WorkingDirectory)
            {
                OwnerSessionId = record.OwnerSessionId,
                AgentId = record.AgentId,
                CallId = record.CallId,
                BackgroundJobs = _backgroundJobTracker.SinkFor(record.SessionId, record.OwnerSessionId, record.AgentId),
                Tools = entry.Host.Tools,
                ScratchDirectory = WorkspaceLayout.SessionScratchPath(record.WorkingDirectory, record.SessionId),
                ToolOutputs = _toolOutputs,
            };
            var call = new ToolCall(record.CallId ?? "resume-" + record.Id, toolName, record.ArgumentsJson);
            ToolResult result;
            try
            {
                result = await tool.InvokeAsync(call, context, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                result = new ToolResult(exception.Message, IsError: true);
            }

            if (result.IsError)
            {
                ForgeLog.Warn("resume", $"background job '{record.Id}' was not relaunched: {result.Content}");
                await AppendResumeNoticeAsync(
                        record.SessionId,
                        Loc.Instance.Format("session.resume.jobGaveUp", claim.ResumeAttempts + 1))
                    .ConfigureAwait(false);
                return;
            }

            // The relaunched job carries a fresh claim: it inherits the attempts this relaunch used, so a job that keeps
            // dying runs out of its budget the way a turn does.
            var next = (await _sessions.ListRunClaimsAsync(CancellationToken.None).ConfigureAwait(false))
                .FirstOrDefault(row => row.Kind == RunClaimKind.Job
                    && string.Equals(row.Scope, record.OwnerSessionId, StringComparison.Ordinal)
                    && !before.Contains(row.Target));
            if (next is not null)
            {
                var carried = await _sessions.SetRunClaimAttemptsAsync(
                        RunClaimKind.Job,
                        next.Scope,
                        next.Target,
                        claim.ResumeAttempts + 1,
                        CancellationToken.None)
                    .ConfigureAwait(false);
                if (!carried)
                {
                    // The relaunched row's attempt count could not be carried over: say so, or a job that dies on every launch
                    // would restart forever instead of running out of its budget.
                    ForgeLog.Warn(
                        "resume",
                        $"relaunched background job '{next.Target}' did not inherit the attempt count of '{record.Id}'");
                }
            }
        }
        finally
        {
            entry.Lease?.Dispose();
        }
    }

    /// <summary>Every durable run claim the store holds (the startup continuation's view; headless verification reads it too).</summary>
    public Task<IReadOnlyList<RunClaim>> ListRunClaimsAsync(CancellationToken ct = default) =>
        _sessions.ListRunClaimsAsync(ct);

    /// <summary>The top session of a child's tree: the session whose host owns the scheduler that ran the child.</summary>
    private async Task<SessionInfo?> FindOwningRootAsync(SessionInfo session)
    {
        var current = session;
        for (var hop = 0; hop < 64 && !string.IsNullOrEmpty(current.ParentSessionId); hop++)
        {
            var parent = await _sessions.GetSessionAsync(current.ParentSessionId, CancellationToken.None).ConfigureAwait(false);
            if (parent is null)
            {
                return null;
            }

            current = parent;
        }

        return current;
    }

    /// <summary>
    /// The host a startup resume runs through: the live one when the window already holds the session, else a freshly
    /// leased host set up the way a turn sets its own up. Null when no configured model can build one.
    /// </summary>
    private async Task<(AgentHost Host, SessionHostLease? Lease)?> AcquireResumeHostAsync(SessionInfo session)
    {
        if (_hostBySession.TryGetValue(session.Id, out var live)
            && TryLeaseSessionHost(session.Id, live) is { } held)
        {
            return (live, held);
        }

        var model = PickConfiguredModel(session.Model) ?? PickConfiguredModel(null);
        if (model is null)
        {
            return null;
        }

        model = await ResolveTurnModelAsync(model, CancellationToken.None).ConfigureAwait(false);
        var workspaceDir = ResolveSessionWorkingDirectory(session);
        var gitEnabled = !await IsGeneralWorkspaceAsync(workspaceDir, CancellationToken.None).ConfigureAwait(false);
        var hostKey = session.Id + "|" + model.ProviderId + "|" + model.ModelId + "|" + workspaceDir;
        var lease = AcquireSessionHostLease(session.Id, hostKey, model, workspaceDir, gitEnabled);
        var host = lease.Host;
        var surface = SurfaceOf(host);
        if (surface is not null)
        {
            RefreshHostForTurn(host, surface, string.Empty);
        }

        return (host, lease);
    }

    /// <summary>
    /// The model a resume runs on: the session's own when it names one, else the configured default - the same pick the
    /// automation turns make, because a resume has no model of its own to resolve.
    /// </summary>
    private ForgeConfiguredModel? PickConfiguredModel(ModelSettings? requested)
    {
        var load = ForgeProviderConfigReader.Load(_paths.SettingsPath, _paths.UserDataDirectory);
        if (requested is not null && !string.IsNullOrWhiteSpace(requested.Model))
        {
            for (var i = 0; i < load.Models.Count; i++)
            {
                var candidate = load.Models[i];
                if (!candidate.IsConfigured || !string.Equals(candidate.ModelId, requested.Model, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(requested.ProviderId) &&
                    !string.Equals(candidate.ProviderId, requested.ProviderId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return candidate;
            }

            return null;
        }

        if (load.Models.Count == 0)
        {
            return null;
        }

        if (load.DefaultModelIndex >= 0 && load.DefaultModelIndex < load.Models.Count &&
            load.Models[load.DefaultModelIndex].IsConfigured)
        {
            return load.Models[load.DefaultModelIndex];
        }

        for (var i = 0; i < load.Models.Count; i++)
        {
            if (load.Models[i].IsConfigured)
            {
                return load.Models[i];
            }
        }

        return null;
    }

    private Task ReleaseClaimAsync(RunClaim claim) =>
        _sessions.ReleaseRunClaimAsync(claim.Kind, claim.Scope, claim.Target, CancellationToken.None);

    /// <summary>Replays the durable synthetic-message outbox once the window's delivery seam is available.</summary>
    private Task FlushPendingMessageOutboxAsync() =>
        FlushPendingOutboxThroughEndpointAsync(sessionId: null, CancellationToken.None);

    private void OnSessionMessagesEndpointAttached()
    {
        var recovery = Volatile.Read(ref _startupRecovery);
        if (recovery is null)
        {
            // Startup recovery has not run yet; its own outbox replay will see this endpoint.
            return;
        }

        _ = FlushPendingOutboxAfterRecoveryAsync(recovery);
    }

    private async Task FlushPendingOutboxAfterRecoveryAsync(Task recovery)
    {
        try
        {
            await recovery.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("message-outbox", $"startup recovery failed before the outbox replay: {exception.Message}");
        }

        try
        {
            await FlushPendingMessageOutboxAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("message-outbox", $"pending messages could not be flushed after the window attached: {exception.Message}");
        }
    }

    private async Task FlushPendingOutboxThroughEndpointAsync(string? sessionId, CancellationToken ct)
    {
        if (_sessions is not ISessionMessageOutbox outbox)
        {
            return;
        }

        if (SessionMessagesEndpoint is not { } endpoint)
        {
            // Nothing can take them yet; the attach/startup flush retries once the window is available.
            return;
        }

        using var lease = await SessionMessageOutboxGate.LockAsync(outbox, ct).ConfigureAwait(false);
        IReadOnlyList<PendingSessionMessage> pending;
        try
        {
            pending = sessionId is null
                ? await outbox.ListAllPendingAsync(ct).ConfigureAwait(false)
                : await outbox.ListPendingAsync(sessionId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            ForgeLog.Warn("message-outbox", $"pending messages could not be read: {exception.Message}");
            return;
        }

        foreach (var item in pending)
        {
            try
            {
                if (SessionMessageOutboxGate.WasDelivered(outbox, item.Id))
                {
                    await SessionMessageOutboxGate.TryRemoveAsync(outbox, item.Id).ConfigureAwait(false);
                    continue;
                }

                var session = await _sessions.GetSessionAsync(item.SessionId, ct).ConfigureAwait(false);
                if (session is not { Status: SessionStatus.Active })
                {
                    await SessionMessageOutboxGate.TryRemoveAsync(outbox, item.Id, delivered: false).ConfigureAwait(false);
                    continue;
                }

                if (await endpoint.DeliverReceiptAsync(item.SessionId, item.Message, item.FromSessionId).ConfigureAwait(false))
                {
                    await SessionMessageOutboxGate.TryRemoveAsync(outbox, item.Id).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                ForgeLog.Warn("message-outbox", $"pending message '{item.Id}' of session '{item.SessionId}' could not be replayed: {exception.Message}");
            }
        }
    }

    private Task AppendResumeNoticeAsync(string sessionId, string text) =>
        _sessions.AppendAsync(
            sessionId,
            ChatMessage.Synthetic(text, source: SyntheticSources.Resume),
            null,
            CancellationToken.None);

    /// <summary>The sink a resumed child's fallback events go to: the host's session-owned seam carries what the app reads.</summary>
    private sealed class NullAgentEventSink : IAgentEventSink
    {
        public static NullAgentEventSink Instance { get; } = new();

        public void Emit(AgentEvent value)
        {
        }
    }
}
