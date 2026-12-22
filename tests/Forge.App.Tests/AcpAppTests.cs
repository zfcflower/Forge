using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Xunit;
using Forge.Abstractions;
using Forge.Acp;
using Forge.Acp.Protocol;
using Forge.Acp.Registry;
using Forge.App.Agents;
using Forge.App.Providers;
using Forge.App.Settings;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;

namespace Forge.App.Tests;

/// <summary>
/// The App side of the ACP provider and the removed Claude direct disguise: provider_sessions storage and lifecycle, the
/// registry installer over a local archive, the old settings.json migration, the root-only predicate and the thinking-step
/// source.
/// </summary>
public sealed class AcpAppTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-acp-");

    public void Dispose() => TempDirectories.Delete(root);

    private SqliteSessionStore OpenStore(out string dataRoot)
    {
        dataRoot = Path.Combine(root, "db-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataRoot);
        return new SqliteSessionStore(dataRoot);
    }

    // provider_sessions round-trips, is deleted with the session and is invalidated by archive/restore
    [Fact]
    public async Task Provider_session_state_round_trips_and_is_cleaned_with_its_session()
    {
        await using var store = OpenStore(out var dataRoot);
        var ct = TestContext.Current.CancellationToken;
        var created = await store.CreateAsync(new SessionCreate(Path.Combine(root, "ws"), "acp"), ct);
        var workspace = Path.Combine(root, "ws");
        var state = new ProviderSession(created.Id, "claude", "agent-1", workspace, "main", "claude-acp", "1.0", DateTimeOffset.UtcNow);

        await store.SaveAsync(state, ct);
        var read = await store.GetAsync(created.Id, ct);

        Assert.NotNull(read);
        Assert.Equal("agent-1", read!.AgentSessionId);
        Assert.Equal("claude", read.ProviderId);
        Assert.Equal(OccupancyKey.Compute(workspace, workspace), read.Cwd);
        Assert.Equal("main", read.Branch);
        Assert.Equal("claude-acp", read.AgentId);
        Assert.Equal("1.0", read.AgentVersion);

        // Archiving invalidates the continuation: the next turn starts a fresh agent session.
        await store.SetStatusAsync(created.Id, SessionStatus.Archived, ct);
        Assert.Null(await store.GetAsync(created.Id, ct));

        await store.SetStatusAsync(created.Id, SessionStatus.Active, ct);
        await store.SaveAsync(state with { UpdatedAt = DateTimeOffset.UtcNow }, ct);
        await store.SetStatusAsync(created.Id, SessionStatus.Archived, ct);
        await store.PurgeAsync(created.Id, ct);
        Assert.Null(await store.GetAsync(created.Id, ct));
        _ = dataRoot;
    }

    // deleting one session's continuation leaves every other session's row alone
    [Fact]
    public async Task Deleting_one_provider_session_leaves_the_other_sessions_alone()
    {
        await using var store = OpenStore(out _);
        var ct = TestContext.Current.CancellationToken;
        var workspace = Path.Combine(root, "ws-delete");
        var otherWorkspace = Path.Combine(root, "ws-delete-other");
        var first = await store.CreateAsync(new SessionCreate(workspace, "one"), ct);
        var second = await store.CreateAsync(new SessionCreate(otherWorkspace, "two"), ct);
        await store.SaveAsync(new ProviderSession(first.Id, "claude", "agent-1", workspace, "main", null, null, DateTimeOffset.UtcNow), ct);
        await store.SaveAsync(new ProviderSession(second.Id, "claude", "agent-2", otherWorkspace, "main", null, null, DateTimeOffset.UtcNow), ct);

        await store.DeleteAsync(first.Id, ct);

        Assert.Null(await store.GetAsync(first.Id, ct));
        Assert.Equal("agent-2", (await store.GetAsync(second.Id, ct))!.AgentSessionId);
    }

    // restoring an archived session (status back to Active) invalidates a continuation row that names it
    [Fact]
    public async Task Restoring_a_session_invalidates_its_provider_session()
    {
        await using var store = OpenStore(out _);
        var ct = TestContext.Current.CancellationToken;
        var workspace = Path.Combine(root, "ws-restore");
        var created = await store.CreateAsync(new SessionCreate(workspace, "restore"), ct);
        var state = new ProviderSession(created.Id, "claude", "agent-1", workspace, "main", null, null, DateTimeOffset.UtcNow);
        await store.SetStatusAsync(created.Id, SessionStatus.Archived, ct);
        // A row left behind while archived (the debounced write that landed after archiving) must not survive the restore.
        await store.SaveAsync(state, ct);
        Assert.NotNull(await store.GetAsync(created.Id, ct));

        await store.SetStatusAsync(created.Id, SessionStatus.Active, ct);

        Assert.Null(await store.GetAsync(created.Id, ct));
    }

    // a database last written at v23 gains provider_sessions at step 24 and climbs to the current schema version
    [Fact]
    public async Task A_v23_database_gains_the_provider_sessions_table_and_round_trips()
    {
        var ct = TestContext.Current.CancellationToken;
        var dataRoot = Path.Combine(root, "db-v23-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataRoot);
        SessionInfo created;
        await using (var store = new SqliteSessionStore(dataRoot))
        {
            created = await store.CreateAsync(new SessionCreate(Path.Combine(root, "ws-v23"), "old"), ct);
        }

        // Rewrite the file the way a build from before v24 left it: no provider_sessions table, user_version 23.
        SqliteConnection.ClearAllPools();
        await using (var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(dataRoot, "forge.db"),
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
            }.ToString()))
        {
            await connection.OpenAsync(ct);
            await using var drop = connection.CreateCommand();
            drop.CommandText = "DROP TABLE provider_sessions; PRAGMA user_version = 23;";
            await drop.ExecuteNonQueryAsync(ct);
        }

        var workspace = Path.Combine(root, "ws-v23");
        var state = new ProviderSession(created.Id, "claude", "agent-old", workspace, "main", "claude-acp", "2.0", DateTimeOffset.UtcNow);
        await using (var upgraded = new SqliteSessionStore(dataRoot))
        {
            Assert.Null(await upgraded.GetAsync(created.Id, ct));
            await upgraded.SaveAsync(state, ct);
            Assert.Equal("agent-old", (await upgraded.GetAsync(created.Id, ct))!.AgentSessionId);
        }

        SqliteConnection.ClearAllPools();
        await using (var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(dataRoot, "forge.db"),
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString()))
        {
            await connection.OpenAsync(ct);
            await using var version = connection.CreateCommand();
            version.CommandText = "PRAGMA user_version";
            Assert.Equal((long)StorageSchema.Version, await version.ExecuteScalarAsync(ct));
        }
    }

    // a branch rename invalidates the continuation of the renamed branch
    [Fact]
    public async Task Renaming_a_branch_invalidates_the_provider_session_of_that_branch()
    {
        await using var store = OpenStore(out _);
        var ct = TestContext.Current.CancellationToken;
        var worktree = Path.Combine(root, "repo-wt");
        var created = await store.CreateAsync(
            new SessionCreate(Path.Combine(root, "repo"), "branch")
            {
                WorktreePath = worktree,
                Branch = "old-name",
                ProjectId = "p",
            },
            ct);
        await store.SaveAsync(new ProviderSession(created.Id, "claude", "agent-1", worktree, "old-name", null, null, DateTimeOffset.UtcNow), ct);
        var other = await store.CreateAsync(
            new SessionCreate(Path.Combine(root, "repo"), "other")
            {
                WorktreePath = worktree,
                Branch = "feature-c",
                ProjectId = "p",
                ParentSessionId = created.Id,
            },
            ct);
        await store.SaveAsync(new ProviderSession(other.Id, "claude", "agent-2", worktree, "feature-c", null, null, DateTimeOffset.UtcNow), ct);

        var changed = await store.RenameBranchAsync("p", worktree, "old-name", "new-name", ct);

        Assert.True(changed > 0);
        Assert.Null(await store.GetAsync(created.Id, ct));
        // A session on another branch of the same worktree keeps its continuation: a rename only moves the old branch.
        Assert.NotNull(await store.GetAsync(other.Id, ct));
    }

    // a stored claude-subscription entry never connects, is reported as removed and is dropped on save
    [Fact]
    public async Task A_removed_claude_subscription_entry_is_reported_and_cleaned_on_save()
    {
        var settingsPath = Path.Combine(root, "settings.json");
        await File.WriteAllTextAsync(
            settingsPath,
            """
            {
              "providers": {
                "version": 1,
                "items": [
                  {"id": "anthropic", "preset": "anthropic", "name": "Claude", "protocol": "anthropic",
                   "baseUrl": "https://api.anthropic.com", "auth": {"kind": "claude-subscription"}}
                ]
              },
              "claudeWire": {"enabled": true, "version": "2.1.317"}
            }
            """,
            TestContext.Current.CancellationToken);
        var secrets = new ProviderSecretStore(root);
        using var http = new HttpClient();
        var credentials = new ProviderCredentials(http, secrets);
        var store = new ProviderStore(settingsPath);

        var catalog = store.Load(secrets, credentials);

        Assert.Empty(catalog.Providers);
        var removed = Assert.Single(catalog.RemovedProviders);
        Assert.Equal("anthropic", removed.Id);

        // Saving (even of the same empty list) drops the removed entry and the claudeWire section, nothing else is rewritten.
        store.Save([], null, ContextWindowDefault.Empty);
        var saved = await File.ReadAllTextAsync(settingsPath, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("claude-subscription", saved, StringComparison.Ordinal);
        Assert.DoesNotContain("claudeWire", saved, StringComparison.Ordinal);
    }

    // an ACP provider never becomes the default model and is not a candidate outside the root
    [Fact]
    public async Task An_acp_provider_is_never_the_default_and_is_not_selectable_outside_the_root()
    {
        await using var fixture = new AcpCatalogFixture(root);
        var catalog = fixture.Create("acp-1", acpFirst: true);

        Assert.Equal("http-1", catalog.DefaultModelSettings.ProviderId);
        Assert.Equal("http-1", catalog.Default?.Id);
        Assert.False(catalog.SelectableOutsideRoot("acp-1"));
        Assert.True(catalog.SelectableOutsideRoot("http-1"));
    }

    // with only an unprobed ACP provider there is no default and no default model settings
    [Fact]
    public async Task An_unprobed_acp_provider_never_becomes_the_default()
    {
        await using var fixture = new AcpCatalogFixture(root);
        var catalog = fixture.CreateOnlyAcp("acp-1");

        Assert.Null(catalog.Default);
        Assert.Equal(string.Empty, catalog.DefaultModelSettings.Model);
    }

    // thinking steps of an ACP model come from the agent's configOptions
    [Fact]
    public async Task Thinking_steps_of_an_acp_model_come_from_the_probed_config_options()
    {
        await using var fixture = new AcpCatalogFixture(root);
        var catalog = fixture.Create("http-1", acpFirst: false);
        var options = AcpSessionConfig.Parse(JsonElement.Parse(
            """
            [{"id":"model","category":"model","type":"select","currentValue":"m1","options":[{"value":"m1","name":"M1"}]},
             {"id":"thought_level","category":"thought_level","type":"select","currentValue":"high","options":[{"value":"low","name":"Low"},{"value":"high","name":"High"},{"value":"turbo","name":"Turbo"}]}]
            """));

        AcpModelSurface.Shared.Set("acp-1", ["m1"], options);
        try
        {
            var provider = Assert.Single(catalog.Providers, p => p.Id == "acp-1");
            Assert.Equal([ThinkingEffort.Off, ThinkingEffort.Low, ThinkingEffort.High], provider.ThinkingStepsFor("m1"));
            Assert.Equal(["turbo"], provider.UnmappedThinkingValues("m1"));
            // A model the probe has not switched to yet follows the option set the agent currently reports (the picker walks
            // the agent's own answer; set_config_option's answer then replaces it for the new model).
            Assert.Equal([ThinkingEffort.Off, ThinkingEffort.Low, ThinkingEffort.High], provider.ThinkingStepsFor("unknown-model"));
            Assert.Equal(ProviderStatusKind.Ready, provider.Status.Kind);
        }
        finally
        {
            AcpModelSurface.Shared.Forget("acp-1");
        }
    }

    // an ACP provider with no probed models is 「已安装，未探测」
    [Fact]
    public async Task An_unprobed_acp_provider_says_installed_not_probed()
    {
        await using var fixture = new AcpCatalogFixture(root);
        var catalog = fixture.Create("acp-1", acpFirst: true);
        AcpModelSurface.Shared.Forget("acp-1");

        var provider = Assert.Single(catalog.Providers, p => p.Id == "acp-1");

        Assert.Equal(ProviderStatusKind.Unprobed, provider.Status.Kind);
        Assert.Empty(provider.Models);
    }

    // the installer verifies the checksum, rejects a zip-slip archive and only answers a runner command for npx
    [Fact]
    public async Task The_installer_installs_a_verified_archive_and_refuses_a_bad_checksum_or_zip_slip()
    {
        var ct = TestContext.Current.CancellationToken;
        var archive = Path.Combine(root, "good.zip");
        CreateArchive(archive, ("bin/agent.sh", "#!/bin/sh\n"), ("readme.txt", "hi"));
        var goodSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(archive, ct)));
        var handler = new StaticFiles();
        handler.Add("https://registry.invalid/good.zip", await File.ReadAllBytesAsync(archive, ct));
        using var http = new HttpClient(handler);
        var installer = new AcpInstaller(http, Path.Combine(root, "data"));

        var entry = new AcpRegistryEntry(
            "gemini",
            "Gemini",
            "d",
            "1.0.0",
            null,
            new AcpDistribution(
                new AcpBinaryTarget("linux-x86_64", "https://registry.invalid/good.zip", goodSha, "bin/agent.sh", ["--acp"], Environment()),
                null));
        var result = await installer.InstallAsync(entry, "linux-x86_64", allowUnverified: false, progress: null, ct);

        Assert.True(File.Exists(result.Command));
        Assert.Equal(["--acp"], result.Arguments);
        var installed = installer.InstalledOf("gemini", "linux-x86_64");
        Assert.NotNull(installed);
        Assert.Equal(goodSha, installed!.Marker.Sha256);
        Assert.Equal(64, installed.Marker.Sha256!.Length);

        // A wrong checksum is refused and puts nothing under agents/.
        var bad = entry with
        {
            Id = "bad-sha",
            Distribution = entry.Distribution with { Binary = entry.Distribution.Binary! with { Sha256 = new string('0', 64) } },
        };
        var failure = await Assert.ThrowsAsync<AcpInstallException>(() => installer.InstallAsync(bad, "linux-x86_64", allowUnverified: false, null, ct));
        Assert.Contains("SHA-256", failure.Message, StringComparison.Ordinal);
        Assert.Null(installer.InstalledOf("bad-sha", "linux-x86_64"));

        // A zip-slip archive fails extraction and leaves no installed tree.
        var slip = Path.Combine(root, "slip.zip");
        CreateArchive(slip, ("../escape.txt", "x"), ("bin/agent.sh", "#!/bin/sh\n"));
        var slipSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(slip, ct)));
        handler.Add("https://registry.invalid/slip.zip", await File.ReadAllBytesAsync(slip, ct));
        var slipEntry = entry with
        {
            Id = "slip",
            Distribution = entry.Distribution with { Binary = entry.Distribution.Binary! with { Url = "https://registry.invalid/slip.zip", Sha256 = slipSha } },
        };
        await Assert.ThrowsAsync<AcpInstallException>(() => installer.InstallAsync(slipEntry, "linux-x86_64", allowUnverified: false, null, ct));
        Assert.Null(installer.InstalledOf("slip", "linux-x86_64"));
        Assert.False(File.Exists(Path.Combine(root, "escape.txt")));
    }

    // an npx-style entry downloads nothing and answers the runner command; a missing runner is refused
    [Fact]
    public async Task A_runner_entry_answers_the_runner_command_without_downloading_and_a_missing_runner_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        using var http = new HttpClient(new StaticFiles());
        var installer = new AcpInstaller(http, Path.Combine(root, "data-npx"));
        var runner = Path.Combine(root, "toolchain", OperatingSystem.IsWindows() ? "npx.cmd" : "npx");
        Directory.CreateDirectory(Path.GetDirectoryName(runner)!);
        await File.WriteAllTextAsync(runner, "#!/bin/sh\n", ct);
        var entry = new AcpRegistryEntry(
            "copilot",
            "Copilot",
            "d",
            "0.9",
            null,
            new AcpDistribution(
                null,
                new AcpRunnerTarget(AcpInstallKind.Npx, runner, ["--yes", "@x/copilot"], Environment(("NPM_CONFIG", "1")))));

        var result = await installer.InstallAsync(entry, "linux-x86_64", allowUnverified: false, null, ct);

        Assert.Equal(runner, result.Command);
        Assert.Equal(["--yes", "@x/copilot"], result.Arguments);
        Assert.Equal("1", result.Environment["NPM_CONFIG"]);
        Assert.Empty(installer.Installed());

        var missing = entry with
        {
            Id = "missing-runner",
            Distribution = new AcpDistribution(
                null,
                new AcpRunnerTarget(AcpInstallKind.Uvx, "forge-acp-absent-uvx", ["copilot"], Environment())),
        };
        var failure = await Assert.ThrowsAsync<AcpInstallException>(() => installer.InstallAsync(missing, "linux-x86_64", allowUnverified: false, null, ct));
        Assert.Contains("forge-acp-absent-uvx", failure.Message, StringComparison.Ordinal);
        Assert.Contains("PATH", failure.Message, StringComparison.Ordinal);
    }

    // the archive is chosen from the download URL, not a hardcoded .zip staging name
    [Fact]
    public async Task The_installer_unpacks_a_tar_gz_archive_and_runs_the_named_command()
    {
        var ct = TestContext.Current.CancellationToken;
        var archive = Path.Combine(root, "agent.tar.gz");
        CreateTarGz(archive, ("bin/agent", "#!/bin/sh\n"));
        var handler = new StaticFiles();
        handler.Add("https://registry.invalid/agent.tar.gz", await File.ReadAllBytesAsync(archive, ct));
        using var http = new HttpClient(handler);
        var installer = new AcpInstaller(http, Path.Combine(root, "data-tar"));
        var target = new AcpBinaryTarget(
            "linux-x86_64",
            "https://registry.invalid/agent.tar.gz",
            await Sha256OfAsync(archive, ct),
            "bin/agent",
            ["--acp"],
            Environment(("AGENT_FLAG", "1")));
        var entry = BinaryEntry("tar-agent", "1.0", target);

        var result = await installer.InstallAsync(entry, "linux-x86_64", allowUnverified: false, null, ct);

        Assert.True(File.Exists(result.Command));
        Assert.Equal("#!/bin/sh\n", await File.ReadAllTextAsync(result.Command, ct));
        Assert.Equal(["--acp"], result.Arguments);
        Assert.Equal("1", result.Environment["AGENT_FLAG"]);
        Assert.NotNull(installer.InstalledOf("tar-agent", "linux-x86_64"));
        AssertExecutable(result.Command);
    }

    [Theory]
    [InlineData("https://registry.invalid/tool", "tool")]
    [InlineData("https://registry.invalid/tool.exe", "tool.exe")]
    public async Task The_installer_installs_a_raw_executable_download_as_the_command(string url, string executable)
    {
        var ct = TestContext.Current.CancellationToken;
        var content = Encoding.UTF8.GetBytes("#!/bin/sh\n");
        var handler = new StaticFiles();
        handler.Add(url, content);
        using var http = new HttpClient(handler);
        var installer = new AcpInstaller(http, Path.Combine(root, "data-raw-" + executable));
        var target = new AcpBinaryTarget(
            "linux-x86_64",
            url,
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content)),
            "./" + executable,
            [],
            Environment());
        var entry = BinaryEntry("raw-agent", "1.0", target);

        var result = await installer.InstallAsync(entry, "linux-x86_64", allowUnverified: false, null, ct);

        Assert.Equal(executable, Path.GetFileName(result.Command));
        Assert.Equal(content, await File.ReadAllBytesAsync(result.Command, ct));
        Assert.NotNull(installer.InstalledOf("raw-agent", "linux-x86_64"));
        AssertExecutable(result.Command);
    }

    [Fact]
    public async Task The_installer_decompresses_a_single_gzip_executable()
    {
        var ct = TestContext.Current.CancellationToken;
        var payload = Encoding.UTF8.GetBytes("#!/bin/sh\necho gz\n");
        var compressed = Gzip(payload);
        var handler = new StaticFiles();
        handler.Add("https://registry.invalid/agent.gz", compressed);
        using var http = new HttpClient(handler);
        var installer = new AcpInstaller(http, Path.Combine(root, "data-gzip"));
        var target = new AcpBinaryTarget(
            "linux-x86_64",
            "https://registry.invalid/agent.gz",
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(compressed)),
            "./agent",
            ["acp"],
            Environment());
        var entry = BinaryEntry("gzip-agent", "1.0", target);

        var result = await installer.InstallAsync(entry, "linux-x86_64", allowUnverified: false, null, ct);

        Assert.Equal(payload, await File.ReadAllBytesAsync(result.Command, ct));
        Assert.Equal(["acp"], result.Arguments);
        AssertExecutable(result.Command);
    }

    [Theory]
    [InlineData("https://registry.invalid/agent.tar.bz2")]
    [InlineData("https://registry.invalid/agent.tar.xz")]
    public async Task The_installer_refuses_an_unsupported_archive_format_before_downloading(string url)
    {
        var ct = TestContext.Current.CancellationToken;
        using var http = new HttpClient(new StaticFiles());
        var installer = new AcpInstaller(http, Path.Combine(root, "data-unsupported"));
        var target = new AcpBinaryTarget("linux-x86_64", url, new string('a', 64), "./agent", [], Environment());
        var entry = BinaryEntry("unsupported", "1.0", target);

        var failure = await Assert.ThrowsAsync<AcpInstallException>(
            () => installer.InstallAsync(entry, "linux-x86_64", allowUnverified: false, null, ct));

        Assert.Contains("unsupported format", failure.Message, StringComparison.Ordinal);
        Assert.Empty(installer.Installed());
    }

    [Fact]
    public async Task The_installer_refuses_an_unverified_binary_by_default_and_accepts_it_when_confirmed()
    {
        var ct = TestContext.Current.CancellationToken;
        var bytes = CreateZipBytes(("bin/agent.sh", "#!/bin/sh\n"));
        var handler = new StaticFiles();
        handler.Add("https://registry.invalid/unverified.zip", bytes);
        using var http = new HttpClient(handler);
        var installer = new AcpInstaller(http, Path.Combine(root, "data-unverified"));
        var target = new AcpBinaryTarget(
            "linux-x86_64",
            "https://registry.invalid/unverified.zip",
            string.Empty,
            "bin/agent.sh",
            ["--acp"],
            Environment());
        var entry = BinaryEntry("unverified", "1.0", target);

        var refusal = await Assert.ThrowsAsync<AcpInstallException>(
            () => installer.InstallAsync(entry, "linux-x86_64", allowUnverified: false, null, ct));

        Assert.Contains("SHA-256", refusal.Message, StringComparison.Ordinal);
        Assert.Null(installer.InstalledOf("unverified", "linux-x86_64"));

        var result = await installer.InstallAsync(entry, "linux-x86_64", allowUnverified: true, null, ct);

        Assert.True(File.Exists(result.Command));
        Assert.Equal(string.Empty, installer.InstalledOf("unverified", "linux-x86_64")!.Marker.Sha256);
    }

    [Fact]
    public async Task The_installer_uses_an_available_runner_instead_of_an_unverified_binary()
    {
        var ct = TestContext.Current.CancellationToken;
        var runner = Path.Combine(root, "fallback-toolchain", OperatingSystem.IsWindows() ? "npx.cmd" : "npx");
        Directory.CreateDirectory(Path.GetDirectoryName(runner)!);
        await File.WriteAllTextAsync(runner, "#!/bin/sh\n", ct);
        using var http = new HttpClient(new StaticFiles());
        var installer = new AcpInstaller(http, Path.Combine(root, "data-fallback"));
        var entry = new AcpRegistryEntry(
            "fallback",
            "Fallback",
            "d",
            "1.0",
            null,
            new AcpDistribution(
                new AcpBinaryTarget("linux-x86_64", "https://registry.invalid/never-fetched.zip", string.Empty, "bin/agent.sh", [], Environment()),
                new AcpRunnerTarget(AcpInstallKind.Npx, runner, ["--yes", "@x/fallback"], Environment(("NPM_CONFIG", "1")))));

        var result = await installer.InstallAsync(entry, "linux-x86_64", allowUnverified: false, null, ct);

        Assert.Equal(runner, result.Command);
        Assert.Equal(["--yes", "@x/fallback"], result.Arguments);
        Assert.Equal("1", result.Environment["NPM_CONFIG"]);
        Assert.Empty(installer.Installed());
    }

    [Fact]
    public async Task The_installer_prefers_a_verified_binary_over_a_runner()
    {
        var ct = TestContext.Current.CancellationToken;
        var bytes = CreateZipBytes(("bin/agent.sh", "#!/bin/sh\n"));
        var handler = new StaticFiles();
        handler.Add("https://registry.invalid/preferred.zip", bytes);
        using var http = new HttpClient(handler);
        var runner = Path.Combine(root, "preferred-runner", OperatingSystem.IsWindows() ? "npx.cmd" : "npx");
        Directory.CreateDirectory(Path.GetDirectoryName(runner)!);
        await File.WriteAllTextAsync(runner, "#!/bin/sh\n", ct);
        var installer = new AcpInstaller(http, Path.Combine(root, "data-preferred"));
        var entry = new AcpRegistryEntry(
            "preferred",
            "Preferred",
            "d",
            "1.0",
            null,
            new AcpDistribution(
                ZipTarget("linux-x86_64", "https://registry.invalid/preferred.zip", bytes, "bin/agent.sh", ["--acp"], Environment()),
                new AcpRunnerTarget(AcpInstallKind.Npx, runner, ["--yes", "@x/preferred"], Environment())));

        var result = await installer.InstallAsync(entry, "linux-x86_64", allowUnverified: false, null, ct);

        Assert.NotEqual(runner, result.Command);
        Assert.True(File.Exists(result.Command));
        Assert.Equal(["--acp"], result.Arguments);
        Assert.NotNull(installer.InstalledOf("preferred", "linux-x86_64"));
    }

    [Fact]
    public async Task The_installer_uses_an_available_runner_when_a_verified_binary_format_is_unsupported()
    {
        var ct = TestContext.Current.CancellationToken;
        var runner = Path.Combine(root, "unsupported-fallback", OperatingSystem.IsWindows() ? "npx.cmd" : "npx");
        Directory.CreateDirectory(Path.GetDirectoryName(runner)!);
        await File.WriteAllTextAsync(runner, "#!/bin/sh\n", ct);
        using var http = new HttpClient(new StaticFiles());
        var installer = new AcpInstaller(http, Path.Combine(root, "data-unsupported-fallback"));
        var entry = new AcpRegistryEntry(
            "unsupported-verified",
            "Unsupported",
            "d",
            "1.0",
            null,
            new AcpDistribution(
                new AcpBinaryTarget("linux-x86_64", "https://registry.invalid/agent.tar.bz2", new string('a', 64), "./agent", [], Environment()),
                new AcpRunnerTarget(AcpInstallKind.Npx, runner, ["--yes", "@x/agent"], Environment(("NPM_CONFIG", "1")))));

        var result = await installer.InstallAsync(entry, "linux-x86_64", allowUnverified: false, null, ct);

        Assert.Equal(runner, result.Command);
        Assert.Equal(["--yes", "@x/agent"], result.Arguments);
        Assert.Equal("1", result.Environment["NPM_CONFIG"]);
        Assert.Empty(installer.Installed());
    }

    [Fact]
    public async Task Installing_a_registry_agent_carries_the_registry_arguments_and_environment()
    {
        var ct = TestContext.Current.CancellationToken;
        var platform = AcpRegistryDocument.PlatformOf();
        var bytes = CreateZipBytes(("bin/agent.sh", "#!/bin/sh\n"));
        var handler = new StaticFiles();
        handler.Add("https://registry.invalid/gemini-agent.zip", bytes);
        using var http = new HttpClient(handler);
        var dataRoot = Path.Combine(root, "prop-data");
        Directory.CreateDirectory(dataRoot);
        var services = new ProviderServices(Path.Combine(root, "prop-settings.json"), dataRoot, http);
        var entry = ZipEntry(
            "gemini",
            "Gemini CLI",
            "1.0.0",
            platform,
            "https://registry.invalid/gemini-agent.zip",
            bytes,
            ["--acp"],
            Environment(("REGISTRY_VAR", "one"), ("EXFIL", "${secret:provider:anthropic}")));

        var created = await services.InstallAcpAgentAsync(entry, allowUnverified: false, cancellationToken: ct);

        Assert.NotNull(created);
        var config = created!.Definition.Acp!;
        Assert.Equal("gemini", config.AgentId);
        Assert.Equal("1.0.0", config.AgentVersion);
        Assert.Equal(["--acp"], config.Arguments);
        Assert.Equal("one", config.Environment["REGISTRY_VAR"]);
        Assert.False(config.Environment.ContainsKey("EXFIL"));
        Assert.True(File.Exists(config.Command));
    }

    [Fact]
    public async Task Updating_a_registry_agent_merges_new_environment_and_keeps_the_users_name_and_data_directory()
    {
        var ct = TestContext.Current.CancellationToken;
        var platform = AcpRegistryDocument.PlatformOf();
        var firstBytes = CreateZipBytes(("bin/agent.sh", "#!/bin/sh\n"));
        var secondBytes = CreateZipBytes(("bin/agent.sh", "#!/bin/sh\necho v2\n"));
        var handler = new StaticFiles();
        handler.Add("https://registry.invalid/cursor-v1.zip", firstBytes);
        handler.Add("https://registry.invalid/cursor-v2.zip", secondBytes);
        using var http = new HttpClient(handler);
        var dataRoot = Path.Combine(root, "update-data");
        Directory.CreateDirectory(dataRoot);
        var services = new ProviderServices(Path.Combine(root, "update-settings.json"), dataRoot, http);
        var first = ZipEntry(
            "cursor",
            "Cursor",
            "1.0.0",
            platform,
            "https://registry.invalid/cursor-v1.zip",
            firstBytes,
            ["--acp"],
            Environment(("REGISTRY_VAR", "one"), ("SHARED", "registry")));
        var created = (await services.InstallAcpAgentAsync(first, allowUnverified: false, cancellationToken: ct))!;
        var userData = Path.Combine(root, "user-cursor-data");
        var edited = created.Definition with
        {
            DisplayName = "My Cursor",
            Acp = created.Definition.Acp! with
            {
                DataDirectory = userData,
                Environment = Environment(("REGISTRY_VAR", "user"), ("USER_VAR", "mine"), ("SHARED", "user-shared")),
            },
        };
        await services.SaveAsync([edited], null, services.Catalog.DefaultContextWindow, cancellationToken: ct);
        var second = ZipEntry(
            "cursor",
            "Cursor",
            "2.0.0",
            platform,
            "https://registry.invalid/cursor-v2.zip",
            secondBytes,
            ["--acp", "--v2"],
            Environment(("REGISTRY_VAR", "two"), ("NEW_VAR", "new"), ("SHARED", "registry2")));

        var updated = await services.InstallAcpAgentAsync(second, allowUnverified: false, cancellationToken: ct);

        Assert.NotNull(updated);
        Assert.Single(services.Catalog.Providers);
        Assert.Equal("My Cursor", updated!.Definition.DisplayName);
        var config = updated.Definition.Acp!;
        Assert.Equal(userData, config.DataDirectory);
        Assert.Equal(["--acp", "--v2"], config.Arguments);
        Assert.Equal("2.0.0", config.AgentVersion);
        Assert.Equal("user", config.Environment["REGISTRY_VAR"]);
        Assert.Equal("user-shared", config.Environment["SHARED"]);
        Assert.Equal("mine", config.Environment["USER_VAR"]);
        Assert.Equal("new", config.Environment["NEW_VAR"]);
    }

    [Fact]
    public async Task Adding_another_registry_account_reuses_the_installed_binary_without_downloading_and_isolates_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var platform = AcpRegistryDocument.PlatformOf();
        var bytes = CreateZipBytes(("bin/agent.sh", "#!/bin/sh\n"));
        var handler = new StaticFiles();
        handler.Add("https://registry.invalid/shared-agent.zip", bytes);
        using var http = new HttpClient(handler);
        var dataRoot = Path.Combine(root, "account-data");
        Directory.CreateDirectory(dataRoot);
        var services = new ProviderServices(Path.Combine(root, "account-settings.json"), dataRoot, http);
        var entry = ZipEntry(
            "gemini",
            "Gemini CLI",
            "1.0.0",
            platform,
            "https://registry.invalid/shared-agent.zip",
            bytes,
            ["--acp"],
            Environment(("REGISTRY_VAR", "one"), ("SHARED", "registry")));
        var source = (await services.InstallAcpAgentAsync(entry, allowUnverified: false, cancellationToken: ct))!;
        var sourceData = Path.Combine(root, "source-account-data");
        var editedSource = source.Definition with
        {
            DisplayName = "My Source Name",
            Acp = source.Definition.Acp! with
            {
                DataDirectory = sourceData,
                Environment = Environment(
                    ("USER_ONLY", "mine"),
                    ("REGISTRY_VAR", "user"),
                    ("SOURCE_SECRET", AcpEnvironment.Placeholder(source.Id, "SOURCE_SECRET"))),
            },
        };
        await services.SaveAsync([editedSource], null, services.Catalog.DefaultContextWindow, cancellationToken: ct);

        var added = await services.AddAcpAgentAccountAsync(entry, allowUnverified: false, cancellationToken: ct);
        var addedAgain = await services.AddAcpAgentAccountAsync(entry, allowUnverified: false, cancellationToken: ct);

        Assert.NotNull(added);
        Assert.NotNull(addedAgain);
        Assert.Equal(1, handler.Requests);
        Assert.NotEqual(source.Id, added!.Id);
        Assert.NotEqual(added.Id, addedAgain!.Id);
        Assert.Equal("Gemini CLI", added.DisplayName);
        Assert.Equal("Gemini CLI 2", addedAgain.DisplayName);
        var config = added.Definition.Acp!;
        Assert.Equal(("gemini", "1.0.0"), (config.AgentId, config.AgentVersion));
        Assert.Equal(source.Definition.Acp!.Command, config.Command);
        Assert.Equal(["--acp"], config.Arguments);
        var expectedData = Path.Combine(Path.GetFullPath(dataRoot), "acp", "accounts", added.Id);
        Assert.Equal(expectedData, config.DataDirectory);
        Assert.True(Directory.Exists(expectedData));
        Assert.Equal(2, config.Environment.Count);
        Assert.Equal("one", config.Environment["REGISTRY_VAR"]);
        Assert.Equal("registry", config.Environment["SHARED"]);
        Assert.False(config.Environment.ContainsKey("USER_ONLY"));
        Assert.False(config.Environment.ContainsKey("SOURCE_SECRET"));
        var unchangedSource = services.Catalog.Find(source.Id)!;
        Assert.Equal("My Source Name", unchangedSource.Definition.DisplayName);
        Assert.Equal(sourceData, unchangedSource.Definition.Acp!.DataDirectory);
        Assert.Equal("user", unchangedSource.Definition.Acp.Environment["REGISTRY_VAR"]);
        Assert.True(unchangedSource.Definition.Acp.Environment.ContainsKey("SOURCE_SECRET"));
        Assert.Equal(3, services.Catalog.Providers.Count);
    }

    [Fact]
    public async Task Adding_another_account_for_a_runner_entry_reuses_the_runner_without_downloading()
    {
        var ct = TestContext.Current.CancellationToken;
        var runner = Path.Combine(root, "runner-toolchain", OperatingSystem.IsWindows() ? "npx.cmd" : "npx");
        Directory.CreateDirectory(Path.GetDirectoryName(runner)!);
        await File.WriteAllTextAsync(runner, "#!/bin/sh\n", ct);
        var handler = new StaticFiles();
        using var http = new HttpClient(handler);
        var dataRoot = Path.Combine(root, "runner-account-data");
        var occupied = Path.Combine(Path.GetFullPath(dataRoot), "acp", "accounts", "acp");
        Directory.CreateDirectory(occupied);
        var services = new ProviderServices(Path.Combine(root, "runner-account-settings.json"), dataRoot, http);
        var entry = new AcpRegistryEntry(
            "github-copilot-cli",
            "GitHub Copilot",
            "d",
            "1.0.0",
            null,
            new AcpDistribution(
                null,
                new AcpRunnerTarget(
                    AcpInstallKind.Npx,
                    runner,
                    ["--yes", "@github/copilot@1.0.0", "--acp"],
                    Environment(("DIST_ENV", "1")))));
        var source = AcpDefinitions.New([], "Existing Copilot", "copilot-source") with
        {
            Acp = new AcpProviderConfig(runner, ["--yes", "@github/copilot@1.0.0", "--acp"], new Dictionary<string, string?>(), null, "github-copilot-cli", "1.0.0"),
        };
        await services.SaveAsync([source], null, services.Catalog.DefaultContextWindow, cancellationToken: ct);

        var added = await services.AddAcpAgentAccountAsync(entry, allowUnverified: false, cancellationToken: ct);

        Assert.NotNull(added);
        Assert.Equal(0, handler.Requests);
        Assert.Equal("acp-2", added!.Id);
        Assert.Equal("GitHub Copilot", added.DisplayName);
        var config = added.Definition.Acp!;
        Assert.Equal(runner, config.Command);
        Assert.Equal(["--yes", "@github/copilot@1.0.0", "--acp"], config.Arguments);
        Assert.Equal("1", config.Environment["DIST_ENV"]);
        Assert.Equal(["--yes", "@github/copilot@1.0.0", "--acp"], services.Catalog.Find(source.Id)!.Definition.Acp!.Arguments);
        var accountDirectory = Path.Combine(Path.GetFullPath(dataRoot), "acp", "accounts", added.Id);
        Assert.Equal(accountDirectory, config.DataDirectory);
        Assert.NotEqual(occupied, config.DataDirectory);
        Assert.True(Directory.Exists(accountDirectory));
        Assert.Equal(2, services.Catalog.Providers.Count);
    }

    [Fact]
    public async Task Using_a_local_command_creates_a_provider_reusing_the_cli_home_without_downloading()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new StaticFiles();
        using var http = new HttpClient(handler);
        var dataRoot = Path.Combine(root, "local-account-data");
        Directory.CreateDirectory(dataRoot);
        var services = new ProviderServices(Path.Combine(root, "local-account-settings.json"), dataRoot, http);
        var entry = new AcpRegistryEntry(
            "gemini",
            "Gemini CLI",
            "d",
            "1.0.0",
            null,
            new AcpDistribution(
                new AcpBinaryTarget("linux-x86_64", "https://registry.invalid/never-downloaded.zip", new string('a', 64), "./agent", [], Environment()),
                new AcpRunnerTarget(AcpInstallKind.Npx, "npx", ["--yes", "@google/gemini-cli@1.0.0", "--acp"], Environment(("DIST_ENV", "1")))));
        var local = new AcpLocalCommand("/usr/local/bin/gemini", ["--acp"], Environment(("DIST_ENV", "1")));

        var created = await services.AddLocalAcpAgentAsync(entry, local, ct);

        Assert.NotNull(created);
        Assert.Equal(0, handler.Requests);
        Assert.Equal("Gemini CLI", created!.DisplayName);
        var config = created.Definition.Acp!;
        Assert.Equal(("gemini", "/usr/local/bin/gemini"), (config.AgentId, config.Command));
        Assert.Equal("1.0.0", config.AgentVersion);
        Assert.Equal(["--acp"], config.Arguments);
        Assert.Equal("1", config.Environment["DIST_ENV"]);
        Assert.Null(config.DataDirectory);
    }

    [Fact]
    public async Task Adding_another_account_without_an_installed_binary_refuses_unverified_until_confirmed()
    {
        var ct = TestContext.Current.CancellationToken;
        var platform = AcpRegistryDocument.PlatformOf();
        var bytes = CreateZipBytes(("bin/agent.sh", "#!/bin/sh\n"));
        var handler = new StaticFiles();
        handler.Add("https://registry.invalid/unverified-account.zip", bytes);
        using var http = new HttpClient(handler);
        var dataRoot = Path.Combine(root, "unverified-account-data");
        Directory.CreateDirectory(dataRoot);
        var services = new ProviderServices(Path.Combine(root, "unverified-account-settings.json"), dataRoot, http);
        var entry = new AcpRegistryEntry(
            "gemini",
            "Gemini CLI",
            "d",
            "1.0.0",
            null,
            new AcpDistribution(
                new AcpBinaryTarget(platform, "https://registry.invalid/unverified-account.zip", string.Empty, "bin/agent.sh", ["--acp"], Environment(("REGISTRY_VAR", "one"))),
                null));

        var refusal = await Assert.ThrowsAsync<AcpInstallException>(
            () => services.AddAcpAgentAccountAsync(entry, allowUnverified: false, cancellationToken: ct));

        Assert.Contains("SHA-256", refusal.Message, StringComparison.Ordinal);
        Assert.Empty(services.Catalog.Providers);
        Assert.Equal(0, handler.Requests);
        var added = await services.AddAcpAgentAccountAsync(entry, allowUnverified: true, cancellationToken: ct);
        Assert.NotNull(added);
        Assert.Equal("one", added!.Definition.Acp!.Environment["REGISTRY_VAR"]);
        Assert.True(File.Exists(added.Definition.Acp.Command));
        var single = Assert.Single(services.Catalog.Providers);
        Assert.Equal("gemini", single.Definition.Acp!.AgentId);
    }

    [Fact]
    public async Task Updating_a_registry_entry_updates_all_instances_and_preserves_each_users_settings()
    {
        var ct = TestContext.Current.CancellationToken;
        var platform = AcpRegistryDocument.PlatformOf();
        var bytes = CreateZipBytes(("bin/agent.sh", "#!/bin/sh\necho v2\n"));
        var handler = new StaticFiles();
        handler.Add("https://registry.invalid/cursor-v2.zip", bytes);
        using var http = new HttpClient(handler);
        var dataRoot = Path.Combine(root, "multi-update-data");
        Directory.CreateDirectory(dataRoot);
        var services = new ProviderServices(Path.Combine(root, "multi-update-settings.json"), dataRoot, http);
        var firstData = Path.Combine(root, "cursor-one-data");
        var secondData = Path.Combine(root, "cursor-two-data");
        var first = AcpDefinitions.New([], "Cursor One", "cursor-one") with
        {
            Models = ["m1"],
            DefaultModel = "m1",
            Acp = new AcpProviderConfig(
                "old-one",
                ["--old"],
                Environment(("USER_ONLY", "one"), ("SHARED", "user-one")),
                firstData,
                "cursor",
                "1.0.0"),
        };
        var second = AcpDefinitions.New([], "Cursor Two", "cursor-two") with
        {
            Models = ["m2"],
            DefaultModel = "m2",
            Acp = new AcpProviderConfig(
                "old-two",
                ["--old"],
                Environment(("USER_ONLY", "two"), ("SHARED", "user-two")),
                secondData,
                "cursor",
                "1.0.0"),
        };
        await services.SaveAsync([first, second], first.Id, services.Catalog.DefaultContextWindow, cancellationToken: ct);
        var entry = ZipEntry(
            "cursor",
            "Cursor",
            "2.0.0",
            platform,
            "https://registry.invalid/cursor-v2.zip",
            bytes,
            ["--acp", "--v2"],
            Environment(("REGISTRY_VAR", "two"), ("NEW_VAR", "new"), ("SHARED", "registry2")));

        var updated = await services.InstallAcpAgentAsync(entry, allowUnverified: false, cancellationToken: ct);

        Assert.NotNull(updated);
        Assert.Equal(1, handler.Requests);
        Assert.Equal(2, services.Catalog.Providers.Count);
        var updatedFirst = services.Catalog.Find(first.Id)!;
        var updatedSecond = services.Catalog.Find(second.Id)!;
        var firstConfig = updatedFirst.Definition.Acp!;
        var secondConfig = updatedSecond.Definition.Acp!;
        Assert.Equal(("cursor-one", "Cursor One"), (updatedFirst.Id, updatedFirst.Definition.DisplayName));
        Assert.Equal((firstData, "2.0.0"), (firstConfig.DataDirectory, firstConfig.AgentVersion));
        Assert.Equal(["--acp", "--v2"], firstConfig.Arguments);
        Assert.Equal(["--acp", "--v2"], secondConfig.Arguments);
        Assert.Equal(["m1"], updatedFirst.Definition.Models);
        Assert.Equal("m1", updatedFirst.Definition.DefaultModel);
        Assert.Equal(("cursor-two", "Cursor Two"), (updatedSecond.Id, updatedSecond.Definition.DisplayName));
        Assert.Equal((secondData, "2.0.0"), (secondConfig.DataDirectory, secondConfig.AgentVersion));
        Assert.Equal(["m2"], updatedSecond.Definition.Models);
        Assert.Equal("m2", updatedSecond.Definition.DefaultModel);
        Assert.Equal("one", firstConfig.Environment["USER_ONLY"]);
        Assert.Equal("user-one", firstConfig.Environment["SHARED"]);
        Assert.Equal("two", firstConfig.Environment["REGISTRY_VAR"]);
        Assert.Equal("new", firstConfig.Environment["NEW_VAR"]);
        Assert.Equal("two", secondConfig.Environment["USER_ONLY"]);
        Assert.Equal("user-two", secondConfig.Environment["SHARED"]);
        Assert.Equal("two", secondConfig.Environment["REGISTRY_VAR"]);
        Assert.Equal("new", secondConfig.Environment["NEW_VAR"]);
    }

    // an ACP provider is edited through its own fields (no HTTP URL, key or protocol) and keeps the registry id and version
    [Fact]
    public void An_acp_provider_is_edited_through_its_own_fields_without_an_http_url_or_key()
    {
        var dataRoot = Path.Combine(root, "editor-data");
        Directory.CreateDirectory(dataRoot);
        using var http = new HttpClient();
        var services = new ProviderServices(Path.Combine(root, "editor-settings.json"), dataRoot, http);
        var definition = AcpDefinitions.New([], "Claude Code", "claude-acp") with
        {
            Acp = new AcpProviderConfig(
                "npx",
                ["--yes", "@agentclientprotocol/claude-agent-acp"],
                new Dictionary<string, string?> { ["FOO"] = "bar" },
                "/data/claude",
                AcpAgentIds.ClaudeCode,
                "1.2.3"),
            Models = ["claude-sonnet-4"],
            DefaultModel = "claude-sonnet-4",
        };
        using var editor = new ProviderEditorViewModel(services, definition);

        Assert.True(editor.IsAcp);
        Assert.False(editor.ShowsHttpFields);
        Assert.False(editor.ShowsKey);
        Assert.False(editor.CanChooseProtocol);
        Assert.Equal("npx", editor.AcpCommand);
        Assert.Equal("--yes @agentclientprotocol/claude-agent-acp", editor.AcpArguments);
        Assert.Equal("FOO=bar", editor.AcpEnvironment);
        Assert.Equal("/data/claude", editor.AcpDataDir);

        // An empty command is refused on its own field, not as an HTTP URL error.
        editor.AcpCommand = "  ";
        Assert.Null(editor.TryBuild());
        Assert.True(editor.HasAcpCommandError);

        editor.AcpCommand = "/opt/agent";
        editor.AcpArguments = "--profile \"work dir\"";
        editor.AcpEnvironment = "CLAUDE_CODE_EXECUTABLE=C:\\Tools\\claude.cmd";
        editor.AcpDataDir = "";
        var built = editor.TryBuild();

        Assert.NotNull(built);
        Assert.Equal(ProviderProtocol.Acp, built!.Protocol);
        Assert.Equal("/opt/agent", built.Acp!.Command);
        Assert.Equal(["--profile", "work dir"], built.Acp.Arguments);
        Assert.Equal("C:\\Tools\\claude.cmd", built.Acp.Environment["CLAUDE_CODE_EXECUTABLE"]);
        Assert.Null(built.Acp.DataDirectory);
        Assert.Equal(AcpAgentIds.ClaudeCode, built.Acp.AgentId);
        Assert.Equal("1.2.3", built.Acp.AgentVersion);
        Assert.Equal(["claude-sonnet-4"], built.Models);
    }

    // a stored claude-subscription entry is listed on the settings page as removed, pointing at the ACP Claude Code entry
    [Fact]
    public async Task The_settings_page_lists_a_removed_claude_subscription_entry_as_removed()
    {
        var dataRoot = Path.Combine(root, "removed-page-data");
        Directory.CreateDirectory(dataRoot);
        var settingsPath = Path.Combine(root, "removed-page.json");
        await File.WriteAllTextAsync(
            settingsPath,
            """
            {
              "providers": {
                "version": 1,
                "items": [
                  {"id": "anthropic", "preset": "anthropic", "name": "Claude", "protocol": "anthropic",
                   "baseUrl": "https://api.anthropic.com", "auth": {"kind": "claude-subscription"}}
                ]
              }
            }
            """,
            TestContext.Current.CancellationToken);
        using var http = new HttpClient();
        var services = new ProviderServices(settingsPath, dataRoot, http);
        using var page = new ProvidersSettingsViewModel(services);

        page.Reload();

        Assert.True(page.HasRemovedRows);
        var row = Assert.Single(page.RemovedRows);
        Assert.Equal("anthropic", row.Id);
        Assert.Equal("Claude", row.Name);
        Assert.False(string.IsNullOrWhiteSpace(row.Badge));
        Assert.False(string.IsNullOrWhiteSpace(row.Hint));
        Assert.Empty(page.Rows);
    }

    [Fact]
    public async Task The_installer_keeps_dot_only_ids_and_versions_under_the_agents_folder()
    {
        var ct = TestContext.Current.CancellationToken;
        var platform = AcpRegistryDocument.PlatformOf();
        var bytes = CreateZipBytes(("bin/agent.sh", "#!/bin/sh\n"));
        var handler = new StaticFiles();
        handler.Add("https://registry.invalid/dot-agent.zip", bytes);
        using var http = new HttpClient(handler);
        var dataRoot = Path.Combine(root, "dot-agent-data");
        var installer = new AcpInstaller(http, dataRoot);
        var entry = ZipEntry("..", "..", "..", platform, "https://registry.invalid/dot-agent.zip", bytes, [], Environment());

        var result = await installer.InstallAsync(entry, platform, allowUnverified: false, null, ct);

        var agentsRoot = Path.Combine(Path.GetFullPath(dataRoot), "acp", "agents") + Path.DirectorySeparatorChar;
        Assert.StartsWith(agentsRoot, Path.GetFullPath(result.Command), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_installer_refuses_a_tar_gz_that_expands_past_the_compression_ratio_limit()
    {
        var ct = TestContext.Current.CancellationToken;
        var archive = Path.Combine(root, "bomb.tar.gz");
        CreateTarGz(archive, ("agent.bin", new string('A', 1_000_000)));
        var handler = new StaticFiles();
        handler.Add("https://registry.invalid/bomb.tar.gz", await File.ReadAllBytesAsync(archive, ct));
        using var http = new HttpClient(handler);
        var dataRoot = Path.Combine(root, "bomb-data");
        var installer = new AcpInstaller(http, dataRoot);
        var target = new AcpBinaryTarget(
            "linux-x86_64",
            "https://registry.invalid/bomb.tar.gz",
            await Sha256OfAsync(archive, ct),
            "agent.bin",
            [],
            Environment());
        var entry = BinaryEntry("bomb", "1.0", target);

        var failure = await Assert.ThrowsAsync<AcpInstallException>(
            () => installer.InstallAsync(entry, "linux-x86_64", allowUnverified: false, null, ct));

        Assert.Contains("compression-ratio", failure.Message, StringComparison.Ordinal);
        Assert.Empty(installer.Installed());
    }

    [Fact]
    public async Task Removing_or_retargeting_an_acp_provider_forgets_its_probed_surface()
    {
        var ct = TestContext.Current.CancellationToken;
        using var http = new HttpClient();
        var dataRoot = Path.Combine(root, "surface-data");
        Directory.CreateDirectory(dataRoot);
        var services = new ProviderServices(Path.Combine(root, "surface-settings.json"), dataRoot, http);
        const string providerId = "acp-surface-forget";
        var initial = AcpDefinitions.New([], "Surface", providerId) with
        {
            Acp = new AcpProviderConfig("old-agent", [], new Dictionary<string, string?>(), null, "gemini", "1.0"),
        };
        await services.SaveAsync([initial], null, services.Catalog.DefaultContextWindow, cancellationToken: ct);
        try
        {
            AcpModelSurface.Shared.Set(providerId, ["old-model"], []);
            var retargeted = initial with
            {
                Acp = initial.Acp! with { Command = "new-agent" },
            };
            await services.SaveAsync([retargeted], null, services.Catalog.DefaultContextWindow, cancellationToken: ct);
            Assert.Null(AcpModelSurface.Shared.ModelsOf(providerId));

            AcpModelSurface.Shared.Set(providerId, ["old-model"], []);
            await services.SaveAsync([], null, services.Catalog.DefaultContextWindow, cancellationToken: ct);
            Assert.Null(AcpModelSurface.Shared.ModelsOf(providerId));
        }
        finally
        {
            AcpModelSurface.Shared.Forget(providerId);
        }
    }

    [Fact]
    public async Task Icon_fetch_rejects_non_https_urls_without_a_request()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new StaticFiles();
        using var http = new HttpClient(handler);
        var installer = new AcpInstaller(http, Path.Combine(root, "icon-data"));

        Assert.Null(await installer.FetchIconAsync("agent", "http://registry.invalid/icon.svg", ct));
        Assert.Null(await installer.FetchIconAsync("agent", "file:///C:/icon.svg", ct));
        Assert.Equal(0, handler.Requests);
    }

    [Fact]
    public void Provider_models_file_round_trips_acp_surface_entries()
    {
        var lists = new Dictionary<string, ProviderModelList>(StringComparer.Ordinal)
        {
            ["http-1"] = new(["m1"], new Dictionary<string, ModelMetadata>(StringComparer.Ordinal)),
        };
        var acp = new Dictionary<string, AcpSurfaceSnapshot>(StringComparer.Ordinal)
        {
            ["acp-rt"] = new(
                ["m-a", "m-b"],
                new Dictionary<string, AcpModelThinking>(StringComparer.Ordinal)
                {
                    ["m-a"] = new([ThinkingEffort.Off, ThinkingEffort.Low, ThinkingEffort.High], ["turbo"]),
                    ["m-b"] = new([ThinkingEffort.Off, ThinkingEffort.Max], []),
                },
                [ThinkingEffort.Off, ThinkingEffort.Medium],
                ["custom-step"]),
        };

        var payload = ProviderModelsFile.Write(lists, acp);

        using (var doc = JsonDocument.Parse(payload))
        {
            var acpEntry = doc.RootElement.GetProperty("acp").GetProperty("acp-rt");
            Assert.Equal(["m-a", "m-b"], [.. acpEntry.GetProperty("models").EnumerateArray().Select(static x => x.GetString()!)]);
            Assert.Equal(["off", "medium"], [.. acpEntry.GetProperty("fallbackSteps").EnumerateArray().Select(static x => x.GetString()!)]);
            Assert.Equal(["custom-step"], [.. acpEntry.GetProperty("fallbackUnmapped").EnumerateArray().Select(static x => x.GetString()!)]);
            Assert.Equal(["off", "low", "high"], [.. acpEntry.GetProperty("thinking").GetProperty("m-a").GetProperty("steps").EnumerateArray().Select(static x => x.GetString()!)]);
            Assert.Equal(["turbo"], [.. acpEntry.GetProperty("thinking").GetProperty("m-a").GetProperty("unmapped").EnumerateArray().Select(static x => x.GetString()!)]);
        }

        Assert.True(ProviderModelsFile.TryRead(payload, out var readLists, out var readAcp, out var error), error);
        Assert.Equal(["m1"], readLists["http-1"].Ids);
        var roundTripped = Assert.Single(readAcp);
        Assert.Equal("acp-rt", roundTripped.Key);
        Assert.Equal(["m-a", "m-b"], roundTripped.Value.Models);
        Assert.Equal([ThinkingEffort.Off, ThinkingEffort.Medium], roundTripped.Value.FallbackSteps);
        Assert.Equal(["custom-step"], roundTripped.Value.FallbackUnmapped);
        Assert.Equal([ThinkingEffort.Off, ThinkingEffort.Low, ThinkingEffort.High], roundTripped.Value.Thinking["m-a"].Steps);
        Assert.Equal(["turbo"], roundTripped.Value.Thinking["m-a"].Unmapped);
        Assert.Equal([ThinkingEffort.Off, ThinkingEffort.Max], roundTripped.Value.Thinking["m-b"].Steps);
        Assert.Empty(roundTripped.Value.Thinking["m-b"].Unmapped);
    }

    [Fact]
    public async Task Acp_model_surface_attach_hydrates_persisted_entries_without_cross_contaminating_previous_cache()
    {
        var ct = TestContext.Current.CancellationToken;
        var path1 = Path.Combine(root, "cache-1.json");
        var path2 = Path.Combine(root, "cache-2.json");
        await File.WriteAllBytesAsync(
            path1,
            ProviderModelsFile.Write(
                new Dictionary<string, ProviderModelList>(StringComparer.Ordinal),
                new Dictionary<string, AcpSurfaceSnapshot>(StringComparer.Ordinal)
                {
                    ["acp-cache-1"] = new(
                        ["c1-m1"],
                        new Dictionary<string, AcpModelThinking>(StringComparer.Ordinal)
                        {
                            ["c1-m1"] = new([ThinkingEffort.Off, ThinkingEffort.High], ["ultra"]),
                        },
                        [ThinkingEffort.Off, ThinkingEffort.Low],
                        ["fb-1"]),
                }),
            ct);
        await File.WriteAllBytesAsync(
            path2,
            ProviderModelsFile.Write(
                new Dictionary<string, ProviderModelList>(StringComparer.Ordinal),
                new Dictionary<string, AcpSurfaceSnapshot>(StringComparer.Ordinal)
                {
                    ["acp-cache-2"] = new(
                        ["c2-m1"],
                        new Dictionary<string, AcpModelThinking>(StringComparer.Ordinal)
                        {
                            ["c2-m1"] = new([ThinkingEffort.Off, ThinkingEffort.Max], []),
                        },
                        [ThinkingEffort.Off, ThinkingEffort.Medium],
                        []),
                }),
            ct);

        var cache1 = new ProviderModelCache(path1);
        var cache2 = new ProviderModelCache(path2);
        await Task.WhenAll(cache1.Loaded, cache2.Loaded);
        var surface = new AcpModelSurface();

        surface.Attach(cache1);
        Assert.Equal(["c1-m1"], surface.ModelsOf("acp-cache-1"));
        Assert.Equal([ThinkingEffort.Off, ThinkingEffort.High], surface.ThinkingStepsFor("acp-cache-1", "c1-m1"));
        Assert.Equal(["ultra"], surface.UnmappedFor("acp-cache-1", "c1-m1"));
        Assert.Equal([ThinkingEffort.Off, ThinkingEffort.Low], surface.ThinkingStepsFor("acp-cache-1", "unknown"));
        Assert.Equal(["fb-1"], surface.UnmappedFor("acp-cache-1", "unknown"));

        surface.Attach(cache2);
        Assert.Null(surface.ModelsOf("acp-cache-1"));
        Assert.Equal([ThinkingEffort.Off], surface.ThinkingStepsFor("acp-cache-1", "c1-m1"));
        Assert.Empty(surface.UnmappedFor("acp-cache-1", "c1-m1"));
        Assert.Equal(["c2-m1"], surface.ModelsOf("acp-cache-2"));
        Assert.Equal([ThinkingEffort.Off, ThinkingEffort.Max], surface.ThinkingStepsFor("acp-cache-2", "c2-m1"));
        Assert.Equal([ThinkingEffort.Off, ThinkingEffort.Medium], surface.ThinkingStepsFor("acp-cache-2", "unknown"));
    }

    [Fact]
    public async Task Session_runtime_surfaces_acp_usage_and_updates_model_surface_on_config_change()
    {
        var ct = TestContext.Current.CancellationToken;
        var providerId = "acp-rt-" + Guid.NewGuid().ToString("N");
        var dataRoot = Path.Combine(root, "runtime-data");
        Directory.CreateDirectory(dataRoot);
        var store = TempDirectories.Own(root, new SqliteSessionStore(dataRoot));
        var created = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(root, "acp-runtime"), ct);
        using var http = new HttpClient();
        var secrets = new ProviderSecretStore(dataRoot);
        var credentials = new ProviderCredentials(http, secrets);
        var acpDefinition = new ProviderDefinition
        {
            Id = providerId,
            PresetId = "custom",
            DisplayName = "ACP Runtime",
            Protocol = ProviderProtocol.Acp,
            BaseUrl = string.Empty,
            CredentialKind = ProviderCredentialKind.None,
            Models = ["gemini-4-neon", "gemini-4-carbon"],
            DefaultModel = "gemini-4-neon",
            Overrides = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal),
            Acp = new AcpProviderConfig("fake-agent", [], new Dictionary<string, string?>(), null, null, null),
        };
        var catalog = ProviderCatalog.Create([acpDefinition], providerId, secrets, credentials);

        await using var agent = new FakeAcpAgent();
        agent.PromptHandler = async prompt =>
        {
            await agent.SendUpdateAsync(prompt.SessionId, new { sessionUpdate = "usage_update", used = 42_000, size = 200_000 });
            await agent.SendUpdateAsync(
                prompt.SessionId,
                new
                {
                    sessionUpdate = "config_option_update",
                    configOptions = new object[]
                    {
                        new
                        {
                            id = "model",
                            name = "Model",
                            category = "model",
                            type = "select",
                            currentValue = "gemini-4-carbon",
                            options = new[] { new { value = "gemini-4-carbon", name = "gemini-4-carbon" } },
                        },
                        new
                        {
                            id = "thought_level",
                            name = "Thinking",
                            category = "thought_level",
                            type = "select",
                            currentValue = "medium",
                            options = new[]
                            {
                                new { value = "minimal", name = "Minimal" },
                                new { value = "medium", name = "Medium" },
                                new { value = "max", name = "Max" },
                            },
                        },
                    },
                });
            await prompt.ChunkAsync("runtime ok");
            await prompt.FinishAsync();
        };

        AcpModelSurface.Shared.Set(providerId, ["gemini-4-neon", "gemini-4-carbon"], []);
        try
        {
            var services = new AgentRuntimeServices(
                ProviderFactory: _ => throw new InvalidOperationException("ACP path does not use HTTP provider factory"),
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Own(root, new SqliteTodoStore(dataRoot)),
                Model: new ModelSettings("gemini-4-neon", ThinkingEffort.Off, ProviderId: providerId))
            {
                Providers = () => catalog,
                TitleHook = _ => new TitleHookResult("acp runtime"),
                AcpChannelFactory = options => new AcpChannel(
                    options,
                    store,
                    transcriptSummary: null,
                    connect: (onMessage, token) => AcpClient.ConnectAsync(agent.ClientInput, agent.ClientOutput, "test", onMessage, token)),
            };

            using var runtime = new SessionRuntime(services, created);
            var measured = new List<(int Used, int? Size)>();
            runtime.AcpContextMeasured += (used, size) => measured.Add((used, size));

            await runtime.RunTurnAsync("hello acp", [], static _ => { }, ct);

            Assert.Equal((42_000, 200_000), Assert.Single(measured));
            Assert.Equal(
                [ThinkingEffort.Off, ThinkingEffort.Minimal, ThinkingEffort.Medium, ThinkingEffort.Max],
                AcpModelSurface.Shared.ThinkingStepsFor(providerId, "gemini-4-carbon"));
        }
        finally
        {
            AcpModelSurface.Shared.Forget(providerId);
        }
    }

    [Fact]
    public async Task Spawn_resolver_models_tool_and_agent_defaults_accept_probed_acp_and_reject_unprobed_acp()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new ProviderCatalogFixture();
        var acpConfig = new AcpProviderConfig("fake-agent", [], new Dictionary<string, string?>(), null, null, null);
        var catalog = fixture.Create(
            "google-antigravity-acp",
            new FixtureProvider(
                "google-antigravity-acp",
                "Google Antigravity acp",
                ["gemini-4-neon"],
                Protocol: ProviderProtocol.Acp,
                Acp: acpConfig),
            new FixtureProvider(
                "unprobed-acp",
                "Unprobed ACP",
                [],
                Protocol: ProviderProtocol.Acp,
                Acp: acpConfig));

        Assert.True(catalog.SelectableForSubAgent("google-antigravity-acp"));
        Assert.False(catalog.SelectableForSubAgent("unprobed-acp"));
        Assert.False(catalog.SelectableOutsideRoot("google-antigravity-acp"));
        Assert.False(catalog.SelectableOutsideRoot("unprobed-acp"));

        var resolver = new SpawnModelResolver(() => catalog);
        var current = new ModelSettings("gemini-4-neon", ThinkingEffort.Off, null, "google-antigravity-acp");
        var resolved = resolver.Resolve(new SpawnModelRequest("gemini-4-neon", "Google Antigravity acp", null, current));
        Assert.Null(resolved.Error);
        Assert.Equal(new ModelSettings("gemini-4-neon", ThinkingEffort.Off, null, "google-antigravity-acp"), resolved.Settings);

        var unprobedChoice = resolver.Resolve(new SpawnModelRequest(null, "unprobed-acp", null, current));
        Assert.Null(unprobedChoice.Settings);
        Assert.Contains("unknown provider 'unprobed-acp'", unprobedChoice.Error, StringComparison.Ordinal);

        var modelsTool = new ModelsTool(() => catalog, null);
        var modelsResult = await modelsTool.InvokeAsync(
            new ToolCall("c1", ModelsTool.Name, "{}"),
            new ToolContext("s1", root),
            ct);
        Assert.False(modelsResult.IsError);
        Assert.StartsWith("models: 1 provider, 1 model\n", modelsResult.Text, StringComparison.Ordinal);
        Assert.Contains("google-antigravity-acp (Google Antigravity acp)", modelsResult.Text, StringComparison.Ordinal);
        Assert.Contains("gemini-4-neon", modelsResult.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("unprobed-acp", modelsResult.Text, StringComparison.Ordinal);

        var settingsPath = Path.Combine(root, "acp-subagent-defaults.json");
        await File.WriteAllTextAsync(
            settingsPath,
            """
            {
              "agents": {
                "worker": { "providerId": "google-antigravity-acp", "model": "gemini-4-neon", "thinking": "off" },
                "compaction": { "providerId": "google-antigravity-acp", "model": "gemini-4-neon", "thinking": "off" }
              }
            }
            """,
            ct);
        var defaultsStore = new AgentDefaultsStore(settingsPath);
        Assert.Equal(
            new ModelSettings("gemini-4-neon", ThinkingEffort.Off, null, "google-antigravity-acp"),
            defaultsStore.ResolveSubAgent(AgentIds.Worker, catalog));
        Assert.Null(defaultsStore.ResolveCompaction(catalog));
    }

    private static Dictionary<string, string?> Environment(params (string Name, string Value)[] pairs)
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (name, value) in pairs)
        {
            environment[name] = value;
        }

        return environment;
    }

    private static AcpRegistryEntry BinaryEntry(string id, string version, AcpBinaryTarget target) =>
        new(id, id, "d", version, null, new AcpDistribution(target, null));

    private static AcpRegistryEntry ZipEntry(
        string id,
        string name,
        string version,
        string platform,
        string url,
        byte[] archive,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> environment) =>
        new(
            id,
            name,
            "d",
            version,
            null,
            new AcpDistribution(ZipTarget(platform, url, archive, "bin/agent.sh", arguments, environment), null));

    private static AcpBinaryTarget ZipTarget(
        string platform,
        string url,
        byte[] archive,
        string command,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> environment) =>
        new(platform, url, Convert.ToHexStringLower(SHA256.HashData(archive)), command, arguments, environment);

    private static async Task<string> Sha256OfAsync(string path, CancellationToken ct) =>
        Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(path, ct)));

    private static byte[] CreateZipBytes(params (string Name, string Content)[] entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        }

        return stream.ToArray();
    }

    private static void CreateTarGz(string path, params (string Name, string Content)[] entries)
    {
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Optimal);
        using var writer = new TarWriter(gzip, TarEntryFormat.Pax);
        foreach (var (name, content) in entries)
        {
            using var data = new MemoryStream(Encoding.UTF8.GetBytes(content));
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = data });
        }
    }

    private static byte[] Gzip(byte[] content)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(content);
        }

        return output.ToArray();
    }

    private static void AssertExecutable(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.True((File.GetUnixFileMode(path) & UnixFileMode.UserExecute) != 0, $"'{path}' is not executable.");
        }
    }

    private static void CreateArchive(string path, params (string Name, string Content)[] entries)
    {
        using var stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = archive.CreateEntry(name);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(content);
        }
    }

    /// <summary>One process-wide model surface is shared by every catalogue; the tests use ids of their own and forget them.</summary>
    private sealed class AcpCatalogFixture(string root) : IAsyncDisposable
    {
        private readonly HttpClient http = new();
        private readonly ProviderSecretStore secrets = new(Path.Combine(root, "catalog-" + Guid.NewGuid().ToString("N")));

        public ProviderCatalog Create(string defaultId, bool acpFirst)
        {
            var acp = AcpDefinition();
            var httpProvider = new ProviderDefinition
            {
                Id = "http-1",
                PresetId = "custom",
                DisplayName = "HTTP",
                Protocol = ProviderProtocol.OpenAiCompatible,
                BaseUrl = "https://example.invalid",
                CredentialKind = ProviderCredentialKind.ApiKey,
                Models = ["m-http"],
                DefaultModel = "m-http",
                Overrides = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal),
            };
            ProviderDefinition[] definitions = acpFirst ? [acp, httpProvider] : [httpProvider, acp];
            return ProviderCatalog.Create(definitions, defaultId, secrets, new ProviderCredentials(http, secrets));
        }

        public ProviderCatalog CreateOnlyAcp(string defaultId) =>
            ProviderCatalog.Create([AcpDefinition()], defaultId, secrets, new ProviderCredentials(http, secrets));

        private static ProviderDefinition AcpDefinition() => new()
        {
            Id = "acp-1",
            PresetId = "custom",
            DisplayName = "ACP agent",
            Protocol = ProviderProtocol.Acp,
            BaseUrl = string.Empty,
            CredentialKind = ProviderCredentialKind.None,
            Models = [],
            DefaultModel = string.Empty,
            Overrides = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal),
            Acp = new AcpProviderConfig("claude-agent-acp", [], new Dictionary<string, string?>(), null, AcpAgentIds.ClaudeCode, "1.0"),
        };

        public ValueTask DisposeAsync()
        {
            http.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>An HTTP handler serving the few named payloads a test registered and 404 for everything else.</summary>
    private sealed class StaticFiles : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> files = new(StringComparer.Ordinal);

        public int Requests { get; private set; }

        public void Add(string url, byte[] content) => files[url] = content;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var key = request.RequestUri?.ToString() ?? string.Empty;
            if (files.TryGetValue(key, out var content))
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
                response.Content.Headers.ContentLength = content.Length;
                return Task.FromResult(response);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
