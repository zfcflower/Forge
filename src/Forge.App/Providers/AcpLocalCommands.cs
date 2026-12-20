using Forge.Acp.Registry;

namespace Forge.App.Providers;

/// <summary>A local CLI found on PATH that can run one curated registry agent without downloading it.</summary>
/// <param name="Command">The executable path the locator answered.</param>
/// <param name="Arguments">The registry runner's arguments after its package (no <c>--yes</c> or package name).</param>
/// <param name="Environment">The registry runner distribution's environment variables.</param>
internal sealed record AcpLocalCommand(
    string Command,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string?> Environment);

/// <summary>
/// Detects an already-installed CLI for the curated npm-based registry agents so Forge can reuse it instead of going
/// through <c>npx</c>. Detection is injectable so tests never touch the process PATH.
/// </summary>
internal static class AcpLocalCommands
{
    private static readonly IReadOnlyDictionary<string, string> LocalBinaries = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["claude-acp"] = "claude-agent-acp",
        ["codex-acp"] = "codex-acp",
        ["gemini"] = "gemini",
        ["github-copilot-cli"] = "copilot",
        ["qwen-code"] = "qwen",
        ["cline"] = "cline",
        ["kimi-code"] = "kimi",
    };

    /// <summary>Finds the curated local CLI for <paramref name="entry"/> on the process PATH.</summary>
    public static AcpLocalCommand? Detect(AcpRegistryEntry entry) =>
        Detect(entry, AcpInstaller.LocateOnPath);

    internal static AcpLocalCommand? Detect(AcpRegistryEntry entry, Func<string, string?> locateOnPath)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(locateOnPath);
        if (entry.Distribution.Runner is not { Kind: AcpInstallKind.Npx } runner
            || !LocalBinaries.TryGetValue(entry.Id, out var binary))
        {
            return null;
        }

        var path = locateOnPath(binary);
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        return new AcpLocalCommand(path, ExtraArguments(runner.Arguments), runner.Environment);
    }

    private static IReadOnlyList<string> ExtraArguments(IReadOnlyList<string> runnerArguments)
    {
        // Registry npx arguments are ["--yes", package, ...extra]; tolerate a missing --yes by treating index 0 as package.
        var packageIndex = runnerArguments.Count > 0 && string.Equals(runnerArguments[0], "--yes", StringComparison.Ordinal) ? 1 : 0;
        var extraIndex = packageIndex + 1;
        if (extraIndex >= runnerArguments.Count)
        {
            return [];
        }

        return [.. runnerArguments.Skip(extraIndex)];
    }
}
