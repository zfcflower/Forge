using Forge.Abstractions;
using Forge.App.Agents;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The 23rd ladder step adds <c>turn_metrics.steps_json</c> to a database that already carries the table, and does nothing to one
/// that never had it. It exists because that column is one of the four the metrics store's shape probe demands: a table without it
/// read as "no table", which switched the whole feature off for the process with nothing in the log — every replayed turn then
/// showed no model, no clock and no tokens, while its steps still came back from the messages. The step that adds the column is
/// therefore what keeps an existing installation's per-turn numbers, and this test is the one that would have caught it missing.
/// </summary>
public sealed class TurnMetricsStepsMigrationTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-steps-v23-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task A_database_that_recorded_turns_before_the_column_keeps_recording_after_it()
    {
        var sessionId = await SeedRecordedTurnAsync();

        // The shape a build from before the column left behind: same rows, one column less, schema 22.
        await RewriteAsOlderSchemaAsync(connection => connection.ExecuteAsync("ALTER TABLE turn_metrics DROP COLUMN steps_json"));

        await using var store = new SqliteSessionStore(directory);
        await using var metrics = new SqliteTurnMetricsStore(directory);

        // Opening the database (what every store does on its first use) runs the ladder: the column is back, and the row that was
        // recorded before it is still readable.
        await store.ListSessionsAsync(null, CancellationToken.None);
        var upgraded = Assert.Single(await metrics.ListAsync(sessionId, CancellationToken.None));
        Assert.Equal("glm-5.3", upgraded.Model);
        Assert.Null(upgraded.StepsJson);

        // The shape probe now answers true, so the recorder writes instead of bypassing itself.
        await using var recorder = new TurnMetricsRecorder(metrics);
        await recorder.Probed;
        Assert.True(recorder.Enabled);

        var row = TurnMetricsRowFactory.Build(
            sessionId,
            2,
            DateTimeOffset.UnixEpoch.AddMinutes(1),
            DateTimeOffset.UnixEpoch.AddMinutes(1).AddSeconds(30),
            error: null,
            rootFailure: null,
            rootInstanceUsage: new TokenUsage(300, 40),
            turnStartUsage: TokenUsage.Empty,
            rootStreamElapsed: TimeSpan.FromSeconds(9),
            turnStartElapsed: TimeSpan.Zero,
            toolCalls: 3,
            provider: "probe",
            model: "glm-5.3",
            effort: null,
            lastSeq: 42,
            stepsJson: """[{"k":0,"n":"read","c":"t1","g":1,"s":0,"e":900,"o":0}]""");
        recorder.Record(row);
        await recorder.DisposeAsync();

        var written = (await metrics.ListAsync(sessionId, CancellationToken.None)).Single(metric => metric.Turn == 2);
        Assert.Equal("glm-5.3", written.Model);
        Assert.Equal(42, written.LastSeq);
        Assert.Equal(row.StepsJson, written.StepsJson);
        Assert.Equal(StorageSchema.Version, await ReadUserVersionAsync());
    }

    /// <summary>One session with one recorded turn, at the schema this build writes.</summary>
    private async Task<string> SeedRecordedTurnAsync()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
        await using var metrics = new SqliteTurnMetricsStore(directory);
        await metrics.WriteAsync(
            new TurnMetric(
                root.Id,
                1,
                DateTimeOffset.UnixEpoch,
                DateTimeOffset.UnixEpoch.AddSeconds(5),
                TurnMetricStatus.Completed,
                "probe",
                "glm-5.3"),
            CancellationToken.None);
        return root.Id;
    }

    /// <summary>Rewrites the database the way a build from before the column would have left it.</summary>
    private async Task RewriteAsOlderSchemaAsync(Func<SqliteConnection, Task> change)
    {
        // Every pooled handle has to go before the file can be changed underneath the stores that just wrote it.
        SqliteConnection.ClearAllPools();
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "forge.db"),
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
            }.ToString());
        await connection.OpenAsync();
        await change(connection);
        await connection.ExecuteAsync("PRAGMA user_version = 22");
    }

    private async Task<int> ReadUserVersionAsync()
    {
        SqliteConnection.ClearAllPools();
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "forge.db"),
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return (int)(long)(await command.ExecuteScalarAsync())!;
    }
}
