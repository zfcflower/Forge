using CushtyUI.Hosting;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.App.UI.Prototype;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

public sealed class AskUserQuestionCardTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Live_ask_user_question_draws_one_answered_card_and_no_stage(bool requestFirst)
    {
        var tempRoot = TempDirectories.Create("forge-ask-card-");
        try
        {
            var paths = CreatePaths(tempRoot);
            using var app = new ForgeWorkbenchPrototypeApp(paths.UserDataDirectory, paths.WorkspaceDirectory);
            using var host = new HeadlessHost(app, new HeadlessOptions { Render = false });
            var result = app.RunLiveAskQuestionForTest(requestFirst);

            Assert.True(
                result.Cards == 1 && result.AskStages == 0 && result.AskSteps == 0 && result.AskSegments == 0,
                $"Expected one question card and no ask stage, step or timing block [cards={result.Cards}; askStages={result.AskStages}; askSteps={result.AskSteps}; askSegments={result.AskSegments}; requestFirst={requestFirst}]");
            Assert.Equal(102, result.CardSeq);
            Assert.Equal(ForgeQuestionState.Answered, result.CardState);
            Assert.Equal("\"Which option?\"=\"A\".", result.AnswerSummary);
            Assert.Equal(1, result.ThinkingSteps);
            Assert.Equal(1, result.TurnSteps);
            Assert.Equal(1, result.TurnStages);
            Assert.Equal(1, result.TurnTools);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    [Fact]
    public void Replayed_ask_user_question_keeps_only_its_question_card_even_with_recorded_steps()
    {
        var at = new DateTimeOffset(2027, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var args = """{"questions":[{"header":"Interaction","question":"Which option?","options":[{"label":"A","description":"first"},{"label":"B","description":"second"}]}]}""";
        var messages = new List<StoredMessage>
        {
            new(1, ChatMessage.User("ask prompt"), null, at),
            new(
                2,
                new ChatMessage(
                    MessageRole.Assistant,
                    [new ThinkingBlock("weigh the options"), new ToolCallBlock("call_ask_replay", AskUserTool.Name, args)]),
                null,
                at.AddSeconds(1)),
            new(
                3,
                new ChatMessage(
                    MessageRole.Tool,
                    [new ToolResultBlock("call_ask_replay", "User has answered your questions: \"Which option?\"=\"A\". You can now continue with the user's answers in mind.")]),
                null,
                at.AddSeconds(2)),
        };
        var recordedSteps = new List<TurnStepRecord>
        {
            new(TurnStepKind.Thinking, string.Empty, string.Empty, 0, 100, TurnStepStatus.Ok, 1),
            new(TurnStepKind.Tool, AskUserTool.Name, "call_ask_replay", 100, 100, TurnStepStatus.Ok, 2),
        };
        var metrics = new List<TurnMetric>
        {
            new(
                "ask-replay-session",
                1,
                at,
                at.AddSeconds(2),
                TurnMetricStatus.Completed,
                Provider: "openai",
                Model: "gpt-5.4",
                InputTokens: 100,
                OutputTokens: 20,
                ToolCalls: 1,
                StreamElapsed: TimeSpan.FromSeconds(1),
                LastSeq: 3,
                StepsJson: TurnStepsJson.Encode(recordedSteps)),
        };

        var rows = ForgeTranscriptMapper.MapMessages(messages, turnMetrics: metrics);

        var card = Assert.Single(rows, static row => row.Kind == ForgeTranscriptRowKind.QuestionCard);
        Assert.Equal(2, card.Seq);
        Assert.Equal(ForgeQuestionState.Answered, card.Question?.State);

        var stage = Assert.Single(rows, static row => row.Kind == ForgeTranscriptRowKind.TurnProcess);
        var step = Assert.Single(stage.Steps!);
        Assert.Equal(ForgeStepFamily.Thinking, step.Family);
        Assert.Equal(ForgeStepFamily.Thinking, Assert.Single(stage.Segments!).Family);
    }

    private static ForgeAppPaths CreatePaths(string tempRoot)
    {
        var dataDir = Path.Combine(tempRoot, "data");
        var wsDir = Path.Combine(tempRoot, "ws");
        var generalDir = Path.Combine(tempRoot, "general");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(generalDir);
        return new ForgeAppPaths(dataDir, wsDir, generalDir, Path.Combine(dataDir, "settings.json"));
    }
}
