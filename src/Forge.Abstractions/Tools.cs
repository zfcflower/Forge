namespace Forge.Abstractions;

public enum ToolSideEffect { ReadOnly, Write, Execute }

/// <summary>
/// Who owns the execution of a tool call. <see cref="Agent"/> is a call Forge's own loop runs: it looks the tool up in the
/// registry, evaluates the approval policy and invokes it. <see cref="ProviderOwned"/> is a call a loop-owning provider
/// (ACP) reported from its own agent: the registry and the policy are not consulted by the loop, the external tool bridge
/// waits for the result the agent reports, and the source-keyed rules (directory grants, approval, tree snapshot) read
/// this marker rather than the tool's name - an ACP agent's tool names are its own.
/// </summary>
public enum ToolCallSource { Agent, ProviderOwned }

public sealed record ToolCall(string Id, string Name, string ArgumentsJson)
{
    /// <summary>Who owns this call's execution; <see cref="ToolCallSource.Agent"/> unless a loop-owning provider made it.</summary>
    public ToolCallSource Source { get; init; }

    /// <summary>Optional provider-reported tool action kind (e.g. ACP <c>read</c>, <c>search</c>, <c>edit</c>, <c>delete</c>, <c>execute</c>, <c>fetch</c>).</summary>
    public string? ToolKind { get; init; }
}

/// <summary>
/// What a tool returns: text, images and files in order. A text-only tool writes <c>new ToolResult("text")</c>; <see cref="Content"/> is
/// the flattened text for every consumer that reads text (an image shows as its placeholder, never as base64). Only
/// <see cref="TextBlock"/>, <see cref="ImageBlock"/> and <see cref="FileBlock"/> are allowed in <paramref name="Blocks"/>, and the list is treated as immutable once passed in.
/// </summary>
public sealed record ToolResult(IReadOnlyList<ContentBlock> Blocks, bool IsError = false)
{
    public ToolResult(string Content, bool IsError = false)
        : this([new TextBlock(Content)], IsError)
    {
    }

    private readonly IReadOnlyList<ContentBlock> blocks = ToolResultBlocks.Validate(Blocks);

    /// <summary>Text, image and file blocks only; a <c>with</c> expression is validated too.</summary>
    public IReadOnlyList<ContentBlock> Blocks
    {
        get => blocks;
        init => blocks = ToolResultBlocks.Validate(value);
    }

    /// <summary>The flattened text of <see cref="Blocks"/>; see <see cref="ToolResultBlocks.Flatten"/>.</summary>
    public string Content => ToolResultBlocks.Flatten(Blocks);

    /// <summary>The tool's own words, without a placeholder for its images; see <see cref="ToolResultBlocks.TextOnly"/>.</summary>
    public string Text => ToolResultBlocks.TextOnly(Blocks);

    /// <summary>
    /// Harness-written notes about the call itself - a script's call ledger, the files a command changed - carried outside the
    /// tool's text so the loop's spill leaves them whole: they describe what happened, which a preview cut may not drop. The
    /// loop appends them after the tool's own text (and after a spill receipt); null when the harness has nothing to add.
    /// </summary>
    public string? Footer { get; init; }

    public bool SelfBounded { get; init; }

    /// <summary>Whether the result carries a picture, without building a list of them.</summary>
    public bool HasImages => ToolResultBlocks.HasImage(Blocks);

    /// <summary>
    /// Active execution time reported by tools whose wall clock includes user waiting time (such as <c>ask_user_question</c>).
    /// Null for ordinary tools, whose duration is measured from start to finish events.
    /// </summary>
    public TimeSpan? RunElapsed { get; init; }

    /// <summary>
    /// True when this result ends the turn instead of asking the model to continue: a question deferred because the user
    /// replied in chat, or abandoned by a stopped run. The loop persists the result and stops before the next model request.
    /// </summary>
    public bool TerminateTurn { get; init; }

