using System.Collections.Frozen;

namespace Forge.Abstractions;

/// <summary>The built-in provider kinds whose name two projects must agree on.</summary>
public static class ProviderKinds
{
    /// <summary>
    /// The loop-owning provider kind (ACP): the agent runs its own loop and tools, Forge keeps the transcript, permissions
    /// and the session continuation. Not one of the four HTTP protocol kinds.
    /// </summary>
    public const string Acp = "acp";
}

/// <summary>
/// What an ACP provider is configured with, apart from its id and display name: the process to start (<c>npx</c>/<c>uvx</c>
/// included), the environment it inherits on top of the app's, the data directory a few agents take as their config root, and
/// which registry entry (with which version) installed it. No credential of Forge's lives here: the agent's own login is its
/// own. The persisted shape is <c>ProviderEntryDocument</c> in <c>Forge.App</c>; this record is the value the two sides pass
/// to each other.
/// </summary>
/// <param name="Command">The executable to start, such as an absolute path under the data directory, <c>npx</c> or <c>uvx</c>.</param>
/// <param name="Arguments">Arguments passed after the executable, e.g. <c>["--yes", "@agentclientprotocol/claude-agent-acp"]</c>.</param>
/// <param name="Environment">Extra environment variables for the child process; an empty value removes one the parent had.</param>
/// <param name="DataDirectory">The provider's own data directory; a known agent is told through its config variable and every
/// other agent through the XDG base directories under it. Null when the agent uses its default login/config root.</param>
/// <param name="AgentId">The ACP registry entry this provider was installed from; null for a hand-filled command.</param>
/// <param name="AgentVersion">The installed version of <paramref name="AgentId"/>; null when unknown or hand-filled.</param>
public sealed record AcpProviderConfig(
    string Command,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string?> Environment,
    string? DataDirectory,
    string? AgentId,
    string? AgentVersion)
{
    public static AcpProviderConfig Empty { get; } = new(
        string.Empty,
        [],
        FrozenDictionary<string, string?>.Empty,
        null,
        null,
        null);
}
