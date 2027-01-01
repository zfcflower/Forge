using Forge.Abstractions;
using Forge.App.Backend;
using Forge.Core.Providers;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

public sealed class ResourceSnapshotTests
{
    [Fact]
    public void Resource_snapshot_reuses_host_projection_and_updates_tool_call_counts()
    {
        var tempRoot = TempDirectories.Create("forge-resource-snapshot-");
        try
        {
            var dataDir = Path.Combine(tempRoot, "data");
            var wsDir = Path.Combine(tempRoot, "ws");
            var otherWsDir = Path.Combine(tempRoot, "other-ws");
            var generalDir = Path.Combine(tempRoot, "general");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(otherWsDir);
            Directory.CreateDirectory(generalDir);
            File.WriteAllText(Path.Combine(wsDir, "AGENTS.md"), "# Workspace rules\n");
            var paths = new ForgeAppPaths(dataDir, Path.Combine(dataDir, "settings.json"), wsDir, generalDir);
            var model = new ForgeConfiguredModel(
                "p-test",
                "Probe",
                "openai-compatible",
                "http://127.0.0.1:9",
                "probe-model",
                "Probe Model",
                null,
                null,
                ThinkingEffort.Off,
                IsConfigured: true);
            using var backend = new ForgeBackendService(paths);
            const string sessionId = "resource-snapshot-session";
            using var lease = backend.LeaseSessionHostForTest(sessionId, model, wsDir);

            var counts = new Dictionary<string, int>(StringComparer.Ordinal) { ["read"] = 2 };
            var first = backend.BuildResourceSnapshot(sessionId, wsDir, counts);
            Assert.True(first.HasHost);
            Assert.Equal(2, Tool(first, "read").Calls);
            Assert.Equal(2, first.TotalToolCalls);

            counts["read"] = 7;
            var second = backend.BuildResourceSnapshot(sessionId, wsDir, counts);
            Assert.Equal(7, Tool(second, "read").Calls);
            Assert.Equal(7, second.TotalToolCalls);
            Assert.Equal(first.TotalTools, second.TotalTools);
            Assert.Equal(first.TotalToolChars, second.TotalToolChars);
            Assert.Equal(first.TotalToolTokens, second.TotalToolTokens);
            Assert.Equal(first.PromptLayers.Count, second.PromptLayers.Count);
            Assert.Equal(first.TotalPromptChars, second.TotalPromptChars);
            Assert.Equal(first.TotalPromptTokens, second.TotalPromptTokens);

            var otherWorkspace = backend.BuildResourceSnapshot(sessionId, otherWsDir, counts);
            var workspaceLayer = otherWorkspace.PromptLayers.Single(static layer => layer.Key == "workspace_agents");
            Assert.EndsWith("/AGENTS.md", workspaceLayer.FileText, StringComparison.Ordinal);
            Assert.NotEqual("AGENTS.md", workspaceLayer.FileText);
            Assert.Equal(second.TotalTools, otherWorkspace.TotalTools);
            Assert.Equal(second.TotalToolCalls, otherWorkspace.TotalToolCalls);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    private static ForgeToolItemRow Tool(ForgeResourceInspectorSnapshot snapshot, string name) =>
        snapshot.ToolCategories.SelectMany(static category => category.Tools).Single(tool => tool.Name == name);
}