    public bool Equals(ToolResult? other) =>
        other is not null
        && IsError == other.IsError
        && SelfBounded == other.SelfBounded
        && TerminateTurn == other.TerminateTurn
        && RunElapsed == other.RunElapsed
        && string.Equals(Footer, other.Footer, StringComparison.Ordinal)
        && ToolResultBlocks.SequenceEqual(Blocks, other.Blocks);

    public override int GetHashCode() =>
        HashCode.Combine(IsError, SelfBounded, TerminateTurn, RunElapsed, Footer, ToolResultBlocks.Hash(Blocks));
}

/// <summary>Execution context handed to every tool; the workspace root bounds file access.</summary>
public sealed record ToolContext(string SessionId, string WorkingDirectory, int AgentDepth = 0)
{
    /// <summary>The main session whose tab owns this agent tree, when different from <see cref="SessionId"/>.</summary>
    public string? OwnerSessionId { get; init; }

    /// <summary>
    /// The session that owns this agent tree: <see cref="OwnerSessionId"/> when set, else <see cref="SessionId"/>. A
    /// sub-agent's own <see cref="SessionId"/> is its child session, which the app's session-scoped state (policy, approval
    /// handler, tool host) is never registered under - code that hands the session to the app asks for this.
    /// </summary>
    public string ResolvedOwnerSessionId => string.IsNullOrEmpty(OwnerSessionId) ? SessionId : OwnerSessionId;

    /// <summary>Starts a background tool job; null where background work is unavailable (e.g. nested script calls).</summary>
    public IBackgroundJobSink? BackgroundJobs { get; init; }

    /// <summary>The calling agent instance's id; null when the caller is not an agent loop (a script, a plugin bridge).</summary>
    public string? AgentId { get; init; }

    /// <summary>The provider's id for this tool call; used to bind background job events to the transcript's tool step.</summary>
    public string? CallId { get; init; }

    /// <summary>The calling agent's display name (its definition name, e.g. "main", "scout"); null like <see cref="AgentId"/>.</summary>
    public string? AgentName { get; init; }

    /// <summary>
    /// The seq the store gave the assistant message that carries this call; 0 when there is none (a host without a store, or a
    /// call a seam drives directly, with no message of its own). A tool that leaves a later reader something to look up - the
    /// dispatch a receipt answers, say - records this seq and prints the <c>session_read</c> call it feeds, so the reader gets the
    /// whole message back instead of a shortened copy of it.
    /// </summary>
    public long MessageSeq { get; init; }

    /// <summary>
    /// Where a long-running tool reports what it is doing: each call carries the <em>latest tail</em> of its live output (a
    /// snapshot, not a delta, so a listener may drop calls without losing state). Bounded by the producer, throttled by the
    /// producer, callable from any thread. Null when nobody watches; a tool must not require it.
    /// </summary>
    public Action<string>? Progress { get; init; }

    /// <summary>
    /// The tools the calling agent actually holds (its permissions after the user's switches), as of the start of the tool batch; null when the caller
    /// is not an agent loop. A tool that must not become a back door around another tool's ownership (<c>shell</c> and git)
    /// asks this instead of guessing from the agent's role.
    /// </summary>
    public IToolRegistry? Tools { get; init; }

    /// <summary>
    /// Hands the caller's parallelism slot back while a tool waits on something it does not control (another agent's
    /// command in the same workspace); disposing the result takes the slot back (with the turn's own token, whatever token is passed in). Null when the caller has no slot.
    /// </summary>
    public Func<CancellationToken, IAsyncDisposable>? YieldSlot { get; init; }

    /// <summary>
    /// The calling agent's file-version ledger, which <c>write</c> consults before overwriting an existing file: no record
    /// means it never read the file, a stale record means someone changed it since. Null when the caller is not an agent loop
    /// (a script, a plugin bridge) - tools must then not check.
    /// </summary>
    public IFileVersionLedger? FileVersions { get; init; }

