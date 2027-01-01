using System.Text;

namespace Forge.Abstractions;

/// <summary>Where a mention token sits in the user's typed text: its range and the token itself (for example <c>@worker</c>).</summary>
public sealed record PromptMention(int Start, int End, string Text);

/// <summary>One session addressed by a <see cref="SessionMentionBlock"/>: the target's id, display name and <c>@</c> token.</summary>
public sealed record SessionMentionRef(string SessionId, string Name, string Token, PromptMention? Mention = null);

public sealed record FileMentionBlock(string Name, string Mime, string DataBase64, string? SourcePath = null) : ContentBlock
{
    public string? Description { get; init; }

    public PromptMention? Mention { get; init; }

    /// <summary>When set, the bytes live in the media store and <see cref="DataBase64"/> is empty; history keeps only this reference.</summary>
    public MediaRef? Media { get; init; }

    /// <summary>The base64 length of the payload, from the inline data or the external reference's decoded size.</summary>
    public long EncodedLength => Media is { } media ? media.EncodedLength : DataBase64.Length;
}

/// <summary>An agent mentioned with <c>@</c>; the <c>@name</c> text in the user's <see cref="TextBlock"/> is what reaches the model.</summary>
public sealed record AgentMentionBlock(string Name) : ContentBlock
{
    public PromptMention? Mention { get; init; }
}

/// <summary>A skill mentioned with <c>@</c>; its body is projected to the model as text.</summary>
public sealed record SkillMentionBlock(string Id, string Name, string Text) : ContentBlock
{
    public PromptMention? Mention { get; init; }
}

/// <summary>The sessions a user message mentions with <c>@</c>; rendered for the model as the delivery rule plus address lines.</summary>
public sealed record SessionMentionBlock(IReadOnlyList<SessionMentionRef> Mentions) : ContentBlock;

/// <summary>
/// The one definition of prompt mentions: the stored structured blocks, the user-content ordering shared by the composer
/// and the inbox, and the projection from stored blocks to what a model reads.
/// </summary>
public static class PromptMentions
{
    /// <summary>The exact per-message rule that precedes the mentioned sessions in the model-visible projection.</summary>
    public const string SessionRule =
        "仅本条消息：对每个下列会话调用 message_session，target 用其 session id，message 用去掉了对应 @ 地址后你理解的完整用户要求（可整理措辞，不得漏意或改意，不带 @ 地址或本段规则）；不要在本会话替目标执行；投递后只用一行回复每个 dispatch 号和状态，然后结束。";

    /// <summary>
    /// Builds one user message's stored block sequence: skill blocks, session blocks, the typed text (when non-empty), file
    /// mention blocks, agent blocks, then the ordinary attachments. Order inside each group is preserved.
    /// </summary>
    public static IReadOnlyList<ContentBlock> BuildUserContent(
        string text,
        IReadOnlyList<ContentBlock> attachments,
        IReadOnlyList<ContentBlock> mentionBlocks)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(attachments);
        ArgumentNullException.ThrowIfNull(mentionBlocks);
        List<ContentBlock>? skills = null;
        List<ContentBlock>? sessions = null;
        List<ContentBlock>? files = null;
        List<ContentBlock>? agents = null;
        foreach (var block in mentionBlocks)
        {
            switch (block)
            {
                case SkillMentionBlock:
                    (skills ??= []).Add(block);
                    break;
                case SessionMentionBlock:
                    (sessions ??= []).Add(block);
                    break;
                case FileMentionBlock:
                    (files ??= []).Add(block);
                    break;
                case AgentMentionBlock:
                    (agents ??= []).Add(block);
                    break;
                default:
                    throw new ArgumentException(
                        $"A mention block must be a file, agent, skill or session mention, not {block?.GetType().Name ?? "null"}.",
                        nameof(mentionBlocks));
            }
        }

        var content = new List<ContentBlock>(
            (skills?.Count ?? 0) + (sessions?.Count ?? 0) + (files?.Count ?? 0) + (agents?.Count ?? 0) + attachments.Count + 1);
        if (skills is not null)
        {
            content.AddRange(skills);
        }

