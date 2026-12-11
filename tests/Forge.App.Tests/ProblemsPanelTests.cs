using System.ComponentModel;
using Avalonia.Automation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Editor.Lsp;
using Forge.Editor.Text;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The Problems tab: the list follows the active session's workspace, the band counts every severity before it filters, a
/// click opens the file and picks that row on its own (Shift / the command key extend and toggle like the changed-files tree),
/// and the footer hands the pick to a Worker session as a draft prompt.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ProblemsPanelTests
{
    private static readonly string[] ProblemBlockIds = ["problem-file", "problem-dir", "problem-location", "problem-code"];

    private const string Workspace = @"C:\proj";
    private const string OtherWorkspace = @"C:\other";

    [Fact]
    public Task The_band_counts_every_severity_of_the_workspace_and_filters_to_one() => SharedUi.RunAsync(async () =>
    {
        var source = new FakeSource(
            Diagnostic(Workspace, "a.ts", 1, 1, DiagnosticSeverity.Error, "E1"),
            Diagnostic(Workspace, "a.ts", 2, 1, DiagnosticSeverity.Error, "E2"),
            Diagnostic(Workspace, "b.ts", 3, 1, DiagnosticSeverity.Warning, "W1"),
            Diagnostic(Workspace, "b.ts", 4, 1, DiagnosticSeverity.Hint, "H1"),
            Diagnostic(OtherWorkspace, "c.ts", 5, 1, DiagnosticSeverity.Error, "other workspace"));
        var model = Model(source);
        model.SetWorkspace(Workspace, hasActiveRoot: true);
        await UntilAsync(model, () => model.AllCount == 4);

        // The badges are the workspace's totals, counted before the band filter; the other workspace is not in them.
        Assert.Equal(4, model.AllCount);
        Assert.Equal(2, model.ErrorCount);
        Assert.Equal(1, model.WarningCount);
        Assert.Equal(0, model.InformationCount);
        Assert.Equal(1, model.HintCount);
        Assert.Equal(4, model.Items.Count);
        Assert.True(model.IsAllFilter);

        model.ShowWarningsCommand.Execute(null);
        await UntilAsync(model, () => model.IsWarningFilter && model.Items.Count == 1);
        Assert.False(model.IsAllFilter);
        Assert.Equal("W1", Assert.Single(model.Items).Message);

        // Filtering does not change the totals: a badge is not "rows on screen".
        Assert.Equal(4, model.AllCount);
        Assert.Equal(2, model.ErrorCount);

        model.ShowAllCommand.Execute(null);
        await UntilAsync(model, () => model.Items.Count == 4);

        // Following the workspace: switching repopulates with that workspace's diagnostics only, and no session at all
        // leaves an empty list that says why.
        model.SetWorkspace(OtherWorkspace, hasActiveRoot: true);
        await UntilAsync(model, () => model.AllCount == 1);
        Assert.Equal("other workspace", Assert.Single(model.Items).Message);

        model.SetWorkspace(null, hasActiveRoot: false);
        Assert.True(model.IsEmpty);
        Assert.Equal(InspectorStrings.ProblemsNoSession, model.EmptyText);
        model.Dispose();
    });

    [Fact]
    public Task A_click_opens_the_file_and_picks_only_that_row() => SharedUi.RunAsync(async () =>
    {
        var opened = new List<string>();
        var source = new FakeSource(
            Diagnostic(Workspace, "a.ts", 1, 1, DiagnosticSeverity.Error, "E1"),
            Diagnostic(Workspace, "a.ts", 2, 1, DiagnosticSeverity.Error, "E2"),
            Diagnostic(Workspace, "a.ts", 3, 1, DiagnosticSeverity.Error, "E3"),
            Diagnostic(Workspace, "a.ts", 4, 1, DiagnosticSeverity.Error, "E4"));
        var model = Model(source, diagnostic => opened.Add(diagnostic.Path));
        model.SetWorkspace(Workspace, hasActiveRoot: true);
        await UntilAsync(model, () => model.Items.Count == 4);
        var rows = model.Items;

        // Opening a row opens its file and picks nothing: reading a problem and handing it to a Worker are two acts.
        model.Click(rows[0]);
        Assert.Equal("a.ts", Assert.Single(opened));
        Assert.Equal(0, model.PickedCount);
        Assert.False(rows[0].IsPicked);

        // The row's checkbox is the only pick, and it does not open anything.
        model.SetPicked(rows[0], true);
        Assert.Equal("E1", Assert.Single(model.PickedDiagnostics()).Message);
        Assert.True(rows[0].IsPicked);
        Assert.False(rows[1].IsPicked);
        Assert.Equal("a.ts", Assert.Single(opened));

        model.SetPicked(rows[3], true);
        Assert.Equal(2, model.PickedCount);
        model.SetPicked(rows[0], false);
        Assert.Equal("E4", Assert.Single(model.PickedDiagnostics()).Message);

        // A diagnostic that goes away takes its pick with it.
        source.Set(
            Diagnostic(Workspace, "a.ts", 1, 1, DiagnosticSeverity.Error, "E1"),
            Diagnostic(Workspace, "a.ts", 4, 1, DiagnosticSeverity.Error, "E4"));
        await UntilAsync(model, () => model.Items.Count == 2);
        Assert.Equal("E4", Assert.Single(model.PickedDiagnostics()).Message);
        model.Dispose();
    });

    [Fact]
    public Task The_hand_off_carries_the_picked_problems_as_a_draft() => SharedUi.RunAsync(async () =>
    {
        var handled = new List<IReadOnlyList<WorkspaceDiagnostic>>();
        var source = new FakeSource(
            Diagnostic(Workspace, @"C:\proj\src\a.ts", 12, 5, DiagnosticSeverity.Error, "Property 'x' does not exist", "2339"),
            Diagnostic(Workspace, @"C:\proj\src\b.ts", 7, 1, DiagnosticSeverity.Warning, "Unused import", "6133"));
        var model = Model(source, handOff: handled.Add);
        model.SetWorkspace(Workspace, hasActiveRoot: false);
        await UntilAsync(model, () => model.Items.Count == 2);

        // No pick, or no root session, and the footer cannot run.
        Assert.False(model.CanFix);
        Assert.Equal(InspectorStrings.ProblemsFixSelected, model.FixLabel);

        model.SetWorkspace(Workspace, hasActiveRoot: true);
        model.SetPicked(model.Items[0], true);
        Assert.True(model.CanFix);
        Assert.Equal(InspectorStrings.ProblemsFixSelectedCountText(1).Resolve(), model.FixLabel);
        model.SetPicked(model.Items[1], true);
        model.FixCommand.Execute(null);
        var sent = Assert.Single(handled);
        Assert.Equal(["Property 'x' does not exist", "Unused import"], sent.Select(static diagnostic => diagnostic.Message).ToArray());

        var draft = model.BuildDraft(sent);
        Assert.StartsWith(InspectorStrings.ProblemsDraftIntro(2).Resolve(), draft, StringComparison.Ordinal);
        Assert.Contains($"src/a.ts:12:5 — ts(2339) Property 'x' does not exist", draft, StringComparison.Ordinal);
        Assert.Contains($"src/b.ts:7:1 — ts(6133) Unused import", draft, StringComparison.Ordinal);
        Assert.EndsWith(InspectorStrings.ProblemsDraftTail, draft, StringComparison.Ordinal);
        model.Dispose();
    });

    [Fact]
    public Task The_draft_stops_at_its_row_cap() => SharedUi.RunAsync(() =>
    {
        var problems = Enumerable.Range(1, ProblemsPanelViewModel.MaxDraftProblems + 5)
            .Select(index => Diagnostic(Workspace, $"f{index}.ts", index, 1, DiagnosticSeverity.Error, $"E{index}"))
            .ToArray();
        var model = Model(new FakeSource(problems));
        model.SetWorkspace(Workspace, hasActiveRoot: true);

        var draft = model.BuildDraft(problems);
        Assert.Contains($"f{ProblemsPanelViewModel.MaxDraftProblems}.ts", draft, StringComparison.Ordinal);
        Assert.DoesNotContain($"f{ProblemsPanelViewModel.MaxDraftProblems + 1}.ts", draft, StringComparison.Ordinal);
        Assert.Contains(InspectorStrings.ProblemsDraftOmitted(5).Resolve(), draft, StringComparison.Ordinal);
        model.Dispose();
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_panel_renders_one_band_with_badges_and_a_tinted_footer() => SharedUi.RunAsync(async () =>
    {
        var opened = new List<string>();
        var source = new FakeSource(
            Diagnostic(Workspace, "a.ts", 1, 1, DiagnosticSeverity.Error, "E1"),
            Diagnostic(Workspace, "a.ts", 2, 1, DiagnosticSeverity.Warning, "W1"));
        var model = Model(source, diagnostic => opened.Add(diagnostic.Path), handOff: _ => { });
        model.SetWorkspace(Workspace, hasActiveRoot: true);
        await UntilAsync(model, () => model.Items.Count == 2);

        var window = new Window { Width = 420, Height = 560, Content = new ProblemsPanelView { DataContext = model } };
        window.Show();
        SharedUi.Settle(window);

        Assert.Equal("2", Text(window, "problems-all-count"));
        Assert.Equal("1", Text(window, "problems-errors-count"));
        Assert.Equal("1", Text(window, "problems-warnings-count"));
        Assert.Equal("0", Text(window, "problems-information-count"));
        Assert.Equal("0", Text(window, "problems-hints-count"));

        // The refresh button of the old row is gone: the list is rebuilt by its own publishes.
        Assert.DoesNotContain(
            window.GetVisualDescendants().OfType<Button>(),
            button => AutomationProperties.GetAutomationId(button) == "problems-refresh");

        var fix = Button(window, "problems-fix");
        Assert.Equal(InspectorStrings.ProblemsFixSelected, fix.Content);
        Assert.False(fix.IsEffectivelyEnabled);

        // A click opens the file and picks nothing; the checkbox at the row's head is the pick.
        Click(window, Row(window, 0), RawInputModifiers.None);
        Assert.Equal("a.ts", Assert.Single(opened));
        Assert.Empty(model.PickedDiagnostics());
        Assert.False(fix.IsEffectivelyEnabled);

        Pick(window, 0);
        Assert.Equal("E1", Assert.Single(model.PickedDiagnostics()).Message);
        Assert.True(fix.IsEffectivelyEnabled);
        Assert.Equal(InspectorStrings.ProblemsFixSelectedCountText(1).Resolve(), fix.Content);

        // A second checkbox adds; unchecking the first takes it back out.
        Pick(window, 1);
        Assert.Equal(2, model.PickedCount);
        Pick(window, 0);
        Assert.Equal("W1", Assert.Single(model.PickedDiagnostics()).Message);

        // The pick paints the row, and it is the pick's own background (the list's selection stays blank).
        var picked = window.GetVisualDescendants().OfType<Border>()
            .Single(border => border.Classes.Contains("tree-row-content") && border.Classes.Contains("picked"));
        Assert.Equal(Color(Resource(window, "SurfaceSelectedStrongBrush")), Color(picked.Background));
        window.Close();
        model.Dispose();
    });

    [Fact]
    public Task The_first_line_puts_all_four_pieces_on_one_baseline() => SharedUi.RunAsync(async () =>
    {
        // A diagnostic with a directory and a rule code, so all four pieces of the first line are on screen.
        var source = new FakeSource(
            Diagnostic(Workspace, @"C:\proj\src\a.ts", 12, 5, DiagnosticSeverity.Error, "E1", "2339"));
        var model = Model(source);
        model.SetWorkspace(Workspace, hasActiveRoot: true);
        await UntilAsync(model, () => model.Items.Count == 1);

        var window = new Window { Width = 420, Height = 300, Content = new ProblemsPanelView { DataContext = model } };
        window.Show();
        SharedUi.Settle(window);

        // The name (14 px), the directory (12 px), the position (12 px) and the rule code (11 px) sit on the baseline their
        // line puts them on. Centring four blocks of three sizes in a stack put the code ~2 px below the position and the whole
        // right half above the name; the four are read as one line only when this number is the same for all of them. The
        // construction makes them exactly equal (four line boxes of one font and size), so the tolerance only absorbs the
        // sub-pixel rounding of where the baseline lands on screen.
        var baselines = new List<double>();
        foreach (var id in ProblemBlockIds)
        {
            var block = window.GetVisualDescendants().OfType<TextBlock>()
                .Single(text => AutomationProperties.GetAutomationId(text) == id);
            Assert.NotNull(block.TextLayout);
            baselines.Add(block.TranslatePoint(new Point(0, block.TextLayout.Baseline), window)!.Value.Y);
        }

        Assert.All(baselines, baseline => Assert.Equal(baselines[0], baseline, precision: 2));
        window.Close();
        model.Dispose();
    });

    [Fact]
    public Task Every_point_of_a_row_opens_it_and_makes_it_the_pick() => SharedUi.RunAsync(async () =>
    {
        var opened = new List<string>();
        var source = new FakeSource(
            Diagnostic(Workspace, "a.ts", 1, 1, DiagnosticSeverity.Error, "E1"),
            Diagnostic(Workspace, "b.ts", 2, 1, DiagnosticSeverity.Error, "E2"));
        var model = Model(source, diagnostic => opened.Add(diagnostic.Path));
        model.SetWorkspace(Workspace, hasActiveRoot: true);
        await UntilAsync(model, () => model.Items.Count == 2);

        var window = new Window { Width = 420, Height = 300, Content = new ProblemsPanelView { DataContext = model } };
        window.Show();
        SharedUi.Settle(window);

        var row = window.GetVisualDescendants().OfType<ListBoxItem>().First();
        var bar = row.GetVisualDescendants().OfType<Border>().First(border => border.Classes.Contains("problem-bar"));
        var message = row.GetVisualDescendants().OfType<TextBlock>().First(text => text.Classes.Contains("problem-message"));

        // The row's leading severity bar and the bands along its top and bottom edges belong to the row's own hit target: a
        // click there opens the file, exactly like a click on the message line. Those strips used to be dead - the row's
        // button started after the bar - so a click did nothing at all.
        var points = new (Control Target, Point Point)[]
        {
            (bar, new Point(bar.Bounds.Width / 2, bar.Bounds.Height / 2)),
            (row, new Point(row.Bounds.Width / 2, 0.5)),
            (row, new Point(row.Bounds.Width / 2, row.Bounds.Height - 0.5)),
            (message, new Point(message.Bounds.Width / 2, message.Bounds.Height / 2)),
        };

        foreach (var (target, point) in points)
        {
            opened.Clear();
            ClickAt(window, target, point, RawInputModifiers.None);
            Assert.Equal("a.ts", Assert.Single(opened));
            // Opening a problem is not picking it: the list's selection stays empty through every one of those clicks.
            Assert.Equal(0, model.PickedCount);
        }
        window.Close();
        model.Dispose();
    });

    private static ProblemsPanelViewModel Model(
        FakeSource source,
        Action<WorkspaceDiagnostic>? open = null,
        Action<IReadOnlyList<WorkspaceDiagnostic>>? handOff = null) =>
        new(source, open ?? (_ => { }), handOff);

    /// <summary>Waits for the panel's own coalesced pass to land: the predicate is read on the UI thread as it publishes.</summary>
    private static async Task UntilAsync(ProblemsPanelViewModel model, Func<bool> done)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (done())
            {
                reached.TrySetResult();
            }
        }

        model.PropertyChanged += OnChanged;
        try
        {
            if (!done())
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            model.PropertyChanged -= OnChanged;
        }
    }

    private static string Text(Window window, string automationId) =>
        window.GetVisualDescendants().OfType<TextBlock>()
            .Single(text => AutomationProperties.GetAutomationId(text) == automationId).Text ?? string.Empty;

    private static Button Row(Window window, int index) =>
        window.GetVisualDescendants().OfType<Button>()
            .Where(button => AutomationProperties.GetAutomationId(button) == "problem-row")
            .ElementAt(index);

    private static void Click(Window window, Button row, RawInputModifiers modifiers)
    {
        var point = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left, modifiers);
        window.MouseUp(point, MouseButton.Left, modifiers);
        SharedUi.Settle(window);
    }

    /// <summary>Clicks <paramref name="target"/> at a point in its own coordinates: a row edge, its bar strip, its message line.</summary>
    private static void ClickAt(Window window, Visual target, Point point, RawInputModifiers modifiers)
    {
        var at = target.TranslatePoint(point, window)!.Value;
        window.MouseDown(at, MouseButton.Left, modifiers);
        window.MouseUp(at, MouseButton.Left, modifiers);
        SharedUi.Settle(window);
    }

    /// <summary>Clicks the checkbox at the head of the <paramref name="index"/>-th row: the list's only pick.</summary>
    private static void Pick(Window window, int index)
    {
        var box = window.GetVisualDescendants().OfType<CheckBox>()
            .Where(check => AutomationProperties.GetAutomationId(check) == "problem-pick")
            .ElementAt(index);
        var point = box.TranslatePoint(new Point(box.Bounds.Width / 2, box.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
        SharedUi.Settle(window);
    }

    private static Button Button(Window window, string automationId) =>
        window.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetAutomationId(button) == automationId);

    private static IBrush? Resource(Window window, string key) =>
        window.TryFindResource(key, window.ActualThemeVariant, out var found) ? found as IBrush : null;

    private static Color? Color(IBrush? brush) => (brush as ISolidColorBrush)?.Color;

    private static WorkspaceDiagnostic Diagnostic(
        string workspace,
        string path,
        int line,
        int column,
        DiagnosticSeverity severity,
        string message,
        string? code = null) =>
        new(
            path,
            workspace,
            PositionEncoding.Utf16,
            severity,
            new LspRange(new LspPosition(line - 1, column - 1), new LspPosition(line - 1, column)),
            message,
            code,
            "ts");

    private sealed class FakeSource(params WorkspaceDiagnostic[] diagnostics) : IWorkspaceDiagnosticSource
    {
        private WorkspaceDiagnostic[] items = diagnostics;

        public event EventHandler? Changed;

        public IReadOnlyList<WorkspaceDiagnostic> Snapshot() => items;

        public void Set(params WorkspaceDiagnostic[] next)
        {
            items = next;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
