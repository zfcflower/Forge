using System.Diagnostics;
using System.Globalization;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Forge.Logging;

namespace Forge.Core.Agents;

public sealed partial class SubAgentScheduler
{
    /// <summary>
    /// Loads the stored sub-agent bookkeeping without rebuilding any child history: id counters move past every stored
    /// id and eligible finished children get their finished markers, while instances are rebuilt only when a spawn or
    /// resume actually picks one (see <see cref="RestoreAutoCandidateAsync"/> / <see cref="RestoreInstanceAsync"/>).
    /// </summary>
    public async Task RestoreIndexAsync(string rootSessionId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootSessionId);
        if (stateStore is null || store is null)
        {
            return;
        }

        IReadOnlyList<RestorableSubAgent> restorable;
        try
        {
            restorable = await stateStore.LoadSubAgentStatesAsync(rootSessionId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ForgeLog.Warn("sub-agent", $"sub-agent state could not be read: {exception.Message}");
            return;
        }

        var now = options.SubAgentReuseClock.GetUtcNow();
        lock (gate)
        {
            foreach (var candidate in restorable)
            {
                var state = candidate.State;
                if (!string.IsNullOrWhiteSpace(state.AgentId))
                {
                    BumpCounterLocked(state.Kind, state.AgentId);
                }

                if (!state.Reusable
                    || state.FinishedAt is not { } finishedAt
                    || finishedAt > now
                    || now - finishedAt > options.SubAgentReuseWindow)
                {
                    continue;
                }

                finished[state.AgentId] = candidate.OwningSession;
                finished[state.SessionId] = candidate.OwningSession;
            }
        }
    }

    /// <summary>
    /// Rebuilds the children a previous process left continuable: the same agent id and conversation, the model the child
    /// started with, and a window counted from the run end the store recorded. Only what
    /// <see cref="AgentOptions.SubAgentReuseWindow"/> still covers is restored; a kind that no longer exists, a child marked
    /// not reusable, and an id this scheduler already holds are skipped. Per owning session only the
    /// <see cref="AgentOptions.SubAgentIdleLimit"/> most recently finished children are rebuilt into the in-memory roster:
    /// the remaining rows keep their stored reuse state and are rebuilt on demand when a spawn or a resume picks them.
    /// Nothing is announced here: the app places its rows from the store itself, and a run announces itself when it starts.
    /// </summary>
    public async Task RestoreAsync(string rootSessionId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootSessionId);
        if (stateStore is null || store is null)
        {
            return;
        }