    /// <summary>
    /// This session's own temporary folder inside the workspace
    /// (<c>Abstractions.WorkspaceLayout.SessionScratchPath</c>). <c>shell</c> points the child's <c>TMPDIR</c>/<c>TMP</c>/
    /// <c>TEMP</c> at it, so a compiler, a package manager or <c>mktemp</c> writes somewhere the agent can read and the
    /// session's release can delete, instead of the OS temp folder the write tools refuse to name. Null when the caller has no
    /// session of its own (a script's nested call, a bridge): the child then inherits the ambient temp folder.
    /// </summary>
    public string? ScratchDirectory { get; init; }

    public IToolOutputStore? ToolOutputs { get; init; }

    /// <summary>
    /// The inline output budget of the loop invoking this call. A tool that shapes its own answer (read, grep, find, ls, shell,
    /// code-intelligence, git_diff) uses this exact bound and marks its result <see cref="ToolResult.SelfBounded"/>, so the
    /// tools and the loop can never disagree about how large an answer may be. Null outside an agent loop, where a tool
    /// falls back to <c>ToolOptions.ReadMaxBytes</c>.
    /// </summary>
    public OutputBudget? Budget { get; init; }

    /// <summary>
    /// Whether this call belongs to a turn that answers another session's receipt. Such a turn still declares
    /// <c>message_session</c> - dropping it would rewrite the tools block and the cached prefix - so the tool itself refuses
    /// here instead: a receipt is answered, never delivered further back, which is what keeps two sessions from ping-ponging.
    /// </summary>
    public bool ReceiptTurn { get; init; }

    /// <summary>
    /// The sessions whose receipts this turn already took off its inbox; null when it took none. A receipt folded into a
    /// running turn is answered by that turn, so delivering straight back to the same session would let two sessions
    /// ping-pong with nobody reading in between: <c>message_session</c> refuses that one target and leaves every other
    /// session deliverable. <see cref="ReceiptTurn"/> still refuses the whole turn a receipt started.
    /// </summary>
    public IReadOnlySet<string>? AnsweredSessionIds { get; init; }

    /// <summary>
    /// Set on the one call the user allowed across the workspace boundary: the file and shell tools then resolve their paths
    /// outside the workspace instead of refusing them. Never set for a call that stayed inside - their own containment check
    /// is the second gate behind the approval policy, so a policy the caller forgot still cannot write outside.
    /// </summary>
    public bool OutOfWorkspaceAllowed { get; init; }

    /// <summary>
    /// Told about every tool call a script made under this call (<c>run_code</c>'s inner calls), once that call has ended,
    /// from whichever thread answered it. The agent loop listens so a script's reads and edits count as the turn's own
    /// evidence; null when nobody listens.
    /// </summary>
    public Action<InnerToolCall>? InnerCalls { get; init; }
}

/// <summary>How one inner call of a script ended, as the main program decided it.</summary>
public enum InnerCallOutcome
{
    /// <summary>The tool ran and answered without an error.</summary>
    Ok,

    /// <summary>The tool ran and answered with an error, or threw.</summary>
    Failed,

    /// <summary>The approval path denied it; the tool never ran.</summary>
    Denied,

    /// <summary>The main program refused it before approval (unknown, not held, or the run had ended); the tool never ran.</summary>
    Refused,
}

/// <summary>One tool call a <c>run_code</c> script made: what it asked for, how it ended and the text it answered with
/// (bounded like every inner result).</summary>
public sealed record InnerToolCall(string Name, string ArgumentsJson, InnerCallOutcome Outcome, string Content);

/// <summary>Where a tool comes from. Declared by whoever registers the tool, never reported by the tool itself.</summary>
public enum ToolOrigin
{
    /// <summary>Ships with Forge (Core or App). The user may switch it off in settings.</summary>
    BuiltIn,

    /// <summary>A plugin tool declared by an installed extension; switched on and off per plugin.</summary>
    Extension,

    /// <summary>A tool of an MCP server; switched on and off per server.</summary>
    Mcp,
}

