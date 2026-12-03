using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Markup.Xaml.Templates;
using Forge.Abstractions;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A transcript the window no longer shows must not stay in memory. Two things outlive the list and would keep it: the window,
/// which lives as long as the app, so a handler a row leaves on it keeps the row, its visual chain up to the list and the
/// transcript behind it; and the process-wide row cache, whose waiting controls still point into the composition tree of the
/// list they came from.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TranscriptReleaseTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public Task A_transcript_taken_off_the_window_is_collected() => SharedUi.RunAsync(() =>
    {
        var window = new Window { Width = 800, Height = 600 };
        window.Show();
        try
        {
            var (list, transcript) = MountAndRemove(window);
            SharedUi.Settle(window);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.False(list.IsAlive, "the removed transcript list is still reachable");
            Assert.False(transcript.IsAlive, "the removed transcript is still reachable");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    /// <summary>Shows a transcript of reply cards in <paramref name="window"/>, then takes it off; only weak references come back.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference List, WeakReference Transcript) MountAndRemove(Window window)
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        for (var turn = 0; turn < 3; turn++)
        {
            transcript.AddUserMessage($"question {turn}", At);
            var card = transcript.BeginTurn(At, closePrevious: true);
            card.AppendText($"Answer {turn}, a reply card with text in it.");
            var call = new ToolCall($"t{turn}", "bash", "{\"command\":\"dir\"}");
            card.AddTool(call);
            card.CompleteTool(call, new ToolResult("ok"));
            card.Finish(TimeSpan.FromSeconds(1), null);
        }

        var list = new TranscriptListBox
        {
            ItemsSource = transcript.Segments,
            ItemsPanel = new ItemsPanelTemplate
            {
                Content = new Func<IServiceProvider?, TemplateResult<Control>?>(_ => new TemplateResult<Control>(new TranscriptStackPanel(), new NameScope())),
            },
        };
        window.Content = new Grid { Children = { list } };
        SharedUi.Settle(window);
        Assert.NotEmpty(list.GetRealizedContainers());

        window.Content = null;
        return (new WeakReference(list), new WeakReference(transcript));
    }
}
