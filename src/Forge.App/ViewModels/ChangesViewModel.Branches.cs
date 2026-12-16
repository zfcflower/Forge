using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using Forge.App.Git;
using Forge.App.Localization;

namespace Forge.App.ViewModels;

/// <summary>
/// The compare-base side of the changes panel. The branch list itself lives in <see cref="BranchPickerViewModel"/>,
/// because the new-branch dialog shows the very same picker; every member here forwards to <see cref="Picker"/> so the
/// panel's own bindings the list, the search and the selection stay on this view model.
/// </summary>
internal sealed partial class ChangesViewModel
{
    private readonly BranchPickerViewModel picker;
    private CancellationTokenSource? loadSource;
    private string? uncommittedFingerprint;

    /// <summary>The shared branch picker the compare-base flyout and the new-branch dialog host.</summary>
    public BranchPickerViewModel Picker => picker;

    public ObservableCollection<BranchChoiceViewModel> LocalBranches => picker.LocalBranches;

    public ObservableCollection<BranchChoiceViewModel> RemoteBranches => picker.RemoteBranches;

    /// <summary>The local branches that match <see cref="BranchSearch"/>, in picker order.</summary>
    public ObservableCollection<BranchChoiceViewModel> VisibleLocalBranches => picker.VisibleLocalBranches;

    /// <summary>The remote-tracking branches that match <see cref="BranchSearch"/>, one group per remote.</summary>
    public ObservableCollection<BranchGroupViewModel> VisibleRemoteGroups => picker.VisibleRemoteGroups;

    public bool HasVisibleLocalBranches => picker.HasVisibleLocalBranches;

    public bool HasVisibleRemoteBranches => picker.HasVisibleRemoteBranches;

    /// <summary>Branches exist but the search filtered all of them out.</summary>
    public bool HasNoBranchMatch => picker.HasNoBranchMatch;

    /// <summary>The default branch of the repository (as resolved on the last branch load); null when none is known.</summary>
    public string? DefaultBranch => picker.DefaultBranch;

    /// <summary>The live, case-insensitive "contains" filter of the picker on the branch names.</summary>
    public string BranchSearch
    {
        get => picker.BranchSearch;
        set => picker.BranchSearch = value;
    }

    public bool HasLocalBranches => picker.HasLocalBranches;

    public bool HasRemoteBranches => picker.HasRemoteBranches;

    public bool HasBranches => picker.HasBranches;

    public bool HasLocalAndRemoteBranches => picker.HasLocalAndRemoteBranches;

    public bool HasNoBranches => picker.HasNoBranches;

    public bool HasNoTurns => Turns.Count == 0;

    public RelayCommand AllChangesCommand { get; }

    public ChangeScope SelectedScope => scope;

    public bool IsAllChanges => scope == ChangeScope.All;

    public string ScopeLabel => scope switch
    {
        ChangeScope.All => InspectorStrings.ChangesAll,
        ChangeScope.ByTurn => selectedTurn?.Title ?? InspectorStrings.ChangesByTurn,
        ChangeScope.Commit => selectedCommit?.Subject ?? ChangesPickerStrings.ChangesPickerCommits,
        _ => InspectorStrings.ChangesUncommitted,
    };

    /// <summary>
    /// The fixed changes tab's name, with the range it lists (<c>forge-app-ui/R10</c>): 「改动 · 未提交」, 「改动 · 全部改动」,
    /// 「改动 · 上一轮」 or the commit's own subject. The tab is one tab showing different comparisons, so its name is the only
    /// place outside the panel that says which one.
    /// </summary>
    public string TabTitle => InspectorStrings.ChangesTabScoped(ShellStrings.WorkbenchChanges, ScopeLabel);

    public string CompareBranchLabel => picker.CompareBranchLabel;

    public BranchChoiceViewModel? SelectedBranch
    {
        get => picker.SelectedBranch;
        set => picker.SelectedBranch = value;
    }

    /// <summary>Reloads the branch list (the refresh icon of the picker).</summary>
    public AsyncRelayCommand ReloadBranchesCommand => picker.ReloadBranchesCommand;