/// <summary>
/// Catalog entry for one tool. <paramref name="Group"/> is one of <see cref="ToolGroups"/> for a built-in tool and the
/// plugin or server name otherwise; <paramref name="Source"/> names the plugin or MCP server (null for a built-in tool).
/// <paramref name="CanDisable"/> is false only for a built-in tool another feature cannot run without.
/// </summary>
public sealed record ToolDescriptor(
    string Name,
    ToolOrigin Origin,
    string Group,
    string? Source = null,
    bool CanDisable = true);

/// <summary>Groups of built-in tools, used to lay out the settings page.</summary>
public static class ToolGroups
{
    public const string Files = "files";
    public const string Git = "git";
    public const string Web = "web";
    public const string Session = "session";
    public const string Agents = "agents";
    public const string Retrieval = "retrieval";
    public const string Extensions = "extensions";
}

/// <summary>
/// The three code-intelligence tools' names, in the order they are offered: what a file declares, where a name is declared,
/// and who else uses it. One list because three readers must agree — the built-in agent permissions
/// (<c>Forge.Core.Prompts.BuiltInAgents</c>), the <c>tools</c> page that has to show a switch for each (<c>ToolCatalog</c>),
/// and the factory that builds them — and a stale copy in any of them would drop a tool from one reader only.
/// </summary>
public static class CodeToolNames
{
    public const string FileSymbols = "file_symbols";
    public const string FindSymbol = "find_symbol";
    public const string FindReferences = "find_references";

    public static IReadOnlyList<string> All { get; } = [FileSymbols, FindSymbol, FindReferences];
}

public interface ITool
{
    ToolDefinition Definition { get; }
    ToolSideEffect SideEffect { get; }
    ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct);
}

/// <summary>
/// A tool whose call is a no-op the second time it is made in the same turn with the same meaning. A turn's request carries
/// the same instruction every time it is sent, so a model that has already answered it can send the same call again on the next
/// request; for a tool that starts work elsewhere (a delivery) that repeat is a second execution, not a retry. The loop answers
/// such a call from the first one's result and does not run it again; a different argument still runs, and the next turn starts
/// clean.
/// <para><see cref="RepeatKey"/> is what "the same" means: the default is the argument JSON byte for byte, and a tool whose
/// arguments can be spelled in more than one way (key order, whitespace, escapes) overrides it with the meaning it actually acts
/// on - otherwise a model that re-emits the same intent reformatted delivers the same message twice.</para>
/// </summary>
public interface ITurnRepeatableTool : ITool
{
    /// <summary>One key per meaning: two calls of this turn with equal keys are one call. Must be stable for equal meaning.</summary>
    string RepeatKey(ToolCall call) => call.ArgumentsJson;
}

public interface IToolRegistry
{
    IReadOnlyList<ITool> Tools { get; }
    bool TryGet(string name, out ITool tool);
    bool IsScriptOnly(string name) => false;
}

/// <summary>
/// A tool whose approval side effect depends on the arguments of the call: a checklist that reads or writes, a command line
/// that only reads. Every approval path asks it per call (the agent loop and a script's inner calls alike), so a call is never
/// judged by the tool's broadest effect when its own is narrower.
/// </summary>
public interface IToolSideEffectResolver
{
    ToolSideEffect Resolve(ToolCall call);

    /// <summary>The side effect of one call: the tool's own answer for it, or its declared side effect.</summary>
    static ToolSideEffect Of(ITool tool, ToolCall call)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return tool is IToolSideEffectResolver resolver ? resolver.Resolve(call) : tool.SideEffect;
    }
}

/// <summary>
/// A tool whose call can change files in the working tree that its arguments do not name: a command, a script, an MCP tool,
/// a plugin's own tool. The agent loop snapshots the worktree before and after such a call, so the paths it wrote are recorded
/// for the session that ran it - the write journal the session's commit scope and review narrowing answer from. The file
/// tools name every path they change and are recorded from their arguments instead, so they do not declare this.
/// </summary>
public interface IToolChangesWorkingTree
{
}

