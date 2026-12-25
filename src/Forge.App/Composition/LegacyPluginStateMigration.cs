using System.Text.Json;
using Forge.App.Logging;
using Forge.PluginRuntime;
using Microsoft.Data.Sqlite;
using ZLogger;

namespace Forge.App.Composition;

/// <summary>One row of the removed approval store: the plugin version and the state it was left in.</summary>
internal sealed record LegacyPluginRecord(string PluginId, string Status);

/// <summary>
/// One-shot upgrade of the pre-switch plugin state. The approval store (or its legacy JSON predecessor) said which plugin
/// versions were approved, disabled or uninstalled; with the approval model gone that becomes the plugin's own enabled
/// switch. The approval files and any staged draft left under the plugins root are removed afterwards, so the upgrade
/// leaves nothing of the old model behind and runs as a no-op on every later start.
/// </summary>
internal static class LegacyPluginStateMigration
{
    private const string DatabaseFileName = "approvals.db";

    private const string LegacyJsonFileName = "approvals.json";

    private const string LegacyJsonMigratedSuffix = ".migrated";

    private const string PendingDirectoryName = ".pending";

    /// <summary>
    /// Applies the recorded state to the installed plugins: a disabled version switches its plugin off, an uninstalled one
    /// loses its directory. Must run after the plugin runtime exists and before anything reads the registry.
    /// </summary>
    public static void Run(string hostDataDirectory, string pluginsDirectory, PluginRuntimeService? plugins)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostDataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginsDirectory);

        var databasePath = Path.Combine(hostDataDirectory, DatabaseFileName);
        var jsonPath = Path.Combine(hostDataDirectory, LegacyJsonFileName);
        try
        {
            IReadOnlyList<LegacyPluginRecord> records;
            if (File.Exists(databasePath))
            {
                records = ReadDatabase(databasePath);
            }
            else if (File.Exists(jsonPath))
            {
                records = ReadLegacyJson(jsonPath);
            }
            else
            {
                records = [];
            }

            var disabled = new HashSet<string>(StringComparer.Ordinal);
            var uninstalled = new HashSet<string>(StringComparer.Ordinal);
            foreach (var record in records)
            {
                if (string.Equals(record.Status, "Disabled", StringComparison.Ordinal))
                {
                    disabled.Add(record.PluginId);
                }
                else if (string.Equals(record.Status, "Uninstalled", StringComparison.Ordinal))
                {
                    uninstalled.Add(record.PluginId);
                }
            }

            if (plugins is not null)
            {
                foreach (var pluginId in disabled)
                {
                    Apply(
                        pluginId,
                        async () => await plugins.SetEnabledAsync(pluginId, enabled: false, CancellationToken.None).ConfigureAwait(false));
                }

                foreach (var pluginId in uninstalled)
                {
                    Apply(pluginId, () => plugins.DeletePluginAsync(pluginId, CancellationToken.None));
                }
            }

            DeleteTree(Path.Combine(pluginsDirectory, PendingDirectoryName));
            DeleteFile(databasePath);
            DeleteFile(databasePath + "-wal");
            DeleteFile(databasePath + "-shm");
            DeleteFile(jsonPath);
            DeleteFile(jsonPath + LegacyJsonMigratedSuffix);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Shell.ZLogWarning($"the legacy plugin approval state could not be migrated: {exception.Message}");
        }
    }

    private static IReadOnlyList<LegacyPluginRecord> ReadDatabase(string path)
    {
        // No pooling: the connection must not keep the file open, the migration deletes it right after this read.
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT plugin_id, status FROM plugin_approval";
        var records = new List<LegacyPluginRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            records.Add(new LegacyPluginRecord(reader.GetString(0), reader.GetString(1)));
        }

        return records;
    }

    private static IReadOnlyList<LegacyPluginRecord> ReadLegacyJson(string path)
    {
        var records = new List<LegacyPluginRecord>();
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return records;
        }

        foreach (var element in document.RootElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var pluginId = StringProperty(element, "pluginId");
            var status = StringProperty(element, "status");
            if (!string.IsNullOrWhiteSpace(pluginId) && status is not null)
            {
                records.Add(new LegacyPluginRecord(pluginId, status));
            }
        }

        return records;
    }

    private static string? StringProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static void Apply(string pluginId, Func<Task> action)
    {
        try
        {
            action().GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Shell.ZLogWarning($"the legacy state of plugin '{pluginId}' could not be applied: {exception.Message}");
        }
    }

    private static void DeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLogs.Shell.ZLogWarning($"the legacy approval file '{path}' could not be removed: {exception.Message}");
        }
    }

    private static void DeleteTree(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLogs.Shell.ZLogWarning($"the staged drafts in '{path}' could not be removed: {exception.Message}");
        }
    }
}