    /// <summary>
    /// The range the panel shows while the reader has not chosen one: uncommitted changes while the working tree has
    /// any, otherwise the branch's committed changes against the compare base. A repository with no compare base to
    /// show (only the current branch) keeps uncommitted, the one comparison that always has something to say.
    /// </summary>
    internal static ChangeScope DefaultScope(bool hasUncommitted, bool hasBase) =>
        hasUncommitted || !hasBase ? ChangeScope.Uncommitted : ChangeScope.All;

    private void SetScope(ChangeScope next, bool forceRefresh = false)
    {
        MarkReaderMoved();
        scopeChosen = true;
        var changed = scope != next;
        if (!changed && !forceRefresh)
        {
            // Picking the scope the panel is already showing is still a choice the reader made: it pins the range
            // against the clean/dirty default, so it is saved even though there is nothing to reload.
            SaveState();
            return;
        }

        if (changed)
        {
            scope = next;
            RaiseScopeChanged();
        }

        SaveState();
        _ = LoadAsync(reloadChoices: false, ct: CancellationToken.None);
    }

    /// <summary>
    /// Switches to the panel's own default <paramref name="next"/>: not the reader's choice, so it is neither saved to
    /// <c>ui_state</c> nor remembered as one — the next clean/dirty turn of the tree moves it again.
    /// </summary>
    private void ApplyDefaultScope(ChangeScope next)
    {
        if (scope == next)
        {
            return;
        }

        scope = next;
        RaiseScopeChanged();
    }

    /// <summary>Re-raises everything derived from <see cref="scope"/>: the picker checks, the tab's name and the summary.</summary>
    private void RaiseScopeChanged()
    {
        OnPropertyChanged(nameof(SelectedScope));
        OnPropertyChanged(nameof(IsByTurn));
        OnPropertyChanged(nameof(IsUncommitted));
        OnPropertyChanged(nameof(IsAllChanges));
        OnPropertyChanged(nameof(IsCommitScope));
        OnPropertyChanged(nameof(ScopeLabel));
        OnPropertyChanged(nameof(Summary));
        RefreshPickerChecks();
    }

    private bool SetSelectedTurn(TurnChoiceViewModel? value)
    {
        if (ReferenceEquals(selectedTurn, value))
        {
            return false;
        }

        selectedTurn?.SetSelected(false);
        selectedTurn = value;
        selectedTurn?.SetSelected(true);
        OnPropertyChanged(nameof(SelectedTurn));
        OnPropertyChanged(nameof(ScopeLabel));
        RefreshPickerChecks();
        return true;
    }

    private void SelectTurn(TurnChoiceViewModel turn)
    {
        var changed = SetSelectedTurn(turn);
        SetScope(ChangeScope.ByTurn, forceRefresh: changed);
    }

    private bool CanGoPreviousFile()
    {
        var index = selectedFile is null ? -1 : files.IndexOf(selectedFile);
        return index > 0;
    }

    private bool CanGoNextFile()
    {
        var index = selectedFile is null ? -1 : files.IndexOf(selectedFile);
        return index >= 0 && index < files.Count - 1;
    }

    private void SelectAdjacentFile(int offset)
    {
        var index = selectedFile is null ? -1 : files.IndexOf(selectedFile);
        var next = index + offset;
        if (next < 0 || next >= files.Count)
        {
            return;
        }

        var file = files[next];
        SelectedFile = file;
        FocusRequested?.Invoke(file);
    }

    private void OpenSelectedFile()
    {
        if (selectedFile is not null)
        {
            openFile?.Invoke(selectedFile.Path);
        }
    }

    public void ReportCopyPathFailure(string message) => SetMessage(InspectorStrings.FileCopyFailed(message));

    /// <summary>Drops the branch lists and the selection of the picker (the diff is reloaded by the caller).</summary>
    private void ClearBranchChoices() => picker.Clear();

    /// <summary>
    /// A pick reloads the diff when the scope actually compares against a branch; the notification itself is raised by the
    /// picker and forwarded through <see cref="OnPickerPropertyChanged"/>.
    /// </summary>
    private void OnBranchPicked()
    {
        MarkReaderMoved();

        // The base belongs to the worktree, not to the scope: remembering it is worth doing whichever range is showing.
        SaveState();
        if (IsAllChanges)
        {
            _ = LoadAsync(reloadChoices: false, ct: CancellationToken.None);
        }
    }

