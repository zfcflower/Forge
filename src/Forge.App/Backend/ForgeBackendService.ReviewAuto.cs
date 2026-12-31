using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Logging;

namespace Forge.App.Backend;

internal sealed partial class ForgeBackendService
{
    /// <summary>
    /// Starts the host-driven re-review after a step was marked done outside a model turn (the plan panel's toggle or a
    /// retried commit). Best effort: a missing model or host leaves the plan untouched, and the review itself runs detached
    /// on the host's scheduler.
    /// </summary>
    private async Task TryTriggerAutoStepReviewFromPanelAsync(string sessionId, string stepId, CancellationToken ct)
    {
        try
        {
            var session = await _sessions.GetSessionAsync(sessionId, ct).ConfigureAwait(false);
            if (session is not { Status: SessionStatus.Active } || session.ParentSessionId is not null)
            {
                return;
            }

            if (!await StepAllowsAutoReviewAsync(sessionId, stepId, ct).ConfigureAwait(false))
            {
                return;
            }

            var workspaceDir = ResolveSessionWorkingDirectory(session);
            if (_hostBySession.TryGetValue(sessionId, out var live)
                && _rootBySession.TryGetValue(sessionId, out var existingRoot)
                && string.Equals(existingRoot.WorkingDirectory, Path.GetFullPath(workspaceDir), StringComparison.Ordinal))
            {
                if (TryLeaseSessionHost(sessionId, live) is { } held)
                {
                    using (held)
                    {
                        held.Host.RequestAutoStepReview(sessionId, workspaceDir, stepId);
                    }

                    return;
                }
            }

            var model = PickConfiguredModel(session.Model) ?? PickConfiguredModel(null);
            if (model is null)
            {
                return;
            }

            model = await ResolveTurnModelAsync(model, ct).ConfigureAwait(false);
            var gitEnabled = !await IsGeneralWorkspaceAsync(workspaceDir, ct).ConfigureAwait(false);
            var hostKey = session.Id + "|" + model.ProviderId + "|" + model.ModelId + "|" + workspaceDir;
            var replacedHost = ApplyPendingPromptReload(session.Id);
            SessionHostLease lease;
            try
            {
                lease = AcquireSessionHostLease(session.Id, hostKey, model, workspaceDir, gitEnabled);
            }
            catch
            {
                if (replacedHost is not null)
                {
                    ReleaseHostSurface(session.Id, replacedHost);
                    replacedHost.Dispose();
                }

                throw;
            }

            using (lease)
            {
                var host = lease.Host;
                CompletePromptReload(session.Id, replacedHost, host);
                var surface = SurfaceOf(host);
                if (surface is not null)
                {
                    RefreshHostForTurn(host, surface, string.Empty);
                }

                ApplyLiveAgentReview(host, gitEnabled);
                await RestoreHostSubAgentsOnceAsync(host, session.Id).WaitAsync(ct).ConfigureAwait(false);
                if (!_rootBySession.TryGetValue(session.Id, out var root))
                {
                    var modelSettings = new ModelSettings(
                        Model: model.ModelId,
                        Thinking: session.Model?.Thinking ?? ThinkingEffort.Off,
                        ProviderId: model.ProviderId);
                    var definition = ResolveTurnRootDefinition(session, workspaceDir, modelSettings, model, null, surface?.Skills);
                    root = await host.ResumeRootAsync(session.Id, workspaceDir, ct, definition).ConfigureAwait(false);
                    _rootBySession[session.Id] = root;
                }

                host.RequestAutoStepReview(sessionId, workspaceDir, stepId);
            }
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            ForgeLog.Warn("review", $"automatic re-review of step '{stepId}' could not be queued: {exception.Message}");
        }
    }

    private async Task<bool> StepAllowsAutoReviewAsync(string sessionId, string stepId, CancellationToken ct)
    {
        var items = await _todos.ListAsync(sessionId, ct).ConfigureAwait(false);
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (string.Equals(item.Id, stepId, StringComparison.Ordinal))
            {
                return item.Status == TodoStatus.Done && string.IsNullOrWhiteSpace(item.CommitError);
            }
        }

        return false;
    }
}
