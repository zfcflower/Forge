using System.Runtime.CompilerServices;
using System.Text;
using Forge.Abstractions;

namespace Forge.Acp;

/// <summary>
/// An <see cref="IChatProvider"/> for one standalone text request through a shared <see cref="AcpHost"/> (the hidden
/// session title call). Unlike <see cref="AcpProvider"/>, it does not use any conversation handle: the host runs it on a
/// fresh temporary session, so it can run alongside main turns without touching their history.
/// ACP has no system field on <c>session/prompt</c>, so the request's system prompt is prefixed to the prompt text.
/// </summary>
public sealed class AcpCompletionProvider : IChatProvider
{
    private readonly AcpHost host;
    private readonly string workingDirectory;

    public AcpCompletionProvider(string id, AcpHost host, string workingDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        Id = id;
        this.host = host;
        this.workingDirectory = workingDirectory;
    }

    public string Id { get; }

    public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
        ChatRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var completion = await host.CompleteAsync(workingDirectory, request.Model, PromptText(request), ct).ConfigureAwait(false);
        if (completion.Text.Length > 0)
        {
            yield return new TextDelta(completion.Text);
        }

        yield return new MessageCompleted(
            ChatMessage.Assistant(completion.Text),
            completion.Usage.ToTokenUsage(),
            StopReason.EndTurn);
    }

    private static string PromptText(ChatRequest request)
    {
        var builder = new StringBuilder();
        if (request.SystemPrompt.Length > 0)
        {
            builder.Append(request.SystemPrompt).Append("\n\n");
        }

        var first = true;
        foreach (var message in request.Messages)
        {
            foreach (var block in message.Content)
            {
                if (block is not TextBlock { Text.Length: > 0 } text)
                {
                    continue;
                }

                if (!first)
                {
                    builder.Append('\n');
                }

                builder.Append(text.Text);
                first = false;
            }
        }

        return builder.ToString();
    }
}
