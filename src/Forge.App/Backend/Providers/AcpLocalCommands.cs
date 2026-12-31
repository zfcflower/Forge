using Forge.Acp.Registry;

namespace Forge.App.Backend.Providers;

/// <summary>A local CLI found on PATH that can run one curated registry agent without downloading it.</summary>
/// <param name="Command">The executable path the locator answered.</param>
/// <param name="Arguments">Arguments to launch the detected CLI in ACP mode.</param>
/// <param name="Environment">The registry distribution's environment variables.</param>
internal sealed record AcpLocalCommand(
    string Command,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string?> Environment);

/// <summary>
/// Detects an already-installed CLI for curated registry agents (whether the registry distributes them via
/// <c>npx</c> or a standalone <c>binary</c> archive) so Forge can reuse the local installation instead of downloading it.
/// Detection is injectable so tests never touch the process PATH.
/// </summary>
internal static class AcpLocalCommands
{
    private sealed record LocalCliCandidate(string Binary, string[] DefaultArguments);

    private static readonly IReadOnlyDictionary<string, LocalCliCandidate[]> LocalBinaries =
        new Dictionary<string, LocalCliCandidate[]>(StringComparer.Ordinal)
        {
            ["claude-acp"] = [new("claude-agent-acp", [])],
            ["codex-acp"] = [new("codex-acp", [])],
            ["gemini"] = [new("gemini", ["--acp"])],
            ["antigravity-acp"] = [new("agy", ["acp"]), new("agy_acp_server", [])],
            ["github-copilot-cli"] = [new("copilot", ["--acp"]), new("github-copilot-cli", ["--acp"])],
            ["cursor"] = [new("cursor-agent", ["acp"]), new("cursor", ["acp"])],
            ["opencode"] = [new("opencode", ["acp"])],
            ["qwen-code"] = [new("qwen", ["--acp"])],
            ["cline"] = [new("cline", ["--acp"])],
            ["kimi-code"] = [new("kimi", ["acp"])],
        };

    /// <summary>Finds the curated local CLI for <paramref name="entry"/> on the process PATH.</summary>
    public static AcpLocalCommand? Detect(AcpRegistryEntry entry) =>
        Detect(entry, AcpInstaller.LocateOnPath);

    internal static AcpLocalCommand? Detect(AcpRegistryEntry entry, Func<string, string?> locateOnPath)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(locateOnPath);
        if (!LocalBinaries.TryGetValue(entry.Id, out var candidates))
        {
            return null;
        }

        IReadOnlyDictionary<string, string?> environment;
        AcpRunnerTarget? npxRunner = null;
        AcpBinaryTarget? binaryTarget = null;
        if (entry.Distribution.Runner is { Kind: AcpInstallKind.Npx } runner)
        {
            npxRunner = runner;
            environment = runner.Environment;
        }
        else if (entry.Distribution.Binary is { } binary)
        {
            binaryTarget = binary;
            environment = binary.Environment;
        }
        else
        {
            return null;
        }

        foreach (var candidate in candidates)
        {
            var path = locateOnPath(candidate.Binary);
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            IReadOnlyList<string> arguments = npxRunner is not null
                ? ExtraArguments(npxRunner.Arguments)
                : ResolveBinaryArguments(binaryTarget!, candidate);
            return new AcpLocalCommand(path, arguments, environment);
        }

        return null;
    }

    private static IReadOnlyList<string> ResolveBinaryArguments(AcpBinaryTarget target, LocalCliCandidate candidate)
    {
        if (target.Arguments.Count > 0)
        {
            var targetName = Path.GetFileNameWithoutExtension(target.Command);
            if (string.Equals(targetName, candidate.Binary, StringComparison.OrdinalIgnoreCase))
            {
                return target.Arguments;
            }
        }

        return candidate.DefaultArguments;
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
