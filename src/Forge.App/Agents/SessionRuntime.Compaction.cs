using System.Diagnostics;
using System.Globalization;
using Forge.Abstractions;
using Forge.Logging;
using Forge.App.Approval;
using Forge.App.Git;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Prompts.Templates;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Forge.Acp;
using Forge.IO;
using Forge.Mcp;
using Forge.RunCodeHost;
using Forge.Workspace;
using Forge.App.Logging;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.Verification;
using ZLogger;

namespace Forge.App.Agents;

internal sealed partial class SessionRuntime
{
    // --- compaction ---
    private bool rootIsCompacting;

    /// <summary>True while a runtime-admitted compaction (manual UI or local API, pending or draining) has not settled.</summary>
    public bool IsCompacting
    {
        get
        {
            lock (gate)
            {
                return compactionOperations.Count > 0;
            }
        }
    }

    /// <summary>Raised (on any thread) when a compaction operation starts or settles.</summary>
    public event Action? CompactionChanged;

    private CompactionOperation BeginCompaction(CancellationToken caller)
    {
        CompactionOperation operation;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            operation = new CompactionOperation(this, caller);
            compactionOperations.Add(operation);
        }

        CompactionChanged?.Invoke();
        return operation;
    }

    private void EndCompaction(CompactionOperation operation)
    {
        bool removed;
        lock (gate)
        {
            removed = compactionOperations.Remove(operation);
        }

        if (removed)
        {
            CompactionChanged?.Invoke();
        }
    }

    /// <summary>Cancels every active runtime-admitted compaction (the tab's Stop button); each settles as interrupted.</summary>
    public void CancelCompaction()
    {
        CompactionOperation[] active;
        lock (gate)
        {
            active = [.. compactionOperations];
        }

        foreach (var operation in active)
        {
            operation.Cancel();
        }
    }

    private sealed class CompactionOperation(SessionRuntime owner, CancellationToken caller) : IDisposable
    {
        private readonly CancellationTokenSource cancellation = caller.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(caller)
            : new CancellationTokenSource();
        private int disposed;

        public SessionRuntime Owner => owner;

        public CancellationToken Token => cancellation.Token;

        public void Cancel()
        {
            try
            {
                cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The request settled and disposed its cancellation before this late Stop reached it.
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            cancellation.Dispose();
        }
    }

    /// <summary>
    /// Admits one idempotent manual compaction request for the session's root agent (the HTTP compact endpoint and
    /// callers that want the queued item before it finishes). The request runs between steps of a running turn, or
    /// immediately on the idle loop drain. The operation stays marked compacting until its completion settles; the
    /// admission itself never takes <c>activeRoot</c> so a request during a running turn returns without waiting for
    /// that turn to end.
    /// </summary>
    public async Task<ManualCompactionRequest> RequestCompactionAsync(
        string? inputId,
        string? delivery,
        Action<AgentEvent>? sink,
        CancellationToken ct)
    {
        var operation = BeginCompaction(ct);
        try
        {
            var token = operation.Token;
            var (agentHost, agent) = await Task.Run(() => ResolveAsync(), token).ConfigureAwait(false);
            IAgentEventSink forwarding = sink is null ? NullAgentEventSink.Instance : new ForwardingSink(sink);
            var request = await agentHost.RequestCompactionAsync(agent, forwarding, inputId, delivery, token).ConfigureAwait(false);
            if (request.Completion.IsCompleted)
            {
                EndCompaction(operation);
                operation.Dispose();
                return request;
            }

            _ = request.Completion.ContinueWith(
                static (_, state) =>
                {
                    var finished = (CompactionOperation)state!;
                    finished.Owner.EndCompaction(finished);
                    finished.Dispose();
                },
                operation,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return request;
        }
        catch
        {
            EndCompaction(operation);
            operation.Dispose();
            throw;
        }
    }

    private sealed class NullAgentEventSink : IAgentEventSink
    {
        public static readonly NullAgentEventSink Instance = new();

        public void Emit(AgentEvent value)
        {
        }
    }

    /// <summary>
    /// Manual compaction of the root context (<c>/compact</c>, the context gauge): ignores the ceiling and the
    /// automatic-compaction switch and summarizes the stored context into a checkpoint. Returns null when nothing was
    /// compacted. During a running turn the request is queued into the loop and runs between model steps; otherwise it
    /// waits for the root slot and runs immediately. Throws <see cref="ObjectDisposedException"/>, cancellation, or
    /// <see cref="CompactionFailedException"/> when no usable summary came back. The operation stays marked compacting
    /// until its completion settles, including while queued behind a running turn.
    /// </summary>
    public async Task<CompactionResult?> CompactNowAsync(Action<AgentEvent> sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sink);
        var operation = BeginCompaction(ct);
        try
        {
            var token = operation.Token;
            var (agentHost, agent) = await Task.Run(() => ResolveAsync(), token).ConfigureAwait(false);
            IAgentEventSink forwarding = new ForwardingSink(sink);
            bool turnActive;
            lock (gate)
            {
                turnActive = activeRoot is not null && !rootIsCompacting;
            }

            if (turnActive)
            {
                var request = await agentHost
                    .RequestCompactionAsync(agent, forwarding, inputId: null, delivery: "steer", token)
                    .ConfigureAwait(false);
                return await AwaitCompactionAsync(request).ConfigureAwait(false);
            }

            await AcquireActiveRootAsync(agent, token).ConfigureAwait(false);
            lock (gate)
            {
                rootIsCompacting = true;
            }

            try
            {
                var request = await agentHost
                    .RequestCompactionAsync(agent, forwarding, inputId: null, delivery: "steer", token)
                    .ConfigureAwait(false);
                return await AwaitCompactionAsync(request).ConfigureAwait(false);
            }
            finally
            {
                lock (gate)
                {
                    rootIsCompacting = false;
                }

                ReleaseActiveRoot(agent);
            }
        }
        finally
        {
            EndCompaction(operation);
            operation.Dispose();
        }
    }

    private static async Task<CompactionResult?> AwaitCompactionAsync(ManualCompactionRequest request)
    {
        // Wait for the request's own settlement instead of racing the caller token: the pending compaction is bound to that
        // token, so cancellation settles it as interrupted (the durable row and the failed/interrupted event included).
        var outcome = await request.Completion.ConfigureAwait(false);
        if (outcome.Status == CompactionStatus.Failed)
        {
            throw new CompactionFailedException(outcome.Error ?? "Compaction failed", errorType: outcome.ErrorType);
        }

        return outcome.Result;
    }
    // --- end compaction ---
}
