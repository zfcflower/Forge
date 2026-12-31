using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.Backend;

internal sealed record ForgeChangesDocumentFile(
    string Path,
    string? OldPath,
    string StatusCode,
    bool IsUntracked,
    bool IsBinary,
    int Added,
    int Removed,
    string Fingerprint,
    FileDiff Diff,
    IReadOnlyList<ChangeBlock> Blocks);

internal sealed record ForgeChangesDocumentSnapshot(
    IReadOnlyList<ForgeChangesDocumentFile> Files,
    string? Error);

internal sealed record ForgeImageSides(byte[]? Before, byte[]? After)
{
    public static ForgeImageSides None { get; } = new(null, null);
}

internal sealed partial class ForgeBackendService
{
    /// <summary>
    /// Reads one change scope in a single git call for the fixed changes document: every file with the root-relative diff
    /// (so block hashes and revert act on the repository paths), its change blocks and its content fingerprint.
    /// </summary>
    public async Task<ForgeChangesDocumentSnapshot> LoadChangesDocumentFilesAsync(
        string workingDirectory,
        string? fromRef,
        string? toRef,
        bool includeUntracked,
        bool ignoreWhitespace,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return new ForgeChangesDocumentSnapshot([], Loc.Instance["backend.workspaceMissing"]);
        }

