using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Forge.App.Changes.Markdown;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A message card selects as one run of text. The block arithmetic and the point-to-character mapping are what make that work
/// across a card's paragraphs and code blocks, so they are checked here directly: which blocks a range covers, what each one
/// contributes, and which character a point lands on.
/// <para>
/// A drag is driven through synthetic pointer input where the drag itself is the subject (press, drag threshold, move,
/// release); capture and edge scroll are still covered by hand in the app.
/// </para>
/// </summary>
[Collection("forge-app-ui")]
public sealed class TranscriptSelectionTests
{
    [Fact]
    public void A_range_inside_one_block_covers_only_that_block()
    {
        var range = new CardSelection(AnchorBlock: 1, AnchorChar: 7, HeadBlock: 1, HeadChar: 3);

        Assert.Equal((1, 3, 1, 7), range.Ordered());
        Assert.Equal((3, 7), range.For(1, 20));
        Assert.Equal((-1, -1), range.For(0, 20));
        Assert.Equal((-1, -1), range.For(2, 20));
    }

    /// <summary>A drag from the middle of block 0 into the middle of block 2 selects all of block 1 and half of each end.</summary>
    [Fact]
    public void A_range_across_blocks_takes_whole_blocks_in_between()
    {
        var range = new CardSelection(AnchorBlock: 0, AnchorChar: 4, HeadBlock: 2, HeadChar: 6);

        Assert.Equal((4, 10), range.For(0, 10));
        Assert.Equal((0, 10), range.For(1, 10));
        Assert.Equal((0, 6), range.For(2, 10));
        Assert.Equal((-1, -1), range.For(3, 10));
    }

    /// <summary>Dragging upwards gives the same selection as dragging downwards over the same text.</summary>
    [Fact]
    public void A_reverse_drag_orders_like_a_forward_one()
    {
        var forward = new CardSelection(0, 3, 2, 5);
        var backward = new CardSelection(2, 5, 0, 3);

        Assert.Equal(forward.Ordered(), backward.Ordered());
        for (var index = 0; index < 3; index++)
        {
            Assert.Equal(forward.For(index, 10), backward.For(index, 10));
        }
    }

    /// <summary>Offsets past the text are clamped, so a drag that ends past the last character still selects the tail.</summary>
    [Fact]
    public void Offsets_past_the_end_are_clamped_to_the_text()
    {
        var range = new CardSelection(0, 99, 1, 99);

        Assert.Equal((5, 5), range.For(0, 5));
        Assert.Equal((0, 3), range.For(1, 3));
    }

    [Fact]
    public void A_block_whose_share_is_empty_contributes_nothing()
    {
        // A range that starts at a block's end and continues past it leaves that block with nothing to paint.
        var range = new CardSelection(0, 5, 1, 4);

        Assert.Equal((5, 5), range.For(0, 5));
        Assert.Equal((0, 4), range.For(1, 10));
    }

    /// <summary>Ctrl+A on a card selects everything it holds — a reply with several blocks, a tool's expanded output, a thinking block.</summary>
    [Fact]
    public Task Selecting_the_card_takes_every_block_it_holds() => SharedUi.RunAsync(() =>
    {
        var one = new MarkdownTextBlock { Text = "first paragraph", TextWrapping = TextWrapping.Wrap };
        var two = new MarkdownCodeTextBlock { Text = "return Managed(path);", TextWrapping = TextWrapping.Wrap };
        var card = new SelectableCard { Child = new StackPanel { Children = { one, two } } };
        var window = new Window { Content = new Panel { Background = Brushes.Transparent, Children = { card } }, Width = 420, Height = 160 };
        window.Show();
        SharedUi.Settle(window);

        card.SelectAll();

        Assert.True(card.HasSelection);
        Assert.Equal(0, one.SelectionStart);
        Assert.Equal("first paragraph".Length, one.SelectionEnd);
        Assert.Equal(0, two.SelectionStart);
        Assert.Equal("return Managed(path);".Length, two.SelectionEnd);

        // A copied code block keeps its fences, so a snippet pasted into an issue is still code.
        var copied = card.SelectedText();
        Assert.NotNull(copied);
        Assert.Contains("first paragraph", copied, StringComparison.Ordinal);
        Assert.Contains("```", copied, StringComparison.Ordinal);
        Assert.Contains("return Managed(path);", copied, StringComparison.Ordinal);

        return Task.CompletedTask;
    });

