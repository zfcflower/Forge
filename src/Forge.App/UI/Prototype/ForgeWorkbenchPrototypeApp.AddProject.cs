using System.Diagnostics;
using System.Globalization;
using CushtyUI;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.Localization;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Logging;
using Forge.Workspace;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private enum AddProjectStage
    {
        None,
        Choice,
        ConfirmGitInit,
        Creation,
    }

    private static string[] AddProjectSegmentLabels() =>
    [
        ForgeSidebarText.AddProjectExisting(),
        ForgeSidebarText.AddProjectClone(),
        ForgeSidebarText.AddProjectCreate(),
    ];

    private AddProjectStage _addProjectStage;
    private int _addProjectChoiceIndex = -1;
    private string _addProjectPendingFolder = string.Empty;
    private AddProjectSourceMode _addProjectMode = AddProjectSourceMode.ExistingFolder;
    private string _addProjectParentDirectory = string.Empty;
    private int _addProjectCloneTimeoutSeconds = 120;
    private readonly TextEditor _addProjectUrlEditor = new() { Multiline = false };
    private readonly TextEditor _addProjectNameEditor = new() { Multiline = false };
    private bool _addProjectNameEdited;
    private bool _addProjectDerivingName;
    private bool _addProjectBusy;
    private ForgeProjectNameProblem _addProjectShapeProblem = ForgeProjectNameProblem.Empty;
    private bool _addProjectTargetOccupied;
    private string _addProjectHint = string.Empty;
    private string _addProjectDestinationText = string.Empty;
    private string? _addProjectError;
    private string? _addProjectCreatedDirectory;
    private string _addProjectProgressText = string.Empty;
    private double _addProjectProgressPercent;
    private bool _addProjectProgressIndeterminate;
    private GitCloneProgress? _addProjectLatestProgress;
    private GitCloneProgress? _addProjectShownProgress;
    private readonly Stopwatch _addProjectProgressClock = Stopwatch.StartNew();
    private int _addProjectOccupancyGeneration;
    private CancellationTokenSource? _addProjectOccupancyCts;
    private int _addProjectRunGeneration;
    private CancellationTokenSource? _addProjectRunCts;

    internal bool IsAddProjectModalOpenForTest => _addProjectStage != AddProjectStage.None;

    private static string AddProjectDefaultParentFromWorkspace()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var projects = string.IsNullOrWhiteSpace(userProfile) ? @"D:\Projects" : Path.Combine(userProfile, "Projects");
        return projects;
    }

    private string ResolveAddProjectFallbackParent() =>
        _backend is not null
            ? ForgeProjectCreationRules.ParentDirectoryOf(_backend.Paths.GeneralWorkspaceDirectory)
            : AddProjectDefaultParentFromWorkspace();

    [Command]
    private void OpenAddProjectModal()
    {
        CancelAddProjectWork();
        _addProjectStage = AddProjectStage.Choice;
        _addProjectChoiceIndex = -1;
        _addProjectPendingFolder = string.Empty;
        _addProjectError = null;
        _addProjectBusy = false;
    }

    [Command]
    private void SelectAddProjectSegment(int index)
    {
        if (_addProjectStage != AddProjectStage.Choice)
        {
            return;
        }

        _addProjectChoiceIndex = index is >= 0 and <= 2 ? index : -1;
    }

    [Command]
    private async void ContinueAddProjectChoice()
    {
        if (_addProjectStage != AddProjectStage.Choice || _addProjectChoiceIndex < 0 || _addProjectChoiceIndex > 2)
        {
            return;
        }

        var choice = _addProjectChoiceIndex;
        if (choice == 0)
        {
            await AddExistingProjectAsync();
            return;
        }

        var mode = choice == 1 ? AddProjectSourceMode.CloneRepository : AddProjectSourceMode.CreateNew;
        _addProjectStage = AddProjectStage.None;
        _addProjectChoiceIndex = -1;
        if (_backend is not { } backend)
        {
            return;
        }

        var preferences = await Task.Run(backend.LoadProjectCreationPreferences).ConfigureAwait(true);
        if (_addProjectStage != AddProjectStage.None)
        {
            return;
        }

        OpenProjectCreationDialog(mode, preferences.DefaultParentDirectory, preferences.CloneTimeoutSeconds);
    }

    private async Task AddExistingProjectAsync()
    {
        _addProjectStage = AddProjectStage.None;
        var answer = await ShowFileDialog(new FileDialog
        {
            Kind = FileDialogKind.Folder,
            Title = ForgeSidebarText.PickRepository(),
        }).ConfigureAwait(true);
        var folder = FirstPickedPath(answer);
        if (folder.Length == 0)
        {
            return;
        }

        if (_backend is not { } backend)
        {
            return;
        }
        bool isRepository;
        try
        {
            isRepository = await Task.Run(() => backend.IsGitRepositoryAsync(folder)).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            NotifyAddProjectFailure(exception.Message);
            return;
        }

        if (!isRepository)
        {
            _addProjectPendingFolder = folder;
            _addProjectStage = AddProjectStage.ConfirmGitInit;
            return;
        }

        await RegisterExistingProjectAsync(folder).ConfigureAwait(true);
    }

    private static string FirstPickedPath(FileDialogResult answer)
    {
        if (answer.Paths is { Length: > 0 } paths)
        {
            for (var i = 0; i < paths.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(paths[i]))
                {
                    return paths[i];
                }
            }
        }

        return string.IsNullOrWhiteSpace(answer.Path) ? string.Empty : answer.Path;
    }

    [Command]
    private async void ConfirmAddProjectGitInit()
    {
        if (_addProjectStage != AddProjectStage.ConfirmGitInit)
        {
            return;
        }

        var folder = _addProjectPendingFolder;
        _addProjectStage = AddProjectStage.None;
        _addProjectPendingFolder = string.Empty;
        if (folder.Length == 0)
        {
            return;
        }

        if (_backend is not { } backend)
        {
            return;
        }
        (bool Success, string StandardError) init;
        try
        {
            init = await Task.Run(() => backend.RunGitInitAsync(folder)).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _statusMessage = ForgeSidebarText.GitInitFailed(exception.Message);
            return;
        }

        if (!init.Success)
        {
            _statusMessage = ForgeSidebarText.GitInitFailed(init.StandardError.Trim());
            return;
        }

        await RegisterExistingProjectAsync(folder).ConfigureAwait(true);
    }

    private async Task RegisterExistingProjectAsync(string folder)
    {
        if (_backend is not { } backend)
        {
            return;
        }
        var result = await Task.Run(() => backend.RegisterProjectDirectoryAsync(folder)).ConfigureAwait(true);
        if (!result.Ok)
        {
            NotifyAddProjectFailure(result.Error);
            return;
        }

        ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, null);
    }

    private static void NotifyAddProjectFailure(string message) =>
        ForgeNotificationCenter.Current.Notify(
            ForgeNotificationLevel.Error,
            new LocText("projectFlow.addFailedTitle"),
            new LocText("projectFlow.addFailed", [message]),
            "project-add-failed");

    private void OpenProjectCreationDialog(AddProjectSourceMode mode, string defaultParentDirectory, int cloneTimeoutSeconds)
    {
        CancelAddProjectOccupancyCheck();
        CancelAddProjectWork();
        _addProjectMode = mode;
        _addProjectParentDirectory = defaultParentDirectory;
        _addProjectCloneTimeoutSeconds = cloneTimeoutSeconds;
        _addProjectUrlEditor.SetText(string.Empty);
        _addProjectNameEditor.SetText(string.Empty);
        _addProjectNameEdited = false;
        _addProjectBusy = false;
        _addProjectError = null;
        _addProjectCreatedDirectory = null;
        _addProjectTargetOccupied = false;
        _addProjectShapeProblem = ForgeProjectNameProblem.Empty;
        _addProjectHint = ForgeSidebarText.ProjectCreateHintNameEmpty();
        _addProjectDestinationText = string.Empty;
        _addProjectLatestProgress = null;
        _addProjectShownProgress = null;
        _addProjectProgressText = string.Empty;
        _addProjectProgressPercent = 0;
        _addProjectProgressIndeterminate = false;
        _addProjectProgressClock.Restart();
        _addProjectStage = AddProjectStage.Creation;
        RefreshAddProjectInputState();
        if (_addProjectMode == AddProjectSourceMode.CloneRepository)
        {
            Focus("project_create_url");
        }
        else
        {
            Focus("project_create_name");
            SelectAllText("project_create_name");
        }
    }

    [Command]
    private void CloseAddProjectFlow()
    {
        if (_addProjectStage == AddProjectStage.Creation && _addProjectBusy)
        {
            CancelAddProjectRun();
            return;
        }

        _addProjectStage = AddProjectStage.None;
        _addProjectPendingFolder = string.Empty;
        _addProjectChoiceIndex = -1;
        CancelAddProjectOccupancyCheck();
        CancelAddProjectWork();
    }

    [Command]
    private void AddProjectUrlChanged()
    {
        if (_addProjectStage != AddProjectStage.Creation || _addProjectBusy)
        {
            return;
        }

        if (!_addProjectNameEdited)
        {
            var suggested = ForgeProjectCreationRules.SuggestNameFromUrl(_addProjectUrlEditor.Text.ToString());
            _addProjectDerivingName = true;
            try
            {
                _addProjectNameEditor.SetText(suggested);
            }
            finally
            {
                _addProjectDerivingName = false;
            }
        }

        RefreshAddProjectInputState();
    }

    [Command]
    private void AddProjectNameChanged()
    {
        if (_addProjectStage != AddProjectStage.Creation || _addProjectBusy || _addProjectDerivingName)
        {
            return;
        }

        _addProjectNameEdited = true;
        RefreshAddProjectInputState();
    }

    [Command]
    private async void BrowseAddProjectParent()
    {
        if (_addProjectStage != AddProjectStage.Creation || _addProjectBusy)
        {
            return;
        }

        var start = Directory.Exists(_addProjectParentDirectory) ? _addProjectParentDirectory : null;
        var answer = await ShowFileDialog(new FileDialog
        {
            Kind = FileDialogKind.Folder,
            Title = ForgeSidebarText.ProjectCreatePickerTitle(),
            Location = start,
        }).ConfigureAwait(true);
        var picked = FirstPickedPath(answer);
        if (picked.Length == 0 || _addProjectStage != AddProjectStage.Creation || _addProjectBusy)
        {
            return;
        }

        _addProjectParentDirectory = picked;
        RefreshAddProjectInputState();
    }

    private void RefreshAddProjectInputState()
    {
        var name = _addProjectNameEditor.Text.ToString();
        var parent = _addProjectParentDirectory.Trim();
        var candidate = name.Trim();
        _addProjectShapeProblem = ForgeProjectCreationRules.ValidateNameShape(name);
        if (candidate.Length == 0 || !Path.IsPathFullyQualified(parent))
        {
            _addProjectDestinationText = string.Empty;
        }
        else
        {
            try
            {
                _addProjectDestinationText = ForgeProjectCreationRules.ResolveDirectory(parent, candidate);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                _addProjectDestinationText = string.Empty;
            }
        }

        RefreshAddProjectHint();
        ScheduleAddProjectOccupancyCheck();
    }

    private void RefreshAddProjectHint()
    {
        _addProjectHint = DescribeAddProjectProblem() ?? string.Empty;
    }

    private string? DescribeAddProjectProblem()
    {
        if (ForgeProjectCreationRules.DescribeParentProblem(_addProjectParentDirectory) is { } parentProblem)
        {
            return parentProblem;
        }

        if (_addProjectShapeProblem != ForgeProjectNameProblem.None)
        {
            return ForgeProjectCreationRules.NameProblemText(_addProjectShapeProblem);
        }

        if (_addProjectMode == AddProjectSourceMode.CloneRepository
            && ForgeProjectCreationRules.DescribeUrlProblem(_addProjectUrlEditor.Text.ToString()) is { } urlProblem)
        {
            return urlProblem;
        }

        return _addProjectTargetOccupied
            ? ForgeProjectCreationRules.NameProblemText(ForgeProjectNameProblem.Exists)
            : null;
    }

    private void ScheduleAddProjectOccupancyCheck()
    {
        CancelAddProjectOccupancyCheck();
        var generation = Interlocked.Increment(ref _addProjectOccupancyGeneration);
        if (_addProjectStage != AddProjectStage.Creation)
        {
            return;
        }

        var parent = _addProjectParentDirectory.Trim();
        var candidate = _addProjectNameEditor.Text.ToString().Trim();
        if (_addProjectShapeProblem != ForgeProjectNameProblem.None
            || candidate.Length == 0
            || !Path.IsPathFullyQualified(parent))
        {
            ApplyAddProjectOccupancy(generation, occupied: false);
            return;
        }

        var source = new CancellationTokenSource();
        _addProjectOccupancyCts = source;
        _ = CheckAddProjectOccupancyAsync(generation, parent, candidate, source.Token);
    }

    private async Task CheckAddProjectOccupancyAsync(int generation, string parent, string candidate, CancellationToken ct)
    {
        try
        {
            await Task.Delay(200, ct).ConfigureAwait(true);
            var occupied = await Task.Run(
                    () => ForgeProjectCreationRules.ValidateName(parent, candidate) == ForgeProjectNameProblem.Exists,
                    ct)
                .ConfigureAwait(true);
            EnqueueUiUpdate(() => ApplyAddProjectOccupancy(generation, occupied));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("tree", $"could not read the project folder: {exception.Message}");
            EnqueueUiUpdate(() => ApplyAddProjectOccupancy(generation, occupied: false));
        }
    }

    private void ApplyAddProjectOccupancy(int generation, bool occupied)
    {
        if (generation != Volatile.Read(ref _addProjectOccupancyGeneration)
            || _addProjectStage != AddProjectStage.Creation)
        {
            return;
        }

        if (_addProjectTargetOccupied == occupied)
        {
            return;
        }

        _addProjectTargetOccupied = occupied;
        RefreshAddProjectHint();
    }

    private void ForgetAddProjectOccupancy()
    {
        Interlocked.Increment(ref _addProjectOccupancyGeneration);
        if (_addProjectTargetOccupied)
        {
            _addProjectTargetOccupied = false;
            RefreshAddProjectHint();
        }
    }

    private void CancelAddProjectOccupancyCheck()
    {
        if (_addProjectOccupancyCts is { } cts)
        {
            _addProjectOccupancyCts = null;
            cts.Cancel();
            cts.Dispose();
        }
    }

    private void CancelAddProjectWork()
    {
        if (_addProjectRunCts is { } cts)
        {
            _addProjectRunCts = null;
            cts.Cancel();
        }

        Interlocked.Increment(ref _addProjectRunGeneration);
    }

    private void CancelAddProjectRun()
    {
        _addProjectRunCts?.Cancel();
    }

    [Command]
    private void CancelAddProjectCreation()
    {
        if (_addProjectStage != AddProjectStage.Creation)
        {
            return;
        }

        if (_addProjectBusy)
        {
            CancelAddProjectRun();
            return;
        }

        CloseAddProjectFlow();
    }

    [Command]
    private void StartAddProjectCreation()
    {
        if (_addProjectStage != AddProjectStage.Creation || _addProjectBusy || _addProjectCreatedDirectory is not null)
        {
            return;
        }

        if (DescribeAddProjectProblem() is not null)
        {
            RefreshAddProjectHint();
            return;
        }

        var mode = _addProjectMode == AddProjectSourceMode.CloneRepository
            ? ForgeProjectCreationMode.Clone
            : ForgeProjectCreationMode.Create;
        var parent = _addProjectParentDirectory.Trim();
        var name = _addProjectNameEditor.Text.ToString().Trim();
        var url = _addProjectUrlEditor.Text.ToString().Trim();
        var timeout = _addProjectCloneTimeoutSeconds;


        if (_backend is not { } backend)
        {
            return;
        }
        CancelAddProjectOccupancyCheck();
        var generation = Interlocked.Increment(ref _addProjectRunGeneration);
        var cts = new CancellationTokenSource();
        _addProjectRunCts = cts;
        _addProjectBusy = true;
        _addProjectError = null;
        _addProjectShownProgress = null;
        _addProjectLatestProgress = null;
        _addProjectProgressText = string.Empty;
        _addProjectProgressPercent = 0;
        _addProjectProgressIndeterminate = false;
        _addProjectProgressClock.Restart();
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            (string? Directory, string? Error) created;
            try
            {
                created = await backend.CreateProjectDirectoryAsync(
                        mode,
                        parent,
                        name,
                        mode == ForgeProjectCreationMode.Clone ? url : null,
                        timeout,
                        progress => ReportAddProjectCloneProgress(generation, progress),
                        token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                EnqueueUiUpdate(() => FinishAddProjectRun(generation, cts, null, ForgeSidebarText.ProjectCreateCancelled()));
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() => FinishAddProjectRun(generation, cts, null, exception.Message));
                return;
            }

            if (created.Directory is null)
            {
                EnqueueUiUpdate(() => FinishAddProjectRun(generation, cts, null, created.Error ?? string.Empty));
                return;
            }

            var directory = created.Directory;
            EnqueueUiUpdate(() => FinishAddProjectRun(generation, cts, directory, null));

            (bool Ok, string Error) registered;
            try
            {
                registered = await backend.RegisterProjectDirectoryAsync(directory).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                registered = (false, exception.Message);
            }

            EnqueueUiUpdate(() =>
            {
                if (!registered.Ok)
                {
                    NotifyAddProjectFailure(registered.Error);
                    return;
                }

                ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, null);
            });
        });
    }

    private void ReportAddProjectCloneProgress(int generation, GitCloneProgress progress)
    {
        if (generation != Volatile.Read(ref _addProjectRunGeneration))
        {
            return;
        }

        Volatile.Write(ref _addProjectLatestProgress, progress);
        if (_addProjectProgressClock.Elapsed < TimeSpan.FromMilliseconds(100))
        {
            return;
        }

        _addProjectProgressClock.Restart();
        EnqueueUiUpdate(() => ApplyAddProjectProgress(generation, progress));
    }

    private void ApplyAddProjectProgress(int generation, GitCloneProgress progress)
    {
        if (generation != Volatile.Read(ref _addProjectRunGeneration)
            || _addProjectStage != AddProjectStage.Creation
            || !_addProjectBusy)
        {
            return;
        }

        _addProjectShownProgress = progress;
        _addProjectProgressText = ForgeProjectCreationRules.ProgressLine(progress);
        _addProjectProgressPercent = progress.Percent ?? 0;
        _addProjectProgressIndeterminate = progress.Percent is null;
    }

    private void FinishAddProjectRun(int generation, CancellationTokenSource cts, string? createdDirectory, string? error)
    {
        if (ReferenceEquals(_addProjectRunCts, cts))
        {
            _addProjectRunCts = null;
        }

        cts.Dispose();
        if (generation != Volatile.Read(ref _addProjectRunGeneration)
            || _addProjectStage != AddProjectStage.Creation)
        {
            return;
        }

        var latest = Volatile.Read(ref _addProjectLatestProgress);
        if (latest is not null && !Equals(latest, _addProjectShownProgress))
        {
            _addProjectShownProgress = latest;
            _addProjectProgressText = ForgeProjectCreationRules.ProgressLine(latest);
            _addProjectProgressPercent = latest.Percent ?? 0;
            _addProjectProgressIndeterminate = latest.Percent is null;
        }

        _addProjectBusy = false;
        if (createdDirectory is not null)
        {
            _addProjectCreatedDirectory = createdDirectory;
            _addProjectStage = AddProjectStage.None;
            CancelAddProjectOccupancyCheck();
            return;
        }

        _addProjectError = error ?? string.Empty;
        ForgetAddProjectOccupancy();
        ScheduleAddProjectOccupancyCheck();
    }

    private void RenderAddProjectFlow(Ui<Command> ui, ForgePalette p)
    {
        switch (_addProjectStage)
        {
            case AddProjectStage.Choice:
                RenderAddProjectChoiceDialog(ui, p);
                break;
            case AddProjectStage.ConfirmGitInit:
                RenderAddProjectGitInitDialog(ui, p);
                break;
            case AddProjectStage.Creation:
                RenderAddProjectCreationDialog(ui, p);
                break;
        }
    }

    private void RenderAddProjectChoiceDialog(Ui<Command> ui, ForgePalette p)
    {
        using (ui.BeginForgeDialog(
            ForgeSidebarText.AddProjectTitle(),
            CloseAddProjectFlowCommand,
            ForgeIcons.Close,
            width: 460f,
            id: "forge_add_project_choice_dialog"))
        {
            using (ui.BeginForgeDialogBody())
            {
                ui.Text(ForgeSidebarText.AddProjectQuestion())
                    .FontSize(13f)
                    .TextColor(p.TextPrimary)
                    .Wrap();
                var segmentLabels = AddProjectSegmentLabels();
                using (ui.Segmented(id: "add_project_source_segments", label: ForgeSidebarText.AddProjectQuestion()).Accent().MinHeight(ForgeMetrics.SegmentHeight).Fill(p.BrandTint).Border(1f, p.BrandTintBorder).SelfStart())
                {
                    for (var i = 0; i < segmentLabels.Length; i++)
                    {
                        ui.Segment(segmentLabels[i], i == _addProjectChoiceIndex, SelectAddProjectSegmentCommand(i), id: i).PadY(2f).HoverFill(ForgeThemeFactory.SegmentHoverFill(p, i == _addProjectChoiceIndex));
                    }
                }
            }

            using (ui.BeginForgeDialogFooter())
            {
                ui.Spacer();
                ui.ForgeButton(ForgeSidebarText.DialogCancel(), CloseAddProjectFlowCommand, ForgeButtonTier.Flat, ForgeButtonSize.Compact);
                ui.ForgeButton(
                    ForgeSidebarText.AddProjectContinue(),
                    ContinueAddProjectChoiceCommand,
                    ForgeButtonTier.Primary,
                    ForgeButtonSize.Compact,
                    disabled: _addProjectChoiceIndex < 0);
            }
        }
    }

    private void RenderAddProjectGitInitDialog(Ui<Command> ui, ForgePalette p)
    {
        using (ui.BeginForgeDialog(
            ForgeSidebarText.NotRepositoryTitle(),
            CloseAddProjectFlowCommand,
            ForgeIcons.Close,
            width: 460f,
            id: "forge_add_project_git_init_dialog"))
        {
            using (ui.BeginForgeDialogBody())
            {
                ui.Text(ForgeSidebarText.NotRepositoryMessage(_addProjectPendingFolder))
                    .FontSize(13f)
                    .TextColor(p.TextPrimary)
                    .Wrap();
            }

            using (ui.BeginForgeDialogFooter())
            {
                ui.Spacer();
                ui.ForgeButton(ForgeSidebarText.DialogCancel(), CloseAddProjectFlowCommand, ForgeButtonTier.Flat, ForgeButtonSize.Compact);
                ui.ForgeButton(
                    ForgeSidebarText.GitInit(),
                    ConfirmAddProjectGitInitCommand,
                    ForgeButtonTier.Primary,
                    ForgeButtonSize.Compact);
            }
        }
    }

    private void RenderAddProjectCreationDialog(Ui<Command> ui, ForgePalette p)
    {
        var clone = _addProjectMode == AddProjectSourceMode.CloneRepository;
        var title = clone ? ForgeSidebarText.ProjectCreateCloneTitle() : ForgeSidebarText.ProjectCreateCreateTitle();
        using (ui.BeginForgeDialog(
            title,
            CloseAddProjectFlowCommand,
            ForgeIcons.Close,
            width: 560f,
            id: "forge_project_creation_dialog"))
        {
            using (ui.BeginForgeDialogBody())
            {
                using (ui.Column().FillWidth().Gap(12f))
                {
                    ui.Text(clone ? ForgeSidebarText.ProjectCreateCloneIntro() : ForgeSidebarText.ProjectCreateCreateIntro())
                        .FontSize(10f)
                        .TextColor(p.TextMuted)
                        .Wrap();

                    if (clone)
                    {
                        using (ui.Column().FillWidth().Gap(4f))
                        {
                            ui.Text(ForgeSidebarText.ProjectCreateUrlLabel()).FontSize(13f).TextColor(p.TextSecondary);
                            ui.ForgeTextField(
                                _addProjectUrlEditor,
                                ForgeSidebarText.ProjectCreateUrlPlaceholder(),
                                disabled: _addProjectBusy,
                                onChange: AddProjectUrlChangedCommand,
                                onSubmit: StartAddProjectCreationCommand,
                                id: "project_create_url");
                        }
                    }

                    using (ui.Column().FillWidth().Gap(4f))
                    {
                        ui.Text(ForgeSidebarText.ProjectCreateParentLabel()).FontSize(13f).TextColor(p.TextSecondary);
                        using (ui.Row().FillWidth().Gap(8f).ItemsCenter())
                        {
                            using (ui.Row(id: "project_create_parent", role: Role.Text, label: ForgeSidebarText.ProjectCreateParentLabel())
                                .Grow()
                                .MinWidth(0f)
                                .Height(28f)
                                .PadX(10f)
                                .Radius(3f)
                                .Fill(p.SurfaceInput)
                                .Border(1f, p.Border)
                                .ItemsCenter())
                            {
                                ui.Text(_addProjectParentDirectory)
                                    .FontSize(13f)
                                    .TextColor(p.TextPrimary)
                                    .Ellipsis()
                                    .Tooltip(_addProjectParentDirectory);
                            }

                            ui.ForgeButton(
                                ForgeSidebarText.ProjectCreateBrowse(),
                                BrowseAddProjectParentCommand,
                                ForgeButtonTier.Outlined,
                                ForgeButtonSize.Compact,
                                disabled: _addProjectBusy,
                                id: "project_create_browse");
                        }
                    }

                    using (ui.Column().FillWidth().Gap(4f))
                    {
                        ui.Text(ForgeSidebarText.ProjectCreateNameLabel()).FontSize(13f).TextColor(p.TextSecondary);
                        ui.ForgeTextField(
                            _addProjectNameEditor,
                            ForgeSidebarText.ProjectCreateNamePlaceholder(),
                            disabled: _addProjectBusy,
                            onChange: AddProjectNameChangedCommand,
                            onSubmit: StartAddProjectCreationCommand,
                            id: "project_create_name");
                        if (_addProjectHint.Length > 0)
                        {
                            ui.Text(_addProjectHint)
                                .FontSize(10f)
                                .TextColor(p.StatusError)
                                .Wrap()
                                .MaxHeight(72f);
                        }
                    }

                    using (ui.Row().FillWidth().Gap(12f).ItemsCenter().Margin(new Edges(0f, 2f, 0f, 0f)))
                    {
                        ui.Text(ForgeSidebarText.ProjectCreateDestinationLabel()).FontSize(13f).TextColor(p.TextSecondary);
                        ui.Text(_addProjectDestinationText)
                            .FontSize(10f)
                            .TextColor(p.TextMuted)
                            .Ellipsis()
                            .Grow()
                            .MinWidth(0f)
                            .Tooltip(_addProjectDestinationText);
                    }

                    if (clone && _addProjectBusy)
                    {
                        using (ui.Column().FillWidth().Gap(4f))
                        {
                            if (_addProjectProgressIndeterminate)
                            {
                                ui.Progress(color: p.BrandAction).FillWidth().Height(6f).Radius(3f);
                            }
                            else
                            {
                                ui.Progress((float)(_addProjectProgressPercent / 100.0)).FillWidth().Height(6f).Radius(3f);
                            }

                            if (_addProjectProgressText.Length > 0)
                            {
                                ui.Text(_addProjectProgressText)
                                    .FontSize(10f)
                                    .TextColor(p.TextMuted)
                                    .Ellipsis();
                            }
                        }
                    }

                    if (_addProjectError is { Length: > 0 } error)
                    {
                        ui.Text(error)
                            .FontSize(10f)
                            .TextColor(p.StatusError)
                            .Wrap()
                            .MaxHeight(120f);
                    }
                }
            }

            using (ui.BeginForgeDialogFooter())
            {
                ui.Spacer();
                ui.ForgeButton(
                    _addProjectBusy ? ForgeSidebarText.ProjectCreateStop() : ForgeSidebarText.ProjectCreateCancel(),
                    CancelAddProjectCreationCommand,
                    ForgeButtonTier.Flat,
                    ForgeButtonSize.Compact);
                var canStart = !_addProjectBusy
                               && _addProjectCreatedDirectory is null
                               && _addProjectHint.Length == 0;
                ui.ForgeButton(
                    clone ? ForgeSidebarText.ProjectCreateCloneStart() : ForgeSidebarText.ProjectCreateCreateStart(),
                    StartAddProjectCreationCommand,
                    ForgeButtonTier.Primary,
                    ForgeButtonSize.Compact,
                    disabled: !canStart);
            }
        }
    }

}
