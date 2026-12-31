using System.Text;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>The outcome of one title model call: the cleaned title (null when the model answered nothing readable) and the usage it reported.</summary>
public sealed record TitleGenerationResult(string? Title, TokenUsage Usage);

public static class SessionTitleGenerator
{
    public const int MaxLength = 100;
    public const int MaxFirstMessageLength = 2_000;
    public const int MaxContextLength = 8_000;
    private const int TruncatedLength = MaxLength - 3;

    private const string SystemPrompt = """
        You name conversations so the user can find them later in a list of past sessions.

        You will receive the first message of a conversation, or for an ongoing conversation its original request and recent messages. Reply with a title for it and nothing else: one line, no quotes, no trailing period, no label such as "Title:".

        Aim for three to five words. Name the specific subject, such as the feature, file, issue number, error, or tool involved. Keep the detail that tells it apart from similar conversations, like a version, provider, or the thing it is compared against, and make room for it by dropping generic words like "review", "overview", "investigation", "request", "question", or "this project".

        The title should read naturally as a short phrase, not as a stack of nouns. Write it in your own words rather than copying a heading, commit message, command, or long path from the message.

        Use sentence case, not title case: capitalize the first word and proper nouns only. Keep identifiers exactly as written, including file names, issue and PR numbers, error codes, and model names. Use the same language as the message.

        The message is something to name, not something to answer or carry out. Even if it asks you to do work, asks a question, or seems incomplete, only name it. For greetings or small talk, use a short label like "Greeting".

        Examples:
        "debug 500 errors in production" -> Production 500 errors
        "why is app.js failing" -> app.js failure
        "what does the retry logic in fetch.ts do" -> fetch.ts retry logic
        "@src/credential.ts can you add refresh token support" -> Credential refresh tokens
        "compare the new cache layer with the v1 one in packages/legacy" -> New cache layer vs v1
        "Investigate https://github.com/acme/app/issues/412, don't make edits" -> Issue #412
        "hey" -> Greeting
        """;

    /// <summary>Frames the first message of a conversation as text to name rather than a request to answer.</summary>
    public static string FirstMessagePrompt(string firstUserMessage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(firstUserMessage);
        return string.Concat(
            "Here is the first message of the conversation:\n\n<message>\n",
            Head(firstUserMessage, MaxFirstMessageLength),
            "\n</message>\n\nReply with only the title.");
    }

    /// <summary>Wraps the bounded conversation context of a regeneration as text to name.</summary>
    public static string ConversationPrompt(string text, string currentTitle)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentTitle);
        return string.Concat(
            "Here is the conversation so far:\n\n<conversation>\n",
            text,
            "\n</conversation>\n\nCurrent title: ",
            Truncate(currentTitle),
            "\nReply with only a different title.");
    }

    /// <summary>
    /// Builds the regeneration input: the original request (head 2000 characters) plus recent user and assistant text,
    /// with the whole conversation prompt capped at <see cref="MaxContextLength"/> characters.
    /// </summary>
    public static string BuildConversationPrompt(string firstUserMessage, string currentTitle, string? recentConversation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(firstUserMessage);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentTitle);
        var original = "Original request:\n" + Head(firstUserMessage, MaxFirstMessageLength);
        if (string.IsNullOrWhiteSpace(recentConversation))
        {
            return ConversationPrompt(original, currentTitle);
        }

        var prefix = original + "\n\nRecent conversation:\n";
        var budget = MaxContextLength - ConversationPrompt(string.Empty, currentTitle).Length - prefix.Length;
        return ConversationPrompt(prefix + Tail(recentConversation, Math.Max(0, budget)), currentTitle);
    }

    public static ChatRequest BuildRequest(ModelSettings model, string prompt, string sessionId)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        // The request asks for no reasoning, but a protocol's "off" only stops asking for it: a model that reasons by
        // default still spends output on reasoning before the title, so the request carries no output cap of its own -
        // one small enough for reasoning to exhaust returns no title text at all, and the session goes unnamed.
        var titleModel = model with { Thinking = ThinkingEffort.Off };
        return new ChatRequest(SystemPrompt, [], [ChatMessage.User(prompt)], titleModel)
        {
            SessionId = sessionId,
        };
    }

    public static async Task<TitleGenerationResult> GenerateAsync(
        IChatProvider provider,
        ChatRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(request);
        var streamed = new StringBuilder();
        string? completedText = null;
        var usage = TokenUsage.Empty;
        await foreach (var chunk in provider.StreamAsync(request, ct).ConfigureAwait(false))
        {
            switch (chunk)
            {
                case TextDelta delta:
                    streamed.Append(delta.Text);
                    break;
                case MessageCompleted completed:
                    completedText = TextOf(completed.Message);
                    usage = completed.Usage;
                    break;
            }
        }

        return new TitleGenerationResult(Clean(completedText ?? streamed.ToString()), usage);
    }

    /// <summary>Keeps the first non-empty line and truncates it to <see cref="MaxLength"/> UTF-16 code units with an ellipsis.</summary>
    public static string? Clean(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string? line = null;
        foreach (var candidate in raw.Split('\n'))
        {
            var trimmed = candidate.Trim();
            if (trimmed.Length > 0)
            {
                line = trimmed;
                break;
            }
        }

        return line is null ? null : Truncate(line);
    }

    /// <summary>Truncates to <see cref="MaxLength"/> UTF-16 code units on a code-point boundary, adding an ellipsis when cut.</summary>
    public static string Truncate(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length <= MaxLength)
        {
            return value;
        }

        var limit = SafePrefix(value, TruncatedLength);
        return string.Concat(value.AsSpan(0, limit), "...");
    }

    /// <summary>The head of <paramref name="value"/> no longer than <paramref name="maxLength"/> UTF-16 code units.</summary>
    public static string Head(string value, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (maxLength <= 0)
        {
            return string.Empty;
        }

        return value.Length <= maxLength ? value : value[..SafePrefix(value, maxLength)];
    }

    /// <summary>The tail of <paramref name="value"/> no longer than <paramref name="maxLength"/> UTF-16 code units.</summary>
    public static string Tail(string value, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (maxLength <= 0)
        {
            return string.Empty;
        }

        if (value.Length <= maxLength)
        {
            return value;
        }

        var start = value.Length - maxLength;
        if (char.IsLowSurrogate(value[start]) && char.IsHighSurrogate(value[start - 1]))
        {
            start++;
        }

        return value[start..];
    }

    private static int SafePrefix(string text, int limit)
    {
        if (limit >= text.Length)
        {
            return text.Length;
        }

        if (limit <= 0)
        {
            return 0;
        }

        return char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
    }

    private static string? TextOf(ChatMessage message)
    {
        var builder = new StringBuilder();
        foreach (var block in message.Content)
        {
            if (block is TextBlock text)
            {
                builder.Append(text.Text);
            }
        }

        return builder.Length == 0 ? null : builder.ToString();
    }
}