    /// <summary>
    /// A rendered paragraph keeps its text in <c>Inlines</c>, so <c>Text</c> is null on it. The card must still select it: this is
    /// the reply's normal shape, and treating the block as zero-length made every drag and Ctrl+A on a reply a no-op.
    /// </summary>
    [Fact]
    public Task A_paragraph_built_from_inlines_is_selectable() => SharedUi.RunAsync(() =>
    {
        var inline = new MarkdownTextBlock
        {
            Inlines = [new Run("inline only")],
            TextWrapping = TextWrapping.Wrap,
        };
        var plain = new SelectableBlock { Text = "plain text", TextWrapping = TextWrapping.Wrap };
        var card = new SelectableCard { Child = new StackPanel { Children = { inline, plain } } };
        var window = new Window { Content = new Panel { Background = Brushes.Transparent, Children = { card } }, Width = 420, Height = 160 };
        window.Show();
        SharedUi.Settle(window);

        Assert.Null(inline.Text);
        card.SelectAll();

        Assert.Equal(0, inline.SelectionStart);
        Assert.Equal("inline only".Length, inline.SelectionEnd);
        Assert.Equal(0, plain.SelectionStart);
        Assert.Equal("plain text".Length, plain.SelectionEnd);

        var copied = card.SelectedText();
        Assert.NotNull(copied);
        Assert.StartsWith("inline only", copied, StringComparison.Ordinal);
        Assert.Contains("plain text", copied, StringComparison.Ordinal);
        return Task.CompletedTask;
    });

    /// <summary>A press outside the card that holds a selection drops it; a press inside it does not.</summary>
    [Fact]
    public Task A_click_outside_the_card_clears_its_selection() => SharedUi.RunAsync(() =>
    {
        var text = new MarkdownTextBlock { Text = "select me", TextWrapping = TextWrapping.Wrap };
        var card = new SelectableCard { Child = new StackPanel { Children = { text } } };
        var elsewhere = new TextBlock { Text = "somewhere else" };
        var window = new Window
        {
            Content = new Panel { Background = Brushes.Transparent, Children = { card, elsewhere } },
            Width = 420,
            Height = 200,
        };
        window.Show();
        SharedUi.Settle(window);

        card.SelectAll();
        Assert.True(card.HasSelection);

        card.ClearWhenPressOutside(elsewhere);
        Assert.False(card.HasSelection);
        Assert.Equal(0, text.SelectionEnd);

        // The root-level check leaves a press inside the card to the card itself (a left press clears there too; the drag
        // needs the press to start a new range).
        card.SelectAll();
        card.ClearWhenPressOutside(text);
        Assert.True(card.HasSelection);
        return Task.CompletedTask;
    });

    /// <summary>
    /// A left press drops the selection wherever it lands, the selected text included: a plain click deselects, and a drag
    /// paints a new range from the press. Only the right press keeps it, because the context menu acts on it.
    /// </summary>
    [Fact]
    public Task A_left_click_inside_the_card_drops_the_selection() => SharedUi.RunAsync(() =>
    {
        var text = new MarkdownTextBlock { Text = "select me", TextWrapping = TextWrapping.Wrap };
        var card = new SelectableCard { Child = new StackPanel { Children = { text } } };
        var window = new Window
        {
            Content = new Panel { Background = Brushes.Transparent, Children = { card } },
            Width = 420,
            Height = 200,
        };
        window.Show();
        SharedUi.Settle(window);

        card.SelectAll();
        Assert.True(card.HasSelection);
        var point = text.TranslatePoint(new Point(6, 4), window)!.Value;
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
        SharedUi.Settle(window);

        Assert.False(card.HasSelection);
        Assert.Equal(text.SelectionStart, text.SelectionEnd);
        return Task.CompletedTask;
    });

