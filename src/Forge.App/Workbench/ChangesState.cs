using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Forge.Abstractions;
using Forge.App.Logging;
using Forge.App.ViewModels;
using ZLogger;

namespace Forge.App.Workbench;

/// <summary>
/// Which comparison the changes document was showing in one worktree, as stored in <c>ui_state</c> (<c>forge-app-ui/R11</c>).
/// The range is part of it because it is a decision the reader made and the panel cannot derive: without it, every restart puts
/// a reader who was reviewing one commit back on the working tree.
/// <para>The commit carries what the scope needs to be rebuilt without the commit list (which is read only when the picker
/// opens): a sha that no longer resolves is then the same "this range is gone" case the document already answers
/// (<c>forge-app-ui/R6</c>). A turn names its session, because a turn number only means something to the session that recorded
/// it.</para>
/// </summary>
internal sealed record ChangesState
{
    public const int CurrentVersion = 2;

    public const string ScopeUncommitted = "uncommitted";

    public const string ScopeAll = "all";

    public const string ScopeCommit = "commit";

    public const string ScopeTurn = "turn";

    /// <summary>
    /// No range of the reader's own: the panel's default, which depends on the tree when it comes back (uncommitted
    /// changes while there are any, the branch's committed changes against the base once it is clean).
    /// </summary>
    public const string ScopeAuto = "";

    [JsonPropertyName("version")]
    public int Version { get; set; }

    /// <summary>The comparison base's full ref name (<c>refs/heads/…</c> / <c>refs/remotes/…</c>), null for the default branch.</summary>
    [JsonPropertyName("base")]
    public string? BaseRef { get; set; }

    [JsonPropertyName("scope")]
    public string Scope { get; set; } = ScopeUncommitted;

    [JsonPropertyName("commit")]
    public StoredCommit? Commit { get; set; }

    [JsonPropertyName("turnSession")]
    public string? TurnSession { get; set; }

    [JsonPropertyName("turn")]
    public int Turn { get; set; }

    /// <summary>Stamp the version on every write, so a reader never has to remember to set it.</summary>
    public ChangesState WithVersion()
    {
        Version = CurrentVersion;
        return this;
    }

    /// <summary>One commit scope, without the list it was picked from.</summary>
    public sealed record StoredCommit(
        [property: JsonPropertyName("sha")] string Sha,
        [property: JsonPropertyName("subject")] string Subject,
        [property: JsonPropertyName("parent")] string? ParentSha);
}

/// <summary>
/// Reads and writes <see cref="ChangesState"/> under the worktree it belongs to. A missing key, a foreign version or unparsable
/// JSON is an absent state, never an exception; a failed write is logged and dropped - remembering which range the reader was
/// looking at must not be able to break the act of looking at it. Every call reaches the store from a pool thread.
/// </summary>
internal sealed class ChangesStateStore
{
    private readonly IUiStateStore uiState;

    public ChangesStateStore(IUiStateStore uiState)
    {
        ArgumentNullException.ThrowIfNull(uiState);
        this.uiState = uiState;
    }

    public async Task<ChangesState?> ReadAsync(string worktree, CancellationToken ct)
    {
        if (worktree.Length == 0)
        {
            return null;
        }

        var key = KeyOf(worktree);
        try
        {
            var entry = await BackgroundRead.RunAsync(token => uiState.GetAsync(key, token), ct).ConfigureAwait(false);
            if (entry is null || entry.Version <= 0)
            {
                return null;
            }

            var json = entry.Json;
            var state = await BackgroundRead.RunAsync(
                    _ => Task.FromResult(JsonSerializer.Deserialize(json, WorkbenchJsonContext.Default.ChangesState)),
                    ct)
                .ConfigureAwait(false);
            return state is { Version: ChangesState.CurrentVersion } ? state : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Layout.ZLogWarning($"ignoring stored {key}: {exception.Message}");
            return null;
        }
    }

    public async Task WriteAsync(string worktree, ChangesState state, CancellationToken ct)
    {
        if (worktree.Length == 0)
        {
            return;
        }

        var key = KeyOf(worktree);
        try
        {
            var json = JsonSerializer.Serialize(state.WithVersion(), WorkbenchJsonContext.Default.ChangesState);
            await BackgroundRead.RunAsync(token => uiState.PutAsync(key, ChangesState.CurrentVersion, json, token), ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Layout.ZLogError(exception, $"saving {key} failed");
        }
    }

    /// <summary>
    /// The key one worktree's state lives under; two worktrees of one repository keep their own ranges. On Windows the path is
    /// folded first: the same directory reaches this code spelled several ways (a drive letter, a case a caller normalized), and
    /// two spellings must be one state rather than two that drift apart.
    /// </summary>
    internal static string KeyOf(string worktree) =>
        "changes:" + (OperatingSystem.IsWindows() ? worktree.ToUpperInvariant() : worktree);
}
