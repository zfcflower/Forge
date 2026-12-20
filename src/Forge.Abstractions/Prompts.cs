namespace Forge.Abstractions;

/// <summary>
/// The three prompt layers, in fixed order: built-in system prompt, global agent, project agent.
/// Null/empty layers are skipped. Per-request text never goes in a layer: it rides the request's own trailing message, so
/// the prefix a provider caches stays byte-identical.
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
    // profile follows the write tools, not the command runner.
    private static readonly string[] MutatingActions =
    [
        "edit",
        "write",
        "patch",
        "copy",
        "move",
        "delete",
        "git_commit",
        "spec_edit",
        VerificationToolNames.VerifySpecs,
        VerificationToolNames.RequestContractChange,
    ];

    /// <summary>
    /// A definition whose policy denies every mutating action is read-only. An unrestricted definition (null permissions)
    /// is the default coding agent; allow-lists narrow it to the actions they grant.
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

    /// <summary>Whether the agent can change the workspace or verify a contract, so it needs the verification contract.</summary>
    public static bool CanMutateWorkspace(AgentDefinition? definition) => Of(definition) == PromptProfile.Coding;
}

/// <summary><see cref="StablePrefix"/> is byte-identical for identical inputs and is the cacheable part.</summary>
public sealed record ComposedPrompt(string StablePrefix);

public interface IPromptComposer
{
    ComposedPrompt Compose(PromptInput input);
}
