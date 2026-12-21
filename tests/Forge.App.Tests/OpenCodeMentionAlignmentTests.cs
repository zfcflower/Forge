using System.Runtime.CompilerServices;
using System.Text;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Core.Providers;
using Forge.Core.Prompts.Templates;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The App half of the <c>@</c> mention alignment: picked files, directories, skills, agents and sessions become
/// structured blocks at submission, typed tokens stay plain text, draft edits drop changed tokens, and the blocks travel
/// through queues, inbox restart, edit/delete and command expansion.
/// </summary>
[Collection("forge-app-ui")]
public sealed class OpenCodeMentionAlignmentTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-opencode-mentions-");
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
    public async Task Typed_at_file_stays_text_while_a_picked_file_becomes_a_file_mention_block()
    {
        Directory.CreateDirectory(Path.Combine(directory, "src"));
        var appPath = Path.Combine(directory, "src", "app.cs");
        await File.WriteAllTextAsync(appPath, "line1\nline2\nline3\nline4", TestContext.Current.CancellationToken);
        var composer = CreateComposer(["src/app.cs"]);

        // Typing the token and sending without picking a row leaves no structured block.
        const string typed = "@src/app.cs";
        composer.UpdateSuggestions(typed, typed.Length);
        Assert.Contains(
            composer.Suggestions,
            static item => item.Value == "src/app.cs" && item.MentionKind == PickedMentionKind.File);
        Assert.Empty(composer.TryTakeMentionBlocks(typed) ?? []);

        // Picking the row records the exact range and materializes the file at submission.
        composer.UpdateSuggestions(typed, typed.Length);
        var accepted = composer.Accept();
        Assert.NotNull(accepted);
        Assert.Equal("@src/app.cs ", accepted.Value.Text);
        Assert.Equal(1, composer.PickedMentionCount);
        var blocks = composer.TryTakeMentionBlocks(accepted.Value.Text);
        Assert.NotNull(blocks);
        var file = Assert.IsType<FileMentionBlock>(Assert.Single(blocks!));
        Assert.Equal("src/app.cs", file.Name);
        Assert.Equal("text/plain", file.Mime);
        Assert.Equal("src/app.cs", file.SourcePath);
        Assert.Equal("line1\nline2\nline3\nline4", Encoding.UTF8.GetString(Convert.FromBase64String(file.DataBase64)));
        Assert.Equal(new PromptMention(0, "@src/app.cs".Length, "@src/app.cs"), file.Mention);
        Assert.Equal(0, composer.PickedMentionCount);

        // The optional #start-end syntax slices the materialized lines.
        const string ranged = "@src/app.cs#2-3";
        composer.UpdateSuggestions(ranged, ranged.Length);
        var rangedItem = Assert.Single(
            composer.Suggestions,
            static item => item.MentionKind == PickedMentionKind.File && item.Value == "src/app.cs#2-3");
        Assert.Equal(2, rangedItem.LineStart);
        Assert.Equal(3, rangedItem.LineEnd);
        var pickedRange = composer.Accept(rangedItem);
        Assert.NotNull(pickedRange);
        var rangedBlocks = composer.TryTakeMentionBlocks(pickedRange.Value.Text);
        var rangedFile = Assert.IsType<FileMentionBlock>(Assert.Single(rangedBlocks!));
        Assert.Equal("line2\nline3", Encoding.UTF8.GetString(Convert.FromBase64String(rangedFile.DataBase64)));
        Assert.Null(rangedFile.Description);
        Assert.Equal("@src/app.cs#2-3", rangedFile.Mention!.Text);

        // OpenCode's trailing dash runs from the start line to the end of the file.
        const string openRanged = "@src/app.cs#3-";
        composer.UpdateSuggestions(openRanged, openRanged.Length);
        var openItem = Assert.Single(
            composer.Suggestions,
            static item => item.MentionKind == PickedMentionKind.File && item.Value == "src/app.cs#3-");
        var pickedOpen = composer.Accept(openItem);
        Assert.NotNull(pickedOpen);
        var openBlocks = composer.TryTakeMentionBlocks(pickedOpen.Value.Text);
        var openFile = Assert.IsType<FileMentionBlock>(Assert.Single(openBlocks!));
        Assert.Equal("line3\nline4", Encoding.UTF8.GetString(Convert.FromBase64String(openFile.DataBase64)));

        // Directories are offered by the picker and materialize as a sorted listing.
        composer.UpdateSuggestions("@src", "@src".Length);
        var directoryItem = Assert.Single(
            composer.Suggestions,
            static item => item.MentionKind == PickedMentionKind.File && item.Value == "src");
        var pickedDirectory = composer.Accept(directoryItem);
        Assert.NotNull(pickedDirectory);
        var directoryBlocks = composer.TryTakeMentionBlocks(pickedDirectory.Value.Text);
        var listing = Assert.IsType<FileMentionBlock>(Assert.Single(directoryBlocks!));
        Assert.Equal("application/x-directory", listing.Mime);
        Assert.Equal("app.cs", Encoding.UTF8.GetString(Convert.FromBase64String(listing.DataBase64)));
        Assert.Equal("@src", listing.Mention!.Text);
    }

    [Fact]
    public Task A_mention_package_round_trips_through_the_inbox_and_restart_with_its_blocks() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(Path.Combine(directory, "src"));
        var appPath = Path.Combine(directory, "src", "app.cs");
        await File.WriteAllTextAsync(appPath, "alpha\nbeta\ngamma", TestContext.Current.CancellationToken);
        var composer = CreateComposer(["src/app.cs"]);
        const string typed = "@src/app.cs";
        composer.UpdateSuggestions(typed, typed.Length);
        var accepted = composer.Accept();
        Assert.NotNull(accepted);
        var blocks = composer.TryTakeMentionBlocks(accepted.Value.Text);
        var file = Assert.IsType<FileMentionBlock>(Assert.Single(blocks!));
        var prompt = new ComposerPrompt("inspect @src/app.cs", []) { MentionBlocks = [file] };

        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "mention inbox"), CancellationToken.None);
        var provider = new CapturingProvider();
        using (var queuedTab = CreateTab(store, root, provider))
        {
            queuedTab.RestoreComposerState(new ComposerCarry(string.Empty, [prompt], []));
            await queuedTab.FlushInboxAsync();
            var row = Assert.Single(await store.ListInboxAsync(root.Id, CancellationToken.None));
            Assert.Equal("inspect @src/app.cs", row.Text);
            var storedFile = Assert.IsType<FileMentionBlock>(Assert.Single(row.Mentions!));
            Assert.Equal(file, storedFile);
            Assert.Equal("alpha\nbeta\ngamma", Encoding.UTF8.GetString(Convert.FromBase64String(storedFile.DataBase64)));
        }

        using var reopened = CreateTab(store, root, provider);
        await reopened.LoadHistoryAsync(CancellationToken.None);
        Assert.True(reopened.QueuePaused);
        var chip = Assert.Single(reopened.Queued);
        Assert.Equal(prompt.Text, chip.Prompt.Text);
        Assert.Equal([file], chip.Prompt.MentionBlocks);

        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reopened.TurnCompleted += _ => ended.TrySetResult();
        reopened.ResumeRemoteQueue();
        await ended.Task.WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
        await reopened.FlushInboxAsync();
        Assert.Empty(await store.ListInboxAsync(root.Id, CancellationToken.None));

        // The model sees the expanded file content; the stored message keeps the structured block.
        lock (provider.Captured)
        {
            var request = Assert.Single(provider.Captured);
            Assert.Contains(
                request.SelectMany(static message => message.Content).OfType<TextBlock>(),
                static text => text.Text.Contains("Attached file: src/app.cs", StringComparison.Ordinal)
                    && text.Text.Contains("beta", StringComparison.Ordinal));
        }

        var storedUser = new List<ChatMessage>();
        await foreach (var stored in store.ReadAsync(root.Id, 0, null, TestContext.Current.CancellationToken))
        {
            if (stored.Message.Role == MessageRole.User)
            {
                storedUser.Add(stored.Message);
            }
        }

        Assert.Contains(
            storedUser,
            message => message.Content.OfType<FileMentionBlock>().Any(block => block == file));
        store.Dispose();
    });

    [Fact]
    public Task A_draft_with_a_picked_mention_restores_its_picked_state_after_restart() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(Path.Combine(directory, "src"));
        var appPath = Path.Combine(directory, "src", "app.cs");
        await File.WriteAllTextAsync(appPath, "draft mention content", TestContext.Current.CancellationToken);
        var store = TempDirectories.Sessions(directory);
        var uiState = TempDirectories.Own(directory, new SqliteUiStateStore(directory));
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "mention draft"), CancellationToken.None);
        var provider = new CapturingProvider();
        string drafted;
        using (var writer = CreateTab(store, root, provider, ["src/app.cs"], uiState: uiState))
        {
            writer.Composer.UpdateSuggestions("@src/app.cs", "@src/app.cs".Length);
            var accepted = writer.Composer.Accept();
            Assert.NotNull(accepted);
            drafted = accepted.Value.Text;
            writer.Draft = drafted;
            await writer.FlushDraftAsync();
        }

        using var reopened = CreateTab(store, root, provider, ["src/app.cs"], uiState: uiState);
        await reopened.LoadHistoryAsync(CancellationToken.None);
        Assert.Equal(drafted, reopened.Draft);
        Assert.Equal(1, reopened.Composer.PickedMentionCount);
        var blocks = reopened.Composer.TryTakeMentionBlocks(reopened.Draft);
        Assert.NotNull(blocks);
        var file = Assert.IsType<FileMentionBlock>(Assert.Single(blocks!));
        Assert.Equal("draft mention content", Encoding.UTF8.GetString(Convert.FromBase64String(file.DataBase64)));
        Assert.Equal(new PromptMention(0, "@src/app.cs".Length, "@src/app.cs"), file.Mention);
    });

    [Fact]
    public void Picking_an_agent_mention_creates_metadata_without_switching_the_active_agent()
    {
        var applied = new List<AgentDefinition?>();
        var composer = CreateComposer([], [], applied.Add);
        applied.Clear();

        const string typed = "@Worker";
        composer.UpdateSuggestions(typed, typed.Length);
        var agent = Assert.Single(
            composer.Suggestions,
            static item => item.MentionKind == PickedMentionKind.Agent && item.Value == "Worker");
        Assert.Equal("Worker", agent.Title);
        var accepted = composer.Accept(agent);
        Assert.NotNull(accepted);
        Assert.Equal("@Worker ", accepted.Value.Text);
        Assert.Null(composer.ActiveAgentName);
        Assert.Empty(applied);
        Assert.Equal(1, composer.PickedMentionCount);

        var blocks = composer.TryTakeMentionBlocks(accepted.Value.Text);
        Assert.NotNull(blocks);
        var mention = Assert.IsType<AgentMentionBlock>(Assert.Single(blocks!));
        Assert.Equal("Worker", mention.Name);
        Assert.Equal(new PromptMention(0, "@Worker".Length, "@Worker"), mention.Mention);

        // The primary/main agent is never offered by the mention picker.
        composer.UpdateSuggestions("@main", "@main".Length);
        Assert.DoesNotContain(
            composer.Suggestions,
            static item => item.MentionKind == PickedMentionKind.Agent
                && string.Equals(item.AgentName, "main", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_skill_mention_materializes_the_opencode_skill_text_once_for_repeated_tokens()
    {
        var skillDirectory = Path.Combine(directory, "alpha-skill");
        Directory.CreateDirectory(Path.Combine(skillDirectory, "scripts"));
        var skillPath = Path.Combine(skillDirectory, "SKILL.md");
        await File.WriteAllTextAsync(skillPath, "# Alpha body\nFollow these steps.", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(skillDirectory, "scripts", "run.sh"), "echo ok", TestContext.Current.CancellationToken);
        var composer = CreateComposer([], [new SlashEntry("alpha-skill", "Alpha skill", IsSkill: true, skillPath)]);

        const string firstToken = "@alpha-skill";
        composer.UpdateSuggestions(firstToken, firstToken.Length);
        var skillRow = Assert.Single(
            composer.Suggestions,
            static item => item.MentionKind == PickedMentionKind.Skill && item.Value == "alpha-skill");
        Assert.Equal("Alpha skill", skillRow.Detail);
        var first = composer.Accept(skillRow);
        Assert.NotNull(first);
        Assert.Equal("@alpha-skill ", first.Value.Text);

        var twice = first.Value.Text + firstToken;
        composer.UpdateSuggestions(twice, twice.Length);
        var second = composer.Accept();
        Assert.NotNull(second);
        Assert.Equal("@alpha-skill @alpha-skill ", second.Value.Text);

        var blocks = composer.TryTakeMentionBlocks(second.Value.Text);
        Assert.NotNull(blocks);
        var skills = blocks!.OfType<SkillMentionBlock>().ToArray();
        Assert.Equal(2, skills.Length);
        Assert.All(skills, static block => Assert.Equal("alpha-skill", block.Id));
        Assert.Equal(0, skills[0].Mention!.Start);
        Assert.Equal(firstToken.Length, skills[0].Mention!.End);
        Assert.Equal(firstToken.Length + 1, skills[1].Mention!.Start);
        var prepared = skills[0].Text;
        Assert.StartsWith("<skill_content name=\"alpha-skill\">", prepared, StringComparison.Ordinal);
        Assert.Contains("# Skill: alpha-skill", prepared, StringComparison.Ordinal);
        Assert.Contains("Follow these steps.", prepared, StringComparison.Ordinal);
        Assert.Contains("Base directory for this skill: " + skillDirectory, prepared, StringComparison.Ordinal);
        Assert.Contains("<file>" + Path.Combine(skillDirectory, "scripts", "run.sh") + "</file>", prepared, StringComparison.Ordinal);
        Assert.EndsWith("</skill_content>", prepared, StringComparison.Ordinal);
        Assert.Equal(string.Empty, skills[1].Text);

        // The model projection carries the skill text once, before the user text.
        var content = PromptMentions.BuildUserContent(second.Value.Text, [], blocks);
        var expanded = PromptMentions.ExpandForModel(content).OfType<TextBlock>().Select(static block => block.Text).ToArray();
        Assert.Equal(2, expanded.Length);
        Assert.Equal(1, expanded.Sum(static text => CountOccurrences(text, "# Alpha body")));
        Assert.Contains(expanded, static text => text.Contains("# Alpha body", StringComparison.Ordinal));
        Assert.Contains(expanded, static text => text == "@alpha-skill @alpha-skill ");

        // The direct /skill path still resolves independently of the @skill mention token.
        var direct = composer.MatchSkillInvocation("/alpha-skill apply it");
        Assert.NotNull(direct);
        Assert.Equal("alpha-skill", direct.Name);
        Assert.Equal("apply it", direct.Arguments);
    }

    [Fact]
    public async Task A_command_template_keeps_at_paths_literal_and_remaps_a_picked_mention()
    {
        Directory.CreateDirectory(Path.Combine(directory, "src"));
        await File.WriteAllTextAsync(
            Path.Combine(directory, "src", "app.cs"),
            "command-file-content",
            TestContext.Current.CancellationToken);
        var composer = CreateComposer(["src/app.cs"]);

        // Typed @path inside a command template stays literal and creates no mention block.
        const string typedCommand = "/explain @src/app.cs";
        var expandedTyped = composer.ExpandCommand(typedCommand);
        Assert.Contains("@src/app.cs", expandedTyped, StringComparison.Ordinal);
        Assert.DoesNotContain("Attached file:", expandedTyped, StringComparison.Ordinal);
        Assert.Empty(composer.TryTakeMentionBlocks(typedCommand, expandedTyped) ?? []);

        // A picked @file survives command expansion as a structured block whose range follows the token.
        composer.UpdateSuggestions("@src/app.cs", "@src/app.cs".Length);
        var accepted = composer.Accept();
        Assert.NotNull(accepted);
        var commandText = "/explain " + accepted.Value.Text;
        composer.UpdateSuggestions(commandText, commandText.Length);
        Assert.Equal(1, composer.PickedMentionCount);
        var expanded = composer.ExpandCommand(commandText);
        var commandBlocks = composer.TryTakeMentionBlocks(commandText, expanded);
        Assert.NotNull(commandBlocks);
        var block = Assert.IsType<FileMentionBlock>(Assert.Single(commandBlocks!));
        var tokenAt = expanded.IndexOf("@src/app.cs", StringComparison.Ordinal);
        Assert.True(tokenAt > 0);
        Assert.Equal(new PromptMention(tokenAt, tokenAt + "@src/app.cs".Length, "@src/app.cs"), block.Mention);
        Assert.Equal("command-file-content", Encoding.UTF8.GetString(Convert.FromBase64String(block.DataBase64)));
        Assert.Equal(0, composer.PickedMentionCount);

        var projected = PromptMentions.ExpandForModel(PromptMentions.BuildUserContent(expanded, [], commandBlocks!))
            .OfType<TextBlock>()
            .Select(static block => block.Text)
            .ToArray();
        Assert.Contains(projected, static text => text.Contains("Explain directly", StringComparison.Ordinal));
        Assert.Contains(projected, static text => text.Contains("command-file-content", StringComparison.Ordinal));
    }

    [Fact]
    public void Editing_or_deleting_a_picked_token_drops_it_while_editing_before_it_shifts_its_range()
    {
        Directory.CreateDirectory(Path.Combine(directory, "src"));
        File.WriteAllText(Path.Combine(directory, "src", "app.cs"), "content");
        var composer = CreateComposer(["src/app.cs"]);

        composer.UpdateSuggestions("@src/app.cs", "@src/app.cs".Length);
        var accepted = composer.Accept();
        Assert.NotNull(accepted);
        var drafted = accepted.Value.Text;

        var edited = drafted.Replace("app.cs", "apx.cs", StringComparison.Ordinal);
        composer.UpdateSuggestions(edited, edited.Length);
        Assert.Equal(0, composer.PickedMentionCount);
        Assert.Empty(composer.TryTakeMentionBlocks(edited) ?? []);

        composer.UpdateSuggestions("@src/app.cs", "@src/app.cs".Length);
        var second = composer.Accept();
        Assert.NotNull(second);
        var prefixed = "please " + second.Value.Text;
        composer.UpdateSuggestions(prefixed, prefixed.Length);
        Assert.Equal(1, composer.PickedMentionCount);
        var shifted = composer.TryTakeMentionBlocks(prefixed);
        Assert.NotNull(shifted);
        var file = Assert.IsType<FileMentionBlock>(Assert.Single(shifted!));
        var start = "please ".Length;
        Assert.Equal(new PromptMention(start, start + "@src/app.cs".Length, "@src/app.cs"), file.Mention);

        composer.UpdateSuggestions("@src/app.cs", "@src/app.cs".Length);
        Assert.NotNull(composer.Accept());
        composer.UpdateSuggestions(string.Empty, 0);
        Assert.Equal(0, composer.PickedMentionCount);
    }

    private ComposerViewModel CreateComposer(
        IReadOnlyList<string>? files = null,
        IReadOnlyList<SlashEntry>? skills = null,
        Action<AgentDefinition?>? apply = null)
    {
        Directory.CreateDirectory(directory);
        var providers = new ProviderServices(Path.Combine(directory, "settings.json"), directory, http);
        var list = files ?? [];
        var skillList = skills ?? [];
        var composer = new ComposerViewModel(
            providers,
            apply is null ? static (_, _) => { } : (definition, _) => apply(definition),
            new ComposerPreferences(Path.Combine(directory, "composer.json")),
            directory,
            fileSource: _ => Task.FromResult<IReadOnlyList<string>>(list),
            skillSource: () => skillList,
            templateSource: () => PromptTemplateSet.BuiltIn());
        composers.Add(composer);
        return composer;
    }

    private SessionWorkspaceViewModel CreateTab(
        SqliteSessionStore store,
        SessionInfo root,
        IChatProvider provider,
        IReadOnlyList<string>? files = null,
        IUiStateStore? uiState = null)
    {
        var fileList = files ?? [];
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => provider,
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            root);
        return new SessionWorkspaceViewModel(
            root,
            runtime,
            checkpoints: null,
            store,
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http),
            fileSource: _ => Task.FromResult<IReadOnlyList<string>>(fileList),
            uiState: uiState)
        {
            AutoResumeDelay = TimeSpan.FromMinutes(5),
        };
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var at = 0;
        while (at <= text.Length - value.Length)
        {
            var found = text.IndexOf(value, at, StringComparison.Ordinal);
            if (found < 0)
            {
                break;
            }

            count++;
            at = found + value.Length;
        }

        return count;
    }

    private sealed class CapturingProvider : IChatProvider
    {
        public List<IReadOnlyList<ChatMessage>> Captured { get; } = [];

        public string Id => "mention-capture";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            lock (Captured)
            {
                Captured.Add(request.Messages);
            }

            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}
