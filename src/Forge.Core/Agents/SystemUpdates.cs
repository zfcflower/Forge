using System.Text;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// Chronological harness updates persisted in the session as system-role messages, the way OpenCode's
/// <c>SessionMessage.System</c> entries live in history. They are ordinary history rows: stored, replayed, counted by the
/// context estimate and lowered by each provider (native system/developer message where supported, wrapped
/// <c>&lt;system-update&gt;</c> user text otherwise). The <see cref="ChatMessage.Source"/> tells the loop which update a
/// row represents (including a withdrawal) without leaking into what the model reads.
/// </summary>
internal static class SystemUpdates
{
    internal const string DynamicContextSource = "dynamic-context";

    internal const string DynamicContextWithdrawnSource = "dynamic-context-withdrawn";

    /// <summary>The update appended when a previously non-empty dynamic context becomes empty.</summary>
    internal const string WithdrawnText = "The earlier harness context update no longer applies.";

    public static ChatMessage DynamicContext(string text) => Message(text, DynamicContextSource);

    public static ChatMessage DynamicContextWithdrawn() => Message(WithdrawnText, DynamicContextWithdrawnSource);

    /// <summary>
    /// The dynamic-context state a stored message represents: null when it is not a dynamic-context update, the empty
    /// string when it withdraws the previous update, otherwise the current text.
    /// </summary>
    public static string? DynamicContextState(ChatMessage message)
    {
        if (message.Role != MessageRole.System)
        {
            return null;
        }

        if (string.Equals(message.Source, DynamicContextWithdrawnSource, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        return string.Equals(message.Source, DynamicContextSource, StringComparison.Ordinal) ? Text(message) : null;
    }

    internal static string Text(ChatMessage message)
    {
        if (message.Content is [TextBlock single])
        {
            return single.Text;
        }

        StringBuilder? builder = null;
        foreach (var block in message.Content)
        {
            if (block is not TextBlock text || text.Text.Length == 0)
            {
                continue;
            }

            if (builder is null)
            {
                builder = new StringBuilder(text.Text.Length * message.Content.Count);
            }
            else
            {
                builder.Append('\n');
            }

            builder.Append(text.Text);
        }

        return builder?.ToString() ?? string.Empty;
    }

    private static ChatMessage Message(string text, string source) => ChatMessage.SystemUpdate(text, source);
}
