using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.VisualTree;
using Forge.App.Changes.Markdown;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The streaming view refreshes the live tail and promotes the blocks a flush committed instead of rebuilding them. A
/// flush that both completes a paragraph's last line and carries the blank line ending that paragraph breaks the
/// promotion's assumption: the control rendered by the previous flush holds the text only up to where that line stood,
/// so promoting it froze the paragraph a few characters short until the reply was re-opened from the store.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ChatMarkdownStreamingTests
{
    [Fact]
    public Task A_paragraph_finished_in_the_flush_that_adds_its_last_characters_keeps_them() => SharedUi.RunAsync(() =>
    {
        var model = new TurnTextViewModel();
        var view = new ChatMarkdownView { DataContext = model };
        var window = new Window { Width = 800, Height = 400, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window);

            model.Append("前一段结尾是 `already_");
            SharedUi.Settle(window);

            // One flush carries the paragraph's remaining characters and the blank line that commits the paragraph.
            model.Append("ran`。\n\n下一段。");
            SharedUi.Settle(window);

            var panel = Assert.Single(window.GetVisualDescendants().OfType<MarkdownBlockPanel>());
            Assert.Equal(
                ["前一段结尾是 already_ran。", "下一段。"],
                panel.Entries.Select(entry => RenderedText(Assert.IsType<MarkdownTextBlock>(entry.Control))).ToArray());
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    private static string RenderedText(MarkdownTextBlock block) => block.Inlines?.Text ?? block.Text ?? string.Empty;
}
