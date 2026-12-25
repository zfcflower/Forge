using Forge.App.Composition;
using Forge.PluginRuntime;
using Forge.WorkerHost;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The one-shot upgrade of the removed approval store: a <c>Disabled</c> record switches its plugin off, an
/// <c>Uninstalled</c> one loses its directory, and the approval files and any staged draft under the plugins root are
/// removed afterwards. A start without approval files changes nothing but still clears the leftover draft directory.
/// </summary>
public sealed class LegacyPluginStateMigrationTests : IDisposable
{
    private static string Source(string toolName) =>
        $$"""
        using System.Threading;
        using System.Threading.Tasks;
        using Forge.Plugin.Sdk;

        public sealed record PingArgs([property: PluginParameter("x")] string X);

        [Plugin]
        public sealed class PingPlugin
        {
            [PluginTool("{{toolName}}", "Pings", SideEffect = ToolSideEffect.ReadOnly)]
            public Task<PluginToolResult> Ping(PingArgs args, PluginToolContext context, CancellationToken ct) =>
                Task.FromResult(new PluginToolResult("pong:" + args.X));
        }
        """;

    private readonly string workspace = TempDirectories.Create("forge-legacy-approval");

    public void Dispose() => TempDirectories.Delete(workspace);

    [Fact]
    public async Task Disabled_records_switch_the_plugin_off_uninstalled_ones_lose_their_directory_and_the_approval_files_go()
    {
        var ct = TestContext.Current.CancellationToken;
        var hostData = Path.Combine(workspace, "data");
        var pluginsDirectory = Path.Combine(hostData, "plugins");
        Directory.CreateDirectory(pluginsDirectory);
        await using var runtime = CreateRuntime(hostData, pluginsDirectory);
        await InstallAsync(runtime, "alpha.plugin", "1.0.0", "alpha_ping", ct);
        await InstallAsync(runtime, "beta.plugin", "1.0.0", "beta_ping", ct);

        var databasePath = Path.Combine(hostData, "approvals.db");
        WriteApprovalDatabase(
            databasePath,
            ("alpha.plugin", "1.0.0", "Disabled"),
            ("beta.plugin", "1.0.0", "Uninstalled"));
        var pending = Path.Combine(pluginsDirectory, ".pending", "stale.plugin");
        Directory.CreateDirectory(pending);
        await File.WriteAllTextAsync(Path.Combine(pending, "manifest.json"), "{}", ct);
        var legacyJson = Path.Combine(hostData, "approvals.json");
        await File.WriteAllTextAsync(legacyJson, "[]", ct);
        var migratedJson = legacyJson + ".migrated";
        await File.WriteAllTextAsync(migratedJson, "[]", ct);

        LegacyPluginStateMigration.Run(hostData, pluginsDirectory, runtime);

        var alpha = Assert.Single(await runtime.ListInstalledAsync(ct), item => item.PluginId == "alpha.plugin");
        Assert.Equal((false, false), (alpha.Enabled, alpha.IsRunnable));
        Assert.DoesNotContain(await runtime.ListInstalledAsync(ct), item => item.PluginId == "beta.plugin");
        Assert.False(Directory.Exists(Path.Combine(pluginsDirectory, "beta.plugin")));
        Assert.False(Directory.Exists(Path.Combine(pluginsDirectory, ".pending")));
        Assert.False(File.Exists(databasePath));
        Assert.False(File.Exists(databasePath + "-wal"));
        Assert.False(File.Exists(databasePath + "-shm"));
        Assert.False(File.Exists(legacyJson));
        Assert.False(File.Exists(migratedJson));
    }

    [Fact]
    public async Task A_start_without_approval_files_leaves_installed_plugins_enabled_and_still_clears_a_leftover_draft()
    {
        var ct = TestContext.Current.CancellationToken;
        var hostData = Path.Combine(workspace, "data");
        var pluginsDirectory = Path.Combine(hostData, "plugins");
        Directory.CreateDirectory(pluginsDirectory);
        await using var runtime = CreateRuntime(hostData, pluginsDirectory);
        await InstallAsync(runtime, "alpha.plugin", "1.0.0", "alpha_ping", ct);
        var pending = Path.Combine(pluginsDirectory, ".pending");
        Directory.CreateDirectory(pending);

        LegacyPluginStateMigration.Run(hostData, pluginsDirectory, runtime);

        var alpha = Assert.Single(await runtime.ListInstalledAsync(ct));
        Assert.Equal((true, true), (alpha.Enabled, alpha.IsRunnable));
        Assert.False(Directory.Exists(pending));
    }

    private static PluginRuntimeService CreateRuntime(string hostData, string pluginsDirectory) =>
        new(new PluginRuntimeOptions
        {
            PluginsDirectory = pluginsDirectory,
            DataDirectory = hostData,
            WorkerExecutablePath = WorkerHostOptions.Locate(),
        });

    private static async Task InstallAsync(
        PluginRuntimeService runtime,
        string pluginId,
        string version,
        string toolName,
        CancellationToken ct)
    {
        var result = await runtime.InstallSourceAsync(
            new PluginInstallRequest { PluginId = pluginId, Version = version, Source = Source(toolName) },
            ct);
        Assert.True(
            result.Success,
            result.ErrorText ?? string.Join("\n", result.Diagnostics.Select(static diagnostic => diagnostic.Message)));
    }

    private static void WriteApprovalDatabase(string path, params (string PluginId, string Version, string Status)[] rows)
    {
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using (var create = connection.CreateCommand())
        {
            create.CommandText =
                "CREATE TABLE plugin_approval (plugin_id TEXT NOT NULL, version TEXT NOT NULL, status TEXT NOT NULL, PRIMARY KEY (plugin_id, version))";
            create.ExecuteNonQuery();
        }

        foreach (var row in rows)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO plugin_approval (plugin_id, version, status) VALUES ($id, $version, $status)";
            insert.Parameters.AddWithValue("$id", row.PluginId);
            insert.Parameters.AddWithValue("$version", row.Version);
            insert.Parameters.AddWithValue("$status", row.Status);
            insert.ExecuteNonQuery();
        }
    }
}
