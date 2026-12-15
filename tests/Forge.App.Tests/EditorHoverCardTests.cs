using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.LogicalTree;
using AvaloniaEdit;
using Forge.App.Editing;
using Forge.App.Localization;
using Forge.App.Views;
using Xunit;
using EditorDocument = AvaloniaEdit.Document.TextDocument;

namespace Forge.App.Tests;

/// <summary>
/// The hover card's contract with the server: a Markdown answer is rendered as Markdown — a fenced signature arrives as a
/// code block with its language and copy badge — while a plaintext answer is shown verbatim, with no Markdown read into it.
/// A signature wider than the card wraps to the card's width instead of hiding behind a scroll bar, and the two actions it
/// offers sit at the card's trailing edge, where a reader looks for controls.
/// </summary>
[Collection("forge-app-ui")]
public sealed class EditorHoverCardTests
{
    private static EditorHoverCard NewCard() =>
        new(new TextEditor { Document = new EditorDocument("var x = 1;\n") });

    [Fact]
    public Task Markdown_hover_renders_a_code_block_while_plaintext_is_shown_verbatim() => SharedUi.RunAsync(() =>
    {
        var card = NewCard();
        card.Show(new EditorLspHoverContent(
            [],
            "**Documentation.**\n\n```csharp\nvar x = 1;\n```",
            IsMarkdown: true));
        card.Measure(new Size(640, 500));

        var block = Assert.Single(card.Body.CodeBlocks);
        Assert.Equal("csharp", block.Info);
        Assert.Equal("var x = 1;", block.Code.TrimEnd('\n'));
        // Markdown markers are markup, not text: nothing may show "**" to the reader, and the paragraph is not a code block.
        Assert.Contains("Documentation.", card.Body.Texts);
        Assert.DoesNotContain(card.Body.Texts, text => text.Contains("**", StringComparison.Ordinal));

        card.Show(new EditorLspHoverContent([], "**not markdown**", IsMarkdown: false));
        card.Measure(new Size(640, 500));

        Assert.Empty(card.Body.CodeBlocks);
        Assert.Contains("**not markdown**", card.Body.Texts);

        return Task.CompletedTask;
    });

    [Fact]
    public Task A_code_fence_without_a_language_or_a_plain_text_info_still_shows_its_code() => SharedUi.RunAsync(() =>
    {
        var card = NewCard();
        card.Show(new EditorLspHoverContent([], "```\nvar x = 1;\n```\n\n```text\nplain text\n```", IsMarkdown: true));
        card.Measure(new Size(640, 500));

        Assert.Equal(2, card.Body.CodeBlocks.Count);
        Assert.Contains(card.Body.Texts, text => text.Contains("var x = 1;", StringComparison.Ordinal));
        Assert.Contains(card.Body.Texts, text => text.Contains("plain text", StringComparison.Ordinal));
        Assert.All(card.Body.CodeBlocks, block => Assert.Equal(1, block.LineCount));

        return Task.CompletedTask;
    });

    [Fact]
    public Task Diagnostics_render_above_the_server_answer() => SharedUi.RunAsync(() =>
    {
        var card = NewCard();
        card.Show(new EditorLspHoverContent(["Error: bad token"], "```csharp\nvar x = 1;\n```", IsMarkdown: true));
        card.Measure(new Size(640, 500));

        var texts = card.Body.Texts.ToList();
        var diagnostic = texts.FindIndex(text => text == "Error: bad token");
        var answer = texts.FindIndex(text => text.Contains("var x = 1;", StringComparison.Ordinal));
        Assert.True(diagnostic >= 0, "the diagnostic line was not laid out");
        Assert.True(answer > diagnostic, $"the diagnostic must sit above the code block: diagnostic {diagnostic}, code {answer}");
        Assert.Single(card.Body.CodeBlocks);

        return Task.CompletedTask;
    });

