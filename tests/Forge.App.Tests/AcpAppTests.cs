using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Xunit;
using Forge.Abstractions;
using Forge.Acp;
using Forge.Acp.Protocol;
using Forge.Acp.Registry;
using Forge.App.Providers;
using Forge.App.Settings;
using Forge.Core.Providers;
using Forge.Core.Storage;

namespace Forge.App.Tests;

/// <summary>
/// The App side of the ACP provider and the removed Claude direct disguise: provider_sessions storage and lifecycle, the
/// registry installer over a local archive, the old settings.json migration, the root-only predicate and the thinking-step
/// source (forge-core-storage R5, forge-app-settings R6-R10).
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

    // forge-core-storage/R5: provider_sessions round-trips, is deleted with the session and is invalidated by archive/restore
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

    // forge-core-storage/R5: deleting one session's continuation leaves every other session's row alone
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

    // forge-core-storage/R5: restoring an archived session (status back to Active) invalidates a continuation row that names it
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

    // forge-core-storage/R5: a database last written at v23 gains provider_sessions at step 24 and round-trips through it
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
            Assert.Equal(24L, await version.ExecuteScalarAsync(ct));
        }
    }

    // forge-acp/R4, forge-core-storage/R5: a branch rename invalidates the continuation of the renamed branch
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
                ChildDriver = "user",
            },
            ct);
        await store.SaveAsync(new ProviderSession(other.Id, "claude", "agent-2", worktree, "feature-c", null, null, DateTimeOffset.UtcNow), ct);

        var changed = await store.RenameBranchAsync("p", worktree, "old-name", "new-name", ct);

        Assert.True(changed > 0);
        Assert.Null(await store.GetAsync(created.Id, ct));
        // A session on another branch of the same worktree keeps its continuation: a rename only moves the old branch.
        Assert.NotNull(await store.GetAsync(other.Id, ct));
    }

    // forge-app-settings/R10: a stored claude-subscription entry never connects, is reported as removed and is dropped on save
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

    // forge-app-settings/R8, forge-acp/R9: an ACP provider never becomes the default model and is not a candidate outside the root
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

    // forge-app-settings/R7, forge-app-settings/R8: with only an unprobed ACP provider there is no default and no default model settings
    [Fact]
    public async Task An_unprobed_acp_provider_never_becomes_the_default()
    {
        await using var fixture = new AcpCatalogFixture(root);
        var catalog = fixture.CreateOnlyAcp("acp-1");

        Assert.Null(catalog.Default);
        Assert.Equal(string.Empty, catalog.DefaultModelSettings.Model);
    }

    // forge-app-settings/R9, forge-acp/R8: thinking steps of an ACP model come from the agent's configOptions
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

    // forge-app-settings/R7: an ACP provider with no probed models is 「已安装，未探测」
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

    // forge-app-settings/R6: the installer verifies the checksum, rejects a zip-slip archive and only answers a runner command for npx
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
            new AcpDistribution(AcpInstallKind.Binary, new AcpBinaryTarget("linux-x64", "https://registry.invalid/good.zip", goodSha, "bin/agent.sh", ["--acp"]), null, []));
        var result = await installer.InstallAsync(entry, "linux-x64", progress: null, ct);

        Assert.True(File.Exists(result.Command));
        Assert.Equal(["--acp"], result.Arguments);
        var installed = installer.InstalledOf("gemini", "linux-x64");
        Assert.NotNull(installed);
        Assert.Equal(goodSha, installed!.Marker.Sha256);
        Assert.Equal(64, installed.Marker.Sha256!.Length);

        // A wrong checksum is refused and puts nothing under agents/.
        var bad = entry with
        {
            Id = "bad-sha",
            Distribution = entry.Distribution with { Target = entry.Distribution.Target! with { Sha256 = new string('0', 64) } },
        };
        var failure = await Assert.ThrowsAsync<AcpInstallException>(() => installer.InstallAsync(bad, "linux-x64", null, ct));
        Assert.Contains("SHA-256", failure.Message, StringComparison.Ordinal);
        Assert.Null(installer.InstalledOf("bad-sha", "linux-x64"));

        // A zip-slip archive fails extraction and leaves no installed tree.
        var slip = Path.Combine(root, "slip.zip");
        CreateArchive(slip, ("../escape.txt", "x"), ("bin/agent.sh", "#!/bin/sh\n"));
        var slipSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(slip, ct)));
        handler.Add("https://registry.invalid/slip.zip", await File.ReadAllBytesAsync(slip, ct));
        var slipEntry = entry with
        {
            Id = "slip",
            Distribution = entry.Distribution with { Target = entry.Distribution.Target! with { Url = "https://registry.invalid/slip.zip", Sha256 = slipSha } },
        };
        await Assert.ThrowsAsync<AcpInstallException>(() => installer.InstallAsync(slipEntry, "linux-x64", null, ct));
        Assert.Null(installer.InstalledOf("slip", "linux-x64"));
        Assert.False(File.Exists(Path.Combine(root, "escape.txt")));
    }

    // forge-app-settings/R6: an npx-style entry downloads nothing and answers the runner command; a missing runner is refused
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
            new AcpDistribution(AcpInstallKind.Npx, null, runner, ["--yes", "@x/copilot"]));

        var result = await installer.InstallAsync(entry, "linux-x64", null, ct);

        Assert.Equal(runner, result.Command);
        Assert.Equal(["--yes", "@x/copilot"], result.Arguments);
        Assert.Empty(installer.Installed());

        var missing = entry with
        {
            Id = "missing-runner",
            Distribution = new AcpDistribution(AcpInstallKind.Uvx, null, "forge-acp-absent-uvx", ["copilot"]),
        };
        var failure = await Assert.ThrowsAsync<AcpInstallException>(() => installer.InstallAsync(missing, "linux-x64", null, ct));
        Assert.Contains("forge-acp-absent-uvx", failure.Message, StringComparison.Ordinal);
        Assert.Contains("PATH", failure.Message, StringComparison.Ordinal);
    }

    // forge-app-settings/R7: an ACP provider is edited through its own fields (no HTTP URL, key or protocol) and keeps the registry id and version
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

    // forge-app-settings/R10: a stored claude-subscription entry is listed on the settings page as removed, pointing at the ACP Claude Code entry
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

        public void Add(string url, byte[] content) => files[url] = content;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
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
