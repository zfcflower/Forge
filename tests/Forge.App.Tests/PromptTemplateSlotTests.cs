using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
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
        using var composer = CreateComposer();

        composer.UpdateSuggestions("/slot-rename", "/slot-rename".Length);
        var accepted = composer.Accept(Assert.Single(composer.Suggestions, static item => item.Value == "slot-rename"));
        Assert.NotNull(accepted);
        var draft = accepted!.Value;
        Assert.Equal("Rename ?name? and update every ?name? reference.", draft.Text);
        Assert.Equal("?name?", draft.Text[draft.SelectionStart..draft.SelectionEnd]);
        Assert.True(composer.HasSlotSession);
        Assert.Equal(2, composer.SlotCount);
        Assert.Equal(SessionStrings.ComposerSlotHint(1, 2), composer.SlotHintText);

        // Typing over the selected marker fills the slot; stepping mirrors the edited text into its group.
        var typed = draft.Text[..draft.SelectionStart] + "Widget" + draft.Text[draft.SelectionEnd..];
        var caret = draft.SelectionStart + "Widget".Length;
        composer.UpdateSuggestions(typed, caret);
        Assert.Equal("Rename Widget and update every ?name? reference.", typed);
        var stepped = composer.StepSlot(typed, caret, 1);
        Assert.NotNull(stepped);
        Assert.Equal("Rename Widget and update every Widget reference.", stepped!.Value.Text);
        Assert.Equal("Widget", stepped.Value.Text[stepped.Value.SelectionStart..stepped.Value.SelectionEnd]);
        Assert.Equal(2, composer.SlotIndex + 1);
        Assert.Equal(SessionStrings.ComposerSlotHint(2, 2), composer.SlotHintText);

        var back = composer.StepSlot(stepped.Value.Text, stepped.Value.SelectionEnd, -1);
        Assert.NotNull(back);
        Assert.Equal(1, composer.SlotIndex + 1);
        Assert.Equal("Widget", back!.Value.Text[back.Value.SelectionStart..back.Value.SelectionEnd]);
        var finalized = composer.FinalizeSlotText(back.Value.Text);
        Assert.Equal("Rename Widget and update every Widget reference.", finalized);
        composer.EndSlotSession(finalized);
        Assert.False(composer.HasSlotSession);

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
        Assert.Equal("Review ?arg1? now", strip!.Value.Text);
        Assert.Equal("Review now", composer.FinalizeSlotText(strip.Value.Text));
        composer.ClearSlotSession();

        // Collapsing an untouched marker selection to its end and typing there preserves the marker and the typed suffix.
        composer.UpdateSuggestions("/slot-growth", "/slot-growth".Length);
        var growth = composer.Accept(Assert.Single(composer.Suggestions, static item => item.Value == "slot-growth"));
        Assert.NotNull(growth);
        composer.UpdateSuggestions(growth.Value.Text, growth.Value.SelectionEnd);
        var grownText = growth.Value.Text.Insert(growth.Value.SelectionEnd, "server.ts");
        composer.UpdateSuggestions(grownText, growth.Value.SelectionEnd + "server.ts".Length);
        Assert.Equal("Review ?arg1?server.ts now", composer.FinalizeSlotText(grownText));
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
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http))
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
            Assert.Equal("?arg1?", tab.Draft);
            Assert.True(tab.Composer.HasSlotSession);

            tab.SendCommand.Execute(null);

            Assert.False(tab.IsRunning);
            Assert.Equal("?arg1?", tab.Draft);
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
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http))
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
            Assert.Equal("Rename ?name? and update every ?name? reference.", input.Text);
            Assert.Equal("?name?", input.Text[input.SelectionStart..input.SelectionEnd]);
            Assert.True(tab.Composer.HasSlotSession);
            var hint = window.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetAutomationId(button) == "composer-slot-hint");
            Assert.True(hint.IsVisible);
            Assert.Equal(SessionStrings.ComposerSlotHint(1, 2), hint.Content);

            window.KeyTextInput("Widget");
            SharedUi.Settle(window);
            Assert.Equal("Rename Widget and update every ?name? reference.", input.Text);
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            SharedUi.Settle(window);
            Assert.Equal("Rename Widget and update every Widget reference.", input.Text);
            Assert.Equal("Widget", input.Text[input.SelectionStart..input.SelectionEnd]);
            Assert.Equal(SessionStrings.ComposerSlotHint(2, 2), hint.Content);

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
            var request = Assert.Single(provider.Requests);
            var sent = string.Join(
                "\n",
                request[^1].Content.OfType<Forge.Abstractions.TextBlock>().Select(static block => block.Text));
            Assert.Equal("Rename Widget and update every Widget reference.", sent);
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
        var providers = new ProviderServices(Path.Combine(directory, "settings.json"), directory, http);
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
