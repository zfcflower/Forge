using Forge.Abstractions;
using Forge.Core.Agents;

namespace Forge.App.Tests;

/// <summary>
/// Reading what a scripted provider was actually sent. A run appends its own dynamic line (the naming nudge, the clock) as a
/// trailing user message, so a task is not necessarily the last user text - a script that keys on the last one answers the
/// child with the parent's script and ends the child before it ever runs (the regression that made every background-spawn case
/// read "completed" for a child that was still gated).
/// </summary>
internal static class TestRequests
{
    /// <summary>The text of every user message, in order: what a script may match a task against.</summary>
    public static IEnumerable<string> UserTexts(ChatRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        foreach (var message in request.Messages)
        {
            if (message.Role != MessageRole.User)
            {
                continue;
            }

            foreach (var block in message.Content)
            {
                if (block is TextBlock text)
                {
                    yield return text.Text;
                }
            }
        }
    }

    /// <summary>
    /// Whether any user message carries <paramref name="marker"/> - a task marker, not the last message: the trailing dynamic
    /// line means the task may sit one message earlier.
    /// </summary>
    public static bool Carries(ChatRequest request, string marker)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(marker);
        return UserTexts(request).Any(text => text.Contains(marker, StringComparison.Ordinal));
    }

    /// <summary>The last user message's first text, or empty: for a request whose shape is known to end with it.</summary>
    public static string LastUserText(ChatRequest request) => UserTexts(request).LastOrDefault() ?? string.Empty;
}

/// <summary>
/// The one sink for runs whose events a case does not read. Stateless, so one instance serves every test; a case that needs the
/// events uses its own recording sink.
/// </summary>
internal sealed class NoOpAgentEventSink : IAgentEventSink
{
    public static NoOpAgentEventSink Instance { get; } = new();

    public void Emit(AgentEvent value)
    {
    }
}
