using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.HostClient;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A file a script's call touched is a link in the open <c>run_code</c> row: clicking it opens the file the way every path
/// link in the transcript does. Driven through the real view, so the link inside the item template must reach the handler.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ScriptFileLinkTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-script-link-");

    public void Dispose() => TempDirectories.Delete(workspace);

    [Fact]
    public Task Clicking_a_file_a_script_read_opens_it_in_the_editor() => SharedUi.RunAsync(() =>
    {
        var file = Path.Combine(workspace, "notes.cs");
        File.WriteAllText(file, "class Notes { }");
        var ledger = new RunLedger();
        ledger.Add(new InnerToolCall("read", JsonSerializer.Serialize(new { path = file }), InnerCallOutcome.Ok, "1→class Notes { }"));
        var row = new ToolRowViewModel("run_code", """{"code":"return 1;"}""");
        row.Complete(new ToolResult("1\n\n" + ledger.Footer()));

        var previous = EditorFileOpener.Handler;
        string? edited = null;
        EditorFileOpener.Handler = path => edited = path;
        try
        {
            var view = new ToolRowExpandedView { DataContext = row };
            var window = new Window { Width = 800, Height = 600, Content = view };
            window.Show();
            SharedUi.Settle(window);

            var link = view.GetVisualDescendants()
                .OfType<Button>()
                .Single(button => AutomationProperties.GetAutomationId(button) == "script-open-file");
            var middle = link.TranslatePoint(new Point(link.Bounds.Width / 2, link.Bounds.Height / 2), window)!.Value;
            window.MouseDown(middle, MouseButton.Left);
            window.MouseUp(middle, MouseButton.Left);
            SharedUi.Settle(window);

            Assert.Equal(file, edited);
            window.Close();
        }
        finally
        {
            EditorFileOpener.Handler = previous;
        }

        return Task.CompletedTask;
    });
}
