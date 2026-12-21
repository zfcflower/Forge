using Forge.Abstractions;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The v35 ladder step removes the plan approval columns and the plan revision history, and drops <c>todos.baseline_tree</c>.
/// A database written at v34 keeps its plan summary text, timestamps and checklist rows while the removed table and columns
/// disappear.
/// </summary>
public sealed class PlanSummarySchemaMigrationTests : IDisposable
{
    private const string Session = "s1";
    private const string SummaryText = "## Summary\nSurvives the migration.\n## Changes\n- One\n## Testing\n- Tests";
    private readonly string directory = TempDirectories.Create("forge-v35-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task A_v34_database_upgrades_to_v35_keeping_the_plan_summary_text_and_dropping_removed_schema()
    {
        Directory.CreateDirectory(directory);
        string stepId;
        await using (var sessions = new SqliteSessionStore(directory))
        {
            await sessions.CreateAsync(new SessionCreate(directory, "Root"), CancellationToken.None);
        }

        await using (var todos = new SqliteTodoStore(directory))
        {
            await todos.SetPlanSummaryAsync(Session, SummaryText, CancellationToken.None);
            var group = await todos.FindOrCreateGroupAsync(Session, "Plan", CancellationToken.None);
            var step = await todos.AddAsync(new TodoAddRequest(Session, "Keep me", GroupId: group.Id), CancellationToken.None);
            stepId = step.Id;
            await todos.UpdateAsync(
                step.Id,
                null,
                TodoStatus.InProgress,
                null,
                new TodoStepFields(Summary: "Kept summary"),
                CancellationToken.None);
        }

        // Rewrite the file into the shape a v34 build left: the two approval-adjacent tables/columns present again.
        await RewriteAsV34Async();

        await using (var sessions = new SqliteSessionStore(directory))
        {
            await sessions.ListSessionsAsync(null, CancellationToken.None);
        }

        await using (var todos = new SqliteTodoStore(directory))
        {
            var summary = await todos.GetPlanSummaryAsync(Session, CancellationToken.None);
            Assert.NotNull(summary);
            Assert.Equal(SummaryText, summary!.Text);
            var step = Assert.Single(await todos.ListAsync(Session, CancellationToken.None), item => item.Id == stepId);
            Assert.Equal("Keep me", step.Title);
            Assert.Equal("Kept summary", step.Summary);
        }

        Assert.Equal(StorageSchema.Version, await ReadUserVersionAsync());
        var schema = await ReadSchemaAsync();
        Assert.DoesNotContain(schema.PlanSummaryColumns, column => column is "approved_text_hash" or "approved_steps_fp" or "approved_at");
        Assert.Contains("updated_at", schema.PlanSummaryColumns);
        Assert.False(schema.HasPlanSummaryRevisions);
        Assert.DoesNotContain("baseline_tree", schema.TodoColumns);
    }

    private async Task RewriteAsV34Async()
    {
        SqliteConnection.ClearAllPools();
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "forge.db"),
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
            }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DROP TABLE plan_summaries;
            CREATE TABLE plan_summaries (
                session_id TEXT PRIMARY KEY,
                text       TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                approved_text_hash TEXT NULL,
                approved_steps_fp  TEXT NULL,
                approved_at        TEXT NULL
            );
            INSERT INTO plan_summaries (session_id, text, updated_at)
                VALUES ($session, $text, $at);
            CREATE TABLE plan_summary_revisions (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id  TEXT NOT NULL,
                text        TEXT NOT NULL,
                replaced_at TEXT NOT NULL
            );
            INSERT INTO plan_summary_revisions (session_id, text, replaced_at)
                VALUES ('s1', 'old text', '2026-01-01T00:00:00.0000000+00:00');
            ALTER TABLE todos ADD COLUMN baseline_tree TEXT NULL;
            UPDATE todos SET baseline_tree = 'T1';
            PRAGMA user_version = 34;
            """;
        command.Parameters.AddWithValue("$session", Session);
        command.Parameters.AddWithValue("$text", SummaryText);
        command.Parameters.AddWithValue("$at", "2026-01-01T00:00:00.0000000+00:00");
        await command.ExecuteNonQueryAsync();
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

    private async Task<(IReadOnlyList<string> PlanSummaryColumns, bool HasPlanSummaryRevisions, IReadOnlyList<string> TodoColumns)> ReadSchemaAsync()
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
        var planColumns = await ColumnNamesAsync(connection, "plan_summaries");
        var todoColumns = await ColumnNamesAsync(connection, "todos");
        await using var table = connection.CreateCommand();
        table.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'plan_summary_revisions'";
        var revisions = Convert.ToInt64(await table.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) > 0;
        return (planColumns, revisions, todoColumns);
    }

    private static async Task<IReadOnlyList<string>> ColumnNamesAsync(SqliteConnection connection, string table)
    {
        await using var info = connection.CreateCommand();
        info.CommandText = "SELECT name FROM pragma_table_info($table)";
        info.Parameters.AddWithValue("$table", table);
        var columns = new List<string>();
        await using var reader = await info.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(0));
        }

        return columns;
    }
}
