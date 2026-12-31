using System.Globalization;
using CushtyUI;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Theme;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private const string HomeSpecWorkflow = "brainstorming";
    private const float HomeCardWidth = 271f;
    private const float HomeCardGap = 12f;
    private const float HomeMaxWidth = 1120f;

    private string? _homeFollowedProjectId;
    private bool _homePageActive;
    private bool _homeVisible;
    private bool _homeShowSpec;
    private bool _homeProjectReadable = true;
    private long _homeSpecCheckGeneration;
    private bool _homeSpecFlowStarting;

    private ProjectInfo? ResolveHomeProject()
    {
        if (!_homeProjectReadable || string.IsNullOrEmpty(_homeFollowedProjectId))
        {
            return null;
        }

        for (var i = 0; i < _liveProjects.Count; i++)
        {
            var project = _liveProjects[i];
            if (project.Kind == ProjectKind.Repository &&
                string.Equals(project.Id, _homeFollowedProjectId, StringComparison.Ordinal))
            {
                return project;
            }
        }

        return null;
    }

    private void FollowHomeProject(string? projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId) ||
            string.Equals(_homeFollowedProjectId, projectId, StringComparison.Ordinal))
        {
            return;
        }

        _homeFollowedProjectId = projectId;
        _homeProjectReadable = true;
        _homeShowSpec = false;
        Interlocked.Increment(ref _homeSpecCheckGeneration);
        if (_homeVisible)
        {
            RequestHomeSpecCheck();
        }
    }

    private void ShowHomePage(string? projectId)
    {
        FollowHomeProject(projectId);
        _homePageActive = true;
        _activeTabIndex = -1;
        _previewPaneActive = false;
        _contextMenuTabIndex = -1;
        _mainOverflowOpen = false;
    }

    internal bool IsHomePageActiveForTest => _homePageActive && GetActiveMainTab() is null;

    internal int MainTabCountForTest => _tabs.Count;

    private void SyncHomeVisibility(bool visible)
    {
        if (_homeVisible == visible)
        {
            return;
        }

        _homeVisible = visible;
        if (visible)
        {
            RequestHomeSpecCheck();
        }
    }

    private void RequestHomeSpecCheck()
    {
        var generation = Interlocked.Increment(ref _homeSpecCheckGeneration);
        _homeShowSpec = false;
        _homeProjectReadable = true;
        var project = ResolveHomeProject();
        if (project is null || !Directory.Exists(project.RootPath))
        {
            return;
        }

        BeginBackgroundLoad();
        _ = Task.Run(async () =>
        {
            var scheduled = false;
            try
            {
                var summaries = await new SpecGraph(project.RootPath).ListAllAsync().ConfigureAwait(false);
                var hasSpec = summaries.Count > 0;
                EnqueueUiUpdate(() =>
                {
                    EndBackgroundLoad();
                    if (generation != Interlocked.Read(ref _homeSpecCheckGeneration))
                    {
                        return;
                    }

                    _homeProjectReadable = true;
                    _homeShowSpec = !hasSpec;
                    Invalidate();
                });
                scheduled = true;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
            {
                EnqueueUiUpdate(() =>
                {
                    EndBackgroundLoad();
                    if (generation != Interlocked.Read(ref _homeSpecCheckGeneration))
                    {
                        return;
                    }

                    _homeProjectReadable = false;
                    _homeShowSpec = false;
                    Invalidate();
                });
                scheduled = true;
            }
            finally
            {
                if (!scheduled)
                {
                    EndBackgroundLoad();
                }
            }
        });
    }

    private void RenderHomePage(Ui<Command> ui, ForgePalette p)
    {
        var project = ResolveHomeProject();
        var hasProject = project is not null;
        var showSpec = hasProject && _homeShowSpec;
        var cardCount = !hasProject ? 1 : showSpec ? 3 : 2;
        var rowWidth = (cardCount * HomeCardWidth) + ((cardCount - 1) * HomeCardGap);
        var projectName = project?.Name ?? string.Empty;

        using (ui.Column(id: "home_page")
            .Grow()
            .MinWidth(0f)
            .MinHeight(0f)
            .Fill(p.CardBg)
            .ScrollY()
            .Scrollbars(ForgeMetrics.ScrollBarSize, false))
        {
            using (ui.Column(id: "home_page_content")
                .FillWidth()
                .Grow()
                .MaxWidth(HomeMaxWidth)
                .Margin(new Edges(32f, 48f, 32f, 48f))
                .SelfCenter()
                .Gap(28f)
                .ItemsCenter()
                .JustifyCenter())
            {
                using (ui.Row(id: "home_brand").Gap(16f).ItemsCenter())
                {
                    var logo = CurrentLogoImage;
                    if (logo is not null)
                    {
                        ui.Image(logo).Size(52f).Decorative();
                    }
                    else
                    {
                        ui.Icon(ForgeIcons.Sparkle).Size(52f).TextColor(p.BrandDisplay).Decorative();
                    }

                    ui.Text("FORGE")
                        .FontSize(44f)
                        .UiBold()
                        .LetterSpacing(6.16f)
                        .TextColor(p.BrandDisplay);
                }

                ui.Box().FillWidth().Height(1f).KeepSize().Fill(p.DividerSubtle);

                using (ui.Row(id: "home_cards")
                    .FillWidth()
                    .MaxWidth(rowWidth)
                    .SelfCenter()
                    .Gap(HomeCardGap))
                {
                    RenderHomeCard(
                        ui,
                        p,
                        "home-add-project",
                        ForgeIcons.ProjectNew,
                        Loc.Instance["home.addProject.title"],
                        Loc.Instance["home.addProject.body"],
                        null,
                        null,
                        null,
                        tint: false,
                        OpenAddProjectModalCommand,
                        disabled: false);

                    if (showSpec)
                    {
                        RenderHomeCard(
                            ui,
                            p,
                            "home-spec",
                            ForgeIcons.Sparkle,
                            Loc.Instance["home.spec.title"],
                            string.Empty,
                            Loc.Instance["home.spec.before"],
                            projectName,
                            Loc.Instance["home.spec.after"],
                            tint: true,
                            StartHomeSpecFlowCommand,
                            disabled: _homeSpecFlowStarting);
                    }

                    if (hasProject)
                    {
                        RenderHomeCard(
                            ui,
                            p,
                            "home-new-workspace",
                            ForgeIcons.Branch,
                            Loc.Instance["home.workspace.title"],
                            string.Empty,
                            Loc.Instance["home.workspace.before"],
                            projectName,
                            Loc.Instance["home.workspace.after"],
                            tint: false,
                            OpenHomeNewWorkspaceCommand,
                            disabled: false);
                    }
                }
            }
        }
    }

    private static void RenderHomeCard(
        Ui<Command> ui,
        ForgePalette p,
        string id,
        VectorPath icon,
        string title,
        string plainBody,
        string? bodyBefore,
        string? projectName,
        string? bodyAfter,
        bool tint,
        Command onClick,
        bool disabled)
    {
        var background = tint ? p.BrandTint : p.CardMuted;
        var border = tint ? p.BrandTintBorder : p.Border;
        var hoverBackground = tint ? p.BrandTintHover : p.SurfaceHover;
        var pressedBackground = tint ? p.BrandTintStrong : p.IconButtonHover;
        var hoverBorder = tint ? p.BrandTintBorder : p.BorderStrong;
        var iconColor = tint ? p.BrandAction : p.TextSecondary;

        var card = ui.Column(id: id, role: Role.Button, label: title)
            .Share(1f)
            .MinHeight(168f)
            .Pad(new Edges(22f, 22f, 22f, 20f))
            .Radius(6f)
            .Fill(background)
            .Border(1f, border)
            .HoverFill(hoverBackground)
            .PressedFill(pressedBackground)
            .HoverBorder(1f, hoverBorder)
            .Focusable(!disabled)
            .FocusRing(!disabled)
            .Cursor(disabled ? PointerCursor.Default : PointerCursor.Pointer);

        if (disabled)
        {
            card.Disabled(true).Opacity(0.5f);
        }
        else
        {
            card.OnClick(onClick);
        }

        using (card)
        {
            ui.Icon(icon).Size(26f).TextColor(iconColor).Decorative();

            ui.Text(title)
                .FontSize(16f)
                .UiBold()
                .TextColor(p.TextPrimary)
                .Margin(new Edges(0f, 28f, 0f, 6f))
                .Ellipsis();

            ui.Spacer();

            if (bodyBefore is not null && projectName is not null && bodyAfter is not null)
            {
                using (ui.Paragraph()
                    .Wrap()
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .LineHeight(1.6f)
                    .TextColor(p.TextSecondary))
                {
                    if (bodyBefore.Length > 0)
                    {
                        ui.Span(bodyBefore);
                    }

                    ui.Span(projectName).UiBold().TextColor(p.TextPrimary);

                    if (bodyAfter.Length > 0)
                    {
                        ui.Span(bodyAfter);
                    }
                }
            }
            else
            {
                ui.Text(plainBody)
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .LineHeight(1.6f)
                    .TextColor(p.TextSecondary)
                    .Wrap();
            }
        }
    }

    [Command]
    private void OpenHomeNewWorkspace()
    {
        if (ResolveHomeProject() is not { } project)
        {
            return;
        }

        var key = "project:" + project.Id;
        if (FindSidebarNode(key) is { } node)
        {
            ActionNewSession(node);
        }
    }

    [Command]
    private void StartHomeSpecFlow()
    {
        if (_homeSpecFlowStarting || _backend is not { } backend || ResolveHomeProject() is not { } project)
        {
            return;
        }

        _homeSpecFlowStarting = true;
        var loadGen = Interlocked.Increment(ref _sessionLoadGeneration);
        var gitGen = Interlocked.Increment(ref _gitRefreshGeneration);
        var title = ForgeSidebarText.WorktreeSessionTitle(DateTime.Now.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture));
        _ = Task.Run(async () =>
        {
            SessionInfo created;
            ForgeGitChangeSnapshot git;
            try
            {
                git = await backend.LoadGitChangesAsync(project.RootPath).ConfigureAwait(false);
                var branch = git.IsDetached || string.IsNullOrWhiteSpace(git.Branch) ? null : git.Branch;
                created = await backend
                    .CreateSessionInWorkspaceAsync(project, project.RootPath, project.RootPath, branch, title)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() =>
                {
                    _homeSpecFlowStarting = false;
                    _statusMessage = "创建会话失败：" + ex.Message;
                    Invalidate();
                });
                return;
            }

            EnqueueUiUpdate(() =>
            {
                _homeSpecFlowStarting = false;
                InstallCreatedLiveSession(
                    created,
                    project,
                    git,
                    loadGen,
                    gitGen,
                    "已创建会话：" + created.Title);
                if (loadGen == Interlocked.Read(ref _sessionLoadGeneration) &&
                    string.Equals(_activeLiveSession?.Id, created.Id, StringComparison.Ordinal))
                {
                    StartComposerLivePrompt(new ComposerPromptState(
                        Loc.Instance["home.spec.prompt"],
                        [],
                        [],
                        ForgeOrchestrationChoice.ForWorkflow(HomeSpecWorkflow),
                        null,
                        null,
                        null,
                        null));
                    Invalidate();
                }
            });
        });
    }
}
