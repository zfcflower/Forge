using Forge.Abstractions;

namespace Forge.App.Services;

/// <summary>
/// Reads the text blocks of a session's assistant messages: what the artifacts panel matches artifact paths against and what
/// the session-removal cleanup uses to tell which <c>.forge/context</c> files a removed session produced. One read path, so
/// "named in a reply" means the same thing in both places.
/// </summary>
internal static class SessionReplyTexts
{
    /// <summary>The non-empty assistant text blocks of <paramref name="sessionId"/>, in stored order.</summary>
    public static async Task<IReadOnlyList<string>> ReadAsync(ISessionStore store, string sessionId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        var texts = new List<string>();
        await foreach (var stored in store.ReadAsync(sessionId, 1, null, ct).ConfigureAwait(false))
        {
            if (stored.Message.Role != MessageRole.Assistant)
            {
                continue;
            }

            foreach (var block in stored.Message.Content)
            {
                if (block is TextBlock text && text.Text.Length > 0)
                {
                    texts.Add(text.Text);
                }
            }
        }

        return texts;
    }
}