    [Fact]
    public Task A_signature_wider_than_the_card_wraps_inside_the_card() => SharedUi.RunAsync(() =>
    {
        var card = NewCard();
        // Fluent drew a scrolling view's bar over the view's own bottom edge, and a one-line code block is exactly that
        // height: the bar sat on the only line there was.
        const string Signature = "int Add(int left, int right, int another, int more, int extra, int last, int andMore, int andEvenMore)";
        card.Show(new EditorLspHoverContent([], $"```csharp\n{Signature}\n```", IsMarkdown: true));

        var window = new Window { Width = 640, Height = 500, Content = card };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);

            var block = Assert.Single(card.Body.CodeBlocks);
            Assert.True(block.LineCount > 1, $"the signature did not wrap: lines={block.LineCount}");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task The_code_blocks_copy_badge_copies_its_text() => SharedUi.RunAsync(async () =>
    {
        var card = NewCard();
        card.Show(new EditorLspHoverContent([], "```csharp\nvar x = 1;\n```", IsMarkdown: true));
        var window = new Window { Width = 640, Height = 400, Content = card };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            var bounds = Assert.IsType<Rect>(card.Body.CopyBounds(0));
            var point = card.Body.TranslatePoint(new Point(bounds.X + (bounds.Width / 2), bounds.Y + (bounds.Height / 2)), window);
            Assert.NotNull(point);

            window.MouseDown(point!.Value, MouseButton.Left);
            window.MouseUp(point.Value, MouseButton.Left);

            Assert.Equal("var x = 1;", (await window.Clipboard!.TryGetTextAsync())!.TrimEnd('\n'));
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Scrolling_builds_a_later_code_block_and_its_copy_badge_copies_it() => SharedUi.RunAsync(async () =>
    {
        var card = NewCard();
        var markdown = string.Join("\n\n", Enumerable.Range(0, 8).Select(index => $"Paragraph {index}: " + new string('x', 300)))
            + "\n\n```csharp\nvar late = 42;\n```";
        card.Show(new EditorLspHoverContent([], markdown, IsMarkdown: true));
        var window = new Window { Width = 640, Height = 500, Content = card };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            var body = card.Body;
            Assert.Empty(body.CodeBlocks);

            var point = body.TranslatePoint(new Point(body.Bounds.Width / 2, body.Bounds.Height / 2), window);
            Assert.NotNull(point);
            for (var tick = 0; tick < 40; tick++)
            {
                window.MouseWheel(point!.Value, new Vector(0, -1));
            }

            SharedUi.Settle(window, 3);
            Assert.Single(body.CodeBlocks);
            var bounds = Assert.IsType<Rect>(body.CopyBounds(0));
            Assert.True(
                bounds.Y >= 0 && bounds.Y + bounds.Height <= body.Bounds.Height,
                $"the copy badge was not scrolled into view: badge {bounds} in body {body.Bounds}");
            var copyPoint = body.TranslatePoint(new Point(bounds.X + (bounds.Width / 2), bounds.Y + (bounds.Height / 2)), window);
            Assert.NotNull(copyPoint);

            window.MouseDown(copyPoint!.Value, MouseButton.Left);
            window.MouseUp(copyPoint.Value, MouseButton.Left);

            Assert.Equal("var late = 42;", (await window.Clipboard!.TryGetTextAsync())!.TrimEnd('\n'));
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task A_markdown_link_shows_the_hand_cursor_and_leaving_it_clears_it() => SharedUi.RunAsync(() =>
    {
        var card = NewCard();
        card.Show(new EditorLspHoverContent([], "[Documentation](https://example.com)", IsMarkdown: true));
        var window = new Window { Width = 640, Height = 400, Content = card };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            var body = card.Body;
            var link = body.TranslatePoint(new Point(8, 8), window);
            Assert.NotNull(link);
            window.MouseMove(link!.Value);
            SharedUi.Settle(window, 2);
            Assert.NotNull(body.Cursor);

            var blank = body.TranslatePoint(new Point(body.Bounds.Width - 8, body.Bounds.Height - 8), window);
            Assert.NotNull(blank);
            window.MouseMove(blank!.Value);
            SharedUi.Settle(window, 2);
            Assert.Null(body.Cursor);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task The_two_actions_end_at_the_cards_trailing_edge() => SharedUi.RunAsync(() =>
    {
        var card = NewCard();
        card.Show(new EditorLspHoverContent([], "Adds two numbers.", IsMarkdown: false));

        var window = new Window { Width = 640, Height = 400, Content = card };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);

            var actions = card.GetLogicalDescendants().OfType<Button>().ToList();
            Assert.Equal(2, actions.Count);
            Assert.Equal(
                [InspectorStrings.InspectorEditorLspHoverDefinition, InspectorStrings.InspectorEditorLspHoverReferences],
                actions.Select(button => (button.Content as TextBlock)?.Text ?? button.Content?.ToString()).ToList());

            // Right-aligned inside the card's own padding: the last action ends where the body's text ends.
            var cardRight = card.Bounds.Width - card.Padding.Right;
            var trailing = actions.Max(button =>
                button.TranslatePoint(new Point(button.Bounds.Width, 0), card)!.Value.X);
            // Layout rounds the button row to whole device pixels, so the edge matches within one rather than exactly.
            Assert.True(
                Math.Abs(cardRight - trailing) <= 1,
                $"the actions end at {trailing}, the card's text column ends at {cardRight}");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task The_two_actions_raise_their_requests() => SharedUi.RunAsync(() =>
    {
        var card = NewCard();
        card.Show(new EditorLspHoverContent([], "Adds two numbers.", IsMarkdown: false));
        var window = new Window { Width = 640, Height = 400, Content = card };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            var actions = card.GetLogicalDescendants().OfType<Button>().ToList();
            Assert.Equal(2, actions.Count);
            var definition = 0;
            var references = 0;
            card.DefinitionRequested += (_, _) => definition++;
            card.ReferencesRequested += (_, _) => references++;

            Click(window, actions[0]);
            Click(window, actions[1]);

            Assert.Equal(1, definition);
            Assert.Equal(1, references);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task A_long_answer_caps_the_body_and_builds_further_blocks_on_scroll() => SharedUi.RunAsync(() =>
    {
        var card = NewCard();
        var markdown = string.Join("\n\n", Enumerable.Range(0, 12).Select(index => $"Paragraph {index}: " + new string('x', 300)));
        card.Show(new EditorLspHoverContent([], markdown, IsMarkdown: true));
        var window = new Window { Width = 640, Height = 500, Content = card };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            var body = card.Body;
            Assert.True(body.Bounds.Height <= 260.5, $"the body grew past its cap: {body.Bounds.Height}");
            var builtBefore = body.Texts.Count(text => text.StartsWith("Paragraph ", StringComparison.Ordinal));
            Assert.InRange(builtBefore, 2, 8);

            var point = body.TranslatePoint(new Point(body.Bounds.Width / 2, body.Bounds.Height / 2), window);
            Assert.NotNull(point);
            for (var tick = 0; tick < 30; tick++)
            {
                window.MouseWheel(point!.Value, new Vector(0, -1));
            }

            SharedUi.Settle(window, 3);
            Assert.Equal(12, body.Texts.Count(text => text.StartsWith("Paragraph ", StringComparison.Ordinal)));
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    private static void Click(Window window, Control control)
    {
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.NotNull(point);
        window.MouseDown(point!.Value, MouseButton.Left);
        window.MouseUp(point.Value, MouseButton.Left);
    }
}