        try
        {
            var scope = await ResolveGitRepoScopeAsync(workingDirectory, ct).ConfigureAwait(false);
            var prefix = scope?.Prefix ?? string.Empty;
            var diffs = await _git
                .GetDiffAsync(
                    workingDirectory,
                    new GitDiffOptions
                    {
                        From = fromRef,
                        To = toRef,
                        IncludeUntracked = includeUntracked,
                        Paths = ["."],
                        ContextLines = 3,
                        IgnoreWhitespace = ignoreWhitespace,
                    },
                    ct)
                .ConfigureAwait(false);
            var files = new List<ForgeChangesDocumentFile>(diffs.Count);
            for (var i = 0; i < diffs.Count; i++)
            {
                var diff = diffs[i];
                if (!TryStripGitScopePath(diff.Path, prefix, out var path) || path.Length == 0)
                {
                    continue;
                }

                string? oldPath = null;
                if (diff.OldPath is { Length: > 0 } rawOldPath)
                {
                    oldPath = StripGitScopePathIfPresent(rawOldPath, prefix);
                }

                var blocks = DiffBlocks.Split(diff);
                var fingerprint = DiffBlocks.Fingerprint(diff, blocks);
                var status = diff.Status switch
                {
                    FileDiffStatus.Added => "A",
                    FileDiffStatus.Deleted => "D",
                    FileDiffStatus.Renamed => "R",
                    FileDiffStatus.Copied => "C",
                    _ => "M",
                };
                files.Add(new ForgeChangesDocumentFile(
                    path,
                    oldPath,
                    status,
                    IsUntracked: toRef is null && diff.Status == FileDiffStatus.Added && diff.OldPath is null,
                    diff.IsBinary,
                    diff.IsBinary ? 0 : diff.AddedLineCount,
                    diff.IsBinary ? 0 : diff.RemovedLineCount,
                    fingerprint,
                    diff,
                    blocks));
            }

            return new ForgeChangesDocumentSnapshot(files, null);
        }
        catch (Exception ex) when (ex is GitException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return new ForgeChangesDocumentSnapshot([], ex.Message);
        }
    }

    /// <summary>
    /// Re-reads one file of the scope with every line of context, so its folded unchanged stretches open in place. Returns
    /// the root-relative diff whose change blocks match the fingerprint the file was loaded with.
    /// </summary>
    public async Task<FileDiff?> LoadFullScopedDiffAsync(
        string workingDirectory,
        string relativePath,
        string? fromRef,
        string? toRef,
        bool includeUntracked,
        bool ignoreWhitespace,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return null;
        }

        try
        {
            var scope = await ResolveGitRepoScopeAsync(workingDirectory, ct).ConfigureAwait(false);
            var prefix = scope?.Prefix ?? string.Empty;
            var normalized = NormalizeGitPath(relativePath).TrimStart('/');
            var rootRelative = prefix.Length > 0 ? prefix + normalized : normalized;
            var diffPath = ":(top)" + rootRelative;
            var diffs = await _git
                .GetDiffAsync(
                    workingDirectory,
                    new GitDiffOptions
                    {
                        From = fromRef,
                        To = toRef,
                        IncludeUntracked = includeUntracked,
                        Paths = [diffPath],
                        ContextLines = GitCli.FullContextLines,
                        IgnoreWhitespace = ignoreWhitespace,
                    },
                    ct)
                .ConfigureAwait(false);
            for (var i = 0; i < diffs.Count; i++)
            {
                if (TryStripGitScopePath(diffs[i].Path, prefix, out var path)
                    && string.Equals(path, normalized, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    return diffs[i];
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is GitException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Forge.Logging.ForgeLog.Warn("changes", $"loading full diff context for '{relativePath}' failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>Reads both sides of an image change (old blob at the base, new working file or newer blob).</summary>
    public async Task<(byte[]? Bytes, string? Error)> ReadWorkspaceImageAsync(
        string rootDirectory,
        string fullPath,
        CancellationToken ct = default)
    {
        if (!TryResolveWithinRoot(rootDirectory, fullPath, out var safePath))
        {
            return (null, Loc.Instance.Format("backend.rejectReadOutside", fullPath));
        }

        if (!File.Exists(safePath))
        {
            return (null, Loc.Instance.Format("backend.fileMissing", safePath));
        }

        var limit = Math.Clamp(
            ForgeSettingsStore.LoadPreferencesSnapshot(_paths.SettingsPath).FilesImagePreviewMaxMegabytes,
            1,
            256) * 1024 * 1024;
        var info = new FileInfo(safePath);
        if (info.Length > limit)
        {
            return (null, Loc.Instance.Format("backend.imagePreviewOverLimit", limit / (1024 * 1024)));
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(safePath, ct).ConfigureAwait(false);
            return (bytes, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, ex.Message);
        }
    }

    public async Task<ForgeImageSides> LoadImageSidesAsync(
        string workingDirectory,
        string relativePath,
        string? oldPath,
        string statusCode,
        string? fromRef,
        string? toRef,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return ForgeImageSides.None;
        }

        var limit = Math.Clamp(
            ForgeSettingsStore.LoadPreferencesSnapshot(_paths.SettingsPath).FilesImagePreviewMaxMegabytes,
            1,
            256) * 1024 * 1024;
        try
        {
            var scope = await ResolveGitRepoScopeAsync(workingDirectory, ct).ConfigureAwait(false);
            var prefix = scope?.Prefix ?? string.Empty;
            var normalized = NormalizeGitPath(relativePath).TrimStart('/');
            var rootRelative = prefix.Length > 0 ? prefix + normalized : normalized;
            var rootOldPath = oldPath is { Length: > 0 } old
                ? (prefix.Length > 0 ? prefix + NormalizeGitPath(old).TrimStart('/') : NormalizeGitPath(old).TrimStart('/'))
                : rootRelative;

            byte[]? before = null;
            if (statusCode != "A" && !string.IsNullOrWhiteSpace(fromRef))
            {
                before = await _git.GetFileBytesAtRevisionAsync(workingDirectory, fromRef, rootOldPath, limit, ct).ConfigureAwait(false);
            }

            byte[]? after = null;
            if (statusCode != "D")
            {
                if (!string.IsNullOrWhiteSpace(toRef))
                {
                    after = await _git.GetFileBytesAtRevisionAsync(workingDirectory, toRef, rootRelative, limit, ct).ConfigureAwait(false);
                }
                else if (TryResolveWithinRoot(workingDirectory, relativePath, out var fullPath) && File.Exists(fullPath))
                {
                    var info = new FileInfo(fullPath);
                    if (info.Length <= limit)
                    {
                        after = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
                    }
                }
            }

            return new ForgeImageSides(before, after);
        }
        catch (Exception ex) when (ex is GitException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Forge.Logging.ForgeLog.Warn("changes", $"reading image sides for '{relativePath}' failed: {ex.Message}");
            return ForgeImageSides.None;
        }
    }

    public async Task<bool> SetReviewMarkAsync(
        string workspacePath,
        string sessionId,
        ReviewMarkKind kind,
        string filePath,
        string itemHash,
        bool set,
        CancellationToken ct = default)
    {
        if (!set)
        {
            return await RunReviewMutationAsync(
                workspacePath,
                () => _reviews.ClearMarkAsync(workspacePath, sessionId, kind, filePath, itemHash, ct),
                ct).ConfigureAwait(false);
        }

        await RunReviewMutationAsync(
            workspacePath,
            () => _reviews.SetMarkAsync(workspacePath, sessionId, kind, filePath, itemHash, ct),
            ct).ConfigureAwait(false);
        return true;
    }

    public Task SetReviewMarksAsync(
        string workspacePath,
        string sessionId,
        ReviewMarkKind kind,
        IReadOnlyList<(string FilePath, string ItemHash)> items,
        CancellationToken ct = default) =>
        RunReviewMutationAsync(
            workspacePath,
            () => _reviews.SetMarksAsync(workspacePath, sessionId, kind, items, ct),
            ct);

    public async Task<RevertResult> RevertChangeBlockAsync(
        string workingDirectory,
        string relativePath,
        int blockIndex,
        string? fromRef,
        string? toRef,
        bool includeUntracked,
        bool ignoreWhitespace,
        CancellationToken ct = default)
    {
        var scope = await ResolveGitRepoScopeAsync(workingDirectory, ct).ConfigureAwait(false);
        if (scope is null)
        {
            return new RevertResult(RevertOutcome.Unsupported, Loc.Instance["backend.notGitRepository"]);
        }

        var normalized = NormalizeGitPath(relativePath).TrimStart('/');
        var diff = await LoadFullScopedDiffAsync(
            workingDirectory,
            normalized,
            fromRef,
            toRef,
            includeUntracked,
            ignoreWhitespace,
            ct).ConfigureAwait(false);
        if (diff is null)
        {
            return new RevertResult(RevertOutcome.Missing);
        }

        var blocks = DiffBlocks.Split(diff);
        if (blockIndex < 0 || blockIndex >= blocks.Count)
        {
            return new RevertResult(RevertOutcome.FileChanged);
        }

        return await ChangeBlockReverter
            .RevertBlockAsync(scope.Root, diff, blocks[blockIndex], ct)
            .ConfigureAwait(false);
    }

    public async Task<RevertResult> RevertChangeFileAsync(
        string workingDirectory,
        string relativePath,
        string? fromRef,
        string? toRef,
        bool includeUntracked,
        bool ignoreWhitespace,
        CancellationToken ct = default)
    {
        var scope = await ResolveGitRepoScopeAsync(workingDirectory, ct).ConfigureAwait(false);
        if (scope is null)
        {
            return new RevertResult(RevertOutcome.Unsupported, Loc.Instance["backend.notGitRepository"]);
        }

        var normalized = NormalizeGitPath(relativePath).TrimStart('/');
        var diff = await LoadFullScopedDiffAsync(
            workingDirectory,
            normalized,
            fromRef,
            toRef,
            includeUntracked,
            ignoreWhitespace,
            ct).ConfigureAwait(false);
        if (diff is null)
        {
            return new RevertResult(RevertOutcome.Missing);
        }

        return await ChangeBlockReverter.RevertFileAsync(scope.Root, diff, ct).ConfigureAwait(false);
    }

    public static Task<UndoOutcome> UndoRevertFileAsync(RevertReceipt receipt, CancellationToken ct = default) =>
        ChangeBlockReverter.UndoAsync(receipt, ct);
}
