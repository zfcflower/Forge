using CushtyUI;
using CushtyUI.Text;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private bool _prComposeOpen;
    private bool _prComposePreparing;
    private bool _prComposeBusy;
    private bool _prComposeFromPlan;
    private bool _prComposeGitLab;
    private bool _prComposeDraft;
    private string _prComposeError = string.Empty;
    private string _prComposeSessionId = string.Empty;
    private string _prComposeWorkspace = string.Empty;
    private string _prComposeBranch = string.Empty;
    private string _prComposeBaseBranch = string.Empty;
    private readonly TextEditor _prComposeTitleEditor = new() { Multiline = false };
    private readonly TextEditor _prComposeBodyEditor = new() { Multiline = true };

    private bool CanComposePullRequest() =>
        (_backend is not null
            && _activeLiveSession is not null
            && !_activeLiveSessionReadOnly
            && _gitHasRepository
            && _gitHasRemote
            && _gitHasUpstream
            && !_gitIsDetached
            && _gitDefaultBranch.Length > 0
            && _gitOperation == GitOperationKind.None
            && !_gitDockRunning);

    private void OpenPullRequestCompose(bool fromPlan, bool gitLab = false)
    {
        if (!CanComposePullRequest())
        {
            return;
        }

        if (_backend is null || _activeLiveSession is not { } session)
        {
            _statusMessage = "打开 PR：当前分支 " + _activeGitBranch;
            if (fromPlan)
            {
                SetPlanStatus(_statusMessage, false);
            }

            return;
        }

        if (_prComposePreparing || _prComposeOpen)
        {
            return;
        }

        _prComposePreparing = true;
        var sessionId = session.Id;
        var workspace = session.WorkspacePath;
        var branch = _activeGitBranch;
        var baseBranch = _gitDefaultBranch;
        _ = Task.Run(async () =>
        {
            var body = await _backend.LoadPlanPullRequestBodyAsync(sessionId).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                _prComposePreparing = false;
                if (!string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                {
                    return;
                }

                _prComposeOpen = true;
                _prComposeBusy = false;
                _prComposeFromPlan = fromPlan;
                _prComposeGitLab = gitLab;
                _prComposeDraft = false;
                _prComposeError = string.Empty;
                _prComposeSessionId = sessionId;
                _prComposeWorkspace = workspace;
                _prComposeBranch = branch;
                _prComposeBaseBranch = baseBranch;
                _prComposeTitleEditor.SetText(branch);
                _prComposeBodyEditor.SetText(body);
                Focus("pull-request-title");
                _prComposeTitleEditor.SelectAll();
            });
        });
    }

    [Command]
    private void DismissPullRequestCompose()
    {
        if (_prComposeBusy)
        {
            return;
        }

        _prComposeOpen = false;
        _prComposeError = string.Empty;
    }

    [Command]
    private void TogglePullRequestDraft()
    {
        _prComposeDraft = !_prComposeDraft;
    }

    [Command]
    private void PullRequestComposeTitleChanged()
    {
        _prComposeError = string.Empty;
    }

    private bool HasPullRequestComposeTitle()
    {
        var text = _prComposeTitleEditor.Text;
        return !text.IsEmpty && !text.IsWhiteSpace();
    }

    [Command]
    private void CreatePullRequest()
    {
        if (!_prComposeOpen || _prComposeBusy || _backend is null)
        {
            return;
        }

        var title = _prComposeTitleEditor.Text.ToString().Trim();
        if (title.Length == 0)
        {
            _prComposeError = Loc.Instance["git.ship.dialog.titleRequired"];
            return;
        }

        var body = _prComposeBodyEditor.Text.ToString();
        var draft = _prComposeDraft;
        var workspace = _prComposeWorkspace;
        var branch = _prComposeBranch;
        var baseBranch = _prComposeBaseBranch;
        var sessionId = _prComposeSessionId;
        var fromPlan = _prComposeFromPlan;
        var gitLab = _prComposeGitLab;

        _prComposeOpen = false;
        _prComposeError = string.Empty;
        _prComposeBusy = true;
        _gitDockRunning = true;
        _gitDockRunningLabel = Loc.Instance[gitLab ? "git.ship.running.creatingMr" : "git.ship.running.creatingPr"];
        _ = Task.Run(async () =>
        {
            try
            {
                var result = gitLab
                    ? await _backend.CreateMergeRequestAsync(
                        workspace,
                        title,
                        body,
                        baseBranch,
                        branch,
                        draft).ConfigureAwait(false)
                    : await _backend.CreatePullRequestAsync(
                        workspace,
                        title,
                        body,
                        baseBranch,
                        branch,
                        draft).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    _prComposeBusy = false;
                    _gitDockRunning = false;
                    _gitDockRunningLabel = string.Empty;
                    _statusMessage = result.Message;
                    if (fromPlan
                        && !gitLab
                        && string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                    {
                        SetPlanStatus(result.Message, !result.Ok);
                    }

                    RefreshLiveGitSnapshot();
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Forge.Logging.ForgeLog.Warn("ship", $"creating pull request failed: {ex.Message}");
                EnqueueUiUpdate(() =>
                {
                    _prComposeBusy = false;
                    _gitDockRunning = false;
                    _gitDockRunningLabel = string.Empty;
                    _statusMessage = Loc.Instance.Format("git.ship.error.createFailed", ex.Message);
                });
            }
        });
    }

    [Command]
    private void GitDockComposeMergeRequest()
    {
        _gitDockMenuOpen = false;
        OpenPullRequestCompose(fromPlan: false, gitLab: true);
    }

    [Command]
    private void GitDockMarkPullRequestReady()
    {
        _gitDockMenuOpen = false;
        UpdatePullRequestState(markReady: true);
    }

    [Command]
    private void GitDockReopenPullRequest()
    {
        _gitDockMenuOpen = false;
        UpdatePullRequestState(markReady: false);
    }

    private bool CanChangeGitPullRequestState() =>
        CanWriteGitSession
        && _gitPullRequest is { Number: > 0 }
        && _gitHasRepository
        && _gitOperation == GitOperationKind.None
        && !_gitDockRunning
        && _backend is not null;

    private void UpdatePullRequestState(bool markReady)
    {
        if (!CanChangeGitPullRequestState() || _backend is null || _gitPullRequest is not { } pullRequest)
        {
            return;
        }

        var workspaceDir = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        var number = pullRequest.Number;
        _gitDockRunning = true;
        _gitRunningVerb = GitRunningVerb.Other;
        _gitDockRunningLabel = Loc.Instance[markReady ? "git.ship.running.updatingPr" : "git.ship.running.reopeningPr"];
        _ = Task.Run(async () =>
        {
            try
            {
                var result = markReady
                    ? await _backend.MarkPullRequestReadyAsync(workspaceDir, number).ConfigureAwait(false)
                    : await _backend.ReopenPullRequestAsync(workspaceDir, number).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    _gitDockRunning = false;
                    _gitRunningVerb = GitRunningVerb.None;
                    _gitDockRunningLabel = string.Empty;
                    _statusMessage = result.Message;
                    RefreshLiveGitSnapshot();
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Forge.Logging.ForgeLog.Warn("ship", $"updating pull request #{number} failed: {ex.Message}");
                EnqueueUiUpdate(() =>
                {
                    _gitDockRunning = false;
                    _gitRunningVerb = GitRunningVerb.None;
                    _gitDockRunningLabel = string.Empty;
                    _statusMessage = Loc.Instance.Format("git.ship.error.updateFailed", ex.Message);
                });
            }
        });
    }

    internal void OpenPullRequestComposeForTest(bool gitLab = false, bool draft = false)
    {
        _prComposePreparing = false;
        _prComposeOpen = true;
        _prComposeBusy = false;
        _prComposeFromPlan = false;
        _prComposeGitLab = gitLab;
        _prComposeDraft = draft;
        _prComposeError = string.Empty;
        _prComposeSessionId = _activeLiveSession?.Id ?? string.Empty;
        _prComposeWorkspace = _activeLiveSession?.WorkspacePath ?? string.Empty;
        _prComposeBranch = _activeGitBranch;
        _prComposeBaseBranch = _gitDefaultBranch;
        _prComposeTitleEditor.SetText(_activeGitBranch);
        _prComposeBodyEditor.SetText("## Summary\n\n- verify");
        Invalidate();
    }

    internal bool IsPullRequestComposeOpenForTest => _prComposeOpen;

    internal bool PullRequestComposeFromPlanForTest => _prComposeFromPlan;

    internal bool PullRequestComposeGitLabForTest => _prComposeGitLab;

    internal bool CanComposePullRequestForTest => CanComposePullRequest();

    internal bool GitLabAvailableForTest => _gitLabAvailable;

    internal int GitPullRequestNumberForTest => _gitPullRequest?.Number ?? 0;

    internal bool GitDockRunningForTest => _gitDockRunning;

    internal string StatusMessageForTest => _statusMessage;

    internal string PullRequestComposeTitleForTest => _prComposeTitleEditor.Text.ToString();

    internal string PullRequestComposeBodyForTest => _prComposeBodyEditor.Text.ToString();

    internal string PullRequestComposeBranchForTest => _prComposeBranch;

    internal string PullRequestComposeBaseBranchForTest => _prComposeBaseBranch;

    internal void RequestPullRequestComposeForTest(bool gitLab) => OpenPullRequestCompose(fromPlan: false, gitLab);

    internal void SetPullRequestComposeFieldsForTest(string title, string body, bool draft)
    {
        _prComposeTitleEditor.SetText(title);
        _prComposeBodyEditor.SetText(body);
        _prComposeDraft = draft;
        _prComposeError = string.Empty;
    }

    internal void ShowGitShipMenuForTest(GhPullRequest? pullRequest, bool glabAvailable)
    {
        _gitPullRequest = pullRequest;
        _gitLabAvailable = glabAvailable;
        _gitDockMenuOpen = true;
        Invalidate();
    }

    internal void CloseGitDockMenuForTest()
    {
        _gitDockMenuOpen = false;
        Invalidate();
    }

    private void RenderPullRequestComposeDialog(Ui<Command> ui, ForgePalette p)
    {
        if (!_prComposeOpen)
        {
            return;
        }

        var canCreate = !_prComposeBusy && HasPullRequestComposeTitle();
        using (ui.BeginForgeDialog(
            Loc.Instance["git.ship.dialog.title"],
            DismissPullRequestComposeCommand,
            ForgeIcons.Close,
            width: 560f,
            id: "pull_request_dialog"))
        {
            using (ui.BeginForgeDialogBody())
            {
                ui.ForgeTextField(
                    _prComposeTitleEditor,
                    string.Empty,
                    label: Loc.Instance["git.ship.dialog.titleLabel"],
                    disabled: _prComposeBusy,
                    onSubmit: CreatePullRequestCommand,
                    onChange: PullRequestComposeTitleChangedCommand,
                    id: "pull-request-title");
                ui.ForgeTextArea(
                    _prComposeBodyEditor,
                    string.Empty,
                    label: Loc.Instance["git.ship.dialog.bodyLabel"],
                    minHeight: 180f,
                    maxHeight: 220f,
                    disabled: _prComposeBusy,
                    id: "pull-request-body");
                ui.ForgeCheckbox(
                    Loc.Instance["git.ship.dialog.draft"],
                    _prComposeDraft,
                    TogglePullRequestDraftCommand,
                    ForgeIcons.Check,
                    disabled: _prComposeBusy,
                    id: "pull-request-draft");
                if (_prComposeError.Length > 0)
                {
                    ui.Text(_prComposeError)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.StatusError)
                        .Wrap();
                }
            }

            using (ui.BeginForgeDialogFooter())
            {
                ui.Spacer();
                ui.ForgeButton(
                    Loc.Instance["automations.banner.cancel"],
                    DismissPullRequestComposeCommand,
                    ForgeButtonTier.Outlined,
                    size: ForgeButtonSize.Small,
                    disabled: _prComposeBusy,
                    id: "pull-request-cancel");
                ui.ForgeButton(
                    Loc.Instance["git.ship.dialog.create"],
                    CreatePullRequestCommand,
                    ForgeButtonTier.Primary,
                    size: ForgeButtonSize.Small,
                    disabled: !canCreate,
                    id: "pull-request-create");
            }
        }
    }
}
