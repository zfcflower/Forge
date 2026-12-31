using CushtyUI.Hosting;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.UI.Controls;
using Forge.App.UI.Prototype;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

public sealed class QuestionCardSeqTests
{
    [Fact]
    public async Task Ask_user_tool_forwards_the_assistant_message_seq_to_the_question_request()
    {
        var ct = TestContext.Current.CancellationToken;
        UserQuestionRequest? captured = null;
        var tool = new AskUserTool(new CapturingQuestionHandler(request =>
        {
            captured = request;
            return UserQuestionResponse.Declined;
        }));

        var result = await tool.InvokeAsync(
            new ToolCall(
                "call-q",
                AskUserTool.Name,
                """{"questions":[{"header":"Seq","question":"Which seq?","options":[{"label":"2","description":"assistant message seq 2"}]}]}"""),
            new ToolContext("session-q", "workspace")
            {
                AgentId = "root",
                AgentName = "Root",
                MessageSeq = 42,
            },
            ct);

        Assert.False(result.IsError);
        Assert.NotNull(captured);
        Assert.Equal(42, captured.MessageSeq);
        Assert.Equal("session-q", captured.SessionId);
    }

    [Fact]
    public void Queued_and_standalone_question_cards_carry_the_replayed_assistant_message_seq()
    {
        var tempRoot = TempDirectories.Create("forge-question-seq-");
        try
        {
            var dataDir = Path.Combine(tempRoot, "data");
            var wsDir = Path.Combine(tempRoot, "ws");
            var generalDir = Path.Combine(tempRoot, "general");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(generalDir);
            var paths = new ForgeAppPaths(dataDir, wsDir, generalDir, Path.Combine(dataDir, "settings.json"));

            var at = new DateTimeOffset(2027, 1, 2, 3, 4, 5, TimeSpan.Zero);
            var replayRows = ForgeTranscriptMapper.MapMessages(
            [
                new StoredMessage(1, ChatMessage.User("task"), null, at),
                new StoredMessage(
                    2,
                    new ChatMessage(
                        MessageRole.Assistant,
                        [new ToolCallBlock("c1", AskUserTool.Name, """{"questions":[{"header":"Seq","question":"Which seq?","options":[{"label":"2","description":"assistant message seq 2"}]}]}""")]),
                    null,
                    at.AddSeconds(1)),
                new StoredMessage(
                    3,
                    new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", "answered")]),
                    null,
                    at.AddSeconds(2)),
            ]);
            var replayed = Assert.Single(replayRows, static row => row.Kind == ForgeTranscriptRowKind.QuestionCard);
            Assert.Equal(2, replayed.Seq);

            using var app = new ForgeWorkbenchPrototypeApp(paths.UserDataDirectory, paths.WorkspaceDirectory);
            using var host = new HeadlessHost(app, new HeadlessOptions { Render = false });
            var (queuedSeq, standaloneSeq) = app.RunQuestionCardSeqParityForTest(replayed.Seq, "seq-check");

            Assert.Equal(replayed.Seq, queuedSeq);
            Assert.Equal(replayed.Seq, standaloneSeq);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    private sealed class CapturingQuestionHandler(Func<UserQuestionRequest, UserQuestionResponse> handle) : IUserQuestionHandler
    {
        public ValueTask<UserQuestionResponse> AskAsync(UserQuestionRequest request, CancellationToken ct) =>
            ValueTask.FromResult(handle(request));
    }
}