        IReadOnlyList<RestorableSubAgent> restorable;
        try
        {
            restorable = await stateStore.LoadSubAgentStatesAsync(rootSessionId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ForgeLog.Warn("sub-agent", $"sub-agent state could not be read: {exception.Message}");
            return;
        }

        var now = options.SubAgentReuseClock.GetUtcNow();
        var eligible = new List<(RestorableSubAgent Candidate, DateTimeOffset FinishedAt)>();
        foreach (var candidate in restorable)
        {
            var state = candidate.State;
            if (!string.IsNullOrWhiteSpace(state.AgentId))
            {
                // Every stored id still moves the counter, including a child whose previous run is unfinished in another
                // host: a new host of this session must never mint the same agent id while that run is still alive.
                lock (gate)
                {
                    BumpCounterLocked(state.Kind, state.AgentId);
                }
            }

            if (!state.Reusable
                || state.FinishedAt is not { } finishedAt
                || finishedAt > now
                || now - finishedAt > options.SubAgentReuseWindow)
            {
                continue;
            }

            eligible.Add((candidate, finishedAt));
        }

        if (eligible.Count == 0)
        {
            return;
        }

        eligible.Sort(static (left, right) => right.FinishedAt.CompareTo(left.FinishedAt));
        var loadedBySession = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (candidate, finishedAt) in eligible)
        {
            var state = candidate.State;
            lock (gate)
            {
                if (instances.ContainsKey(state.AgentId))
                {
                    continue;
                }

                if (loadedBySession.GetValueOrDefault(candidate.OwningSession) >= options.SubAgentIdleLimit)
                {
                    // Beyond the idle cap for this owning session: the row stays reusable in the store and is rebuilt
                    // lazily when a spawn or an explicit resume picks it. Seed the finished marker a restored child gets,
                    // so control calls still answer AlreadyFinished for its own tree.
                    finished[state.AgentId] = candidate.OwningSession;
                    finished[state.SessionId] = candidate.OwningSession;
                    BumpCounterLocked(state.Kind, state.AgentId);
                    continue;
                }
            }

            var instance = await BuildRestoredInstanceAsync(candidate, ct).ConfigureAwait(false);
            if (instance is null)
            {
                continue;
            }

            lock (gate)
            {
                if (!instances.TryAdd(state.AgentId, instance))
                {
                    continue;
                }

                loadedBySession[candidate.OwningSession] = loadedBySession.GetValueOrDefault(candidate.OwningSession) + 1;
                lastFinishedAt[state.AgentId] = finishedAt;
                if (state.Task is { Length: > 0 } task)
                {
                    lastTask[state.AgentId] = task;
                }

                // A restored child has not run in this process, so Detach never wrote its finished entry: seed it here the
                // way Detach would, so its own tree keeps hearing AlreadyFinished (and everyone else keeps hearing unknown)
                // before and after the idle instance is evicted again.
                finished[instance.Id] = instance.OwningSession;
                finished[instance.SessionId] = instance.OwningSession;
                BumpCounterLocked(instance.Definition.Name, state.AgentId);
            }
        }
    }

    /// <summary>
    /// Resolves the child <paramref name="resumeId"/> names and takes its run gate. The roster is consulted first; a child
    /// it no longer holds - its reuse window closed, memory pressure dropped its history, a restart never restored it - is
    /// rebuilt from the store, which is what an id its parent names still continues. Resolution, ownership, kind and
    /// <see cref="AgentInstance.TryAcquire"/> are decided under one gate, so a concurrent prune or memory trim cannot drop
    /// the instance between the lookup and its run gate; a rebuilt instance is re-checked against the roster for the same
    /// reason and read again if it was trimmed while its history was loading.
    /// </summary>
    private async Task<(AgentInstance? Instance, SubAgentOutcome? Refusal, bool Restored)> AcquireResumeAsync(
        string resumeId,
        string owningSession,
        string kind,
        CancellationToken ct)
    {
        AgentInstance? existing = null;
        var restores = 0;
        var rebuilt = false;
        while (true)
        {
            AgentInstance? acquired = null;
            SubAgentOutcome? refusal = null;
            lock (gate)
            {
                if (existing is null)
                {
                    if (restores == 0)
                    {
                        PruneExpiredModelSubAgentsLocked(options.SubAgentReuseClock.GetUtcNow());
                        if (TryResolveResumeInstanceLocked(resumeId, out var held))
                        {
                            existing = held;
                        }
                    }
                }
                else if (!instances.TryGetValue(existing.Id, out var current) || !ReferenceEquals(current, existing))
                {
                    // Trimmed while its history was loading: a run gate is taken on a roster entry, not on a reference.
                    existing = null;
                }

                if (existing is not null)
                {
                    refusal = ResumeRefusal(resumeId, existing, owningSession, kind);
                    if (refusal is null)
                    {
                        if (existing.TryAcquire())
                        {
                            acquired = existing;
                        }
                        else
                        {
                            refusal = new SubAgentOutcome(resumeId, $"Sub-agent '{resumeId}' is still running.", IsError: true);
                        }
                    }
                }
            }

            if (refusal is not null)
            {
                return (null, refusal, rebuilt);
            }

            if (acquired is not null)
            {
                return (acquired, null, rebuilt);
            }

            if (restores >= 2)
            {
                // The roster keeps dropping it (memory pressure running hot): stop here rather than spin on the store.
                break;
            }

            restores++;
            var restored = await RestoreInstanceAsync(owningSession, resumeId, kind, ct).ConfigureAwait(false);
            if (restored.Refusal is not null)
            {
                return (null, restored.Refusal, rebuilt);
            }

            if (restored.Instance is null)
            {
                break;
            }

            existing = restored.Instance;
            rebuilt = true;
        }

        return (null, new SubAgentOutcome(resumeId, $"No sub-agent with id '{resumeId}' exists.", IsError: true), rebuilt);
    }

    /// <summary>The refusals a resolved resume answers before its run gate is taken; null when the child may be run.</summary>
    private static SubAgentOutcome? ResumeRefusal(string resumeId, AgentInstance existing, string owningSession, string kind)
    {
        if (!string.Equals(existing.OwningSession, owningSession, StringComparison.Ordinal))
        {
            return new SubAgentOutcome(resumeId, $"No sub-agent with id '{resumeId}' exists.", IsError: true);
        }

        if (!string.Equals(existing.Definition.Name, kind, StringComparison.OrdinalIgnoreCase))
        {
            return new SubAgentOutcome(
                resumeId,
                $"Sub-agent '{resumeId}' is a {existing.Definition.Name}, not a {kind}.",
                IsError: true);
        }

        return null;
    }

    /// <summary>
    /// Rebuilds one child by id from the store when the roster no longer holds it - its reuse window closed, memory pressure
    /// dropped its history, or a restart never restored it - so a <c>resumeId</c> its parent names still continues that
    /// conversation. Only a child of <paramref name="owningSession"/>'s tree resolves, and the stored row decides the model
    /// the way a restart restores it. A row of another kind than <paramref name="kind"/> answers as the roster does, without
    /// the history being read for a restore that is refused anyway. Null instance with no refusal means no such child - an
    /// id nobody stored, a row with nothing to read back, or an id another conversation already holds.
    /// </summary>
    private async Task<(AgentInstance? Instance, SubAgentOutcome? Refusal)> RestoreInstanceAsync(
        string owningSession,
        string id,
        string kind,
        CancellationToken ct)
    {
        if (stateStore is null || string.IsNullOrWhiteSpace(owningSession))
        {
            return (null, null);
        }

        RestorableSubAgent? candidate;
        try
        {
            candidate = await stateStore.FindSubAgentStateAsync(owningSession, id, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ForgeLog.Warn("sub-agent", $"sub-agent state could not be read: {exception.Message}");
            return (null, null);
        }

        if (candidate is null)
        {
            return (null, null);
        }

        var state = candidate.State;
        if (!Catalog.TryGet(state.Kind, out var stored))
        {
            return (null, null);
        }

        if (!string.Equals(stored.Name, kind, StringComparison.OrdinalIgnoreCase))
        {
            return (null, new SubAgentOutcome(id, $"Sub-agent '{id}' is a {stored.Name}, not a {kind}.", IsError: true));
        }

        var instance = await BuildRestoredInstanceAsync(candidate, ct).ConfigureAwait(false);
        if (instance is null)
        {
            return (null, null);
        }

        lock (gate)
        {
            if (instances.TryGetValue(state.AgentId, out var present))
            {
                // Another resume won the race, or a fresh child took the id while this row was being read. Only the
                // conversation the row names may answer for that id: continuing anything else would silently drop it.
                if (!string.Equals(present.SessionId, state.SessionId, StringComparison.Ordinal))
                {
                    return (null, null);
                }

                Account(state, present);
                return (present, null);
            }

            instances[state.AgentId] = instance;
            Account(state, instance);
        }

        return (instance, null);
    }

    /// <summary>
    /// Brings a restored instance's scheduling state in line with its stored row: the row's own end decides what a later
    /// plain spawn may pick up - a child a <c>reuse: false</c> spawn created stays out of the automatic pick, one the store
    /// marks reusable keeps its place in it - and the id counter moves past the restored id. Called under
    /// <see cref="gate"/>.
    /// </summary>
    private void Account(SubAgentState state, AgentInstance instance)
    {
        if (state.FinishedAt is { } finishedAt)
        {
            lastFinishedAt.TryAdd(state.AgentId, finishedAt);
            // The stored row says this child ended, and nothing in this process wrote that end into the finished table:
            // seed it the way Detach would, so the model's own tree hears AlreadyFinished for it too.
            finished[instance.Id] = instance.OwningSession;
            finished[instance.SessionId] = instance.OwningSession;
        }

        if (state.Task is { Length: > 0 } task)
        {
            lastTask[state.AgentId] = task;
        }

        if (!state.Reusable)
        {
            notReusable.Add(state.AgentId);
        }

        BumpCounterLocked(instance.Definition.Name, state.AgentId);
    }

    /// <summary>
    /// Builds one child from its stored state: the model it started with, the directory and depth it ran at, and the
    /// conversation the store kept. Null when there is nothing to continue - a kind the catalog no longer carries with
    /// tools.
    /// </summary>
    private async Task<AgentInstance?> BuildRestoredInstanceAsync(
        RestorableSubAgent candidate,
        CancellationToken ct)
    {
        if (store is not { } sessionStore)
        {
            return null;
        }

        var state = candidate.State;
        if (!Catalog.TryGet(state.Kind, out var definition))
        {
            return null;
        }

        definition = definition with { Model = state.Model };
        try
        {
            var instance = new AgentInstance(
                state.AgentId,
                definition,
                state.SessionId,
                Path.GetFullPath(candidate.WorkingDirectory),
                candidate.Depth,
                composer.Compose(new PromptInput(layers, definition.Prompt, PromptProfile(definition, candidate.Depth))))
            {
                OwningSession = candidate.OwningSession,
            };
            var loaded = await SessionHistory.LoadForResumeAsync(
                    sessionStore,
                    state.SessionId,
                    definition.Model,
                    ct,
                    options.CredentialId?.Invoke(definition.Model))
                .ConfigureAwait(false);

            instance.ReplaceHistory(loaded.History, loaded.State);
            instance.CompactionsSettled = loaded.CompactionsSettled;
            return instance;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ForgeLog.Warn("sub-agent", $"sub-agent '{state.AgentId}' was not restored: {exception.Message}");
            return null;
        }
    }


    /// <summary>
    /// Moves the id counter past a restored id, so the next spawn of that kind cannot hand out a number a living child still
    /// holds. Called under <see cref="gate"/>.
    /// </summary>
    private void BumpCounterLocked(string kind, string agentId)
    {
        var prefix = Identifier(kind);
        if (!agentId.StartsWith(prefix + "-", StringComparison.Ordinal)
            || !int.TryParse(agentId.AsSpan(prefix.Length + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            return;
        }

        if (number > counters.GetValueOrDefault(prefix))
        {
            counters[prefix] = number;
        }
    }

    private static string Identifier(string kind)
    {
        var builder = new StringBuilder(kind.Length);
        foreach (var ch in kind)
        {
            builder.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-');
        }

        return builder.Length == 0 ? "agent" : builder.ToString();
    }
}
