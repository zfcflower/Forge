using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Core.Agents;
using Forge.Core.Prompts.Templates;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Prompt templates keep ThinkRail's placeholder session in the composer: picking a <c>/</c> command replaces the draft with
/// its body, selects the first placeholder, Tab/Shift+Tab step between them while mirroring repeated groups, and sending
/// strips untouched markers.
/// </summary>
[Collection("forge-app-ui")]
public sealed class PromptTemplateSlotTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-template-slots-");
    private readonly HttpClient http = new();
    private readonly List<ComposerViewModel> composers = [];

    public void Dispose()
    {
        foreach (var composer in composers)
        {
            composer.Dispose();
        }

        http.Dispose();
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public void Picking_a_template_starts_slot_navigation_mirrors_edits_and_finalizes()
    {
        WriteTemplate("slot-rename", "---\ndescription: Rename\nargument-hint: \"[name]\"\n---\nRename $1 and update every $1 reference.");
        WriteTemplate("slot-defaults", "---\ndescription: Defaults\n---\nReview ${1:-foo} vs ${1:-bar}");
        WriteTemplate("slot-strip", "---\ndescription: Strip\n---\nReview $1 now");
        WriteTemplate("slot-growth", "---\ndescription: Growth\n---\nReview $1 now");
        WriteTemplate("slot-empty-defaults", "---\ndescription: Empty defaults\n---\nReview ${1:-} vs ${1:-} now");
        WriteTemplate("slot-adjacent-empty", "---\ndescription: Adjacent empty\n---\n${1:-}${1:-}");
        WriteTemplate("slot-only-empty", "---\ndescription: Empty only\n---\n${1:-}");
        using var composer = CreateComposer();

        composer.UpdateSuggestions("/slot-rename", "/slot-rename".Length);
        var accepted = composer.Accept(Assert.Single(composer.Suggestions, static item => item.Value == "slot-rename"));
        Assert.NotNull(accepted);
        var draft = accepted!.Value;
        Assert.Equal("Rename name and update every name reference.", draft.Text);
        Assert.Equal("name", draft.Text[draft.SelectionStart..draft.SelectionEnd]);
        Assert.True(composer.HasSlotSession);
        Assert.Equal(2, composer.SlotCount);
        Assert.Equal(SessionStrings.ComposerSlotHint(1, 2), composer.SlotHintText);
        Assert.Collection(
            composer.SlotSegments,
            static segment => AssertSlot(segment, "Rename ", TemplateSlotVisualState.Plain),
            static segment => AssertSlot(segment, "name", TemplateSlotVisualState.Active),
            static segment => AssertSlot(segment, " and update every ", TemplateSlotVisualState.Plain),
            static segment => AssertSlot(segment, "name", TemplateSlotVisualState.Unfilled),
            static segment => AssertSlot(segment, " reference.", TemplateSlotVisualState.Plain));

        // Typing over the selected marker fills the slot; stepping mirrors the edited text into its group.
        var typed = draft.Text[..draft.SelectionStart] + "Widget" + draft.Text[draft.SelectionEnd..];
        var caret = draft.SelectionStart + "Widget".Length;
        composer.UpdateSuggestions(typed, caret);
        Assert.Equal("Rename Widget and update every name reference.", typed);
        Assert.Equal("Widget", composer.SlotSegments.Single(static segment => segment.State == TemplateSlotVisualState.Active).Text);
        var stepped = composer.StepSlot(typed, caret, 1);
        Assert.NotNull(stepped);
        Assert.Equal("Rename Widget and update every Widget reference.", stepped!.Value.Text);
        Assert.Equal("Widget", stepped.Value.Text[stepped.Value.SelectionStart..stepped.Value.SelectionEnd]);
        Assert.Equal(2, composer.SlotIndex + 1);
        Assert.Equal(SessionStrings.ComposerSlotHint(2, 2), composer.SlotHintText);
        Assert.Equal("Widget", composer.SlotSegments.Single(static segment => segment.State == TemplateSlotVisualState.Filled).Text);
        Assert.Equal("Widget", composer.SlotSegments.Single(static segment => segment.State == TemplateSlotVisualState.Active).Text);

        var back = composer.StepSlot(stepped.Value.Text, stepped.Value.SelectionEnd, -1);
        Assert.NotNull(back);
        Assert.Equal(1, composer.SlotIndex + 1);
        Assert.Equal("Widget", back!.Value.Text[back.Value.SelectionStart..back.Value.SelectionEnd]);
        var finalized = composer.FinalizeSlotText(back.Value.Text);
        Assert.Equal("Rename Widget and update every Widget reference.", finalized);
        composer.EndSlotSession(finalized);
        Assert.False(composer.HasSlotSession);
        Assert.Empty(composer.SlotSegments);

        // Differing defaults in one group stay independent until one is edited, then mirror on send.
        composer.UpdateSuggestions("/slot-defaults", "/slot-defaults".Length);
        var defaults = composer.Accept(Assert.Single(composer.Suggestions, static item => item.Value == "slot-defaults"));
        Assert.NotNull(defaults);
        Assert.Equal("Review foo vs bar", defaults!.Value.Text);
        Assert.Equal("foo", defaults.Value.Text[defaults.Value.SelectionStart..defaults.Value.SelectionEnd]);
        var second = composer.StepSlot(defaults.Value.Text, defaults.Value.SelectionStart, 1);
        Assert.NotNull(second);
        Assert.Equal("bar", second!.Value.Text[second.Value.SelectionStart..second.Value.SelectionEnd]);
        Assert.Equal("Review foo vs bar", composer.FinalizeSlotText(second.Value.Text));
        var editedDefault = second.Value.Text[..defaults.Value.SelectionStart] + "baz" + second.Value.Text[defaults.Value.SelectionEnd..];
        composer.UpdateSuggestions(editedDefault, defaults.Value.SelectionStart + "baz".Length);
        Assert.Equal("Review baz vs baz", composer.FinalizeSlotText(editedDefault));
        composer.ClearSlotSession();

        composer.UpdateSuggestions("/slot-strip", "/slot-strip".Length);
        var strip = composer.Accept(Assert.Single(composer.Suggestions, static item => item.Value == "slot-strip"));
        Assert.NotNull(strip);
        Assert.Equal("Review arg1 now", strip!.Value.Text);
        Assert.Equal("Review now", composer.FinalizeSlotText(strip.Value.Text));
        composer.ClearSlotSession();

        // Collapsing an untouched marker selection to its end and typing there preserves the marker and the typed suffix.
        composer.UpdateSuggestions("/slot-growth", "/slot-growth".Length);
        var growth = composer.Accept(Assert.Single(composer.Suggestions, static item => item.Value == "slot-growth"));
        Assert.NotNull(growth);
        composer.UpdateSuggestions(growth.Value.Text, growth.Value.SelectionEnd);
        var grownText = growth.Value.Text.Insert(growth.Value.SelectionEnd, "server.ts");
        composer.UpdateSuggestions(grownText, growth.Value.SelectionEnd + "server.ts".Length);
        Assert.Equal("Review arg1server.ts now", composer.FinalizeSlotText(grownText));
        composer.ClearSlotSession();

        // Empty defaults are zero-length slots that absorb typing and mirror into their group.
        composer.UpdateSuggestions("/slot-empty-defaults", "/slot-empty-defaults".Length);
        var emptyDefaults = composer.Accept(Assert.Single(composer.Suggestions, static item => item.Value == "slot-empty-defaults"));
        Assert.NotNull(emptyDefaults);
        Assert.Equal("Review  vs  now", emptyDefaults!.Value.Text);
        Assert.Equal(string.Empty, composer.SlotSegments.Single(static segment => segment.State == TemplateSlotVisualState.Active).Text);
        var filledEmpty = emptyDefaults.Value.Text.Insert(emptyDefaults.Value.SelectionStart, "foo");
        composer.UpdateSuggestions(filledEmpty, emptyDefaults.Value.SelectionStart + "foo".Length);
        Assert.Equal("foo", composer.SlotSegments.Single(static segment => segment.State == TemplateSlotVisualState.Active).Text);
        var mirroredEmpty = composer.StepSlot(filledEmpty, emptyDefaults.Value.SelectionStart + "foo".Length, 1);
        Assert.NotNull(mirroredEmpty);
        Assert.Equal("Review foo vs foo now", mirroredEmpty!.Value.Text);
        Assert.Equal("foo", mirroredEmpty.Value.Text[mirroredEmpty.Value.SelectionStart..mirroredEmpty.Value.SelectionEnd]);
        composer.ClearSlotSession();

        // Adjacent empty defaults each keep their own range when the first fills, then mirror on step.
        composer.UpdateSuggestions("/slot-adjacent-empty", "/slot-adjacent-empty".Length);
        var adjacent = composer.Accept(Assert.Single(composer.Suggestions, static item => item.Value == "slot-adjacent-empty"));
        Assert.NotNull(adjacent);
        Assert.Equal(string.Empty, adjacent!.Value.Text);
        composer.UpdateSuggestions("ab", 2);
        var adjacentMirrored = composer.StepSlot("ab", 2, 1);
        Assert.NotNull(adjacentMirrored);
        Assert.Equal("abab", adjacentMirrored!.Value.Text);
        Assert.Equal(2, adjacentMirrored.Value.SelectionStart);
        Assert.Equal(4, adjacentMirrored.Value.SelectionEnd);
        Assert.Equal("abab", composer.FinalizeSlotText(adjacentMirrored.Value.Text));
        composer.ClearSlotSession();

        // Deleting the active slot's default mirrors the deletion into its group.
        composer.UpdateSuggestions("/slot-defaults", "/slot-defaults".Length);
        var deleteDraft = composer.Accept(Assert.Single(composer.Suggestions, static item => item.Value == "slot-defaults"));
        Assert.NotNull(deleteDraft);
        var deleteSecond = composer.StepSlot(deleteDraft!.Value.Text, deleteDraft.Value.SelectionEnd, 1);
        Assert.NotNull(deleteSecond);
        Assert.Equal("bar", deleteSecond!.Value.Text[deleteSecond.Value.SelectionStart..deleteSecond.Value.SelectionEnd]);
        var deletedText = "Review foo vs ";
        composer.UpdateSuggestions(deletedText, deletedText.Length);
        var afterDeleteStep = composer.StepSlot(deletedText, deletedText.Length, -1);
        Assert.NotNull(afterDeleteStep);
        Assert.Equal("Review  vs ", afterDeleteStep!.Value.Text);
        Assert.Equal(7, afterDeleteStep.Value.SelectionStart);
        Assert.Equal(7, afterDeleteStep.Value.SelectionEnd);
        Assert.Equal("Review vs ", composer.FinalizeSlotText(afterDeleteStep.Value.Text));
        composer.ClearSlotSession();

        // A template whose only content is an empty default still starts a session and accepts the first character.
        composer.UpdateSuggestions("/slot-only-empty", "/slot-only-empty".Length);
        var onlyEmpty = composer.Accept(Assert.Single(composer.Suggestions, static item => item.Value == "slot-only-empty"));
        Assert.NotNull(onlyEmpty);
        Assert.Equal(string.Empty, onlyEmpty!.Value.Text);
        Assert.True(composer.HasSlotSession);
        composer.UpdateSuggestions("x", 1);
        Assert.Equal("x", composer.SlotSegments.Single(static segment => segment.State == TemplateSlotVisualState.Active).Text);
        Assert.Equal("x", composer.FinalizeSlotText("x"));
        composer.UpdateSuggestions(string.Empty, 0);
        Assert.False(composer.HasSlotSession);
        composer.ClearSlotSession();

        // Direct send mirrors an edited slot without ever stepping off it.
        composer.UpdateSuggestions("/slot-rename", "/slot-rename".Length);
        var direct = composer.Accept(Assert.Single(composer.Suggestions, static item => item.Value == "slot-rename"));
        Assert.NotNull(direct);
        var directDraft = direct!.Value;
        var directTyped = directDraft.Text[..directDraft.SelectionStart] + "Widget" + directDraft.Text[directDraft.SelectionEnd..];
        composer.UpdateSuggestions(directTyped, directDraft.SelectionStart + "Widget".Length);
        Assert.Equal("Rename Widget and update every Widget reference.", composer.FinalizeSlotText(directTyped));
        composer.ClearSlotSession();

        // Ending the session leaves the draft exactly as typed.
        composer.UpdateSuggestions("/slot-rename", "/slot-rename".Length);
        var escaped = composer.Accept(Assert.Single(composer.Suggestions, static item => item.Value == "slot-rename"));
        Assert.NotNull(escaped);
        composer.ClearSlotSession();
        Assert.False(composer.HasSlotSession);
        Assert.Equal(string.Empty, composer.SlotHintText);
        Assert.Equal(-1, composer.SlotIndex);
    }

    [Fact]
    public void Command_expansion_supports_defaults_and_argument_slices()
    {
        Assert.Equal("Use a and b", CommandExpander.Expand("Use ${1:-x} and ${@:2}", "a b"));
        Assert.Equal("Use x and b c", CommandExpander.Expand("Use ${1:-x} and ${@:2}", "\"\" b c"));
        Assert.Equal("Use b", CommandExpander.Expand("Use ${@:2:1}", "a b c"));
        Assert.Equal("a c", CommandExpander.Expand("$1 $3", "a b c"));
        Assert.Equal("$١", CommandExpander.Expand("$١", null));
        Assert.Equal(string.Empty, CommandExpander.Expand("${@:999999999999}", "a b"));
        Assert.Empty(TemplateSlots.Parse("$١").Slots);
    }

    [Fact]
    public void Chinese_argument_hint_keywords_stay_readable_as_slot_markers()
    {
        var keyword = "\u5173\u952e\u8bcd";
        var scope = "\u8303\u56f4";
        WriteTemplate(
            "slot-zh",
            "---\ndescription: \u4e2d\u6587\nargument-hint: \"[" + keyword + "] [" + scope + "]\"\n---\n"
            + "\u8bf7\u5904\u7406 $1 \u548c $2");
        using var composer = CreateComposer();

        composer.UpdateSuggestions("/slot-zh", "/slot-zh".Length);
        var accepted = composer.Accept(Assert.Single(composer.Suggestions, static item => item.Value == "slot-zh"));

        Assert.NotNull(accepted);
        Assert.Equal("\u8bf7\u5904\u7406 " + keyword + " \u548c " + scope, accepted!.Value.Text);
        Assert.Equal(keyword, accepted.Value.Text[accepted.Value.SelectionStart..accepted.Value.SelectionEnd]);

        WriteTemplate(
            "slot-zh-escaped",
            "---\ndescription: \u4e2d\u6587\nargument-hint: \"[\\u5173\\u952e\\u8bcd]\"\n---\n"
            + "\u8bf7\u5904\u7406 $1");
        composer.UpdateSuggestions("/slot-zh-escaped", "/slot-zh-escaped".Length);
        var escaped = composer.Accept(Assert.Single(composer.Suggestions, static item => item.Value == "slot-zh-escaped"));
        Assert.NotNull(escaped);
        Assert.Equal("\u8bf7\u5904\u7406 " + keyword, escaped!.Value.Text);
        Assert.Equal(keyword, escaped.Value.Text[escaped.Value.SelectionStart..escaped.Value.SelectionEnd]);

        var bomPath = Path.Combine(directory, ".forge", "commands", "slot-zh-bom.md");
        File.WriteAllBytes(
            bomPath,
            [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("---\nargument-hint: \"[" + keyword + "]\"\n---\n\u8bf7\u5904\u7406 $1\n")]);
        composer.UpdateSuggestions("/slot-zh-bom", "/slot-zh-bom".Length);
        var bom = composer.Accept(Assert.Single(composer.Suggestions, static item => item.Value == "slot-zh-bom"));
        Assert.NotNull(bom);
        Assert.Equal("\u8bf7\u5904\u7406 " + keyword, bom!.Value.Text);
        Assert.Equal(keyword, bom.Value.Text[bom.Value.SelectionStart..bom.Value.SelectionEnd]);
    }

    [Fact]
    public void Highlight_segments_cover_adjacent_slots_without_empty_plain_runs()
    {
        var segments = TemplateSlots.Highlight(
            "abc",
            [new TemplateSlot(0, 1, 0, Filled: false), new TemplateSlot(1, 3, 1, Filled: true)],
            activeIndex: 1);

        Assert.Collection(
            segments,
            static segment => AssertSlot(segment, "a", TemplateSlotVisualState.Unfilled),
            static segment => AssertSlot(segment, "bc", TemplateSlotVisualState.Active));
    }

    private static void AssertSlot(TemplateSlotSegment segment, string text, TemplateSlotVisualState state)
    {
        Assert.Equal(text, segment.Text);
        Assert.Equal(state, segment.State);
    }

    private static (string Text, TemplateSlotVisualState State)[] ComposerSegments(ComposerViewModel composer) =>
        [.. composer.SlotSegments.Select(static segment => (segment.Text, segment.State))];

    [Fact]
    public Task Template_whose_untouched_markers_strip_to_nothing_is_not_sent() => SharedUi.RunAsync(async () =>
    {
        WriteTemplate("slot-empty", "---\ndescription: Empty\n---\n$1");
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "empty slot", TestContext.Current.CancellationToken);
        var provider = new RecordingAnswerProvider();
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => provider,
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            root);
        using var tab = new SessionWorkspaceViewModel(
            root,
            runtime,
            checkpoints: null,
            store,
            TestProviders.Configure(new ProviderServices(Path.Combine(directory, "settings.json"), directory, http)))
        {
            AutoResumeDelay = TimeSpan.FromMinutes(5),
        };
        try
        {
            tab.Draft = "/slot-empty";
            tab.Composer.UpdateSuggestions(tab.Draft, tab.Draft.Length);
            var accepted = tab.Composer.Accept(
                Assert.Single(tab.Composer.Suggestions, static item => item.Value == "slot-empty"));
            Assert.NotNull(accepted);
            tab.Draft = accepted.Value.Text;
            tab.Composer.UpdateSuggestions(tab.Draft, accepted.Value.SelectionEnd);
            Assert.Equal("arg1", tab.Draft);
            Assert.True(tab.Composer.HasSlotSession);

            tab.SendCommand.Execute(null);

            Assert.False(tab.IsRunning);
            Assert.Equal("arg1", tab.Draft);
            Assert.True(tab.Composer.HasSlotSession);
            Assert.Empty(provider.Requests);
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
        }
    });

    [Fact]
    public Task Template_tab_navigation_hint_and_send_work_through_the_session_view() => SharedUi.RunAsync(async () =>
    {
        WriteTemplate("slot-rename", "---\ndescription: Rename\nargument-hint: \"[name]\"\n---\nRename $1 and update every $1 reference.");
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "slots", TestContext.Current.CancellationToken);
        var provider = new RecordingAnswerProvider();
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => provider,
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            root);
        using var tab = new SessionWorkspaceViewModel(
            root,
            runtime,
            checkpoints: null,
            store,
            TestProviders.Configure(new ProviderServices(Path.Combine(directory, "settings.json"), directory, http)))
        {
            AutoResumeDelay = TimeSpan.FromMinutes(5),
        };
        Window? window = null;
        try
        {
            window = new Window { Width = 900, Height = 640, Content = new SessionView { DataContext = tab } };
            window.Show();
            SharedUi.Settle(window);
            var input = window.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "Input");
            input.Focus();
            input.Text = "/slot-rename";
            input.CaretIndex = input.Text.Length;
            SharedUi.Settle(window);
            Assert.True(tab.Composer.IsSuggestionOpen);

            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            SharedUi.Settle(window);
            Assert.Equal("Rename name and update every name reference.", input.Text);
            Assert.Equal("name", input.Text[input.SelectionStart..input.SelectionEnd]);
            Assert.True(tab.Composer.HasSlotSession);
            var hint = window.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetAutomationId(button) == "composer-slot-hint");
            Assert.True(hint.IsVisible);
            Assert.Equal(SessionStrings.ComposerSlotHint(1, 2), hint.Content);
            var backdrop = window.GetVisualDescendants().OfType<Border>()
                .Single(border => AutomationProperties.GetAutomationId(border) == "composer-slot-backdrop");
            Assert.True(backdrop.IsVisible);
            var mirror = window.GetVisualDescendants().OfType<ComposerInputBackdrop>().Single();
            Assert.Equal(input.Text, mirror.Text);
            Assert.Equal(
                ComposerSegments(tab.Composer),
                (mirror.Segments ?? []).Select(static segment => (segment.Text, segment.State)));

            window.KeyTextInput("Widget");
            SharedUi.Settle(window);
            Assert.Equal("Rename Widget and update every name reference.", input.Text);
            Assert.Equal(input.Text, mirror.Text);
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            SharedUi.Settle(window);
            Assert.Equal("Rename Widget and update every Widget reference.", input.Text);
            Assert.Equal("Widget", input.Text[input.SelectionStart..input.SelectionEnd]);
            Assert.Equal(SessionStrings.ComposerSlotHint(2, 2), hint.Content);
            Assert.Equal(
                ComposerSegments(tab.Composer),
                (mirror.Segments ?? []).Select(static segment => (segment.Text, segment.State)));

            window.KeyPress(Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab, null);
            SharedUi.Settle(window);
            Assert.Equal(SessionStrings.ComposerSlotHint(1, 2), hint.Content);
            Assert.Equal("Widget", input.Text[input.SelectionStart..input.SelectionEnd]);

            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => completed.TrySetResult();
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            await completed.Task.WaitAsync(TimeSpan.FromMinutes(1));

            Assert.Equal(string.Empty, tab.Draft);
            Assert.False(tab.Composer.HasSlotSession);
            Assert.False(hint.IsVisible);
            Assert.Equal(string.Empty, mirror.Text);
            Assert.Empty(mirror.Segments ?? []);

            input.Text = "- \u4e2d\u6587 **\u52a0\u7c97**";
            input.CaretIndex = 2;
            SharedUi.Settle(window);
            Assert.Equal("- \u4e2d\u6587 **\u52a0\u7c97**", input.Text);
            Assert.Equal(input.Text, mirror.Text);
            Assert.True(backdrop.IsVisible);
            var presenter = input.GetVisualDescendants().OfType<TextPresenter>().Single();
            presenter.PreeditText = "\u4e2d";
            SharedUi.Settle(window);
            Assert.True(backdrop.IsVisible);
            Assert.True(mirror.IsVisible);
            Assert.Equal("\u4e2d", mirror.PreeditText);
            Assert.Equal(2, mirror.CaretIndex);
            presenter.PreeditText = null;
            SharedUi.Settle(window);
            Assert.Null(mirror.PreeditText);
            Assert.Equal("- \u4e2d\u6587 **\u52a0\u7c97**", input.Text);

            Assert.Equal("\n", input.NewLine);
            input.Text = "plain";
            input.CaretIndex = input.Text.Length;
            SharedUi.Settle(window);
            window.KeyPress(Key.Enter, RawInputModifiers.Shift, PhysicalKey.Enter, null);
            SharedUi.Settle(window);
            Assert.Equal("plain\n", input.Text);
            Assert.Equal(input.Text.Length, input.CaretIndex);

            input.Text = "- item";
            input.CaretIndex = input.Text.Length;
            SharedUi.Settle(window);
            window.KeyPress(Key.Enter, RawInputModifiers.Shift, PhysicalKey.Enter, null);
            SharedUi.Settle(window);
            Assert.Equal("- item\n- ", input.Text);
            Assert.Equal(input.Text.Length, input.CaretIndex);
            Assert.Equal("- item\n- ", tab.Draft);
            Assert.Equal(input.Text, mirror.Text);
            Assert.True(input.CanUndo);
            input.Undo();
            SharedUi.Settle(window);
            Assert.Equal("- item", input.Text);
            input.Redo();
            SharedUi.Settle(window);
            Assert.Equal("- item\n- ", input.Text);

            input.CaretIndex = 4;
            input.SelectionStart = 2;
            input.SelectionEnd = 4;
            SharedUi.Settle(window);
            window.KeyPress(Key.Enter, RawInputModifiers.Shift, PhysicalKey.Enter, null);
            SharedUi.Settle(window);
            Assert.Equal("- \n- em\n- ", input.Text);
            Assert.Equal(5, input.CaretIndex);

            input.Text = "- item\n- ";
            input.CaretIndex = input.Text.Length;
            SharedUi.Settle(window);
            window.KeyPress(Key.Enter, RawInputModifiers.Alt, PhysicalKey.Enter, null);
            SharedUi.Settle(window);
            Assert.Equal("- item\n", input.Text);
            Assert.Equal(7, input.CaretIndex);
            input.Undo();
            SharedUi.Settle(window);
            Assert.Equal("- item\n- ", input.Text);
            var request = Assert.Single(provider.Requests);
            var sent = string.Join(
                "\n",
                request[^1].Content.OfType<Forge.Abstractions.TextBlock>().Select(static block => block.Text));
            Assert.Equal("Rename Widget and update every Widget reference.", sent);

            // Typing the exact plain marker keyword still fills it; Tab mirrors and preserves both references.
            input.Focus();
            input.Text = "/slot-rename";
            input.CaretIndex = input.Text.Length;
            SharedUi.Settle(window);
            Assert.True(tab.Composer.IsSuggestionOpen);
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            SharedUi.Settle(window);
            Assert.Equal("name", input.Text[input.SelectionStart..input.SelectionEnd]);
            window.KeyTextInput("name");
            SharedUi.Settle(window);
            Assert.Equal("Rename name and update every name reference.", input.Text);
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            SharedUi.Settle(window);
            var typedSegments = tab.Composer.SlotSegments.ToArray();
            Assert.Equal("Rename ", typedSegments[0].Text);
            Assert.Equal("name", typedSegments[1].Text);
            Assert.Equal(TemplateSlotVisualState.Filled, typedSegments[1].State);
            Assert.Equal(" and update every ", typedSegments[2].Text);
            Assert.Equal("name", typedSegments[3].Text);
            Assert.Equal(TemplateSlotVisualState.Active, typedSegments[3].State);
        }
        finally
        {
            window?.Close();
            tab.Dispose();
            runtime.Dispose();
        }
    });

    [Fact]
    public Task Template_backdrop_tracks_a_long_draft_scroll() => SharedUi.RunAsync(async () =>
    {
        WriteTemplate("slot-long", "---\ndescription: Long\n---\nStart $1 end");
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "long slot", TestContext.Current.CancellationToken);
        var provider = new RecordingAnswerProvider();
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => provider,
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            root);
        using var tab = new SessionWorkspaceViewModel(
            root,
            runtime,
            checkpoints: null,
            store,
            TestProviders.Configure(new ProviderServices(Path.Combine(directory, "settings.json"), directory, http)))
        {
            AutoResumeDelay = TimeSpan.FromMinutes(5),
        };
        Window? window = null;
        try
        {
            window = new Window { Width = 900, Height = 640, Content = new SessionView { DataContext = tab } };
            window.Show();
            SharedUi.Settle(window);
            var input = window.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "Input");
            input.Focus();
            input.Text = "/slot-long";
            input.CaretIndex = input.Text.Length;
            SharedUi.Settle(window);
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            SharedUi.Settle(window);
            Assert.Equal("Start arg1 end", input.Text);

            var longText = new string('x', 2000);
            window.KeyTextInput(longText);
            SharedUi.Settle(window);
            var inputScroll = input.GetVisualDescendants().OfType<ScrollViewer>()
                .Single(scroller => scroller.Name == "PART_ScrollViewer");
            var backdropScroll = window.GetVisualDescendants().OfType<ScrollViewer>()
                .Single(scroller => scroller.Name == "SlotBackdropScroll");
            Assert.True(inputScroll.Extent.Height > inputScroll.Viewport.Height);
            inputScroll.Offset = new Vector(0, inputScroll.Extent.Height - inputScroll.Viewport.Height);
            SharedUi.Settle(window);
            Assert.True(inputScroll.Offset.Y > 0);
            Assert.Equal(inputScroll.Offset.Y, backdropScroll.Offset.Y);
            var mirror = window.GetVisualDescendants().OfType<ComposerInputBackdrop>().Single();
            Assert.Equal(input.Text, mirror.Text);
        }
        finally
        {
            window?.Close();
            tab.Dispose();
            runtime.Dispose();
        }
    });

    private void WriteTemplate(string name, string text)
    {
        var commands = Path.Combine(directory, ".forge", "commands");
        Directory.CreateDirectory(commands);
        File.WriteAllText(Path.Combine(commands, name + ".md"), text + "\n");
    }

    private ComposerViewModel CreateComposer()
    {
        Directory.CreateDirectory(directory);
        var providers = TestProviders.Configure(new ProviderServices(Path.Combine(directory, "settings.json"), directory, http));
        var composer = new ComposerViewModel(
            providers,
            static (_, _) => { },
            new ComposerPreferences(Path.Combine(directory, "composer.json")),
            directory,
            fileSource: _ => Task.FromResult<IReadOnlyList<string>>([]),
            skillSource: () => [],
            templateSource: () => new PromptTemplateStore(
                    PromptTemplateRegistry.Core,
                    Path.Combine(directory, "user"))
                .Resolve(directory));
        composers.Add(composer);
        return composer;
    }

    private sealed class RecordingAnswerProvider : IChatProvider
    {
        public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

        public string Id => "slot-answer";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            lock (Requests)
            {
                Requests.Add([.. request.Messages]);
            }

            await Task.CompletedTask;
            ct.ThrowIfCancellationRequested();
            yield return new TextDelta("ok");
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new Forge.Abstractions.TextBlock("ok")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}
