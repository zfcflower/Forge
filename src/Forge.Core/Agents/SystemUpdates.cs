using Forge.Abstractions;

namespace Forge.Core.Agents;

internal static class SystemUpdates
{
    internal const string DynamicContextSource = SystemUpdateSources.DynamicContext;

    internal const string DynamicContextWithdrawnSource = SystemUpdateSources.DynamicContextWithdrawn;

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

    internal static string Text(ChatMessage message) => ChatMessage.FlattenText(message);

    private static ChatMessage Message(string text, string source) => ChatMessage.SystemUpdate(text, source);
}