        if (sessions is not null)
        {
            content.AddRange(sessions);
        }

        if (text.Length > 0)
        {
            content.Add(new TextBlock(text));
        }

        if (files is not null)
        {
            content.AddRange(files);
        }

        if (agents is not null)
        {
            content.AddRange(agents);
        }

        content.AddRange(attachments);
        return content;
    }

    /// <summary>Renders a session mention block as the rule line followed by one <c>@name = sessionId</c> line per target.</summary>
    public static string RenderSessionMentions(SessionMentionBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        var builder = new StringBuilder(160 + block.Mentions.Count * 32);
        builder.Append("<session-mentions>\n").Append(SessionRule);
        foreach (var mention in block.Mentions)
        {
            builder.Append('\n').Append(mention.Token).Append(" = ").Append(mention.SessionId);
        }

        return builder.Append("\n</session-mentions>").ToString();
    }

    /// <summary>
    /// Projects stored blocks to the model-visible blocks. Skill, session and file mentions expand in place, agent mentions
    /// disappear (their <c>@name</c> stays in the typed text), and every other block passes through unchanged. A list with
    /// no mention blocks is returned as-is, so expanding an already expanded message is a no-op.
    /// </summary>
    public static IReadOnlyList<ContentBlock> ExpandForModel(IReadOnlyList<ContentBlock> blocks)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        List<ContentBlock>? expanded = null;
        for (var index = 0; index < blocks.Count; index++)
        {
            var block = blocks[index];
            if (block is not (SkillMentionBlock or SessionMentionBlock or FileMentionBlock or AgentMentionBlock))
            {
                expanded?.Add(block);
                continue;
            }

            if (expanded is null)
            {
                expanded = new List<ContentBlock>(blocks.Count + 1);
                for (var prefix = 0; prefix < index; prefix++)
                {
                    expanded.Add(blocks[prefix]);
                }
            }

            switch (block)
            {
                case SkillMentionBlock skill:
                    // A repeated skill mention keeps its attachment metadata but carries no body; only the first emits text.
                    if (skill.Text.Length > 0)
                    {
                        expanded.Add(new TextBlock(skill.Text));
                    }

                    break;
                case SessionMentionBlock session:
                    expanded.Add(new TextBlock(RenderSessionMentions(session)));
                    break;
                case FileMentionBlock file:
                    AppendFileMention(expanded, file);
                    break;
                case AgentMentionBlock:
                    break;
            }
        }

        return expanded ?? blocks;
    }

    /// <summary>Expands one stored message for the model without mutating it; an already expanded message is returned as-is.</summary>
    public static ChatMessage ExpandMessage(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var content = ExpandForModel(message.Content);
        return ReferenceEquals(content, message.Content) ? message : message with { Content = content };
    }

    private static void AppendFileMention(List<ContentBlock> content, FileMentionBlock file)
    {
        var isDirectory = string.Equals(file.Mime, "application/x-directory", StringComparison.OrdinalIgnoreCase);
        if (isDirectory || string.Equals(file.Mime, "text/plain", StringComparison.OrdinalIgnoreCase))
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(file.DataBase64));
            var builder = new StringBuilder(text.Length + file.Name.Length + (file.Description?.Length ?? 0) + 32);
            builder.Append(isDirectory ? "Attached directory: " : "Attached file: ")
                .Append(isDirectory ? file.SourcePath ?? file.Name : file.Name);
            if (file.Description is { Length: > 0 } description)
            {
                builder.Append("\nDescription: ").Append(description);
            }

            content.Add(new TextBlock(builder.Append("\n\n").Append(text).ToString()));
            return;
        }

        content.Add(new TextBlock("Attached file: " + file.Name));
        if (file.Mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            content.Add(new ImageBlock(file.Mime, file.DataBase64) { Name = file.Name, Media = file.Media });
        }
        else
        {
            content.Add(new FileBlock(file.Mime, file.DataBase64, file.Name) { Media = file.Media });
        }
    }
}
