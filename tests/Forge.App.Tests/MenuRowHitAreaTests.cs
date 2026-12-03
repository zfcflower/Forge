using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// An option row of a flyout menu is one full-width rectangle: the blank end of a short label belongs to the row, so the
/// pointer lights it and a click there picks the option. A row that left-aligns to its content instead leaves that blank end
/// outside the hit area, and nothing inside either flyout notices when it regresses.
/// <para>Both families are covered: the finished-agent menu (rows inside an <see cref="ItemsControl"/>, bounded by the list's
/// own width) and the change-scope picker (a row laid directly in the card, bounded by the window). Both row kinds are the
/// shared <see cref="MenuRow"/> decorator now, styled by the app-wide <c>Resources/MenuStyles.axaml</c> — a test window adds
/// no sheet of its own, so a menu that forgets the standard shows up here.</para>
/// </summary>
[Collection("forge-app-ui")]
public sealed class MenuRowHitAreaTests
{
    [Fact]
    public Task A_finished_agent_row_spans_the_width_of_its_menu() => SharedUi.RunAsync(() =>
    {
        var menu = new FinishedSubAgentsViewModel();
        menu.Bind([FinishedAgent()], static _ => { });
        var view = new FinishedSubAgentsHeaderView { DataContext = menu };
        var button = view.FindControl<Button>("MenuButton");
        Assert.NotNull(button);
        var flyout = Assert.IsType<Flyout>(button.Flyout);

        // The flyout's own popup needs a top level that hosts popups; hosting the menu content in the presenter a flyout puts
        // around it lays the rows out the same way (and inside the scope the menu sheet is written for) and keeps the assertion
        // on the one relationship that matters. The content is bound to the menu the button's own DataContext is, so the item
        // template renders as it does in the app.
        var window = new Window
        {
            DataContext = menu,
            Width = 400,
            Height = 240,
            Content = new FlyoutPresenter { Content = Assert.IsAssignableFrom<Control>(flyout.Content) },
        };
        window.Show();
        SharedUi.Settle(window);

        var list = Assert.Single(window.GetVisualDescendants().OfType<ItemsControl>());
        var row = Assert.Single(list.GetVisualDescendants().OfType<MenuRow>());

        // The menu is capped at 320 and the window is wider, so a row that spans the menu is the whole hit area.
        Assert.Equal(320, list.Bounds.Width);
        Assert.Equal(list.Bounds.Width, row.Bounds.Width);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_change_scope_row_spans_the_width_of_its_menu() => SharedUi.RunAsync(() =>
    {
        // No style include: the row is the standard one, and the sheet that shapes it is the application's. The row sits in
        // the flyout's own presenter, as the change-scope picker's rows do.
        var row = new MenuRow { Child = new TextBlock { Text = "全部改动" } };
        var card = new StackPanel { Children = { row } };
        var window = new Window
        {
            Width = 360,
            Height = 120,
            Content = new FlyoutPresenter { Content = card },
        };
        window.Show();
        SharedUi.Settle(window);

        // The card offers its whole width; a row that spans it is the whole hit area.
        Assert.Equal(card.Bounds.Width, row.Bounds.Width);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_menu_opened_from_a_tinted_button_paints_body_ink() => SharedUi.RunAsync(() =>
    {
        // A flyout's content is a logical child of the button that opened it, so a button-tier ink rule reaches into the
        // menu: `Button.tinted TextBlock` (Buttons.axaml) would paint every label in a menu opened from a tinted button -
        // the git dock's ship menu came up brand-coloured. The menu sheet is the last one applied, which is what makes
        // its `TextBlock.menu-label` win; this pins that order.
        var label = new TextBlock { Classes = { "menu-label" }, Text = "打开" };
        var button = new Button { Classes = { "tinted" }, Content = "动作" };
        var flyout = new Flyout { Content = new MenuRow { Child = label } };
        button.Flyout = flyout;
        var window = new Window { Width = 320, Height = 240, Content = button };
        window.Show();
        SharedUi.Settle(window);

        flyout.ShowAt(button);
        SharedUi.Settle(window);

        var shown = window.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == "打开");
        Assert.Same(Brush(window, "TextPrimaryBrush"), shown.Foreground);

        flyout.Hide();
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task An_unavailable_row_lights_up_but_never_runs() => SharedUi.RunAsync(() =>
    {
        // The git dock's actions stay hit-testable so the row can explain why it cannot run. That must not make it clickable:
        // a row that says "cannot" and then acts is worse than a silent one.
        var runs = 0;
        var row = new MenuRow
        {
            IsAvailable = false,
            Command = new CountingCommand(() => runs++),
            Child = new TextBlock { Classes = { "menu-label" }, Text = "追加到上次提交" },
        };
        var window = new Window { Width = 240, Height = 120, Content = new FlyoutPresenter { Content = new StackPanel { Children = { row } } } };
        window.Show();
        SharedUi.Settle(window);

        var point = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
        Click(window, point);

        // It lights up - that is the whole reason it is not simply disabled ...
        Assert.Same(Brush(window, "SurfaceHoverBrush"), row.Background);
        // ... and the click ran nothing.
        Assert.Equal(0, runs);

        row.IsAvailable = true;
        Click(window, point);
        Assert.Equal(1, runs);

        window.Close();
        return Task.CompletedTask;
    });

    private static void Click(Window window, Point point)
    {
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        SharedUi.Settle(window);
    }

    private sealed class CountingCommand(Action run) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter) => run();
    }

    private static IBrush Brush(Control context, string key) =>
        context.TryFindResource(key, context.ActualThemeVariant, out var value) && value is IBrush brush
            ? brush
            : throw new InvalidOperationException("no brush " + key);

    private static SubAgentViewModel FinishedAgent() => new(
        sessionId: "session-1",
        agentId: "agent-1",
        childSessionId: "child-session-1",
        kind: "Worker",
        task: "Say hi.",
        model: "test-model",
        stopRequested: null,
        parentAgentId: "root");
}
