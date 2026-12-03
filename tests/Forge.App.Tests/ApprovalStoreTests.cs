using System.Reflection;
using System.Text.Json;
using Forge.Approval;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The approval store's persisted contract (forge-approval "Rules"): a version runs only while all three content hashes
/// still match the approval, a block survives every re-approval, a write that never committed changes neither the
/// database nor the snapshot, an unusable database is refused instead of read as empty, and the one-time legacy import
/// cannot resurrect a revoked approval.
/// </summary>
public sealed class ApprovalStoreTests : IDisposable
{
    private const string Id = "acme.hello";
    private const string Version = "1.0.0";
    private const string Source = "source-hash";
    private const string Dependencies = "dependency-hash";
    private const string Sdk = "forge.sdk/3";

    private readonly string dir = TempDirectories.Create("forge-approval-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string DatabasePath => Path.Combine(dir, ApprovalStore.FileName);

    private static PluginRecord Candidate(string source = Source, string dependencies = Dependencies, string sdk = Sdk) => new()
    {
        PluginId = Id,
        Version = Version,
        SourceHash = source,
        DependencyHash = dependencies,
        SdkVersion = sdk,
    };

    private static PluginRecord Uninstalled(string version) => new()
    {
        PluginId = Id,
        Version = version,
        SourceHash = Source,
        DependencyHash = Dependencies,
        SdkVersion = Sdk,
        Status = PluginStatus.Uninstalled,
    };

    private void Execute(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=false");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // forge-approval/R1
    [Fact]
    public void A_version_runs_only_while_all_three_hashes_still_match_its_approval()
    {
        using var store = new ApprovalStore(dir);

        Assert.Equal(ApprovalOutcome.RequiresApproval, ApprovalEngine.Evaluate(Candidate(), store).Outcome);

        store.SetApproved(Id, Version, Source, Dependencies, Sdk, Ct);

        Assert.Equal(ApprovalOutcome.Allowed, ApprovalEngine.Evaluate(Candidate(), store).Outcome);
        Assert.Equal(ApprovalOutcome.RequiresApproval, ApprovalEngine.Evaluate(Candidate(source: "other"), store).Outcome);
        Assert.Equal(ApprovalOutcome.RequiresApproval, ApprovalEngine.Evaluate(Candidate(dependencies: "other"), store).Outcome);
        Assert.Equal(ApprovalOutcome.RequiresApproval, ApprovalEngine.Evaluate(Candidate(sdk: "other"), store).Outcome);
    }

    // forge-approval/R2
    [Fact]
    public void Approving_again_never_lifts_a_block_and_enable_only_lifts_disabled()
    {
        using var store = new ApprovalStore(dir);
        store.SetApproved(Id, Version, Source, Dependencies, Sdk, Ct);
        store.Disable(Id, Version, Ct);

        Assert.Equal(ApprovalOutcome.Blocked, ApprovalEngine.Evaluate(Candidate(), store).Outcome);
        store.SetApproved(Id, Version, Source, Dependencies, Sdk, Ct);
        Assert.Equal(PluginStatus.Disabled, store.Get(Id, Version)!.Status);
        store.Revoke(Id, Version, Ct);
        Assert.Equal(PluginStatus.Disabled, store.Get(Id, Version)!.Status);

        store.Enable(Id, Version, Ct);
        Assert.Equal(PluginStatus.Approved, store.Get(Id, Version)!.Status);
        Assert.Equal(ApprovalOutcome.Allowed, ApprovalEngine.Evaluate(Candidate(), store).Outcome);

        store.Upsert(Uninstalled("2.0.0"), Ct);
        store.SetApproved(Id, "2.0.0", Source, Dependencies, Sdk, Ct);
        Assert.Equal(PluginStatus.Uninstalled, store.Get(Id, "2.0.0")!.Status);
        store.Enable(Id, "2.0.0", Ct);
        Assert.Equal(PluginStatus.Uninstalled, store.Get(Id, "2.0.0")!.Status);
        Assert.Equal(ApprovalOutcome.Blocked, ApprovalEngine.Evaluate(Candidate() with { Version = "2.0.0" }, store).Outcome);
    }

    // forge-approval/R3
    [Fact]
    public void A_cancelled_write_leaves_the_database_and_the_snapshot_alone()
    {
        using var store = new ApprovalStore(dir);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(
            () => store.SetApproved(Id, Version, Source, Dependencies, Sdk, cancelled.Token));

        Assert.Equal(0, store.Count);
        using var reopened = new ApprovalStore(dir);
        Assert.Equal(0, reopened.Count);
    }

    // forge-approval/R4
    [Fact]
    public void A_write_is_already_on_disk_when_it_returns()
    {
        using var store = new ApprovalStore(dir);
        var written = store.SetApproved(Id, Version, Source, Dependencies, Sdk, Ct);
        Assert.NotNull(written);

        using var other = new ApprovalStore(dir);
        var read = other.Get(Id, Version);

        Assert.NotNull(read);
        var record = read!;
        Assert.Equal(PluginStatus.Approved, record.Status);
        Assert.Equal(written!.ApprovedHash, record.ApprovedHash);
    }

    // forge-approval/R5
    [Fact]
    public void Bytes_that_are_not_a_database_are_refused_instead_of_read_as_empty()
    {
        File.WriteAllBytes(DatabasePath, [1, 2, 3, 4]);

        Assert.Throws<InvalidDataException>(() => new ApprovalStore(dir));
    }

    // forge-approval/R5
    [Fact]
    public void A_directory_where_the_database_belongs_is_refused()
    {
        Directory.CreateDirectory(DatabasePath);

        Assert.Throws<InvalidDataException>(() => new ApprovalStore(dir));
    }

    // forge-approval/R5
    [Fact]
    public void A_schema_written_by_a_newer_build_is_refused()
    {
        using (var store = new ApprovalStore(dir))
        {
            store.SetApproved(Id, Version, Source, Dependencies, Sdk, Ct);
        }

        Execute("PRAGMA user_version = 99;");

        Assert.Throws<InvalidDataException>(() => new ApprovalStore(dir));
    }

    // forge-approval/R5
    [Fact]
    public void A_row_with_an_unknown_status_makes_the_reload_fail()
    {
        using var store = new ApprovalStore(dir);
        store.SetApproved(Id, Version, Source, Dependencies, Sdk, Ct);

        Execute("UPDATE plugin_approval SET created_at = '2026-01-02';");

        Assert.Throws<InvalidDataException>(() => store.Reload());
    }

    // forge-approval/R6
    [Fact]
    public void The_legacy_file_is_imported_once_and_a_revoked_approval_does_not_come_back()
    {
        var legacy = new PluginRecord
        {
            PluginId = Id,
            Version = Version,
            SourceHash = Source,
            DependencyHash = Dependencies,
            SdkVersion = Sdk,
            Status = PluginStatus.Approved,
            ApprovedHash = Hashing.ApprovalFingerprint(Source, Dependencies, Sdk),
            CreatedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
        };
        File.WriteAllText(
            Path.Combine(dir, ApprovalStore.LegacyFileName),
            JsonSerializer.Serialize([legacy], ApprovalJsonContext.Default.PluginRecordArray));

        using (var store = new ApprovalStore(dir))
        {
            Assert.Equal(PluginStatus.Approved, store.Get(Id, Version)!.Status);
            store.Revoke(Id, Version, Ct);
        }

        Assert.True(File.Exists(Path.Combine(dir, ApprovalStore.LegacyFileName + ApprovalStore.MigratedSuffix)));

        using var reopened = new ApprovalStore(dir);
        var read = reopened.Get(Id, Version);
        Assert.NotNull(read);
        var record = read!;
        Assert.Equal(PluginStatus.Draft, record.Status);
        Assert.Null(record.ApprovedHash);
    }

    // forge-approval/R7
    [Fact]
    public void A_permanent_block_needs_a_new_version_because_there_is_no_delete()
    {
        using var store = new ApprovalStore(dir);
        var blocked = store.Upsert(Uninstalled(Version), Ct);
        Assert.Null(blocked.ApprovedHash);

        store.SetApproved(Id, Version, Source, Dependencies, Sdk, Ct);

        Assert.Equal(PluginStatus.Uninstalled, store.Get(Id, Version)!.Status);
        Assert.Equal(ApprovalOutcome.Blocked, ApprovalEngine.Evaluate(Candidate(), store).Outcome);

        store.SetApproved(Id, "2.0.0", Source, Dependencies, Sdk, Ct);
        Assert.Equal(ApprovalOutcome.Allowed, ApprovalEngine.Evaluate(Candidate() with { Version = "2.0.0" }, store).Outcome);

        Assert.DoesNotContain(
            typeof(ApprovalStore).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static),
            method => method.Name.Contains("Delete", StringComparison.Ordinal));
    }
}
