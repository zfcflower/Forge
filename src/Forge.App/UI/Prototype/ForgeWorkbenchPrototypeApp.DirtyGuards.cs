using System.Globalization;
using CushtyUI;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Logging;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private string _dirtyGuardTitle = string.Empty;
    private string _dirtyGuardMessage = string.Empty;
    private string _dirtyGuardConfirmLabel = string.Empty;
    private TaskCompletionSource<bool>? _dirtyGuardAnswer;
    private bool _windowCloseConfirmed;
    private bool _windowCloseConfirming;

    private bool HasUnsavedCodeFiles()
    {
        for (var i = 0; i < _tabs.Count; i++)
        {
            if (_tabs[i].CodeState is { IsDirty: true })
            {
                return true;
            }
        }

        for (var i = 0; i < _previewTabs.Count; i++)
        {
            if (_previewTabs[i].Code is { IsDirty: true })
            {
                return true;
            }
        }

        return false;
    }

    private List<CodeTabState> DirtyCodeFiles(string? underRoot)
    {
        var result = new List<CodeTabState>();
        string? prefix = null;
        if (!string.IsNullOrEmpty(underRoot))
        {
            try
            {
                prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(underRoot.Trim())) + Path.DirectorySeparatorChar;
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return result;
            }
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var seen = new HashSet<CodeTabState>();
        for (var i = 0; i < _tabs.Count; i++)
        {
            if (_tabs[i].CodeState is { IsDirty: true } state
                && (prefix is null || state.FullPath.StartsWith(prefix, comparison))
                && seen.Add(state))
            {
                result.Add(state);
            }
        }

        for (var i = 0; i < _previewTabs.Count; i++)
        {
            if (_previewTabs[i].Code is { IsDirty: true } state
                && (prefix is null || state.FullPath.StartsWith(prefix, comparison))
                && seen.Add(state))
            {
                result.Add(state);
            }
        }

        return result;
    }

    private async Task<bool> ConfirmClosePreviewTabAsync(PreviewTabState tab)
    {
        return tab.Code is not { IsDirty: true } code
            || await ConfirmDiscardManyAsync(() => [code]).ConfigureAwait(true);
    }

    private async Task<bool> ConfirmDiscardCodeFileAsync(CodeTabState file, bool archive)
    {
        var name = Path.GetFileName(file.FullPath);
        var title = archive ? ForgeSidebarText.FilesArchiveTitle() : ForgeSidebarText.FilesDiscardTitle();
        var message = archive
            ? ForgeSidebarText.FilesArchiveMessage(name)
            : ForgeSidebarText.FilesDiscardMessage(name);
        var confirm = archive ? ForgeSidebarText.FilesArchiveConfirm() : ForgeSidebarText.FilesDiscardConfirm();
        _dirtyGuardTitle = title;
        _dirtyGuardMessage = message;
        _dirtyGuardConfirmLabel = confirm;
        var answer = new TaskCompletionSource<bool>();
        _dirtyGuardAnswer = answer;
        return await answer.Task.ConfigureAwait(true);
    }

    private async Task<bool> ConfirmDiscardManyAsync(Func<List<CodeTabState>> collect, bool archive = false)
    {
        for (var round = 0; round < 2; round++)
        {
            var snapshot = new List<(CodeTabState File, string Text)>();
            foreach (var file in collect())
            {
                if (file.IsSaving)
                {
                    _statusMessage = ForgeSidebarText.FilesBusy();
                    return false;
                }

                if (file.IsDirty)
                {
                    snapshot.Add((file, file.Editor.Text.ToString()));
                }
            }

            if (snapshot.Count == 0)
            {
                return true;
            }

            foreach (var (file, _) in snapshot)
            {
                if (!await ConfirmDiscardCodeFileAsync(file, archive).ConfigureAwait(true))
                {
                    return false;
                }
            }

            if (DirtySnapshotStillCurrent(snapshot, collect()))
            {
                return true;
            }
        }

        _statusMessage = ForgeSidebarText.FilesUnsaved();
        return false;
    }

    private static bool DirtySnapshotStillCurrent(List<(CodeTabState File, string Text)> snapshot, List<CodeTabState> now)
    {
        foreach (var file in now)
        {
            if (!file.IsDirty)
            {
                continue;
            }

            var found = false;
            foreach (var (known, text) in snapshot)
            {
                if (ReferenceEquals(known, file))
                {
                    found = string.Equals(text, file.Editor.Text.ToString(), StringComparison.Ordinal);
                    break;
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }

    private Task<bool> ConfirmArchiveDirectoryAsync(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return Task.FromResult(true);
        }

        return ConfirmDiscardManyAsync(() => DirtyCodeFiles(directory), archive: true);
    }

    private async Task<bool> ConfirmCloseProjectAsync(ProjectInfo project)
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddRoot(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (seen.Add(full))
                {
                    roots.Add(full);
                }
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        AddRoot(project.RootPath);
        for (var p = 0; p < _lastSidebarSnapshots.Count; p++)
        {
            var snapshot = _lastSidebarSnapshots[p];
            if (!string.Equals(snapshot.Project.Id, project.Id, StringComparison.Ordinal))
            {
                continue;
            }

            for (var s = 0; s < snapshot.Sessions.Count; s++)
            {
                var session = snapshot.Sessions[s];
                AddRoot(session.WorktreePath is { Length: > 0 } worktree ? worktree : session.WorkspacePath);
            }
        }

        for (var i = 0; i < roots.Count; i++)
        {
            if (!await ConfirmArchiveDirectoryAsync(roots[i]).ConfigureAwait(true))
            {
                return false;
            }
        }

        return true;
    }

    [Command]
    private void ConfirmDirtyGuardDialog()
    {
        var answer = _dirtyGuardAnswer;
        _dirtyGuardAnswer = null;
        answer?.TrySetResult(true);
    }

    [Command]
    private void CancelDirtyGuardDialog()
    {
        var answer = _dirtyGuardAnswer;
        _dirtyGuardAnswer = null;
        answer?.TrySetResult(false);
    }

    private void RenderDirtyGuardDialog(Ui<Command> ui, ForgePalette p)
    {
        if (_dirtyGuardAnswer is null)
        {
            return;
        }

        using (ui.BeginForgeDialog(
            _dirtyGuardTitle,
            CancelDirtyGuardDialogCommand,
            ForgeIcons.Close,
            width: 460f,
            id: "forge_dirty_guard_dialog"))
        {
            using (ui.BeginForgeDialogBody())
            {
                ui.Text(_dirtyGuardMessage)
                    .FontSize(13f)
                    .TextColor(p.TextPrimary)
                    .Wrap();
            }

            using (ui.BeginForgeDialogFooter())
            {
                ui.Spacer();
                ui.ForgeButton(ForgeSidebarText.DialogCancel(), CancelDirtyGuardDialogCommand, ForgeButtonTier.Flat, ForgeButtonSize.Compact);
                ui.ForgeButton(_dirtyGuardConfirmLabel, ConfirmDirtyGuardDialogCommand, ForgeButtonTier.Primary, ForgeButtonSize.Compact);
            }
        }
    }

    public override bool OnCloseRequested(UiContext ui, CloseReason reason)
    {
        if (_windowCloseConfirmed)
        {
            _windowCloseConfirmed = false;
            return true;
        }

        if (!HasUnsavedCodeFiles())
        {
            return true;
        }

        if (!_windowCloseConfirming)
        {
            _windowCloseConfirming = true;
            _ = ConfirmCloseWindowAsync();
        }

        return false;
    }

    private async Task ConfirmCloseWindowAsync()
    {
        try
        {
            if (await ConfirmDiscardManyAsync(() => DirtyCodeFiles(null)).ConfigureAwait(true))
            {
                _windowCloseConfirmed = true;
                Window.Close();
            }
        }
        catch (InvalidOperationException exception)
        {
            ForgeLog.Warn("shell", $"close confirmation failed: {exception.Message}");
        }
        finally
        {
            _windowCloseConfirming = false;
        }
    }
}
