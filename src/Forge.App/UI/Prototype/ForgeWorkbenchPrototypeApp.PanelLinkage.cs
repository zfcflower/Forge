using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.Localization;
using Forge.Core.Storage;
using Forge.Logging;
using Forge.Workspace;
using Microsoft.Data.Sqlite;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private const int StoredChangesScopeVersion = 2;
    private string _panelLocalizedLanguageTag = Loc.Instance.Language.Tag;
    private long _changesScopeRestoreGeneration;
    private bool _changesScopeUserTouched;
    private Task _changesScopeSaveChain = Task.CompletedTask;
    private SqliteUiStateStore? _changesScopeStore;

    private sealed class StoredChangesScope
    {
        public int Version { get; set; }

        public string? BaseRef { get; set; }

        public string Scope { get; set; } = string.Empty;

        public StoredChangesCommit? Commit { get; set; }

        public string? TurnSession { get; set; }

        public int Turn { get; set; }
    }

    private sealed class StoredChangesCommit
    {
        public string Sha { get; set; } = string.Empty;

        public string Subject { get; set; } = string.Empty;

        public string? ParentSha { get; set; }
    }

    /// <summary>
    /// Closes every conversation tab bound to a session that is going away. The backend releases the session's host
    /// (archive, purge, close project); this only drops the local UI tabs that would otherwise keep pointing at it.
    /// </summary>
    private void CloseConversationTabsForSession(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        CloseConversationTabsForSessions([sessionId]);
    }

    private void CloseConversationTabsForSessions(IReadOnlyCollection<string> sessionIds)
    {
        if (sessionIds.Count == 0)
        {
            return;
        }

        var closing = new HashSet<string>(sessionIds, StringComparer.Ordinal);
        foreach (var sessionId in closing)
        {
            _backend?.MarkSessionClosedInUi(sessionId);
        }
        var activeTab = _activeTabIndex >= 0 && _activeTabIndex < _tabs.Count ? _tabs[_activeTabIndex] : null;
        var activeRemoved = false;
        var write = 0;
        var removed = false;
        for (var i = 0; i < _tabs.Count; i++)
        {
            var tab = _tabs[i];
            if (tab.Kind == WorkbenchTabKind.Conversation
                && closing.Contains(tab.SessionId))
            {
                if (ReferenceEquals(tab, activeTab))
                {
                    activeRemoved = true;
                }

                _floatingMainTabIds.Remove(tab.Id);
                _floatingMainTabLines.Remove(tab.Id);
                RemoveFloatingItemCaches(new ForgeFloatingItem(ForgeFloatingItemKind.MainTab, -1, tab.Id));
                removed = true;
                continue;
            }

            _tabs[write++] = tab;
        }

        if (!removed)
        {
            return;
        }

        _tabs.RemoveRange(write, _tabs.Count - write);
        if (activeTab is not null && !activeRemoved)
        {
            var kept = _tabs.IndexOf(activeTab);
            _activeTabIndex = kept >= 0 ? kept : -1;
        }
        else if (_tabs.Count == 0)
        {
            _activeTabIndex = -1;
        }
        else
        {
            _activeTabIndex = Math.Clamp(_activeTabIndex, 0, _tabs.Count - 1);
        }

        _contextMenuTabIndex = -1;
        if (activeRemoved)
        {
            ActivateSessionForActiveMainTab();
        }

        RefreshTelemetryText();
        Invalidate();
    }

    private void DetachWorkspaceFilesForDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        var active = _activeLiveSession;
        var matches = (active is not null
                       && (SidebarSameDirectory(active.WorkspacePath, directory)
                           || SidebarSameDirectory(active.WorktreePath, directory)))
            || SidebarSameDirectory(_watchedWorkspacePath, directory);
        if (matches)
        {
            DetachActiveWorkspaceFiles();
        }
    }

    /// <summary>Stops the workspace watcher and forgets the loaded tree/index so a removed workspace is not watched.</summary>
    private void DetachActiveWorkspaceFiles()
    {
        DisposeWorkspaceWatcher();
        Interlocked.Increment(ref _fileTreeLoadGeneration);
        _fileTreeRoots.Clear();
        _workspaceFileIndex = null;
        _totalWorkspaceFileCount = 0;
        _expandedFileTreePaths.Clear();
        _fileTreeDirty = true;
        _filesLoading = false;
        _filesError = null;
    }

    /// <summary>
    /// Refreshes the cached localized strings of the review, todo, plan and spec panels. The existing language switch
    /// path ends in <see cref="RefreshLiveSidebarTree"/>, so watching the language tag there covers settings and tests
    /// without adding another settings dependency.
    /// </summary>
    private void RefreshPanelLocalizedTextIfLanguageChanged()
    {
        var tag = Loc.Instance.Language.Tag;
        if (string.Equals(_panelLocalizedLanguageTag, tag, StringComparison.Ordinal))
        {
            return;
        }

        _panelLocalizedLanguageTag = tag;
        RefreshPanelLocalizedText();
    }

    private void RefreshPanelLocalizedText()
    {
        if (_reviewCommentsRaw.Count > 0 || _reviewGroups.Count > 0)
        {
            RebuildReviewGroups();
        }
        else
        {
            UpdateReviewDerivedLabels();
        }

        var expandedGroups = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < _todoGroups.Count; i++)
        {
            if (_todoGroups[i].IsExpanded)
            {
                expandedGroups.Add(_todoGroups[i].Id);
            }
        }

        RebuildTodoDisplayRows();
        for (var i = 0; i < _todoGroups.Count; i++)
        {
            _todoGroups[i].IsExpanded = expandedGroups.Contains(_todoGroups[i].Id);
        }

        UpdateTodoPanelStatusFromRows();
        if (_planSummaryUpdatedAt is { } updated)
        {
            _planSummaryStampText = Loc.Instance.Format(
                "plan.summary.updated",
                updated.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture));
        }

        _planRowsDirty = true;
        _planStepsHeaderCacheKey = -1;
        _planReviewHeaderCacheKey = -1;
        _planNextActionBannerCacheKey = -1;
        _planStepsHeaderCache = string.Empty;
        _planReviewHeaderCache = string.Empty;
        _planNextActionBannerCache = string.Empty;
        if (_planOverlayOpen)
        {
            LoadPlanData();
        }

        RefreshSpecSummaryText();
        RefreshScopePickerLabels();
        RefreshChangedScopeLabels();
    }

    private SqliteUiStateStore? ChangesScopeStore()
    {
        if (_backend is not { } backend)
        {
            return null;
        }

        return _changesScopeStore ??= new SqliteUiStateStore(backend.Paths.UserDataDirectory);
    }

    private static string ChangesScopeStoreKey(string workspaceDirectory) =>
        "changes:" + (OperatingSystem.IsWindows() ? workspaceDirectory.ToUpperInvariant() : workspaceDirectory);

    private StoredChangesScope BuildChangesScopeState()
    {
        var state = new StoredChangesScope
        {
            Version = StoredChangesScopeVersion,
            BaseRef = _compareBranchRef.Length > 0 ? _compareBranchRef : null,
            Scope = string.Empty,
        };
        if (!_changedScopeChosen)
        {
            return state;
        }

        switch (_changedScopeMode)
        {
            case ChangedScopeMode.Uncommitted:
                state.Scope = "uncommitted";
                break;
            case ChangedScopeMode.AllChanges:
                state.Scope = "all";
                break;
            case ChangedScopeMode.Commit when _selectedCommitSha is { Length: > 0 } sha:
                state.Scope = "commit";
                state.Commit = new StoredChangesCommit
                {
                    Sha = sha,
                    Subject = _selectedCommitSubject,
                    ParentSha = _selectedCommitParent,
                };
                break;
            case ChangedScopeMode.LatestTurn when _selectedTurn is { } turn:
                state.Scope = "turn";
                state.TurnSession = _activeLiveSession?.Id;
                state.Turn = turn;
                break;
            default:
                state.Scope = "uncommitted";
                break;
        }

        return state;
    }

    private void PersistChangesScopeState(string? workspaceDirectory = null)
    {
        var workspace = !string.IsNullOrWhiteSpace(workspaceDirectory)
            ? workspaceDirectory
            : _activeLiveSession?.WorkspacePath;
        if (string.IsNullOrWhiteSpace(workspace))
        {
            return;
        }

        var store = ChangesScopeStore();
        if (store is null)
        {
            return;
        }

        var json = SerializeChangesScopeState(BuildChangesScopeState());
        var key = ChangesScopeStoreKey(workspace);
        _changesScopeSaveChain = SaveChangesScopeStateAsync(store, key, json, _changesScopeSaveChain);
    }

    private static string SerializeChangesScopeState(StoredChangesScope state)
    {
        using var stream = new MemoryStream(160);
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", state.Version);
            if (state.BaseRef is { Length: > 0 } baseRef)
            {
                writer.WriteString("base", baseRef);
            }
            else
            {
                writer.WriteNull("base");
            }

            writer.WriteString("scope", state.Scope);
            if (state.Commit is { } commit)
            {
                writer.WriteStartObject("commit");
                writer.WriteString("sha", commit.Sha);
                writer.WriteString("subject", commit.Subject);
                if (commit.ParentSha is { Length: > 0 } parent)
                {
                    writer.WriteString("parent", parent);
                }
                else
                {
                    writer.WriteNull("parent");
                }

                writer.WriteEndObject();
            }

            if (state.TurnSession is { Length: > 0 } turnSession)
            {
                writer.WriteString("turnSession", turnSession);
            }
            else
            {
                writer.WriteNull("turnSession");
            }

            writer.WriteNumber("turn", state.Turn);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static StoredChangesScope? ParseChangesScopeState(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var state = new StoredChangesScope
        {
            Version = ReadScopeInt(root, "version"),
            BaseRef = ReadScopeString(root, "base"),
            Scope = ReadScopeString(root, "scope") ?? string.Empty,
            TurnSession = ReadScopeString(root, "turnSession"),
            Turn = ReadScopeInt(root, "turn"),
        };
        if (root.TryGetProperty("commit", out var commit) && commit.ValueKind == JsonValueKind.Object)
        {
            state.Commit = new StoredChangesCommit
            {
                Sha = ReadScopeString(commit, "sha") ?? string.Empty,
                Subject = ReadScopeString(commit, "subject") ?? string.Empty,
                ParentSha = ReadScopeString(commit, "parent"),
            };
        }

        return state.Version == StoredChangesScopeVersion ? state : null;
    }

    private static string? ReadScopeString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int ReadScopeInt(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number)
            ? number
            : 0;

    private static async Task SaveChangesScopeStateAsync(
        SqliteUiStateStore store,
        string key,
        string json,
        Task previous)
    {
        await previous.ConfigureAwait(false);
        try
        {
            await store.PutAsync(key, StoredChangesScopeVersion, json, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or InvalidOperationException or JsonException or SqliteException)
        {
            ForgeLog.Warn("changes", $"could not save the changes scope for '{key}': {ex.Message}");
        }
    }

    private void RestoreChangesScopeStateForWorkspace(string workspaceDirectory)
    {
        var restoreGeneration = Interlocked.Increment(ref _changesScopeRestoreGeneration);
        if (string.IsNullOrWhiteSpace(workspaceDirectory))
        {
            return;
        }

        var store = ChangesScopeStore();
        if (store is null)
        {
            return;
        }

        var sessionId = _activeLiveSession?.Id ?? string.Empty;
        var key = ChangesScopeStoreKey(workspaceDirectory);
        _ = Task.Run(async () =>
        {
            StoredChangesScope? state = null;
            IReadOnlyList<ForgeGitTurnOption>? turns = null;
            try
            {
                var entry = await store.GetAsync(key, CancellationToken.None).ConfigureAwait(false);
                if (entry is null || entry.Version <= 0)
                {
                    return;
                }

                state = ParseChangesScopeState(entry.Json);
                if (state is null)
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                           or InvalidOperationException or JsonException or SqliteException)
            {
                ForgeLog.Warn("changes", $"could not read the changes scope for '{key}': {ex.Message}");
                return;
            }

            if (state.Scope == "turn"
                && state.Turn > 0
                && string.Equals(state.TurnSession, sessionId, StringComparison.Ordinal)
                && _backend is { } backend)
            {
                try
                {
                    turns = await backend.LoadGitTurnsAsync(workspaceDirectory, sessionId).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                {
                    ForgeLog.Warn("changes", $"could not list turns while restoring the changes scope of '{workspaceDirectory}': {ex.Message}");
                    turns = [];
                }
            }

            EnqueueUiUpdate(() =>
            {
                if (restoreGeneration != Interlocked.Read(ref _changesScopeRestoreGeneration)
                    || _changesScopeUserTouched
                    || !string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal)
                    || !SidebarSameDirectory(_activeLiveSession?.WorkspacePath, workspaceDirectory))
                {
                    return;
                }

                ApplyRestoredChangesScope(state, turns, workspaceDirectory);
            });
        });
    }

    private void ApplyRestoredChangesScope(
        StoredChangesScope state,
        IReadOnlyList<ForgeGitTurnOption>? turns,
        string workspaceDirectory)
    {
        if (!string.IsNullOrWhiteSpace(state.BaseRef))
        {
            _compareBranchRef = state.BaseRef;
            _compareBranchDisplay = ResolveCompareBranchDisplay(state.BaseRef);
            RefreshChangedScopeLabels();
        }

        switch (state.Scope)
        {
            case "uncommitted":
                _changedScopeChosen = true;
                ApplyUncommittedScope();
                return;
            case "all":
                _changedScopeChosen = true;
                ClearChangedPicksForScopeSwitch();
                _changedScopeMode = ChangedScopeMode.AllChanges;
                RefreshChangedScopeLabels();
                if (_compareBranchRef.Length > 0)
                {
                    StartLoadCommittedScope();
                }

                return;
            case "commit" when state.Commit is { Sha.Length: > 0 } commit:
                _changedScopeChosen = true;
                ClearChangedPicksForScopeSwitch();
                _selectedCommitSha = commit.Sha;
                _selectedCommitParent = commit.ParentSha;
                _selectedCommitSubject = commit.Subject;
                _selectedTurn = null;
                _selectedTurnTitle = string.Empty;
                _changedScopeMode = ChangedScopeMode.Commit;
                RefreshChangedScopeLabels();
                StartLoadCommitScope(
                    new ForgeGitCommitOption(
                        commit.Sha,
                        commit.Sha[..Math.Min(7, commit.Sha.Length)],
                        commit.Subject ?? string.Empty,
                        DateTimeOffset.Now,
                        commit.ParentSha),
                    fallbackToUncommitted: true);
                return;
            case "turn" when state.Turn > 0
                                && string.Equals(state.TurnSession, _activeLiveSession?.Id, StringComparison.Ordinal)
                                && turns is not null:
                var index = -1;
                for (var i = 0; i < turns.Count; i++)
                {
                    if (turns[i].Turn == state.Turn)
                    {
                        index = i;
                        break;
                    }
                }

                if (index >= 0)
                {
                    _changedScopeChosen = true;
                    ClearChangedPicksForScopeSwitch();
                    _selectedTurn = state.Turn;
                    _selectedTurnTitle = index == 0
                        ? Loc.Instance["changes.picker.latestTurn"]
                        : Loc.Instance.Format(
                            "changes.picker.turnTitle",
                            turns[index].StartedAt.ToLocalTime().ToString(
                                Loc.Instance["automations.settings.editor.timesHint"],
                                CultureInfo.InvariantCulture));
                    _changedScopeMode = ChangedScopeMode.LatestTurn;
                    RefreshChangedScopeLabels();
                    StartLoadTurnScope(state.Turn, fallbackToUncommitted: true);
                    return;
                }

                break;
        }

        if (state.Scope.Length == 0)
        {
            if (_changedScopeMode == ChangedScopeMode.AllChanges && _compareBranchRef.Length > 0)
            {
                StartLoadCommittedScope();
            }

            return;
        }

        if (state.Scope is "commit" or "turn")
        {
            FallbackChangesScopeToUncommitted();
            PersistChangesScopeState(workspaceDirectory);
        }
    }

    private void FallbackChangesScopeToUncommitted()
    {
        _selectedCommitSha = null;
        _selectedCommitParent = null;
        _selectedCommitSubject = string.Empty;
        _selectedTurn = null;
        _selectedTurnTitle = string.Empty;
        _changedScopeChosen = true;
        ApplyUncommittedScope();
    }

    private string ResolveCompareBranchDisplay(string refName)
    {
        for (var i = 0; i < _gitBranches.Count; i++)
        {
            if (string.Equals(_gitBranches[i].RefName, refName, StringComparison.Ordinal))
            {
                return _gitBranches[i].Name;
            }
        }

        const string localPrefix = "refs/heads/";
        const string remotePrefix = "refs/remotes/";
        if (refName.StartsWith(localPrefix, StringComparison.Ordinal))
        {
            return refName[localPrefix.Length..];
        }

        if (refName.StartsWith(remotePrefix, StringComparison.Ordinal))
        {
            return refName[remotePrefix.Length..];
        }

        return refName;
    }
}
