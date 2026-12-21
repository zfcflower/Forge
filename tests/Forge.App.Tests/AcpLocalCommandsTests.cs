using Xunit;
using Forge.Acp.Registry;
using Forge.App.Providers;

namespace Forge.App.Tests;

/// <summary>Curated local CLI detection for registry npx and binary entries, without touching the process PATH.</summary>
public sealed class AcpLocalCommandsTests
{
    [Theory]
    [InlineData("claude-acp", "claude-agent-acp", false)]
    [InlineData("codex-acp", "codex-acp", false)]
    [InlineData("gemini", "gemini", true)]
    [InlineData("github-copilot-cli", "copilot", true)]
    [InlineData("qwen-code", "qwen", true)]
    [InlineData("cline", "cline", true)]
    [InlineData("kimi-code", "kimi", true)]
    public void Curated_npx_entries_detect_local_binaries_and_keep_only_post_package_arguments(
        string id,
        string binary,
        bool hasAcpArgument)
    {
        var runnerArguments = new List<string> { "--yes", $"@scope/{id}@1.0.0" };
        if (hasAcpArgument)
        {
            runnerArguments.Add("--acp");
            runnerArguments.Add("--verbose");
        }

        var entry = NpxEntry(id, binary, runnerArguments, new Dictionary<string, string?> { ["DIST_ENV"] = "1" });
        string? requested = null;
        var local = AcpLocalCommands.Detect(entry, name =>
        {
            requested = name;
            return "/fake/bin/" + name;
        });

        Assert.Equal(binary, requested);
        Assert.NotNull(local);
        Assert.Equal("/fake/bin/" + binary, local!.Command);
        string[] expectedArguments = hasAcpArgument ? ["--acp", "--verbose"] : [];
        Assert.Equal(expectedArguments, local.Arguments);
        Assert.Equal("1", local.Environment["DIST_ENV"]);
        Assert.DoesNotContain(local.Arguments, static argument => argument.Contains("--yes", StringComparison.Ordinal)
            || argument.Contains("@scope/", StringComparison.Ordinal));
    }

    [Fact]
    public void A_missing_local_binary_returns_null()
    {
        var entry = NpxEntry("gemini", "gemini", ["--yes", "@google/gemini-cli@1.0.0", "--acp"], new Dictionary<string, string?>());

        var local = AcpLocalCommands.Detect(entry, static _ => null);

        Assert.Null(local);
    }

    [Fact]
    public void Detection_skips_unknown_agents_and_unsupported_runner_only_entries()
    {
        var calls = 0;
        string? Locate(string name)
        {
            calls++;
            return "/fake/bin/" + name;
        }

        var unknown = NpxEntry("unknown-agent", "unknown", ["--yes", "unknown@1.0.0"], new Dictionary<string, string?>());
        var uvx = new AcpRegistryEntry(
            "gemini",
            "Gemini CLI",
            "d",
            "1.0.0",
            null,
            new AcpDistribution(null, new AcpRunnerTarget(AcpInstallKind.Uvx, "uvx", ["gemini@1.0.0", "--acp"], new Dictionary<string, string?>())));
        var none = new AcpRegistryEntry(
            "claude-acp",
            "Claude Code",
            "d",
            "1.0.0",
            null,
            new AcpDistribution(null, null));

        Assert.Null(AcpLocalCommands.Detect(unknown, Locate));
        Assert.Null(AcpLocalCommands.Detect(uvx, Locate));
        Assert.Null(AcpLocalCommands.Detect(none, Locate));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("antigravity-acp", "agy", new[] { "acp" })]
    [InlineData("antigravity-acp", "agy_acp_server", new string[0])]
    [InlineData("claude-acp", "claude-agent-acp", new string[0])]
    [InlineData("codex-acp", "codex-acp", new string[0])]
    [InlineData("cursor", "cursor-agent", new[] { "acp" })]
    [InlineData("opencode", "opencode", new[] { "acp" })]
    [InlineData("kimi-code", "kimi", new[] { "acp" })]
    [InlineData("gemini", "gemini", new[] { "--acp" })]
    [InlineData("github-copilot-cli", "copilot", new[] { "--acp" })]
    public void Curated_binary_only_entries_detect_local_clis_with_default_acp_arguments(
        string id,
        string binary,
        string[] expectedArguments)
    {
        var binaryOnly = new AcpRegistryEntry(
            id,
            id,
            "d",
            "1.0.0",
            null,
            new AcpDistribution(
                new AcpBinaryTarget("windows-x86_64", "https://registry.invalid/agent.zip", new string('a', 64), "./agent.exe", [], new Dictionary<string, string?> { ["DIST_ENV"] = "1" }),
                null));

        var local = AcpLocalCommands.Detect(binaryOnly, name => name == binary ? $@"C:\tools\{binary}.exe" : null);
        Assert.NotNull(local);
        Assert.Equal($@"C:\tools\{binary}.exe", local!.Command);
        Assert.Equal(expectedArguments, local.Arguments);
        Assert.Equal("1", local.Environment["DIST_ENV"]);

        Assert.Null(AcpLocalCommands.Detect(binaryOnly, static _ => null));
    }

    private static AcpRegistryEntry NpxEntry(
        string id,
        string name,
        IReadOnlyList<string> runnerArguments,
        IReadOnlyDictionary<string, string?> environment) =>
        new(
            id,
            name,
            "d",
            "1.0.0",
            null,
            new AcpDistribution(null, new AcpRunnerTarget(AcpInstallKind.Npx, "npx", runnerArguments, environment)));
}
