namespace Forge.Abstractions;

/// <summary>
/// The three prompt layers, in fixed order: built-in system prompt, global agent, project agent.
/// Null/empty layers are skipped. Dynamic and per-request text never goes in a layer: it lives outside the cached prefix as
/// a persisted chronological system update, so the prefix a provider caches stays byte-identical.
/// </summary>
public sealed record PromptLayers(string System, string? GlobalAgent, string? ProjectAgent);

/// <summary>
/// Which prompt shape an agent needs. Coding agents get the full system prompt and the deliverables folder contract;
/// read-only agents replace the default system prompt with the compact read-only one and skip deliverables, so a Scout
/// does not carry build, commit or artifact instructions it cannot use. User- and project-owned AGENTS.md layers stay
/// on both profiles: repository conventions remain relevant to every role.
/// </summary>
public enum PromptProfile
{
    Coding,
    ReadOnly,
}

/// <summary>What a composed prefix carries for one agent: the shared layers, its role, and the profile derived from its tools.</summary>
public sealed record PromptInput(PromptLayers Layers, string? AgentRole, PromptProfile Profile);

/// <summary>Resolves the prompt profile from an agent's tool policy.</summary>
public static class PromptProfiles
{
    // A read-only agent may hold `shell` for builds, tests and reads: its write/edit/copy/move/delete tools are the
    // workspace-mutation capability (and the shell policy refuses those commands when the tools are not held), so the
    // profile follows the write tools, not the command runner. Mirrors the selected-tools overload below.
    private static readonly string[] MutatingActions =
    [
        "edit",
        "write",
        "patch",
        "copy",
        "move",
        "delete",
        "git_commit",
        "git_branch",
        "git_sync",
        "git_fetch",
        "extension",
        "review_comment_resolve",
        "message_session",
        "todo_list",
        "todo_add",
        "todo_update",
        "todo_promote",
        "todo_remove",
        "todo_write",
        "todo_plan_summary",
        "spec_edit",
        VerificationToolNames.VerifySpecs,
    ];

    /// <summary>
    /// A definition whose policy denies every mutating action is read-only. An unrestricted definition (null permissions)
    /// is the default coding agent; allow-lists narrow it to the actions they grant. This policy-only answer is the
    /// fallback for callers without a host; a built host classifies its actual selected tools through the
    /// <c>IReadOnlyList&lt;ITool&gt;</c> overload (which includes the session rules and runtime effects).
    /// </summary>
    public static PromptProfile Of(AgentDefinition? definition)
    {
        if (definition?.Permissions is not { } permissions)
        {
            return PromptProfile.Coding;
        }

        foreach (var action in MutatingActions)
        {
            if (!permissions.IsDenied(action))
            {
                return PromptProfile.Coding;
            }
        }

        return PromptProfile.ReadOnly;
    }

    /// <summary>
    /// The profile of one agent's actual selected tools: any write tool, verification tool or other external effect is
    /// mutating. <c>shell</c> and <c>run_code</c> alone are containers whose write capability is gated by the write tools
    /// the same selection holds, and <c>cancel</c>/<c>subagent</c> only steer this session's background work and children
    /// (Write for the approval policy's and the model's benefit, but no workspace change), so a Reviewer or Scout holding
    /// them stays read-only.
    /// </summary>
    public static PromptProfile Of(IReadOnlyList<ITool> tools, IReadOnlyList<ITool> scripted)
    {
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(scripted);
        foreach (var tool in tools)
        {
            if (IsMutating(tool))
            {
                return PromptProfile.Coding;
            }
        }

        foreach (var tool in scripted)
        {
            if (IsMutating(tool))
            {
                return PromptProfile.Coding;
            }
        }

        return PromptProfile.ReadOnly;
    }

    /// <summary>Whether the agent can change the workspace or run the verification check.</summary>
    public static bool CanMutateWorkspace(AgentDefinition? definition) => Of(definition) == PromptProfile.Coding;

    private static bool IsMutating(ITool tool)
    {
        if (tool.SideEffect == ToolSideEffect.ReadOnly)
        {
            return false;
        }

        var name = tool.Definition.Name;
        return name is not ("shell" or "run_code" or "cancel" or "subagent");
    }
}

/// <summary><see cref="StablePrefix"/> is byte-identical for identical inputs and is the cacheable part.</summary>
public sealed record ComposedPrompt(string StablePrefix);

public interface IPromptComposer
{
    ComposedPrompt Compose(PromptInput input);
}
