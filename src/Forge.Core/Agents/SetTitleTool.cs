using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// Names the conversation the model is working in (<c>set_title</c>). The host writes the name, so the model never touches
/// the store, and it decides when: the name lands only in the session's first turn, a name a person typed is never replaced,
/// and a name the model already wrote stays put - a late or repeated call is harmless instead of a fight over the label.
/// <para>It names the calling instance's own session, taken from the tool context: a session that hangs under another one
/// (the user's Agent session or a model-spawned child) is titled by its own name rather than the root's, and the host
/// answers "kept" for a session whose naming window is not open - a reused child, a later turn, or a name a person set.</para>
/// <para>The definition stays neutral on purpose: it says what the tool does and that a settled name is kept, never when to
/// call it or how to word the name. The cue to name a chat is the app's per-request tail, injected only while the session is
/// unnamed, so a session that already has a name is never prompted to rename itself.</para>
/// <para>It carries no file, network or git effect: the worktree branch and directory keep the name they were created with,
/// so a rename can never move a checkout out from under a review or a commit.</para>
/// </summary>
public sealed class SetTitleTool : ITool
{
    public const string Name = "set_title";

    private const string SchemaJson =
        """{"type":"object","properties":{"title":{"type":"string","description":"The new title for this chat's tab."}},"required":["title"],"additionalProperties":false}""";

    private const string Description =
        "Set this chat's tab/tree title (renames nothing on disk; the worktree branch and directory keep their names). "
        + "A name already set by a person, an earlier turn, or a prior call is kept.";

    private readonly Func<string, string, CancellationToken, ValueTask<string?>> rename;

    /// <param name="rename">Writes the name to the session the call names (the caller's own) and answers the name it now shows -
    /// the host cuts it to one tab label - or null when a person, an earlier call or the session's first turn already settled
    /// it.</param>
    public SetTitleTool(Func<string, string, CancellationToken, ValueTask<string?>> rename)
    {
        ArgumentNullException.ThrowIfNull(rename);
        this.rename = rename;
    }

    public ToolDefinition Definition { get; } = new(Name, Description, SchemaJson);

    /// <summary>A write, but session state rather than workspace state: the session policy allows it without a card.</summary>
    public ToolSideEffect SideEffect => ToolSideEffect.Write;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);

        string? raw;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            raw = JsonArguments.OptionalString(document.RootElement, "title");
        }
        catch (JsonException exception)
        {
            return new ToolResult($"{Name} arguments are invalid: {exception.Message}", IsError: true);
        }

        if (Fold(raw) is not { } title)
        {
            return new ToolResult($"{Name}: title must contain letters or digits.", IsError: true);
        }

        return await rename(context.SessionId, title, ct).ConfigureAwait(false) is { } written
            ? new ToolResult($"Chat title set to \"{written}\".")
            : new ToolResult("Chat title kept: this chat's name is already settled.");
    }

    /// <summary>Folds a name onto one line and rejects one with nothing readable in it; the host cuts the length, because the
    /// budget belongs to the label that shows it rather than to this tool.</summary>
    internal static string? Fold(string? raw)
    {
        var text = string.Join(' ', (raw ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length == 0 || !text.Any(char.IsLetterOrDigit) ? null : text;
    }
}
