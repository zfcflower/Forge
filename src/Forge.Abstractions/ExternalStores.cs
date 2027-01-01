namespace Forge.Abstractions;

/// <summary>
/// What the next process needs to continue a spawned sub-agent: its id (<c>"worker-1"</c>, the word the model resumes it by),
/// the kind it ran as, the model it started with, and when its last run ended. The session row already tells Core where and
/// whose child it is; this is the half that lived only in the scheduler's memory (forge-core "子 Agent 复用").
/// </summary>
public sealed record SubAgentState(string SessionId, string AgentId, string Kind, ModelSettings Model, DateTimeOffset? FinishedAt)
{
    /// <summary>False for a child a <c>reuse: false</c> spawn created (an automation's): it is never continued.</summary>
    public bool Reusable { get; init; } = true;

    /// <summary>
    /// The task the child last ran, so a parent that asks which children it can continue sees what each one worked on
    /// instead of only an id. Null for a row written by a build or a caller that carried none.
    /// </summary>
    public string? Task { get; init; }
}

/// <summary>One restorable child: its state, where it ran, and how deep under the root it sits (a direct child is 1).</summary>
public sealed record RestorableSubAgent(SubAgentState State, string WorkingDirectory, int Depth, string OwningSession);

/// <summary>
/// Where spawned sub-agents outlive the process that ran them. A store that does not implement it cannot restore them, which
/// is what a test store or a script host looks like.
/// </summary>
public interface ISubAgentStateStore
{
    /// <summary>Inserts or replaces one child's state; called when the child is spawned and after every run ends.</summary>
    Task SaveSubAgentStateAsync(SubAgentState state, CancellationToken ct = default);

    /// <summary>Every spawned child below <paramref name="rootSessionId"/>, the descendants of its children included.</summary>
    Task<IReadOnlyList<RestorableSubAgent>> LoadSubAgentStatesAsync(string rootSessionId, CancellationToken ct = default);

    /// <summary>
    /// The one spawned child below <paramref name="rootSessionId"/> whose agent id or child session id is
    /// <paramref name="id"/>, matched without regard to case (a model types the id), or null when the tree holds none. The
    /// single-row read behind an explicit <c>resumeId</c>: it needs the child it names, not the whole tree's rows.
    /// </summary>
    Task<RestorableSubAgent?> FindSubAgentStateAsync(
        string rootSessionId,
        string id,
        CancellationToken ct = default);
}

/// <summary>
/// One root session's ACP agent session state (<c>provider_sessions</c>): which provider served it,
/// the agent's own session id, the directory and branch it was started in, and the agent's id and version. A continuation is
/// valid only while all of them still match.
/// </summary>
public sealed record ProviderSession(
    string SessionId,
    string ProviderId,
    string AgentSessionId,
    string Cwd,
    string? Branch,
    string? AgentId,
    string? AgentVersion,
    DateTimeOffset UpdatedAt);

/// <summary>
/// Where an ACP provider remembers the agent session a root session is continuing. The table, its migration and its
/// per-session cleanup belong to <c>Forge.Core</c>; <c>Forge.Acp</c> only reads and writes one row.
/// </summary>
public interface IProviderSessionStore
{
    /// <summary>The stored state of one Forge session, or null when it has none.</summary>
    Task<ProviderSession?> GetAsync(string sessionId, CancellationToken ct = default);

    /// <summary>Inserts or replaces the session's state.</summary>
    Task SaveAsync(ProviderSession session, CancellationToken ct = default);

    /// <summary>Drops the session's state (a continuation that can no longer be used is invalidated by deleting it).</summary>
    Task DeleteAsync(string sessionId, CancellationToken ct = default);
}

/// <summary>
/// Writes the complete text of a tool result that exceeded the inline budget to a retained file and returns its absolute
/// path. The file lives outside the workspace under the app data directory and expires by retention; a failure to write is
/// reported to the caller, which still returns the bounded head+tail preview with the failure in its cut note.
/// </summary>
public interface IToolOutputStore
{
    Task<string> SaveAsync(ReadOnlyMemory<byte> content, CancellationToken ct);

    /// <summary>
    /// Reserves a fresh absolute path under the store's directory (creating the directory and sweeping expired files) for a
    /// tool that streams its complete output to disk while it runs. The file itself is created only when the stream overflows,
    /// so a small result leaves no empty file behind; the same retention sweep removes it once it expires.
    /// </summary>
    string CreatePath();
}

/// <summary>The retained path and the line count counted while the text was encoded.</summary>
public readonly record struct SavedToolOutput(string Path, int LineCount);

/// <summary>
/// Optional companion for an <see cref="IToolOutputStore"/> that can persist text without first materialising the complete
/// UTF-8 byte array in memory. Callers use <see cref="IToolOutputStore.CreatePath"/> when another store has to stream.
/// </summary>
public interface IToolOutputTextStore
{
    /// <summary>Writes <paramref name="text"/> as UTF-8 without BOM and returns the retained file and its line count.</summary>
    SavedToolOutput SaveText(string text, CancellationToken ct);
}
