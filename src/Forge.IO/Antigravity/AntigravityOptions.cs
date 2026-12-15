using Forge.Abstractions;

namespace Forge.IO.Antigravity;

/// <summary>
/// What the Antigravity channel needs to run: the executable, the client identity it gives in <c>initialize</c>, and the two
/// bounds. Model and thinking defaults are not here: they are read from the settings on every call, so a change reaches the
/// next delegation without rebuilding a host.
/// </summary>
public sealed record AntigravityOptions
{
    public required string Executable { get; init; }

    /// <summary>The Forge version sent as <c>clientInfo.version</c> in <c>initialize</c>.</summary>
    public required string ClientVersion { get; init; }

    /// <summary>
    /// How long one delegated task may run before it is cancelled and its process tree is killed. The turn has no other
    /// bound: a task may build, test and iterate, so the cap is measured in tens of minutes rather than <c>shell</c>'s.
    /// </summary>
    public TimeSpan TurnTimeout { get; init; } = TimeSpan.FromMinutes(60);

    /// <summary>How long <c>agy usage</c> may take before its reading is given up (it is a network call, about six seconds).</summary>
    public TimeSpan QuotaTimeout { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// How long a cancelled turn has to answer after <c>session/cancel</c> before its process tree is killed. An agent that
    /// keeps working on a turn nobody waits for is the one thing this bound exists for; ten seconds is far more than agy
    /// takes to answer a cancel it honours.
    /// </summary>
    public TimeSpan CancelGrace { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>One delegated task as the model asked for it.</summary>
/// <param name="Task">The self-contained instructions Antigravity runs.</param>
/// <param name="Model">A model value the agent lists, or a combined id; null for the settings' default.</param>
/// <param name="Thinking">A thinking level, when the chosen model offers one; null to keep the model's own.</param>
/// <param name="Fresh">Start a new Antigravity conversation instead of continuing this session's.</param>
public sealed record AntigravityRunRequest(string Task, string? Model, string? Thinking, bool Fresh);

/// <summary>
/// One action Antigravity asked to be allowed (a <c>session/request_permission</c>): what it wants to do, in its own words,
/// with the arguments it would run and the workspace boundary those arguments were judged against.
/// </summary>
/// <param name="Name">The agent's tool name, such as <c>write_file</c> or <c>run_command</c>.</param>
/// <param name="Title">What the agent calls the action, shown on the card.</param>
/// <param name="Kind">The ACP kind: <c>edit</c>, <c>execute</c>, <c>read</c>, …</param>
/// <param name="ArgsJson">The action's arguments as JSON; the card and the directory rules read it.</param>
/// <param name="Scope">Whether the action's named places stay inside the workspace.</param>
public sealed record AntigravityPermissionRequest(
    string Name,
    string Title,
    string Kind,
    string ArgsJson,
    ToolCallScope Scope)
{
    /// <summary>The side effect the approval policy judges: an execution or a write, never a read (reads never ask).</summary>
    public ToolSideEffect SideEffect => string.Equals(Kind, "execute", StringComparison.Ordinal)
        ? ToolSideEffect.Execute
        : ToolSideEffect.Write;
}

/// <summary>The token usage one delegated turn reported; zeroes when the agent reported none.</summary>
public sealed record AntigravityTurnUsage(
    long InputTokens,
    long OutputTokens,
    long ThinkingTokens,
    long CachedReadTokens)
{
    public long TotalTokens => InputTokens + OutputTokens + ThinkingTokens;
}

/// <summary>What one delegated task produced.</summary>
public sealed record AntigravityRunResult(
    string Text,
    string StopReason,
    string Model,
    string? Thinking,
    AntigravityTurnUsage Usage,
    int Denied,
    TimeSpan Elapsed);

/// <summary>
/// A caller's model or thinking value is not one this session offers, or the agent refused it. The message lists what the
/// session does offer, so the model can correct itself the same way it does after a refused <c>spawn_agent</c> model.
/// </summary>
public sealed class AntigravityRefusalException(string message) : Exception(message);
