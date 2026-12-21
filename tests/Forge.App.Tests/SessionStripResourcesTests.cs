using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The composer strip's resource button opens the resource window directly, without a dropdown menu.
/// </summary>
[Collection("forge-app-ui")]
public sealed class SessionStripResourcesTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-strip-resources-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task Clicking_the_resource_button_opens_the_window_without_a_menu() => SharedUi.RunAsync(async () =>
    {
        var opened = 0;
        var session = await SessionAsync(() => opened++);
        var view = new SessionView { DataContext = session };
        var window = new Window { Width = 900, Height = 640, Content = view };
        window.Show();
        SharedUi.Settle(window);

        var button = Assert.Single(
            window.GetVisualDescendants().OfType<Button>(),
            candidate => AutomationProperties.GetAutomationId(candidate) == "strip-resources");
        Assert.True(button.IsEffectivelyVisible);
        Assert.True(button.IsEffectivelyEnabled);
        Assert.Null(button.Flyout);

        var centre = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseDown(centre, MouseButton.Left);
        window.MouseUp(centre, MouseButton.Left);
        SharedUi.Settle(window);

        Assert.Equal(1, opened);
        Assert.Null(button.Flyout);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<MenuItem>(), item => item.IsEffectivelyVisible);

        session.Dispose();
        window.Close();
    });

    private async Task<SessionWorkspaceViewModel> SessionAsync(Action openInspector)
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateAsync(new SessionCreate(directory, "strip"), CancellationToken.None);
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: static _ => throw new InvalidOperationException("no turn is run here"),
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            root);
        var providers = new ProviderServices(Path.Combine(directory, "settings.json"), directory, http);
        return new SessionWorkspaceViewModel(
            root,
            runtime,
            checkpoints: null,
            store: store,
            providers,
            composerPreferences: new ComposerPreferences(Path.Combine(directory, "composer.json")),
            openInspector: openInspector);
    }
}
