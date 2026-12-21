using System.Text;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Prompt mentions stay structured in storage and inbox rows, and project to model-visible content in one fixed order:
/// skills and sessions before the typed text, file content after it, and agent mentions omitted.
/// </summary>
public sealed class PromptMentionsTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-prompt-mentions-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public void User_content_orders_mention_groups_and_expands_for_the_model()
    {
        var skill = new SkillMentionBlock("review", "review", "skill body") { Mention = new PromptMention(0, 7, "@review") };
        var session = new SessionMentionBlock([new SessionMentionRef("child-1", "Worker", "@Worker", new PromptMention(8, 15, "@Worker"))]);
        var file = new FileMentionBlock("notes.txt", "text/plain", Base64("hello"), "docs/notes.txt")
        {
            Description = "notes",
            Mention = new PromptMention(16, 28, "@notes.txt"),
        };
        var agent = new AgentMentionBlock("Reviewer") { Mention = new PromptMention(29, 38, "@Reviewer") };
        var attachment = new ImageBlock("image/png", "AAAA") { Name = "shot.png" };

        var content = PromptMentions.BuildUserContent("Please do it", [attachment], [agent, file, session, skill]);

        Assert.Equal(
            [typeof(SkillMentionBlock), typeof(SessionMentionBlock), typeof(TextBlock), typeof(FileMentionBlock), typeof(AgentMentionBlock), typeof(ImageBlock)],
            content.Select(static block => block.GetType()).ToArray());
        Assert.Same(skill, content[0]);
        Assert.Same(session, content[1]);
        Assert.Equal("Please do it", Assert.IsType<TextBlock>(content[2]).Text);
        Assert.Same(file, content[3]);
        Assert.Same(agent, content[4]);
        Assert.Same(attachment, content[5]);

        var expanded = PromptMentions.ExpandForModel(content);

        Assert.Equal(5, expanded.Count);
        Assert.Equal("skill body", Assert.IsType<TextBlock>(expanded[0]).Text);
        Assert.Equal(PromptMentions.RenderSessionMentions(session), Assert.IsType<TextBlock>(expanded[1]).Text);
        Assert.Equal("Please do it", Assert.IsType<TextBlock>(expanded[2]).Text);
        Assert.Equal("Attached file: notes.txt\nDescription: notes\n\nhello", Assert.IsType<TextBlock>(expanded[3]).Text);
        Assert.Same(attachment, expanded[4]);
        Assert.Same(expanded, PromptMentions.ExpandForModel(expanded));
        Assert.Empty(PromptMentions.ExpandForModel([new AgentMentionBlock("Reviewer")]));
    }

    [Fact]
    public void File_mentions_render_text_directory_image_and_media_content()
    {
        var text = PromptMentions.ExpandForModel([new FileMentionBlock("a.txt", "text/plain", Base64("line1\nline2"))]);
        Assert.Equal("Attached file: a.txt\n\nline1\nline2", Assert.IsType<TextBlock>(Assert.Single(text)).Text);

        var directoryBlocks = PromptMentions.ExpandForModel(
            [new FileMentionBlock("src", "application/x-directory", Base64("a.cs\nb.cs")) { Description = "source" }]);
        Assert.Equal(
            "Attached directory: src\nDescription: source\n\na.cs\nb.cs",
            Assert.IsType<TextBlock>(Assert.Single(directoryBlocks)).Text);

        var image = PromptMentions.ExpandForModel([new FileMentionBlock("pic.png", "image/png", "AAAA")]);
        Assert.Equal(2, image.Count);
        Assert.Equal("Attached file: pic.png", Assert.IsType<TextBlock>(image[0]).Text);
        var imageBlock = Assert.IsType<ImageBlock>(image[1]);
        Assert.Equal("image/png", imageBlock.MediaType);
        Assert.Equal("AAAA", imageBlock.Data);
        Assert.Equal("pic.png", imageBlock.Name);

        var pdf = PromptMentions.ExpandForModel([new FileMentionBlock("doc.pdf", "application/pdf", "BBBB")]);
        Assert.Equal("Attached file: doc.pdf", Assert.IsType<TextBlock>(pdf[0]).Text);
        Assert.Equal(new FileBlock("application/pdf", "BBBB", "doc.pdf"), Assert.IsType<FileBlock>(pdf[1]));

        foreach (var (name, mime) in new[] { ("clip.mp3", "audio/mpeg"), ("movie.mp4", "video/mp4") })
        {
            var media = PromptMentions.ExpandForModel([new FileMentionBlock(name, mime, "CCCC")]);
            Assert.Equal("Attached file: " + name, Assert.IsType<TextBlock>(media[0]).Text);
            var file = Assert.IsType<FileBlock>(media[1]);
            Assert.Equal(mime, file.MediaType);
            Assert.Equal("CCCC", file.Data);
            Assert.Equal(name, file.Name);
        }
    }

    [Fact]
    public void Message_json_round_trips_mention_fields_deterministically_and_extracts_both_views()
    {
        var message = new ChatMessage(
            MessageRole.User,
            [
                new SkillMentionBlock("review", "review", "skill body") { Mention = new PromptMention(0, 7, "@review") },
                new SessionMentionBlock(
                [
                    new SessionMentionRef("child-1", "Worker", "@Worker", new PromptMention(8, 15, "@Worker")),
                    new SessionMentionRef("child-2", "Other", "@Other"),
                ]),
                new TextBlock("typed"),
                new FileMentionBlock("notes.txt", "text/plain", Base64("hello"), "docs/notes.txt")
                {
                    Description = "notes",
                    Mention = new PromptMention(16, 28, "@notes.txt"),
                },
                new AgentMentionBlock("Reviewer") { Mention = new PromptMention(29, 38, "@Reviewer") },
            ]);

        var json = MessageJson.Serialize(message);
        Assert.Equal(json, MessageJson.Serialize(message));

        var restored = MessageJson.Deserialize(json);
        Assert.Equal(json, MessageJson.Serialize(restored));
        Assert.Equal(MessageRole.User, restored.Role);
        Assert.Equal(5, restored.Content.Count);

        var skill = Assert.IsType<SkillMentionBlock>(restored.Content[0]);
        Assert.Equal("review", skill.Id);
        Assert.Equal("review", skill.Name);
        Assert.Equal("skill body", skill.Text);
        Assert.Equal(new PromptMention(0, 7, "@review"), skill.Mention);

        var session = Assert.IsType<SessionMentionBlock>(restored.Content[1]);
        Assert.Equal(2, session.Mentions.Count);
        Assert.Equal(
            new SessionMentionRef("child-1", "Worker", "@Worker", new PromptMention(8, 15, "@Worker")),
            session.Mentions[0]);
        Assert.Equal(new SessionMentionRef("child-2", "Other", "@Other"), session.Mentions[1]);

        var file = Assert.IsType<FileMentionBlock>(restored.Content[3]);
        Assert.Equal("notes.txt", file.Name);
        Assert.Equal("text/plain", file.Mime);
        Assert.Equal(Base64("hello"), file.DataBase64);
        Assert.Equal("docs/notes.txt", file.SourcePath);
        Assert.Equal("notes", file.Description);
        Assert.Equal(new PromptMention(16, 28, "@notes.txt"), file.Mention);

        var agent = Assert.IsType<AgentMentionBlock>(restored.Content[4]);
        Assert.Equal("Reviewer", agent.Name);
        Assert.Equal(new PromptMention(29, 38, "@Reviewer"), agent.Mention);

        var minimal = MessageJson.Serialize(new ChatMessage(MessageRole.User, [new FileMentionBlock("a.txt", "text/plain", "QQ==")]));
        Assert.DoesNotContain("\"source_path\"", minimal, StringComparison.Ordinal);
        Assert.DoesNotContain("\"description\"", minimal, StringComparison.Ordinal);
        Assert.DoesNotContain("\"mention\"", minimal, StringComparison.Ordinal);

        Assert.Equal("typed", MessageJson.ExtractVisibleText(message));
        var full = MessageJson.ExtractFullText(message);
        Assert.Contains("skill body", full, StringComparison.Ordinal);
        Assert.Contains(PromptMentions.SessionRule, full, StringComparison.Ordinal);
        Assert.Contains("@Worker = child-1", full, StringComparison.Ordinal);
        Assert.Contains("Attached file: notes.txt\nDescription: notes\n\nhello", full, StringComparison.Ordinal);
        Assert.DoesNotContain("Reviewer", full, StringComparison.Ordinal);
    }

    [Fact]
    public void Session_rule_text_is_exact_and_session_mentions_render_after_it()
    {
        const string expectedRule =
            "仅本条消息：对每个下列会话调用 message_session，target 用其 session id，message 用去掉了对应 @ 地址后你理解的完整用户要求（可整理措辞，不得漏意或改意，不带 @ 地址或本段规则）；不要在本会话替目标执行；投递后只用一行回复每个 dispatch 号和状态，然后结束。";
        Assert.Equal(expectedRule, PromptMentions.SessionRule);

        var block = new SessionMentionBlock(
        [
            new SessionMentionRef("child-1", "Worker", "@Worker"),
            new SessionMentionRef("child-2", "Other", "@Other"),
        ]);
        var expected = "<session-mentions>\n"
            + expectedRule
            + "\n@Worker = child-1\n@Other = child-2\n</session-mentions>";

        Assert.Equal(expected, PromptMentions.RenderSessionMentions(block));
        var expanded = PromptMentions.ExpandForModel([block]);
        Assert.Equal(expected, Assert.IsType<TextBlock>(Assert.Single(expanded)).Text);
    }

    [Fact]
    public void Session_projection_expands_mentions_only_for_model_messages()
    {
        var skill = new SkillMentionBlock("review", "review", "skill body");
        var session = new SessionMentionBlock([new SessionMentionRef("child-1", "Worker", "@Worker")]);
        var file = new FileMentionBlock("notes.txt", "text/plain", Base64("hello"));
        var agent = new AgentMentionBlock("Reviewer");
        var original = new ChatMessage(MessageRole.User, [skill, session, new TextBlock("typed"), file, agent]);
        var entry = new CompactionEntry(1, original, null, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var model = new ModelSettings("model");

        var projected = Assert.Single(SessionProjection.ToMessages([entry], model));
        Assert.Equal(4, projected.Content.Count);
        Assert.Equal("skill body", Assert.IsType<TextBlock>(projected.Content[0]).Text);
        Assert.Equal(PromptMentions.RenderSessionMentions(session), Assert.IsType<TextBlock>(projected.Content[1]).Text);
        Assert.Equal("typed", Assert.IsType<TextBlock>(projected.Content[2]).Text);
        Assert.Equal("Attached file: notes.txt\n\nhello", Assert.IsType<TextBlock>(projected.Content[3]).Text);

        var fromHistory = Assert.Single(SessionProjection.ToMessages([new AgentMessage(original, 1)], model));
        Assert.Equal(4, fromHistory.Content.Count);
        Assert.Equal("skill body", Assert.IsType<TextBlock>(fromHistory.Content[0]).Text);

        var history = Assert.Single(SessionProjection.ToHistory([entry], model));
        Assert.Same(original.Content, history.Message.Content);
        Assert.IsType<SkillMentionBlock>(history.Message.Content[0]);
        Assert.IsType<SessionMentionBlock>(history.Message.Content[1]);
        Assert.IsType<FileMentionBlock>(history.Message.Content[3]);
        Assert.IsType<AgentMentionBlock>(history.Message.Content[4]);
    }

    [Fact]
    public async Task Inbox_mentions_round_trip_through_sqlite_and_idempotent_result()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "inbox mentions", ct);
        var skill = new SkillMentionBlock("review", "review", "skill body") { Mention = new PromptMention(0, 7, "@review") };
        var session = new SessionMentionBlock([new SessionMentionRef("child-1", "Worker", "@Worker", new PromptMention(8, 15, "@Worker"))]);
        var file = new FileMentionBlock("notes.txt", "text/plain", Base64("hello"), "docs/notes.txt") { Description = "notes" };
        var agent = new AgentMentionBlock("Reviewer");
        var image = new ImageBlock("image/png", "AAAA") { Name = "shot.png" };
        var textAttachment = TextAttachment.Create("note.txt", "attached");
        var at = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
        var item = new SessionInboxItem(
            "item-mentions",
            root.Id,
            SessionInboxKind.User,
            SessionInboxDelivery.Queue,
            "typed text",
            [image, textAttachment],
            EnqueuedAt: at)
        {
            InputId = "input-mentions",
            Mentions = [skill, session, file, agent],
        };

        var enqueued = await store.EnqueueAsync(item, ct);
        Assert.True(enqueued.Created);

        var stored = Assert.Single(await store.ListInboxAsync(root.Id, ct));
        Assert.Equal("typed text", stored.Text);
        Assert.Equal(at, stored.EnqueuedAt);
        Assert.NotNull(stored.Attachments);
        Assert.Equal(2, stored.Attachments.Count);
        Assert.Equal(image, Assert.IsType<ImageBlock>(stored.Attachments[0]));
        Assert.True(TextAttachment.TryExtract(Assert.IsType<TextBlock>(stored.Attachments[1]).Text, out var attachmentName, out var attachmentContent));
        Assert.Equal("note.txt", attachmentName);
        Assert.Equal("attached\n", attachmentContent);

        Assert.NotNull(stored.Mentions);
        Assert.Equal(4, stored.Mentions.Count);
        var storedSkill = Assert.IsType<SkillMentionBlock>(stored.Mentions[0]);
        Assert.Equal("skill body", storedSkill.Text);
        Assert.Equal(new PromptMention(0, 7, "@review"), storedSkill.Mention);
        var storedSession = Assert.IsType<SessionMentionBlock>(stored.Mentions[1]);
        Assert.Equal(
            new SessionMentionRef("child-1", "Worker", "@Worker", new PromptMention(8, 15, "@Worker")),
            Assert.Single(storedSession.Mentions));
        var storedFile = Assert.IsType<FileMentionBlock>(stored.Mentions[2]);
        Assert.Equal("notes.txt", storedFile.Name);
        Assert.Equal("docs/notes.txt", storedFile.SourcePath);
        Assert.Equal("notes", storedFile.Description);
        Assert.Equal("Reviewer", Assert.IsType<AgentMentionBlock>(stored.Mentions[3]).Name);

        var rebuilt = stored.ToMessage();
        Assert.Equal(
            [
                typeof(SkillMentionBlock),
                typeof(SessionMentionBlock),
                typeof(TextBlock),
                typeof(FileMentionBlock),
                typeof(AgentMentionBlock),
                typeof(ImageBlock),
                typeof(TextBlock),
            ],
            rebuilt.Content.Select(static block => block.GetType()).ToArray());
        Assert.Equal("typed text", Assert.IsType<TextBlock>(rebuilt.Content[2]).Text);

        var duplicate = await store.EnqueueAsync(
            item with { Id = "item-duplicate", Text = "changed", Attachments = null, Mentions = null },
            ct);
        Assert.False(duplicate.Created);
        Assert.Equal("item-mentions", duplicate.Item.Id);
        Assert.Equal("typed text", duplicate.Item.Text);
        Assert.NotNull(duplicate.Item.Mentions);
        Assert.Equal(4, duplicate.Item.Mentions.Count);
        Assert.IsType<SkillMentionBlock>(duplicate.Item.Mentions[0]);
        Assert.IsType<SessionMentionBlock>(duplicate.Item.Mentions[1]);
        Assert.IsType<FileMentionBlock>(duplicate.Item.Mentions[2]);
        Assert.IsType<AgentMentionBlock>(duplicate.Item.Mentions[3]);
        Assert.Equal(2, duplicate.Item.Attachments!.Count);
    }

    [Fact]
    public void Interjections_keep_mention_blocks_and_merge_them_apart_from_text()
    {
        var skill = new SkillMentionBlock("review", "review", "skill body");
        var session = new SessionMentionBlock([new SessionMentionRef("child-1", "Worker", "@Worker")]);
        var file = new FileMentionBlock("notes.txt", "text/plain", Base64("hello"));
        var agent = new AgentMentionBlock("Reviewer");
        var image = new ImageBlock("image/png", "AAAA") { Name = "shot.png" };
        var first = Interjection.Create([new TextBlock("first"), skill, file]);
        var second = Interjection.Create([new TextBlock("second"), agent, session, image]);

        Assert.Equal("first", first.Text);
        Assert.Empty(first.Attachments);
        Assert.Equal("second", second.Text);
        Assert.Same(image, Assert.Single(second.Attachments));

        var message = Assert.Single(Interjection.ToMessageGroups([first, second])).Message;
        Assert.Equal(
            [
                typeof(SkillMentionBlock),
                typeof(SessionMentionBlock),
                typeof(TextBlock),
                typeof(FileMentionBlock),
                typeof(AgentMentionBlock),
                typeof(ImageBlock),
            ],
            message.Content.Select(static block => block.GetType()).ToArray());
        Assert.Same(skill, message.Content[0]);
        Assert.Same(session, message.Content[1]);
        Assert.Equal("first\n\nsecond", Assert.IsType<TextBlock>(message.Content[2]).Text);
        Assert.Same(file, message.Content[3]);
        Assert.Same(agent, message.Content[4]);
        Assert.Same(image, message.Content[5]);
    }

    [Fact]
    public void Message_session_tool_has_no_mention_rule_in_its_description_or_schema()
    {
        using var messenger = new SessionMessenger(() => null, null, null, () => null, static (_, _, _) => Task.CompletedTask);
        var tool = new MessageSessionTool(messenger);

        Assert.DoesNotContain("@", tool.Definition.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("picker", tool.Definition.Description, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@", SessionReplies.InputSchemaJson, StringComparison.Ordinal);
        Assert.DoesNotContain("picker", SessionReplies.InputSchemaJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Target session name or session id", SessionReplies.InputSchemaJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Compaction_recent_text_uses_the_same_materialized_mention_projection()
    {
        var message = new ChatMessage(
            MessageRole.User,
            [
                new SkillMentionBlock("review", "review", "skill body"),
                new TextBlock("typed"),
                new FileMentionBlock("notes.txt", "text/plain", Base64("file body")),
                new AgentMentionBlock("Reviewer"),
            ]);

        var text = SessionRecentText.MessageToText(message);

        Assert.Contains("[User]: skill body", text, StringComparison.Ordinal);
        Assert.Contains("Attached file: notes.txt\n\nfile body", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Reviewer", text, StringComparison.Ordinal);
        Assert.IsType<SkillMentionBlock>(message.Content[0]);
        Assert.Equal(13, CompactionTokens.EstimateMessage(message));
    }

    private static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
}
