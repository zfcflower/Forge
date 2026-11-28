using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;
using Path = System.IO.Path;
using Forge.App.Localization;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The artifacts page as the user sees it: one scope row (no refresh button - the watcher rebuilds the tree), the eye's
/// accessible name exactly the two contract strings, and the named dot only on the files a reply pointed at. The tree itself is
/// the shared file tree, so these cases also pin that both panels really draw the same row.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ArtifactsToolViewTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("forge-artifacts-view-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public Task The_eye_is_named_by_the_contract_and_the_dot_follows_the_reply() => SharedUi.RunAsync(async () =>
    {
        var worktree = Path.Combine(root, "a");
        var context = Path.Combine(worktree, ".forge", "context", "reports");
        Directory.CreateDirectory(context);
        File.WriteAllText(Path.Combine(context, "named.md"), "content");
        File.WriteAllText(Path.Combine(context, "stray.md"), "content");

        using var panel = new ArtifactsPanelViewModel(
            (_, _) => Task.FromResult<IReadOnlyList<string>>(["报告写进了 `.forge/context/reports/named.md`。"]),
            _ => { },
            _ => Task.CompletedTask,
            trash: null,
            new FileClipboard(),
            _ => { });
        panel.Attach(new PanelContext("session", worktree, null));
        await panel.RefreshAsync(TestContext.Current.CancellationToken);

        var view = new ArtifactsToolView { DataContext = panel };
        var window = new Window { Width = 420, Height = 500, Content = view };
        window.Show();
        SharedUi.Settle(window);

        // The scope row is the files panel's row: one count badge per tab, no "N files" sentence beside them. This session's
        // badge counts what its replies named (one file), the all-sessions badge the whole tree.
        Assert.Equal("1", Badge(window, "artifacts-this-session-count"));
        Assert.Equal("2", Badge(window, "artifacts-all-sessions-count"));
        // This session's view is already only what its replies named, so the eye has nothing to hide and stays away.
        Assert.False(Eye(window).IsVisible);

        // The named dot is the all-sessions scope's marker: it says "a reply of this session pointed at this file", which is
        // how this session's artifacts are told from another worktree's. This session's own view draws none.
        Assert.All(Dots(window), dot => Assert.False(dot.IsVisible, "this session's own view draws no named dot"));

        panel.AllSessionsCommand.Execute(null);
        await panel.RefreshAsync(TestContext.Current.CancellationToken);
        SharedUi.Settle(window);
        // There the eye is on show, and it is an icon rather than a glyph: the open eye while nothing is hidden.
        Assert.True(Eye(window).IsVisible);
        Assert.Equal(InspectorStrings.ArtifactsEyeOff, AutomationProperties.GetName(Eye(window)));
        Assert.Same(Icon(window, "IconEye"), ShownEyeGlyph(window));
        var folder = Assert.Single(panel.Rows);
        folder.ToggleCommand.Execute(null);
        SharedUi.Settle(window);
        var dots = Dots(window);
        Assert.Equal(["reports", "reports/named.md", "reports/stray.md"], dots.Select(AutomationProperties.GetName).Order(StringComparer.Ordinal));
        Assert.True(dots.Single(dot => AutomationProperties.GetName(dot) == "reports/named.md").IsVisible);
        Assert.False(dots.Single(dot => AutomationProperties.GetName(dot) == "reports/stray.md").IsVisible);
        // A folder is never "named" by a reply: only the file rows dot.
        Assert.False(dots.Single(dot => AutomationProperties.GetName(dot) == "reports").IsVisible);

        panel.ToggleEyeCommand.Execute(null);
        SharedUi.Settle(window);
        Assert.Equal(InspectorStrings.ArtifactsEyeOn, AutomationProperties.GetName(Eye(window)));
        Assert.Equal("Eye Tracking On", AutomationProperties.GetName(Eye(window)));
        // Hidden means the struck-through eye.
        Assert.Same(Icon(window, "IconEyeHide"), ShownEyeGlyph(window));

        window.Close();
    });

    private static string Badge(Window window, string id) =>
        window.GetVisualDescendants()
            .OfType<TextBlock>()
            .Single(text => AutomationProperties.GetAutomationId(text) == id)
            .Text ?? string.Empty;

    private static Avalonia.Media.Geometry? Icon(Window window, string key) =>
        window.TryFindResource(key, window.ActualThemeVariant, out var value) ? value as Avalonia.Media.Geometry : null;

    /// <summary>The eye button's glyph on screen: exactly one of its two icons is visible.</summary>
    private static Avalonia.Media.Geometry? ShownEyeGlyph(Window window) =>
        window.GetVisualDescendants()
            .OfType<Forge.App.Workbench.Controls.FluentIcon>()
            .Single(icon => icon.IsVisible && icon.FindAncestorOfType<Button>() is { } owner
                                                      && AutomationProperties.GetAutomationId(owner) == "artifacts-eye")
            .Data;

    private static Button Eye(Window window) =>
        window.GetVisualDescendants()
            .OfType<Button>()
            .Single(button => AutomationProperties.GetAutomationId(button) == "artifacts-eye");

    private static List<Ellipse> Dots(Window window) =>
        [.. window.GetVisualDescendants()
            .OfType<Ellipse>()
            .Where(dot => AutomationProperties.GetAutomationId(dot) == "file-row-named")];
}
