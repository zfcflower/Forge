using System.Globalization;
using System.Text;
using CushtyUI;
using Forge.App.Models;
using Forge.App.UI.Controls;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    /// <summary>
    /// A transcript of <paramref name="shortRows"/> short prompts ending in an answer taller than the transcript
    /// view: the shape a chat is in when its newest message is longer than a screen.
    /// </summary>
    internal void SeedTallLastAnswerForScrollTest(int shortRows, int paragraphs)
    {
        ClearTranscriptForTest();
        for (var i = 0; i < shortRows; i++)
        {
            _transcriptItems.Add(new ForgeTranscriptItem
            {
                Id = "scroll_verify_prompt_" + i.ToString(CultureInfo.InvariantCulture),
                Kind = ForgeTranscriptRowKind.UserMessage,
                AuthorLabel = ForgeTranscriptLocalization.UserAuthor,
                HasRailBelow = true,
                Text = "第 " + i.ToString(CultureInfo.InvariantCulture) + " 条短提问",
            });
        }

        _transcriptRows.Reset(_transcriptItems.Count);
        AppendTallAnswerRowForScrollTest(paragraphs);
    }

    /// <summary>Appends one more answer taller than the transcript view, as a reply that grew past the screen.</summary>
    internal void AppendTallAnswerRowForScrollTest(int paragraphs)
    {
        var text = new StringBuilder();
        for (var i = 0; i < paragraphs; i++)
        {
            text.Append("第 ").Append(i.ToString(CultureInfo.InvariantCulture))
                .Append(" 段：这一段回答比转录区的一屏还高，用来检验视图停在哪里。")
                .Append("\n\n");
        }

        _transcriptItems.Add(new ForgeTranscriptItem
        {
            Id = "scroll_verify_answer_" + _transcriptItems.Count.ToString(CultureInfo.InvariantCulture),
            Kind = ForgeTranscriptRowKind.AssistantResponse,
            AuthorLabel = "Forge",
            HasRailAbove = true,
            Text = text.ToString(),
        });
        _transcriptRows.Add(1);
        Invalidate();
    }

    /// <summary>
    /// Grows the newest answer in place, as a streamed reply does: the row keeps its place in the list and only its
    /// height changes.
    /// </summary>
    internal void GrowLastAnswerRowForScrollTest(int paragraphs)
    {
        if (_transcriptItems.Count == 0 || _transcriptItems[^1] is not { } row)
        {
            return;
        }

        var text = new StringBuilder(row.Text);
        for (var i = 0; i < paragraphs; i++)
        {
            text.Append("第 ").Append(i.ToString(CultureInfo.InvariantCulture))
                .Append(" 段：流式追加的输出，同样是这条长回答的一部分。")
                .Append("\n\n");
        }

        var raw = text.ToString();
        var previousDoc = row.MarkdownDoc;
        row.Text = raw;
        row.IsStreaming = true;
        row.MarkdownDoc = ForgeMarkdownImages.Parse(raw, previousDoc, streaming: true);
        ForgeMarkdownPaths.Linkify(row.MarkdownDoc, TranscriptWorkspaceRoot, previousDoc);
        Invalidate();
    }
}