    /// <summary>
    /// The card's context menu: right-clicking a block must not drop the selection (the menu is about it), Copy takes the
    /// card's whole selection — not just the block it was opened on, which is what the framework's own menu did — and
    /// Select all is the card's Ctrl+A.
    /// </summary>
    [Fact]
    public Task The_context_menu_copies_the_card_selection_and_selects_it_all() => SharedUi.RunAsync(async () =>
    {
        var one = new MarkdownTextBlock { Text = "first paragraph", TextWrapping = TextWrapping.Wrap };
        var two = new MarkdownCodeTextBlock { Text = "return Managed(path);", TextWrapping = TextWrapping.Wrap };
        var card = new SelectableCard { Child = new StackPanel { Children = { one, two } } };
        var window = new Window
        {
            Content = new Panel { Background = Brushes.Transparent, Children = { card } },
            Width = 420,
            Height = 200,
        };
        window.Show();
        SharedUi.Settle(window);

        card.SelectAll();
        var point = two.TranslatePoint(new Point(6, 4), window)!.Value;
        window.MouseDown(point, MouseButton.Right, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Right, RawInputModifiers.None);
        SharedUi.Settle(window);

        Assert.True(card.HasSelection);
        var menu = Assert.IsType<MenuFlyout>(two.ContextFlyout);
        Assert.Same(menu, one.ContextFlyout);
        var items = menu.Items.OfType<MenuItem>().ToArray();
        Assert.Equal(2, items.Length);
        Assert.Equal(new KeyGesture(Key.C, KeyModifiers.Control), items[0].InputGesture);
        Assert.Equal(new KeyGesture(Key.A, KeyModifiers.Control), items[1].InputGesture);

        // The card's selection is copied as a whole, code block fenced like Ctrl+C.
        items[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, items[0]));
        var copied = await window.Clipboard!.TryGetTextAsync();
        Assert.NotNull(copied);
        Assert.Contains("first paragraph", copied, StringComparison.Ordinal);
        Assert.Contains("```", copied, StringComparison.Ordinal);
        Assert.Contains("return Managed(path);", copied, StringComparison.Ordinal);

        card.Clear();
        items[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, items[1]));
        Assert.True(card.HasSelection);
        Assert.Equal("first paragraph".Length, one.SelectionEnd);
        Assert.Equal("return Managed(path);".Length, two.SelectionEnd);
    });

    /// <summary>
    /// A card is one selectable area, so the menu answers everywhere on it: a right press on the border's own padding - which
    /// belongs to no block, and used to show nothing at all - opens the card's menu, and with no selection Copy is the whole
    /// card.
    /// </summary>
    [Fact]
    public Task The_card_menu_opens_from_the_padding_that_holds_no_block() => SharedUi.RunAsync(async () =>
    {
        var one = new MarkdownTextBlock { Text = "first paragraph", TextWrapping = TextWrapping.Wrap };
        var two = new MarkdownCodeTextBlock { Text = "return Managed(path);", TextWrapping = TextWrapping.Wrap };
        var card = new SelectableCard
        {
            // Transparent, not unset: a card's own surface is what makes the padding hit-testable, and every card in the
            // transcript paints one (Controls.axaml, user-bubble / assistant-card / drawer-card).
            Background = Brushes.Transparent,
            Padding = new Thickness(24),
            Child = new StackPanel { Children = { one, two } },
        };
        var window = new Window
        {
            Content = new Panel { Background = Brushes.Transparent, Children = { card } },
            Width = 420,
            Height = 260,
        };
        window.Show();
        SharedUi.Settle(window);

        Assert.False(card.HasSelection);
        var point = card.TranslatePoint(new Point(8, 8), window)!.Value;
        window.MouseDown(point, MouseButton.Right, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Right, RawInputModifiers.None);
        SharedUi.Settle(window);

        var menu = Assert.IsType<MenuFlyout>(card.ContextFlyout);
        Assert.True(menu.IsOpen);
        var items = menu.Items.OfType<MenuItem>().ToArray();
        Assert.Equal(2, items.Length);

        items[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, items[0]));
        var copied = await window.Clipboard!.TryGetTextAsync();
        Assert.NotNull(copied);
        Assert.Contains("first paragraph", copied, StringComparison.Ordinal);
        Assert.Contains("```", copied, StringComparison.Ordinal);

        // A second right click while the menu is up closes it and opens it again, on that same click: the menu's card lets the
        // dismissing press through to the window, otherwise the reader had to click a third time to get the menu back.
        window.MouseDown(point, MouseButton.Right, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Right, RawInputModifiers.None);
        SharedUi.Settle(window);
        Assert.True(menu.IsOpen, "a right click on the card reopens its menu instead of only dismissing it");
    });

    /// <summary>
    /// The card paints its range from each block's length. A paragraph built from inlines answers that number by walking the
    /// inlines (no string rebuilt per drag move), so the walk has to agree with <see cref="InlineCollection.Text"/> - runs,
    /// nested spans, line breaks - and follow the content when the inlines change in place (a streaming update).
    /// </summary>
    [Fact]
    public Task A_block_length_matches_its_text_and_follows_inline_changes() => SharedUi.RunAsync(() =>
    {
        var block = new MarkdownTextBlock { TextWrapping = TextWrapping.Wrap };
        block.Inlines!.Add(new Run("ab "));
        var bold = new Bold();
        bold.Inlines.Add(new Run("bold"));
        block.Inlines.Add(bold);
        block.Inlines.Add(new LineBreak());
        block.Inlines.Add(new Run("cd"));

        Assert.Equal(block.Inlines.Text!.Length, ((ISelectableBlock)block).TextLength);

        block.Inlines.Add(new Run(" ef"));
        Assert.Equal(block.Inlines.Text!.Length, ((ISelectableBlock)block).TextLength);

        block.Inlines.RemoveAt(block.Inlines.Count - 1);
        Assert.Equal(block.Inlines.Text!.Length, ((ISelectableBlock)block).TextLength);

        var plain = new MarkdownTextBlock { Text = "plain text" };
        Assert.Equal("plain text".Length, ((ISelectableBlock)plain).TextLength);

        var code = new SelectableBlock { Text = "return 1;" };
        Assert.Equal("return 1;".Length, ((ISelectableBlock)code).TextLength);
        return Task.CompletedTask;
    });

    /// <summary>
    /// A drag that starts in the gap between two blocks has no block caret of its own to lean on: the press lands on the
    /// card, so the first move past the threshold must write both ends of the new range from the anchor character, not only
    /// the end - otherwise the first block is selected from character 0 and Ctrl+C copies text the reader never dragged over.
    /// </summary>
    [Fact]
    public Task A_drag_from_the_gap_between_blocks_starts_at_the_anchor_character() => SharedUi.RunAsync(() =>
    {
        var first = new MarkdownTextBlock { Text = "0123456789 abcdefghij klmnopqrst uvwxyz", TextWrapping = TextWrapping.NoWrap };
        var second = new MarkdownTextBlock { Text = "second paragraph text", TextWrapping = TextWrapping.NoWrap };
        var card = new SelectableCard
        {
            Background = Brushes.Transparent,
            Child = new StackPanel { Spacing = 12, Children = { first, second } },
        };
        var window = new Window
        {
            Width = 480,
            Height = 200,
            Content = new Panel { Background = Brushes.Transparent, Children = { card } },
        };
        window.Show();
        SharedUi.Settle(window);

        var bottom = first.TranslatePoint(new Point(0, first.Bounds.Height), window)!.Value;
        var top = second.TranslatePoint(new Point(0, 0), window)!.Value;
        var gap = new Point(150, (bottom.Y + top.Y) / 2);
        var inside = second.TranslatePoint(new Point(80, 6), window)!.Value;

        // What the card's geometry reads as the anchor: the gap point in the first block's own coordinates (its last line).
        var text = first.Text!;
        var anchor = first.IndexAt(window.TranslatePoint(gap, first)!.Value);
        Assert.InRange(anchor, 1, text.Length - 1);

        window.MouseDown(gap, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(inside, RawInputModifiers.LeftMouseButton);
        window.MouseUp(inside, MouseButton.Left, RawInputModifiers.None);
        SharedUi.Settle(window);

        Assert.True(card.HasSelection);
        Assert.Equal(anchor, first.SelectionStart);
        Assert.Equal(text.Length, first.SelectionEnd);
        Assert.Equal(0, second.SelectionStart);
        Assert.True(second.SelectionEnd > 0);
        var copied = card.SelectedText();
        Assert.NotNull(copied);
        Assert.StartsWith(text[anchor..], copied, StringComparison.Ordinal);
        return Task.CompletedTask;
    });

    /// <summary>
    /// Dragging up across a block the pointer only touches at its end: the head block's share is (length, length) at that
    /// move - an empty range - and the next move makes that block a fully covered middle block. The card has to write both
    /// halves then; remembering the empty step as applied skipped the block's end and left it unselected entirely (manual
    /// test: dragging up skipped blocks).
    /// </summary>
    [Fact]
    public Task Dragging_up_across_a_block_touched_at_its_end_keeps_it_selected() => SharedUi.RunAsync(() =>
    {
        var first = new MarkdownTextBlock { Text = "first block text", TextWrapping = TextWrapping.NoWrap };
        var middle = new MarkdownTextBlock { Text = "middle block text", TextWrapping = TextWrapping.NoWrap };
        var last = new MarkdownTextBlock { Text = "last block text", TextWrapping = TextWrapping.NoWrap };
        var card = new SelectableCard
        {
            Background = Brushes.Transparent,
            Child = new StackPanel { Spacing = 8, Children = { first, middle, last } },
        };
        var window = new Window
        {
            Width = 420,
            Height = 200,
            Content = new Panel { Background = Brushes.Transparent, Children = { card } },
        };
        window.Show();
        SharedUi.Settle(window);

        var press = last.TranslatePoint(new Point(20, 6), window)!.Value;
        var touchLocal = new Point(Math.Max(0, middle.Bounds.Width - 1), Math.Max(0, middle.Bounds.Height - 1));
        var touchEnd = middle.TranslatePoint(touchLocal, window)!.Value;
        var head = first.TranslatePoint(new Point(10, 6), window)!.Value;
        Assert.Equal(middle.Text!.Length, middle.IndexAt(touchLocal));

        window.MouseDown(press, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(touchEnd, RawInputModifiers.LeftMouseButton);
        window.MouseMove(head, RawInputModifiers.LeftMouseButton);
        window.MouseUp(head, MouseButton.Left, RawInputModifiers.None);
        SharedUi.Settle(window);

        Assert.True(card.HasSelection);
        Assert.Equal(0, middle.SelectionStart);
        Assert.Equal(middle.Text!.Length, middle.SelectionEnd);
        var copied = card.SelectedText();
        Assert.NotNull(copied);
        Assert.Contains(middle.Text, copied, StringComparison.Ordinal);
        return Task.CompletedTask;
    });

    /// <summary>
    /// A highlighted code block draws runs whose line breaks are folded to <c>\n</c>, so the block's own plain text must not
    /// stay beside them: a Windows-written JSON argument still carries <c>\r\n</c>, and the selection reads the block's length
    /// from the text while the layout paints the runs - every offset a drag asked for then landed three characters behind the
    /// pointer, and the drawer's argument block could not be taken past its last line.
    /// </summary>
    [Fact]
    public Task A_highlighted_code_block_selects_its_whole_text() => SharedUi.RunAsync(() =>
    {
        var code = new DrawerCodeView { Language = "json", Text = "{\r\n  \"path\": \"a.cs\",\r\n  \"limit\": 40\r\n}" };
        var card = new SelectableCard { Background = Brushes.Transparent, Child = code };
        var window = new Window
        {
            Width = 520,
            Height = 220,
            Content = new Panel { Background = Brushes.Transparent, Children = { card } },
        };
        window.Show();
        SharedUi.Settle(window);

        var block = Assert.Single(card.GetVisualDescendants().OfType<MarkdownCodeTextBlock>());
        var whole = ((ISelectableBlock)block).Text;
        Assert.Equal("{\n  \"path\": \"a.cs\",\n  \"limit\": 40\n}", whole);

        card.SelectAll();

        Assert.Equal(whole!.Length, ((ISelectableBlock)block).TextLength);
        Assert.Equal(whole, block.SelectedText);
        Assert.Equal("```\n" + whole + "\n```", card.SelectedText());
        return Task.CompletedTask;
    });

    /// <summary>The point-to-character map the card's drag relies on: a point in a block lands on the character under it.</summary>
    [Fact]
    public Task A_point_maps_to_the_character_under_it() => SharedUi.RunAsync(() =>
    {
        var block = new MarkdownTextBlock { Text = "hello world", Width = 420, TextWrapping = TextWrapping.Wrap };
        var window = new Window { Content = new Panel { Background = Brushes.Transparent, Children = { block } }, Width = 420, Height = 80 };
        window.Show();
        SharedUi.Settle(window);

        Assert.Equal(0, block.IndexAt(new Point(0, 3)));
        Assert.True(block.IndexAt(new Point(60, 3)) is > 0 and < 11);
        Assert.Equal(11, block.IndexAt(new Point(415, 3)));
        return Task.CompletedTask;
    });
}
