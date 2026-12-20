using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.RunCodeHost;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A file a script's call touched is a link in the open <c>run_code</c> step: clicking it opens the file the way every path
/// link in the transcript does. Driven through the real bar and its drawer, so the link inside the drawer's item template must
/// reach the handler the drawer attaches.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ScriptFileLinkTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private readonly string workspace = TempDirectories.Create("forge-script-link-");

    public void Dispose() => TempDirectories.Delete(workspace);

    [Fact]
    public Task Clicking_a_file_a_script_read_opens_it_in_the_editor() => SharedUi.RunAsync(() =>
    {
        var file = Path.Combine(workspace, "notes.cs");
        File.WriteAllText(file, "class Notes { }");
        var ledger = new RunLedger();
        ledger.Add(new InnerToolCall("read", JsonSerializer.Serialize(new { path = file }), InnerCallOutcome.Ok, "1→class Notes { }"));

        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("run it", At);
        var card = transcript.BeginTurn(At);
        var call = new ToolCall("t1", "run_code", """{"code":"return 1;"}""");
        card.AddTool(call, At);
        card.CompleteTool(call, new ToolResult("1\n\n" + ledger.Footer()), At.AddSeconds(1));
        card.Finish(TimeSpan.FromSeconds(1), null);

        // The stage's one segment is the script call; opening it is what builds the drawer the link lives in.
        var bar = Assert.IsType<TurnBarViewModel>(Assert.Single(card.Blocks.OfType<TurnBarViewModel>()));
        bar.Select(0, 1);

        var previous = EditorFileOpener.Handler;
        string? edited = null;
        EditorFileOpener.Handler = path => edited = path;
        try
        {
            var view = new TurnBarView { DataContext = bar };
            var window = new Window { Width = 800, Height = 600, Content = view };
            window.Show();
            SharedUi.Settle(window);

            var link = view.GetVisualDescendants()
                .OfType<Button>()
                .Single(button => button.Tag as string == file);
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
