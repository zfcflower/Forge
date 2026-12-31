using System.Runtime.CompilerServices;
using Forge.Abstractions;

namespace Forge.App.Tests;

/// <summary>A pass-through session store whose individual calls tests can observe or replace.</summary>
internal class ForwardingSessionStore(ISessionStore inner) : ISessionStore
{
    protected ISessionStore Inner { get; } = inner;

    public virtual Task<SessionInfo> CreateSessionAsync(string workspacePath, string title, CancellationToken ct) =>
        Inner.CreateSessionAsync(workspacePath, title, ct);

    public virtual Task<SessionInfo?> GetSessionAsync(string sessionId, CancellationToken ct) =>
        Inner.GetSessionAsync(sessionId, ct);

    public virtual Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(string? workspacePath, CancellationToken ct) =>
        Inner.ListSessionsAsync(workspacePath, ct);

    public virtual Task<long> AppendAsync(
        string sessionId,
        ChatMessage message,
        TokenUsage? usage,
        CancellationToken ct,
        string? modelKey = null) =>
        Inner.AppendAsync(sessionId, message, usage, ct, modelKey);

    public virtual IAsyncEnumerable<StoredMessage> ReadAsync(
        string sessionId,
        long fromSeq,
        long? toSeq,
        CancellationToken ct) =>
        Inner.ReadAsync(sessionId, fromSeq, toSeq, ct);

    public virtual Task<long> LastSeqAsync(string sessionId, CancellationToken ct) =>
        Inner.LastSeqAsync(sessionId, ct);

    public virtual Task<SessionPage> ReadTailAsync(string sessionId, long beforeSeq, int maxMessages, CancellationToken ct) =>
        Inner.ReadTailAsync(sessionId, beforeSeq, maxMessages, ct);

    public virtual Task<SessionPage> ReadTailAsync(
        string sessionId,
        long beforeSeq,
        int maxMessages,
        long? turnsAboveBeforeSeq,
        CancellationToken ct) =>
        Inner.ReadTailAsync(sessionId, beforeSeq, maxMessages, turnsAboveBeforeSeq, ct);

    public virtual Task<long> AppendCompactionAsync(string sessionId, CompactionRecord record, CancellationToken ct) =>
        Inner.AppendCompactionAsync(sessionId, record, ct);

    public virtual Task UpdateCompactionAsync(CompactionRecord record, CancellationToken ct) =>
        Inner.UpdateCompactionAsync(record, ct);

    public virtual Task<long> MoveCompactionAsync(string sessionId, long fromSeq, CompactionRecord record, CancellationToken ct) =>
        Inner.MoveCompactionAsync(sessionId, fromSeq, record, ct);

    public virtual Task<IReadOnlyList<CompactionRecord>> GetCompactionsAsync(string sessionId, CancellationToken ct) =>
        Inner.GetCompactionsAsync(sessionId, ct);

    public virtual Task<IReadOnlyList<CompactionRecord>> GetCompactionsAsync(
        string sessionId,
        long fromSeq,
        long beforeSeq,
        CancellationToken ct) =>
        Inner.GetCompactionsAsync(sessionId, fromSeq, beforeSeq, ct);

    public virtual Task<CompactionRecord?> GetLatestCompletedCompactionAsync(string sessionId, CancellationToken ct) =>
        Inner.GetLatestCompletedCompactionAsync(sessionId, ct);

    public virtual Task<CompactionRecord?> FindCompactionByInputIdAsync(string inputId, CancellationToken ct) =>
        Inner.FindCompactionByInputIdAsync(inputId, ct);

    public virtual Task<IReadOnlyList<ToolCallCount>> ToolCallsAsync(string sessionId, CancellationToken ct) =>
        Inner.ToolCallsAsync(sessionId, ct);

    public virtual Task RecordToolCallsAsync(string sessionId, string toolName, int calls, CancellationToken ct) =>
        Inner.RecordToolCallsAsync(sessionId, toolName, calls, ct);

    public virtual Task ClaimTurnRunAsync(string sessionId, CancellationToken ct = default) =>
        Inner.ClaimTurnRunAsync(sessionId, ct);

    public virtual Task ReleaseTurnRunAsync(string sessionId, CancellationToken ct = default) =>
        Inner.ReleaseTurnRunAsync(sessionId, ct);

    public virtual Task ReleaseRunClaimAsync(RunClaimKind kind, string scope, string target, CancellationToken ct = default) =>
        Inner.ReleaseRunClaimAsync(kind, scope, target, ct);

    public virtual Task<bool> SetRunClaimAttemptsAsync(
        RunClaimKind kind,
        string scope,
        string target,
        int attempts,
        CancellationToken ct = default) =>
        Inner.SetRunClaimAttemptsAsync(kind, scope, target, attempts, ct);

    public virtual Task<IReadOnlyList<RunClaim>> ListRunClaimsAsync(CancellationToken ct = default) =>
        Inner.ListRunClaimsAsync(ct);

    public virtual Task<bool> TakeRunClaimAsync(RunClaim claim, CancellationToken ct = default) =>
        Inner.TakeRunClaimAsync(claim, ct);
}

/// <summary>Counts the reads a caller makes and can fail full-history reads, to prove a path is bounded.</summary>
internal sealed class ProbeSessionStore(ISessionStore inner) : ForwardingSessionStore(inner)
{
    public int TailReads { get; private set; }

    public int FullMessageReads { get; private set; }

    public int FullCompactionReads { get; private set; }

    public override async IAsyncEnumerable<StoredMessage> ReadAsync(
        string sessionId,
        long fromSeq,
        long? toSeq,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (fromSeq <= 1 && toSeq is null)
        {
            FullMessageReads++;
        }

        await foreach (var message in base.ReadAsync(sessionId, fromSeq, toSeq, ct).ConfigureAwait(false))
        {
            yield return message;
        }
    }

    public override Task<SessionPage> ReadTailAsync(string sessionId, long beforeSeq, int maxMessages, CancellationToken ct)
    {
        TailReads++;
        return base.ReadTailAsync(sessionId, beforeSeq, maxMessages, ct);
    }

    public override Task<SessionPage> ReadTailAsync(
        string sessionId,
        long beforeSeq,
        int maxMessages,
        long? turnsAboveBeforeSeq,
        CancellationToken ct)
    {
        TailReads++;
        return base.ReadTailAsync(sessionId, beforeSeq, maxMessages, turnsAboveBeforeSeq, ct);
    }

    public override Task<IReadOnlyList<CompactionRecord>> GetCompactionsAsync(string sessionId, CancellationToken ct)
    {
        FullCompactionReads++;
        return base.GetCompactionsAsync(sessionId, ct);
    }
}
