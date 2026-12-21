using System.Text;
using Forge.Abstractions;
using Forge.Core.Storage;

namespace Forge.Core.Agents;

/// <summary>
/// One user message handed to a running turn (<see cref="AgentInstance.Interject(IReadOnlyList{ContentBlock})"/>): typed text
/// and attachments, in the order the user composed them. <see cref="Text"/> is the typed part only (inlined text files are
/// attachments), which is what <see cref="AgentInterjected"/> reports and the UI shows.
/// </summary>
public sealed class Interjection
{
    internal Interjection(
        IReadOnlyList<ContentBlock> content,
        string? fromSessionId,
        MessageKind kind = MessageKind.Standard,
        string? source = null,
        string? description = null)
    {
        Content = content;
        Text = TypedText(content);
        Attachments = AttachmentsOf(content);
        FromSessionId = fromSessionId;
        Kind = kind;
        Source = source;
        Description = description;
    }

    /// <summary>The message kind the interjection is stored as; synthetic receipts keep their harness origin in history.</summary>
    public MessageKind Kind { get; }

    /// <summary>The synthetic message's source (for example <c>background</c>, <c>subagent</c> or <c>session</c>).</summary>
    public string? Source { get; }

    /// <summary>The synthetic message's short label, shown instead of the full text where supported.</summary>
    public string? Description { get; }

    /// <summary>The block sequence as it is persisted when this interjection reaches the model.</summary>
    internal ChatMessage ToMessage() =>
        new(MessageRole.User, Content)
        {
            Kind = Kind,
            Source = Source,
            Description = Description,
        };

    /// <summary>The blocks of the message: text, images, files and the four mention block kinds.</summary>
    public IReadOnlyList<ContentBlock> Content { get; }

    /// <summary>
    /// The session whose receipt this message is, or null for a message the user typed and for a spawned child's report. A turn
    /// that took one records the source and refuses to deliver straight back to it (see <c>AgentInstance.AnsweredSessionIds</c>).
    /// </summary>
    public string? FromSessionId { get; }

    /// <summary>The typed text (text blocks that are not attached files, joined by a blank line); empty for attachments only.</summary>
    public string Text { get; }

    /// <summary>
    /// The attachments (images, files, inlined text files) in their order, the same block instances as in
    /// <see cref="Content"/>; empty for a text-only message. <see cref="AgentInterjected"/> reports this list.
    /// </summary>
    public IReadOnlyList<ContentBlock> Attachments { get; }

    private static ContentBlock[] AttachmentsOf(IReadOnlyList<ContentBlock> content)
    {
        var count = 0;
        foreach (var block in content)
        {
            if (IsAttachment(block))
            {
                count++;
            }
        }

        if (count == 0)
        {
            return [];
        }

        var attachments = new ContentBlock[count];
        var index = 0;
        foreach (var block in content)
        {
            if (IsAttachment(block))
            {
                attachments[index++] = block;
            }
        }

        return attachments;
    }

    internal static Interjection Create(
        IReadOnlyList<ContentBlock> content,
        string? fromSessionId = null,
        MessageKind kind = MessageKind.Standard,
        string? source = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        var copy = new ContentBlock[content.Count];
        var meaningful = false;
        for (var i = 0; i < copy.Length; i++)
        {
            var block = content[i];
            switch (block)
            {
                case TextBlock text:
                    meaningful |= !string.IsNullOrWhiteSpace(text.Text);
                    break;
                case ImageBlock or FileBlock or FileMentionBlock or SkillMentionBlock or SessionMentionBlock:
                    meaningful = true;
                    break;
                case AgentMentionBlock:
                    // The @name itself lives in the typed text; an agent block alone has nothing the model would read.
                    break;
                default:
                    throw new ArgumentException(
                        $"An interjection carries text, images, files and mentions only, not {block?.GetType().Name ?? "null"}.",
                        nameof(content));
            }

            copy[i] = block;
        }

        if (!meaningful)
        {
            throw new ArgumentException("An interjection needs text or at least one attachment.", nameof(content));
        }

        return new Interjection(copy, fromSessionId, kind, source, description);
    }

    /// <summary>One persisted user message plus the range of pending interjections it represents.</summary>
    internal readonly record struct MessageGroup(ChatMessage Message, int Start, int Count);

    /// <summary>
    /// Groups the pending interjections into the messages persisted at one tool-batch boundary, in arrival order: consecutive
    /// user-typed interjections merge into one user message as before, while a synthetic harness message (a background receipt
    /// or a sub-agent report) stays a separate typed message with its own kind, source and label. Each group names its source
    /// range so a failed store write can put exactly the unpersisted interjections back.
    /// </summary>
    internal static IReadOnlyList<MessageGroup> ToMessageGroups(IReadOnlyList<Interjection> taken)
    {
        ArgumentNullException.ThrowIfNull(taken);
        List<MessageGroup>? groups = null;
        var index = 0;
        while (index < taken.Count)
        {
            if (taken[index].Kind != MessageKind.Standard)
            {
                (groups ??= []).Add(new MessageGroup(taken[index].ToMessage(), index, 1));
                index++;
                continue;
            }

            var end = index + 1;
            while (end < taken.Count && taken[end].Kind == MessageKind.Standard)
            {
                end++;
            }

            (groups ??= []).Add(new MessageGroup(MergeStandard(taken, index, end), index, end - index));
            index = end;
        }

        return groups ?? [];
    }

    private static ChatMessage MergeStandard(IReadOnlyList<Interjection> taken, int start, int end)
    {
        var text = new StringBuilder();
        List<ContentBlock>? mentions = null;
        List<ContentBlock>? attachments = null;
        for (var index = start; index < end; index++)
        {
            var interjection = taken[index];
            if (interjection.Text.Length > 0)
            {
                if (text.Length > 0)
                {
                    text.Append("\n\n");
                }

                text.Append(interjection.Text);
            }

            foreach (var block in interjection.Content)
            {
                if (block is SkillMentionBlock or SessionMentionBlock or FileMentionBlock or AgentMentionBlock)
                {
                    (mentions ??= []).Add(block);
                }
            }

            if (interjection.Attachments.Count > 0)
            {
                (attachments ??= []).AddRange(interjection.Attachments);
            }
        }

        return new ChatMessage(
            MessageRole.User,
            PromptMentions.BuildUserContent(text.ToString(), attachments ?? [], mentions ?? []));
    }

    private static bool IsAttachment(ContentBlock block) =>
        block is ImageBlock or FileBlock || TextAttachment.IsAttachment(block);

    private static string TypedText(IReadOnlyList<ContentBlock> content)
    {
        string? single = null;
        StringBuilder? builder = null;
        foreach (var block in content)
        {
            if (block is not TextBlock text || string.IsNullOrWhiteSpace(text.Text) || TextAttachment.IsAttachment(text))
            {
                continue;
            }

            if (single is null && builder is null)
            {
                single = text.Text;
                continue;
            }

            builder ??= new StringBuilder(single);
            single = null;
            builder.Append("\n\n").Append(text.Text);
        }

        return builder?.ToString() ?? single ?? string.Empty;
    }
}
