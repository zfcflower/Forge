using Forge.Abstractions;
using Forge.App.Workbench;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The bottom group now starts minimized. Old layouts are folded once on upgrade while every other stored layout value
/// carries over; a v6 layout keeps the user's own expand/collapse choice.
/// </summary>
public sealed class LayoutSnapshotMigrationTests
{
    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task An_old_layout_migrates_to_a_minimized_bottom_group(int version)
    {
        var uiState = new RecordingUiState();
        uiState.Entries["layout"] = (version, $$"""{"version":{{version}},"bottomMinimized":false,"bottomCollapsed":false,"bottomHeight":260}""");

        var snapshot = await new LayoutStateLoader(uiState).ReadLayoutAsync(CancellationToken.None);

        Assert.NotNull(snapshot);
        Assert.Equal(LayoutSnapshot.CurrentVersion, snapshot.Version);
        Assert.True(snapshot.BottomMinimized);
        Assert.Equal(260, snapshot.BottomHeight);
    }

    [Fact]
    public async Task A_current_layout_keeps_the_users_manual_expansion()
    {
        var uiState = new RecordingUiState();
        uiState.Entries["layout"] = (
            LayoutSnapshot.CurrentVersion,
            $$"""{"version":{{LayoutSnapshot.CurrentVersion}},"bottomMinimized":false,"bottomHeight":260}""");

        var snapshot = await new LayoutStateLoader(uiState).ReadLayoutAsync(CancellationToken.None);

        Assert.NotNull(snapshot);
        Assert.False(snapshot.BottomMinimized);
    }

    private sealed class RecordingUiState : IUiStateStore
    {
        public Dictionary<string, (int Version, string Json)> Entries { get; } = new(StringComparer.Ordinal);

        public Task<UiStateEntry?> GetAsync(string key, CancellationToken ct) =>
            Task.FromResult(Entries.TryGetValue(key, out var entry)
                ? new UiStateEntry(key, entry.Version, entry.Json, DateTimeOffset.UnixEpoch)
                : null);

        public Task PutAsync(string key, int version, string json, CancellationToken ct)
        {
            Entries[key] = (version, json);
            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(string key, CancellationToken ct) => Task.FromResult(Entries.Remove(key));
    }
}
