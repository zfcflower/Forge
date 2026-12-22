namespace Forge.Abstractions;

public enum ApprovalMode { Allow, Ask, Deny }
public enum ApprovalDecision { Allow, Deny }

/// <summary>
/// The user's global tool permission setting (<c>settings.json</c> <c>preferences.toolsPermission</c>), read on every evaluation
/// so a change reaches the next call of every session.
/// </summary>
public enum ToolPermissionMode
{
    /// <summary>Writes and executions are free inside the session's workspace; one that names a path outside asks once.</summary>
    Workspace,

    /// <summary>Every call runs without a card. Plugin approvals and deletion confirmations are not tool permissions and still ask.</summary>
    All,
}

/// <summary>
/// One approval ask. <paramref name="Scope"/> is that call's boundary, answered by <see cref="ToolScopes.Of"/> before the
/// policy runs; it has no default so a caller cannot forget it and get a silent allow - a call whose arguments name no path but
/// whose reach is known to be the app's own state (a plugin command, say) says <see cref="ToolCallScope.InsideWorkspace"/> out
/// loud, next to the reason. The policy allows a call inside the workspace and asks about one outside, and only an allowed
/// outside call carries <see cref="ToolContext.OutOfWorkspaceAllowed"/> into the tool.
/// </summary>
public sealed record ApprovalRequest(
    string ToolName,
    string ArgumentsJson,
    ToolSideEffect SideEffect,
    string WorkingDirectory,
    ToolCallScope Scope)
{
    /// <summary>
    /// Who owns the call this request is about. A provider-owned request (an ACP agent's action) never offers a directory
    /// grant - the arguments are another agent's own tool input and do not bound what it reaches.
    /// </summary>
    public ToolCallSource Source { get; init; }

    /// <summary>
    /// Explicit target paths reported by a loop-owning provider (for example ACP <c>locations[].path</c>), when available.
    /// Used by the verification guard to enforce policy and frozen-contract checks before execution.
    /// </summary>
    public IReadOnlyList<string>? TargetPaths { get; init; }
}

/// <summary>Pure policy evaluation; configurable per tool/directory in settings.</summary>
public interface IApprovalPolicy
{
    ApprovalMode Evaluate(ApprovalRequest request);
}

/// <summary>Interactive side of approval; implemented by the UI layer.</summary>
public interface IApprovalHandler
{
    ValueTask<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken ct);
}

/// <summary>
/// The one approval path a loop-owning provider's bridge calls: the agent loop binds it around <see cref="IApprovalPolicy.Evaluate"/>
/// and the gated <c>IsApprovedAsync</c> (one card per tree, refusal once the host is released), so a permission request is judged
/// by the same policy and the same card a <c>write</c> or <c>shell</c> call goes through, and the loop branch never evaluates a
/// provider-owned call a second time.
/// </summary>
public delegate ValueTask<ApprovalDecision> ApprovalJudge(ApprovalRequest request, CancellationToken ct);

/// <summary>
/// A loop-owning provider's bridge (ACP): a provider that implements this runs the agent's own loop, so its messages' tool calls
/// carry <see cref="ToolCallSource.ProviderOwned"/>. The agent loop then does not look the call up in the registry and does not
/// evaluate the policy for it; it hands the call here and waits for the result the agent reports. The bridge calls the bound
/// <see cref="ApprovalJudge"/> for every permission request the agent sends while a turn runs.
/// </summary>
public interface IExternalToolBridge
{
    /// <summary>
    /// Runs one provider-owned call: waits until the agent reports the call's result (<c>tool_call_update</c> completed or
    /// failed). A turn that ends or a connection that drops fails the wait rather than leaving the loop parked.
    /// </summary>
    ValueTask<ToolResult> ExecuteAsync(ToolCall call, CancellationToken ct);

    /// <summary>
    /// Binds the approval delegate for one turn. Disposing the result unbinds it (and withdraws a permission ask still waiting
    /// on a card), so a delegate from a finished turn is never called by a later one.
    /// </summary>
    IDisposable BindApproval(ApprovalJudge approve);

    /// <summary>
    /// Closes the bridge's turn state when the agent loop exits: a no-op if the prompt already finished normally, otherwise
    /// cancels the in-flight prompt (sending <c>session/cancel</c>) and releases the prompt gate so the next turn is never
    /// wedged by a cancellation or failure that happened outside <see cref="IChatProvider.StreamAsync"/> (for example during
    /// tool execution).
    /// </summary>
    ValueTask EndTurnAsync(bool cancelled);
}
