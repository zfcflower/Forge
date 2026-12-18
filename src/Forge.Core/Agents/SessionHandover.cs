using System.Text;
using Forge.Abstractions;
using Forge.Core.Storage;

namespace Forge.Core.Agents;

/// <summary>The handover summary could not be produced: the provider failed or answered with nothing.</summary>
public sealed class HandoverSummaryException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Handover summary (context mode "summary", section 8.1): one model call that turns the old session's context and a
/// description of its uncommitted changes into the text of the first, persisted user message of the new session.
/// It has its own prompt; the compactor's <see cref="SummaryCompactor.SummarizerPrompt"/> serves a different reader.
/// </summary>
public static class HandoverSummary
{
    public const string Prompt =
        """
        Write the handover note so a fresh coding-agent session can continue this work without seeing the prior conversation.

        Output exactly these Markdown sections in order:
        ## Goal
        The user's task and constraints as stated.
        ## Done
        Completed work: touched files/symbols, decisions made and why, facts verified by tool output.
        ## Uncommitted changes
        What the working-tree report shows and why; write "None." if clean.
        ## Open items
        Unresolved questions, failing or unrun checks, remaining plan steps, known risks.
        ## Next steps
        Concrete first actions to take, in order.

        Use only facts from the conversation and working-tree report. Preserve exact paths, symbols, commands, and error messages. No preamble; under 500 words.
        """;

    /// <summary>Opening line of the persisted message, so the model can tell the note from a user request.</summary>
    public const string MessageHeading = "Handover summary from the previous session (its conversation is not in this context):";

    private const int MaxMessageChars = 6_000;
    private const int MaxTranscriptChars = 400_000;

    /// <summary>
    /// Generates the summary with <paramref name="provider"/> / <paramref name="model"/> (thinking off) and returns the
    /// complete text of the user message to persist. Cancellation surfaces as <see cref="OperationCanceledException"/>;
    /// every other failure, and an empty answer, as <see cref="HandoverSummaryException"/>.
    /// </summary>
    /// <param name="history">The old session's context, oldest first; when it is too long the most recent part is kept.</param>
    /// <param name="uncommittedChanges">Description of the working tree (for example <c>git status</c> / a diff stat); null or empty = none.</param>
    /// <param name="prompt">The effective <c>handover.summary</c> slot; null or blank = <see cref="Prompt"/>.</param>
    public static async Task<string> GenerateAsync(
        IChatProvider provider,
        ModelSettings model,
        IReadOnlyList<ChatMessage> history,
        string? uncommittedChanges,
        CancellationToken ct,
        string? prompt = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(history);
        ct.ThrowIfCancellationRequested();

        var request = new ChatRequest(
            string.IsNullOrWhiteSpace(prompt) ? Prompt : prompt,
            [],
            [ChatMessage.User(RenderInput(history, uncommittedChanges))],
            model with { Thinking = ThinkingEffort.Off });
        var builder = new StringBuilder(2048);
        try
        {
            await foreach (var chunk in provider.StreamAsync(request, ct).ConfigureAwait(false))
            {
                switch (chunk)
                {
                    case TextDelta text:
                        builder.Append(text.Text);
                        break;
                    case MessageCompleted completed when builder.Length == 0:
                        foreach (var block in completed.Message.Content)
                        {
                            if (block is TextBlock text)
                            {
                                builder.Append(text.Text);
                            }
                        }

                        break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new HandoverSummaryException("The handover summary could not be generated: " + exception.Message, exception);
        }

        var summary = builder.ToString().Trim();
        if (summary.Length == 0)
        {
            throw new HandoverSummaryException("The handover summary could not be generated: the model returned no text.");
        }

        return string.Concat(MessageHeading, "\n\n", summary);
    }

    internal static string RenderInput(IReadOnlyList<ChatMessage> history, string? uncommittedChanges)
    {
        var lines = new List<string>(history.Count);
        var total = 0;
        var omitted = false;
        for (var index = history.Count - 1; index >= 0; index--)
        {
            var message = history[index];
            var text = MessageJson.ExtractVisibleText(message);
            if (text.Length > MaxMessageChars)
            {
                text = text[..MaxMessageChars];
            }

            var line = string.Concat(MessageJson.RoleName(message.Role), ": ", text);
            if (total + line.Length > MaxTranscriptChars && lines.Count > 0)
            {
                omitted = true;
                break;
            }

            lines.Add(line);
            total += line.Length + 1;
        }

        lines.Reverse();
        var builder = new StringBuilder(total + 256);
        builder.Append("# Conversation\n\n");
        if (omitted)
        {
            builder.Append(HarnessMarkers.Fact("earlier messages omitted for length")).Append('\n');
        }

        foreach (var line in lines)
        {
            builder.Append(line).Append('\n');
        }

        builder.Append("\n# Working tree\n\n");
        builder.Append(string.IsNullOrWhiteSpace(uncommittedChanges) ? "No uncommitted changes." : uncommittedChanges.Trim());
        return builder.ToString();
    }
}