/// <summary>
/// A tool that must always be confirmed for some of its calls, whatever the approval policy would decide. It exists for the
/// one tool that merged two intents behind an <c>action</c> argument: removing an extension for good is the only extension
/// change that asks, and a name-keyed rule can no longer say that once <c>disable</c> and <c>delete</c> are one name. The
/// answer is per call, read before the policy, and it can only make the call ask - never allow it.
/// </summary>
public interface IToolCallConfirmation
{
    /// <summary>Whether this call must be confirmed even where the policy would allow it. Must not throw.</summary>
    bool RequiresConfirmation(ToolCall call);

    /// <summary>The tool's own answer for one call, or false for a tool that never forces a confirmation.</summary>
    static bool Of(ITool tool, ToolCall call)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return tool is IToolCallConfirmation confirmation && confirmation.RequiresConfirmation(call);
    }
}

/// <summary>
/// A tool that refuses a call outright, before any approval card: the answer is the text the call would give if it ran, and
/// no confirmation changes it. The five file writers refuse a target inside the OS temp folder for that reason - it is a
/// place whose content the user never sees - so asking first wastes a click on a call that is going to fail anyway.
/// </summary>
public interface IToolCallRefusal
{
    /// <summary>
    /// The refusal text for this call, or null when the call may proceed (including when its arguments cannot be read: a
    /// malformed call is the tool's own error, shown by the tool, not a refusal).
    /// </summary>
    string? RefusalOf(ToolCall call, ToolContext context);
}

/// <summary>
/// The tools a <c>run_code</c> script can never call, whatever the agent holds: the script tool itself, interactive
/// questions, MCP tool search and extension authoring. The tool description, the script registry filter and the
/// unknown-tool message all read this one list.
/// </summary>
public static class ScriptToolBoundary
{
    public static IReadOnlyList<string> NeverCallable { get; } =
    [
        "run_code",
        "ask_user_question",
        "mcp_tool_search",
        "extension",
    ];
}

/// <summary>
/// Derives the typed script request struct name (<c>snake_case</c> → <c>PascalCaseRequest</c>) for built-in tool names.
/// Rejects MCP names (<c>server__tool</c>) and plugin names containing hyphens, dots, or mixed casing so callers never
/// fabricate invalid C# type names.
/// </summary>
public static class ScriptToolNaming
{
    public static bool TryToPascalRequest(string toolName, out string requestName)
    {
        requestName = string.Empty;
        if (string.IsNullOrEmpty(toolName) || toolName[0] == '_' || toolName[^1] == '_')
        {
            return false;
        }

        var prevUnderscore = false;
        foreach (var ch in toolName)
        {
            if (ch == '_')
            {
                if (prevUnderscore)
                {
                    return false;
                }

                prevUnderscore = true;
                continue;
            }

            if (!((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9')))
            {
                return false;
            }

            prevUnderscore = false;
        }

        var builder = new System.Text.StringBuilder(toolName.Length + 8);
        var upper = true;
        foreach (var ch in toolName)
        {
            if (ch == '_')
            {
                upper = true;
                continue;
            }

            builder.Append(upper ? char.ToUpperInvariant(ch) : ch);
            upper = false;
        }

        requestName = builder.Append("Request").ToString();
        return true;
    }
}

/// <summary>
/// Names of the git tools whose contract lives outside <c>Forge.Workspace</c>'s assembly (Core decides who is shown them, the
/// workspace project defines them), so the name is written once.
/// </summary>
public static class GitToolNames
{
    /// <summary>
    /// <c>git_commit</c>: the one git write the root, or a session the user drives under it, may make on its own behalf, over
    /// the paths its own turns changed (see <see cref="ISessionCommitScopeSource"/>). Never shown to a model-spawned child.
    /// </summary>
    public const string Commit = "git_commit";
}
