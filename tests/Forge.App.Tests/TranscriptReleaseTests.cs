using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Markup.Xaml.Templates;
using Forge.Abstractions;
using Forge.App.Changes;
using Forge.App.Changes.Markdown;
using Forge.App.Localization;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Editor.Text;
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
            var call = new ToolCall($"t{turn}", "shell", "{\"command\":\"dir\"}");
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

    [Fact]
    public Task A_detached_transcript_with_follower_is_collected_while_the_transcript_stays_alive() => SharedUi.RunAsync(() =>
    {
        var window = new Window { Width = 800, Height = 600 };
        window.Show();
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        try
        {
            var listRef = MountWithFollowerAndRemove(window, transcript);
            SharedUi.Settle(window);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.False(listRef.IsAlive, "TranscriptFollower kept a detached list pinned to a live transcript");
            GC.KeepAlive(transcript);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference MountWithFollowerAndRemove(Window window, TranscriptViewModel transcript)
    {
        transcript.AddUserMessage("hello", At);
        var list = new TranscriptListBox
        {
            ItemsSource = transcript.Segments,
            ItemsPanel = new ItemsPanelTemplate
            {
                Content = new Func<IServiceProvider?, TemplateResult<Control>?>(_ => new TemplateResult<Control>(new TranscriptStackPanel(), new NameScope())),
            },
        };
        var host = new Grid { Children = { list } };
        var follower = TranscriptFollower.Attach(list);
        Assert.NotNull(follower);

        window.Content = host;
        SharedUi.Settle(window);

        // Detach without clearing ItemsSource (mirrors PanelChrome switching tabs while the session stays open).
        window.Content = null;
        return new WeakReference(list);
    }

    [Fact]
    public Task A_detached_diff_editor_is_collected_instead_of_leaking_through_review_overlay_events() => SharedUi.RunAsync(() =>
    {
        var window = new Window { Width = 900, Height = 600 };
        window.Show();
        try
        {
            var diffRef = MountDiffEditorAndRemove(window);
            SharedUi.Settle(window);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.False(diffRef.IsAlive, "DiffEditorView remained rooted after detaching from the visual tree");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference MountDiffEditorAndRemove(Window window)
    {
        var diff = new DiffEditorView();
        window.Content = diff;
        SharedUi.Settle(window);
        window.Content = null;
        return new WeakReference(diff);
    }

    [Fact]
    public void Completed_streaming_markdown_and_thinking_preserve_content_after_releasing_build_buffers()
    {
        var markdown = new StreamingMarkdown();
        markdown.Append("# Heading\n\nParagraph line 1\n```csharp\nvar x = 1;");
        markdown.Complete();
        markdown.Complete();
        markdown.Append("\nlate chunk after complete");

        Assert.False(markdown.IsEmpty);
        Assert.Equal("# Heading\n\nParagraph line 1\n```csharp\nvar x = 1;", markdown.Source);
        Assert.Equal(5, markdown.CompleteLines);
        Assert.NotEmpty(markdown.Stable);

        var thinking = new TurnThinkingViewModel();
        thinking.Append("First thought\n\n\n\nSecond thought");
        thinking.Complete();
        thinking.Complete();

        Assert.True(thinking.HasText);
        Assert.False(thinking.IsStreaming);
        Assert.Equal("First thought\nSecond thought", thinking.Text);
        Assert.Equal("First thought", thinking.Preview);
    }

    [Fact]
    public void TempFiles_PathForParts_matches_independent_sha256_across_chunk_and_surrogate_boundaries()
    {
        // 16,383 ASCII bytes plus a 4-byte UTF-8 surrogate pair crosses the 16 KiB ArrayPool chunk boundary mid-character.
        var payload = new string('A', 16_383) + "\U0001F680" + new string('中', 6_000);
        var folder = Path.Combine(Path.GetTempPath(), "forge-hash-parity");
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"file|application/pdf|{payload}")))[..16];
        var expectedPath = Path.Combine(folder, $"{expectedHash}-doc.pdf");
        var streamed = TempFiles.PathForParts(folder, "doc.pdf", "file", "application/pdf", payload);

        Assert.Equal(expectedPath, streamed);
    }

    [Fact]
    public void TextFileCodec_detects_binary_without_decoding_payload_and_undo_replays_without_retained_snapshots()
    {
        var binary = new byte[1024];
        binary[10] = 0;
        binary[11] = 1;
        var decoded = TextFileCodec.Decode(binary);
        Assert.True(decoded.IsBinary);
        Assert.Equal(string.Empty, decoded.Text);

        var doc = new TextDocument("hello world");
        doc.ApplyChange(new TextChange(6, 5, "forge"));
        Assert.Equal("hello forge", doc.Snapshot.GetText());
        Assert.NotNull(doc.Undo());
        Assert.Equal("hello world", doc.Snapshot.GetText());
        Assert.NotNull(doc.Redo());
        Assert.Equal("hello forge", doc.Snapshot.GetText());
    }

    [Fact]
    public void TurnCard_releases_Prompt_after_non_failed_finish_or_when_superseded_by_next_turn()
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);

        var completed = transcript.BeginTurn(At);
        completed.Prompt = new ComposerPrompt("hello", []);
        completed.Finish(TimeSpan.FromSeconds(1), null);
        Assert.Null(completed.Prompt);

        var failed = transcript.BeginTurn(At.AddSeconds(2));
        failed.Prompt = new ComposerPrompt("retry me", []);
        failed.Finish(TimeSpan.FromSeconds(1), LocText.Literal("transient error"));
        Assert.NotNull(failed.Prompt);

        _ = transcript.BeginTurn(At.AddSeconds(4));
        Assert.Null(failed.Prompt);
    }
}
