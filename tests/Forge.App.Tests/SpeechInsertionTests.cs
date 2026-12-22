using Avalonia.Controls;
using Avalonia.Input;
using AvaloniaEdit;
using Forge.App.Input;
using Forge.App.Speech;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Where a finished transcription lands and which key press starts or cancels it: insertion at the caret of the last
/// focused TextBox or code editor, rejection of a control that left the tree or lives inside the terminal, and the exact
/// gesture match that lets the window's tunnel handler win over a focused terminal.
/// </summary>
[Collection("forge-app-ui")]
public sealed class SpeechInsertionTests
{
    [Fact]
    public Task Inserting_into_a_focused_text_box_replaces_the_selection_and_places_the_caret() => SharedUi.RunAsync(() =>
    {
        var box = new TextBox { Text = "hello world" };
        var window = new Window { Width = 400, Height = 200, Content = box };
        window.Show();
        SharedUi.Settle(window);
        try
        {
            var tracker = new SpeechTextTargetTracker();
            tracker.Attach(window);
            box.Focus();
            SharedUi.Settle(window);
            Assert.True(box.IsFocused);

            box.SelectionStart = 6;
            box.SelectionEnd = 11;

            Assert.True(tracker.TryInsert("forge"));

            Assert.Equal("hello forge", box.Text);
            Assert.Equal(11, box.CaretIndex);
            Assert.Equal(11, box.SelectionStart);
            Assert.Equal(11, box.SelectionEnd);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task Inserting_into_a_text_box_without_a_selection_inserts_at_the_caret() => SharedUi.RunAsync(() =>
    {
        var box = new TextBox { Text = "ab" };
        var window = new Window { Width = 400, Height = 200, Content = box };
        window.Show();
        SharedUi.Settle(window);
        try
        {
            var tracker = new SpeechTextTargetTracker();
            tracker.Attach(window);
            box.Focus();
            SharedUi.Settle(window);

            box.CaretIndex = 1;
            box.SelectionStart = 1;
            box.SelectionEnd = 1;

            Assert.True(tracker.TryInsert("XY"));

            Assert.Equal("aXYb", box.Text);
            Assert.Equal(3, box.CaretIndex);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task Inserting_into_the_code_editor_is_one_undo_step() => SharedUi.RunAsync(() =>
    {
        var editor = new TextEditor { Text = "abc" };
        var window = new Window { Width = 600, Height = 400, Content = editor };
        window.Show();
        SharedUi.Settle(window);
        try
        {
            var tracker = new SpeechTextTargetTracker();
            tracker.Attach(window);
            editor.TextArea.Focus();
            SharedUi.Settle(window);

            editor.Select(1, 1);

            Assert.True(tracker.TryInsert("XY"));

            Assert.Equal("aXYc", editor.Text);
            Assert.Equal(3, editor.CaretOffset);

            editor.Document.UndoStack.Undo();
            Assert.Equal("abc", editor.Document.Text);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task A_target_that_left_the_tree_inserts_nowhere() => SharedUi.RunAsync(() =>
    {
        var box = new TextBox { Text = "before" };
        var window = new Window { Width = 400, Height = 200, Content = box };
        window.Show();
        SharedUi.Settle(window);
        try
        {
            var tracker = new SpeechTextTargetTracker();
            tracker.Attach(window);
            box.Focus();
            SharedUi.Settle(window);

            window.Content = null;
            SharedUi.Settle(window);

            Assert.False(tracker.TryInsert("late"));
            Assert.Equal("before", box.Text);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task A_text_box_inside_the_terminal_is_never_the_insertion_target() => SharedUi.RunAsync(() =>
    {
        var box = new TextBox { Text = "terminal" };
        var terminal = new Terminal.TerminalView { Content = box };
        var window = new Window { Width = 400, Height = 200, Content = terminal };
        window.Show();
        SharedUi.Settle(window);
        try
        {
            var tracker = new SpeechTextTargetTracker();
            tracker.Attach(window);
            box.Focus();
            SharedUi.Settle(window);

            Assert.False(tracker.TryInsert("dictated"));
            Assert.Equal("terminal", box.Text);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public void The_speech_gestures_match_exactly_and_no_longer_produce_window_key_bindings()
    {
        var toggle = KeymapApplier.Gesture(KeymapActionIds.ToggleSpeech);
        var cancel = KeymapApplier.Gesture(KeymapActionIds.CancelSpeech);

        Assert.Equal(new KeyGesture(Key.M, KeyModifiers.Alt), toggle);
        Assert.Equal(new KeyGesture(Key.N, KeyModifiers.Alt), cancel);
        Assert.True(MainWindow.MatchesKey(toggle, Press(Key.M, KeyModifiers.Alt)));
        Assert.True(MainWindow.MatchesKey(cancel, Press(Key.N, KeyModifiers.Alt)));
        Assert.False(MainWindow.MatchesKey(toggle, Press(Key.M, KeyModifiers.Alt | KeyModifiers.Shift)));
        Assert.False(MainWindow.MatchesKey(toggle, Press(Key.M, KeyModifiers.None)));
        Assert.False(MainWindow.MatchesKey(toggle, Press(Key.N, KeyModifiers.Alt)));

        // The tunnel handler is the one authoritative path: a window key binding for the same gesture would run twice.
        var commands = KeymapApplier.WindowKeyBindings(
            new NoopCommand(),
            new NoopCommand(),
            new NoopCommand(),
            new NoopCommand());
        Assert.DoesNotContain(commands, binding => toggle.Equals(binding.Gesture) || cancel.Equals(binding.Gesture));
    }

    private static KeyEventArgs Press(Key key, KeyModifiers modifiers) => new()
    {
        RoutedEvent = InputElement.KeyDownEvent,
        Key = key,
        KeyModifiers = modifiers,
    };

    private sealed class NoopCommand : System.Windows.Input.ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter)
        {
        }
    }
}
