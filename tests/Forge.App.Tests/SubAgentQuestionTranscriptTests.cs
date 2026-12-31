using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.UI.Controls;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

public sealed class SubAgentQuestionTranscriptTests
{
    [Fact]
    public void Only_root_ask_user_question_maps_to_a_question_card()
    {
        var at = new DateTimeOffset(2027, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var messages = new List<StoredMessage>
        {
            new(1, ChatMessage.User("task"), null, at),
            new(
                2,
                new ChatMessage(
                    MessageRole.Assistant,
                    [new ToolCallBlock("c1", AskUserTool.Name, """{"questions":[{"header":"Route","question":"Which path?","options":[{"label":"A","description":"first"},{"label":"B","description":"second"}]}]}""")]),
                null,
                at.AddSeconds(1)),
            new(
                3,
                new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", "answered")]),
                null,
                at.AddSeconds(2)),
        };

        var rootRows = ForgeTranscriptMapper.MapMessages(messages);
        var rootQuestion = Assert.Single(rootRows, static row => row.Kind == ForgeTranscriptRowKind.QuestionCard);
        Assert.NotNull(rootQuestion.Question);
        Assert.Equal(2, rootQuestion.Seq);
        Assert.DoesNotContain(rootRows, static row => row.Kind == ForgeTranscriptRowKind.TurnProcess);

        var subAgentRows = ForgeTranscriptMapper.MapMessages(messages, subAgent: true);
        Assert.DoesNotContain(subAgentRows, static row => row.Kind == ForgeTranscriptRowKind.QuestionCard || row.Question is not null);
        var process = Assert.Single(subAgentRows, static row => row.Kind == ForgeTranscriptRowKind.TurnProcess);
        Assert.Single(process.Steps!, static item => item.Title == AskUserTool.Name);
    }
}