    /// <summary>
    /// The picker notifies its own members (selection, search, list flags); this view model forwards them so its bindings
    /// and the same events keep arriving as when the list lived here.
    /// </summary>
    private void OnPickerPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) =>
        OnPropertyChanged(e.PropertyName);

    /// <param name="read">The status the file panel just read for the same change; null (or a read of another directory) reads it here.</param>
    public async Task RefreshFromFileSystemChangeAsync(WorkingTreeStatus? read, CancellationToken ct)
    {
        // Both live ranges follow the working tree; a range the reader chose (a commit, a turn) is history and stays put,
        // and so does a compare range they picked themselves.
        if (!context.HasSession || !(IsUncommitted || (IsAllChanges && !scopeChosen)))
        {
            return;
        }

        var currentGeneration = Volatile.Read(ref generation);
        var uncommitted = await ReadUncommittedAsync(context.WorkingDirectory, read, ct, picker.SelectedBranch?.RefName).ConfigureAwait(true);
        if (currentGeneration != Volatile.Read(ref generation)
            || string.Equals(uncommitted?.Fingerprint, Volatile.Read(ref uncommittedFingerprint), StringComparison.Ordinal))
        {
            return;
        }

        await LoadAsync(reloadChoices: false, precomputed: uncommitted, ct: ct).ConfigureAwait(true);
    }

    /// <summary>
    /// What the uncommitted scope was read against: the repository root and HEAD (the diff that follows reuses both) and a
    /// fingerprint of the status that changes whenever a changed file is written again.
    /// </summary>
    private sealed record UncommittedRead(string Root, string? Head, int ChangedCount, string Fingerprint);

    /// <summary>The uncommitted read of <paramref name="workingDirectory"/>, or null when it is not inside a repository.</summary>
    /// <param name="baseRef">
    /// The compare base whose tip the fingerprint covers as well: the branch's committed range is read between that ref's
    /// merge base and HEAD, so a fetch that moves it is a change the watcher has to see (null when nothing is compared).
    /// </param>
    private async Task<UncommittedRead?> ReadUncommittedAsync(
        string workingDirectory,
        WorkingTreeStatus? known,
        CancellationToken ct,
        string? baseRef = null) =>
        await Task.Run(
                async () =>
                {
                    var read = known is not null && known.Describes(workingDirectory)
                        ? known
                        : await WorkingTreeStatus.ReadAsync(git, workingDirectory, ct).ConfigureAwait(false);
                    if (read is null)
                    {
                        return null;
                    }

                    var root = read.Root;
                    var head = await git.RevParseAsync(root, "HEAD", ct).ConfigureAwait(false);
                    var builder = new StringBuilder(workingDirectory);
                    builder.Append('\n').Append(head ?? "<unborn>");
                    if (baseRef is { Length: > 0 })
                    {
                        var tip = await git.RevParseAsync(root, baseRef, ct).ConfigureAwait(false);
                        builder.Append('\n').Append(baseRef).Append('=').Append(tip ?? "<none>");
                    }

                    foreach (var entry in read.Entries)
                    {
                        ct.ThrowIfCancellationRequested();
                        builder.Append('\n').Append(entry.Path)
                            .Append(':').Append((int)entry.Kind)
                            .Append(':').Append((int)entry.IndexStatus)
                            .Append(':').Append((int)entry.WorkTreeStatus)
                            .Append(':').Append(entry.OriginalPath);
                        try
                        {
                            var path = entry.Path.Replace('/', Path.DirectorySeparatorChar);
                            var info = new FileInfo(Path.Combine(root, path));
                            if (info.Exists)
                            {
                                builder.Append(':').Append(info.Length.ToString(CultureInfo.InvariantCulture))
                                    .Append(':').Append(info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture));
                            }
                        }
                        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
                        {
                            builder.Append(":?");
                        }
                    }

                    return new UncommittedRead(root, head, read.Entries.Count, builder.ToString());
                },
                ct)
            .ConfigureAwait(true);
}
