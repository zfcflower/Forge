using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.App.Workbench;
using Forge.App.Workbench.Controls;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The home page: the main group shows it exactly while it has no tab, and its cards follow the current project - "add
/// project" always, the three project cards only for a repository project, the spec card only while that project has no
/// spec. A card under the pointer changes its own fill only.
/// </summary>
[Collection("forge-app-ui")]
public sealed class HomePageTests
{
    private static readonly ProjectInfo Repository = new("repo", "forge", "C:/forge", ProjectKind.Repository, 0, DateTimeOffset.UnixEpoch);
    private static readonly ProjectInfo General = new("general", "General", "C:/general", ProjectKind.General, 1, DateTimeOffset.UnixEpoch);

    [Fact]
    public Task The_main_group_shows_the_home_page_only_while_it_has_no_tab() => SharedUi.RunAsync(() =>
    {
        var home = NewHome(hasSpec: false);
        using var layout = new WorkbenchLayout(new object(), new object(), new object(), new object(), new object(), new object(), home: home);
        var (window, chrome) = Show(layout);
        Assert.Single(chrome.GetVisualDescendants().OfType<HomeView>());

        var tab = layout.OpenTab(layout.MainTabs, "session:s1", TabKind.Session, new Avalonia.Controls.TextBlock { Text = "session" }, "Session");
        SharedUi.Settle(window);
        Assert.Empty(chrome.GetVisualDescendants().OfType<HomeView>());

        layout.CloseTab(tab);
        SharedUi.Settle(window);
        Assert.Single(chrome.GetVisualDescendants().OfType<HomeView>());

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_cards_follow_the_current_project_and_its_spec() => SharedUi.RunAsync(async () =>
    {
        var hasSpec = false;
        var home = NewHome(() => hasSpec);
        using var layout = new WorkbenchLayout(new object(), new object(), new object(), new object(), new object(), new object(), home: home);
        var (window, chrome) = Show(layout);

        // No session has been active yet: only "add project".
        Assert.Equal(["home-add-project"], VisibleCards(chrome));

        // A repository project without a spec: all four.
        home.Follow(Repository.Id);
        await home.ReadAsync();
        SharedUi.Settle(window);
        Assert.Equal(["home-add-project", "home-spec", "home-new-workspace", "home-tests"], VisibleCards(chrome));

        // A spec was written meanwhile: the next read takes the spec card away.
        hasSpec = true;
        await home.ReadAsync();
        SharedUi.Settle(window);
        Assert.Equal(["home-add-project", "home-new-workspace", "home-tests"], VisibleCards(chrome));

        // A general chat's project is not a project the cards can act on.
        home.Follow(General.Id);
        await home.ReadAsync();
        SharedUi.Settle(window);
        Assert.Equal(["home-add-project"], VisibleCards(chrome));

        window.Close();
    });

    [Fact]
    public Task A_hovered_card_changes_its_own_fill_and_nothing_inside_it() => SharedUi.RunAsync(async () =>
    {
        var home = NewHome(hasSpec: false);
        home.Follow(Repository.Id);
        await home.ReadAsync();
        var window = new Window { Width = 1200, Height = 700, Content = new HomeView { DataContext = home } };
        window.Show();
        SharedUi.Settle(window);
        var card = window.GetVisualDescendants()
            .OfType<Button>()
            .Single(button => AutomationProperties.GetAutomationId(button) == "home-new-workspace");

        window.MouseMove(card.TranslatePoint(new Point(card.Bounds.Width / 2, card.Bounds.Height / 2), window)!.Value, RawInputModifiers.None);
        SharedUi.Settle(window);

        Assert.True(card.IsPointerOver);
        Assert.Equal(Colour(window, "SurfaceHoverBrush"), Assert.IsAssignableFrom<ISolidColorBrush>(card.Background).Color);
        // Fluent's button theme paints a presenter named PART_ContentPresenter on hover; inside the card nothing has a fill.
        Assert.All(card.GetVisualDescendants().OfType<ContentPresenter>(), presenter => Assert.Null(presenter.Background));

        window.Close();
    });

    [Fact]
    public void The_new_workspace_switch_answers_the_checkout_only_where_it_is_offered()
    {
        var repository = TempDirectories.Create("forge-home-switch-");
        try
        {
            // The project row's dialog has no switch: turning it off is refused, and no answer exists before a branch does.
            using var plain = new NewBranchDialogViewModel(new GitCli(), new NewBranchRequest(repository, "forge/x", OfferSparse: true), CancellationToken.None);
            plain.IsNewWorkspace = false;
            Assert.True(plain.IsNewWorkspace);
            Assert.Null(plain.Result);

            // The home flow's dialog: on by default and still waiting for a branch; off answers the checkout at once.
            using var home = new NewBranchDialogViewModel(
                new GitCli(),
                new NewBranchRequest(repository, "forge/x", OfferSparse: true, OfferCheckout: true),
                CancellationToken.None);
            Assert.True(home.IsNewWorkspace);
            Assert.False(home.CanCreate);

            home.IsNewWorkspace = false;
            Assert.True(home.CanCreate);
            Assert.Equal(new NewBranchChoice(string.Empty, string.Empty, InCheckout: true), home.Result);
        }
        finally
        {
            TempDirectories.Delete(repository);
        }
    }

    [Fact]
    public async Task The_new_workspace_dialog_creates_a_root_session_only_while_its_switch_is_on()
    {
        var repository = TempDirectories.Create("forge-root-session-switch-");
        try
        {
            await WorkspaceRuleGit.InitRepositoryAsync(new GitCli(), repository, CancellationToken.None);

            // The project row's dialog offers the switch, on by default; the answer carries it into the choice.
            using var offering = new NewBranchDialogViewModel(
                new GitCli(),
                new NewBranchRequest(repository, "forge/branch", OfferSparse: true, OfferRootSession: true),
                CancellationToken.None);
            Assert.True(offering.OfferRootSession);
            Assert.True(offering.CreateRootSession);
            Assert.Equal(
                new NewBranchChoice("refs/heads/main", "forge/branch"),
                await CreateEnabledAsync(offering));

            offering.CreateRootSession = false;
            Assert.Equal(
                new NewBranchChoice("refs/heads/main", "forge/branch", CreateRootSession: false),
                offering.Result);

            // The home flow's dialogs decide their own answer: no switch, so turning it off is refused.
            using var home = new NewBranchDialogViewModel(
                new GitCli(),
                new NewBranchRequest(repository, "forge/branch", OfferSparse: true, OfferCheckout: true),
                CancellationToken.None);
            Assert.False(home.OfferRootSession);
            home.CreateRootSession = false;
            Assert.True(home.CreateRootSession);
        }
        finally
        {
            TempDirectories.Delete(repository);
        }
    }

    /// <summary>
    /// The dialog becomes creatable only after its debounced name check answers, and it answers with a change notification:
    /// waiting on that notification is the dialog's own signal, so the test needs no sleep and no polling.
    /// </summary>
    private static async Task<NewBranchChoice?> CreateEnabledAsync(NewBranchDialogViewModel dialog)
    {
        var creatable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NewBranchDialogViewModel.CanCreate) && dialog.CanCreate)
            {
                creatable.TrySetResult();
            }
        };
        await dialog.InitializeAsync();
        await creatable.Task.WaitAsync(TimeSpan.FromSeconds(60));
        return dialog.Result;
    }

    private static Color Colour(Window window, string key) =>
        Assert.IsAssignableFrom<ISolidColorBrush>(window.FindResource(window.ActualThemeVariant, key)).Color;

    private static HomeViewModel NewHome(bool hasSpec) => NewHome(() => hasSpec);

    private static HomeViewModel NewHome(Func<bool> hasSpec) =>
        new(
            new RelayCommand(static () => { }),
            static (_, _) => Task.CompletedTask,
            static (_, _) => Task.CompletedTask,
            static (_, _) => Task.CompletedTask,
            static _ => Task.FromResult<IReadOnlyList<ProjectInfo>>([Repository, General]),
            (_, _) => Task.FromResult(hasSpec()),
            static exception => throw exception);

    /// <summary>Shows the workbench and returns the window and the main group's panel.</summary>
    private static (Window Window, PanelChrome Chrome) Show(WorkbenchLayout layout)
    {
        var host = new WorkbenchHost { Layout = layout };
        var window = new Window { Width = 1600, Height = 900, Content = host };
        window.Show();
        SharedUi.Settle(window);
        var chrome = host.GetVisualDescendants()
            .OfType<PanelChrome>()
            .Single(candidate => ReferenceEquals(candidate.Model, layout.MainTabs));
        return (window, chrome);
    }

    /// <summary>The automation ids of the cards on show, in row order.</summary>
    private static string?[] VisibleCards(PanelChrome chrome) =>
        [.. chrome.GetVisualDescendants()
            .OfType<Button>()
            .Where(button => button.IsEffectivelyVisible && button.Classes.Contains("home-card"))
            .Select(AutomationProperties.GetAutomationId)];
}
