namespace Forge.Abstractions;

public enum MessageRole { System, User, Assistant, Tool }

public enum MessageKind { Standard, Synthetic, Skill, Shell, LocationSwitched }

/// <summary>
/// The <c>metadata.source</c> values of synthetic messages. <see cref="Shell"/> and <see cref="CodeMode"/> are the background
/// job kinds, <see cref="Subagent"/> a spawned child's report, <see cref="Session"/> a session-to-session reply receipt,
/// <see cref="Automation"/> scheduled task input and <see cref="Fork"/> the fork notice. <see cref="Background"/> is read
/// from older stored rows.
/// </summary>
public static class SyntheticSources
{
    public const string Shell = "shell";

    public const string CodeMode = "codemode";

    public const string Subagent = "subagent";

    public const string Session = "session";

    public const string Automation = "automation";

    public const string Fork = "fork";

    public const string Background = "background";
}

/// <summary>
/// The <c>metadata.source</c> values of chronological harness system updates
/// (<see cref="ChatMessage.SystemUpdate(string, string?, string?)"/>): the active dynamic context, and the update that
/// withdraws a previously persisted one.
/// </summary>
public static class SystemUpdateSources
{
    public const string DynamicContext = "dynamic-context";

    public const string DynamicContextWithdrawn = "dynamic-context-withdrawn";
}

/// <summary>Provider-independent content block.</summary>
public abstract record ContentBlock;

public sealed record TextBlock(string Text) : ContentBlock;

public sealed record ThinkingBlock(string Text, string? Signature = null) : ContentBlock;

/// <summary>
/// One tool call the model asked for. <see cref="Signature"/> is the provider's own opaque receipt for this call
/// (Gemini's thought signature, carried in <c>extra_content.google.thought_signature</c>), replayed verbatim on the
/// next request. Null for providers that issue none, for calls the harness synthesised itself, and for stored calls
/// from before signatures were kept.
/// </summary>
/// <remarks>
/// The receipt is an init property, not a fourth positional component: the three-argument constructor and the
/// three-value <c>Deconstruct</c> a consumer already compiled against stay exactly as they were.
/// </remarks>
public sealed record ToolCallBlock(string Id, string Name, string ArgumentsJson) : ContentBlock
{
    public string? Signature { get; init; }

    /// <summary>
    /// Who owns this call's execution (see <see cref="ToolCallSource"/>). A provider-owned block comes from a loop-owning
    /// provider (ACP); it is never written to the store (the stored message has no source), and every rule that has to tell
    /// the two apart reads this rather than the tool's name.
    /// </summary>
    public ToolCallSource Source { get; init; }

    /// <summary>Optional provider-reported tool action kind (e.g. ACP <c>read</c>, <c>search</c>, <c>edit</c>, <c>delete</c>, <c>execute</c>, <c>fetch</c>).</summary>
    public string? ToolKind { get; init; }

    public ToolCallBlock(string id, string name, string argumentsJson, string? signature)
        : this(id, name, argumentsJson) => Signature = signature;
}

/// <summary>The answer to one <see cref="ToolCallBlock"/>: text, images and files in order, like <see cref="ToolResult"/>.</summary>
public sealed record ToolResultBlock(string CallId, IReadOnlyList<ContentBlock> Blocks, bool IsError = false) : ContentBlock
{
    public ToolResultBlock(string CallId, string Content, bool IsError = false)
        : this(CallId, [new TextBlock(Content)], IsError)
    {
    }

    private readonly IReadOnlyList<ContentBlock> blocks = ToolResultBlocks.Validate(Blocks);

    /// <summary>Text, image and file blocks only; a <c>with</c> expression is validated too.</summary>
    public IReadOnlyList<ContentBlock> Blocks
    {
        get => blocks;
        init => blocks = ToolResultBlocks.Validate(value);
    }

    /// <summary>The flattened text of <see cref="Blocks"/>; see <see cref="ToolResultBlocks.Flatten"/>.</summary>
    public string Content => ToolResultBlocks.Flatten(Blocks);

    /// <summary>The tool's own words, without a placeholder for its images; see <see cref="ToolResultBlocks.TextOnly"/>.</summary>
    public string Text => ToolResultBlocks.TextOnly(Blocks);

    /// <summary>Whether the result carries a picture, without building a list of them.</summary>
    public bool HasImages => ToolResultBlocks.HasImage(Blocks);

    public bool Equals(ToolResultBlock? other) =>
        other is not null && CallId == other.CallId && IsError == other.IsError && ToolResultBlocks.SequenceEqual(Blocks, other.Blocks);

    public override int GetHashCode() => HashCode.Combine(CallId, IsError, ToolResultBlocks.Hash(Blocks));
}

/// <summary>
/// An image the user attached (user messages only for now). <paramref name="MediaType"/> is one of <c>image/png</c>,
/// <c>image/jpeg</c>, <c>image/gif</c>, <c>image/webp</c>; <paramref name="Data"/> is the encoded image as base64, already
/// bounded by the attaching side (long edge, byte size). Providers write it in their own wire shape; a summary or a search
/// view shows a placeholder instead of the data.
/// </summary>
public sealed record ImageBlock(string MediaType, string Data) : ContentBlock
{
    /// <summary>The attached file's original name when known; recent-text labels and search placeholders carry it.</summary>
    public string? Name { get; init; }
}

/// <summary>
/// A non-image binary file the user attached (user messages only): a PDF (<c>application/pdf</c>), audio
/// (<c>audio/*</c>) or video (<c>video/*</c>). <paramref name="Data"/> is the file as base64, already bounded by the attaching
/// side; <paramref name="Name"/> is the original file name when known (shown to the model where the wire format carries
/// one). Text and source files are not a <see cref="FileBlock"/>: the attaching side inlines them as a <see cref="TextBlock"/>.
/// Whether a model may receive a kind is decided from <see cref="ModelInputs"/> before sending; a provider whose wire format
/// has no shape for a kind fails the request instead of dropping the block. A summary or a search view shows a placeholder.
/// </summary>
public sealed record FileBlock(string MediaType, string Data, string? Name = null) : ContentBlock;

/// <summary>Reference to a large output stored outside the context; retrieved on demand by id.</summary>
public sealed record ArtifactRefBlock(string ArtifactId, string Description, long SizeBytes) : ContentBlock;

/// <summary>
/// A provider-native compaction window carried in history as an opaque block. Only the provider format named by
/// <see cref="Format"/> may interpret <see cref="ItemsJson"/>; it is never persisted as a message content block.
/// </summary>
public sealed record NativeCompactionBlock(string Format, string ItemsJson) : ContentBlock;

public sealed record ChatMessage(MessageRole Role, IReadOnlyList<ContentBlock> Content)
{
    public static ChatMessage User(string text) => new(MessageRole.User, [new TextBlock(text)]);
    public static ChatMessage Assistant(string text) => new(MessageRole.Assistant, [new TextBlock(text)]);

    /// <summary>
    /// A chronological harness update: persisted in history and lowered by each provider to a native system/developer
    /// message where the wire supports one, or wrapped <c>&lt;system-update&gt;</c> user text otherwise.
    /// </summary>
    public static ChatMessage SystemUpdate(string text, string? source = null, string? description = null) =>
        new(MessageRole.System, [new TextBlock(text)])
        {
            Source = source,
            Description = description,
        };

    /// <summary>
    /// The flattened text of <paramref name="message"/>'s text blocks in order, one per line; empty text blocks carry
    /// nothing and are skipped, and a single text block is that text itself. Core (the active dynamic-context state) and
    /// the app (seeding it from stored history) both read a stored update through this one flattener, so the strings they
    /// compare stay byte-identical.
    /// </summary>
    public static string FlattenText(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Content is [TextBlock single])
        {
            return single.Text;
        }

        System.Text.StringBuilder? builder = null;
        foreach (var block in message.Content)
        {
            if (block is not TextBlock text || text.Text.Length == 0)
            {
                continue;
            }

            if (builder is null)
            {
                builder = new System.Text.StringBuilder(text.Text.Length * message.Content.Count);
            }
            else
            {
                builder.Append('\n');
            }

            builder.Append(text.Text);
        }

        return builder?.ToString() ?? string.Empty;
    }

    /// <summary>The message kind; <see cref="MessageKind.Standard"/> for ordinary messages and every stored legacy row.</summary>
    public MessageKind Kind { get; init; } = MessageKind.Standard;

    /// <summary>Optional short label shown to readers instead of the full text (synthetic/instruction messages).</summary>
    public string? Description { get; init; }

    /// <summary>Metadata source for synthetic messages: see <see cref="SyntheticSources"/>.</summary>
    public string? Source { get; init; }

    /// <summary>Skill name for <see cref="MessageKind.Skill"/> messages.</summary>
    public string? SkillName { get; init; }

    /// <summary>Command text for <see cref="MessageKind.Shell"/> messages.</summary>
    public string? ShellCommand { get; init; }

    /// <summary>Whether a shell message describes a background command.</summary>
    public bool Background { get; init; }

    /// <summary>Working directory for <see cref="MessageKind.LocationSwitched"/> messages.</summary>
    public string? Directory { get; init; }

    public static ChatMessage Synthetic(string text, string? description = null, string? source = null) =>
        new(MessageRole.User, [new TextBlock(text)])
        {
            Kind = MessageKind.Synthetic,
            Description = description,
            Source = source,
        };

    public static ChatMessage Skill(string name, string text, string? description = null) =>
        new(MessageRole.User, [new TextBlock(text)])
        {
            Kind = MessageKind.Skill,
            SkillName = name,
            Description = description,
        };

    public static ChatMessage Shell(string command, string output, bool background = false) =>
        new(MessageRole.User, [new TextBlock(string.Concat(
            "The following shell command was executed by the user:\n\nCommand:\n", command,
            "\n\nOutput:\n", output))])
        {
            Kind = MessageKind.Shell,
            ShellCommand = command,
            Background = background,
        };

    public static ChatMessage LocationSwitched(string directory) =>
        new(MessageRole.User, [new TextBlock(string.Concat("The working directory has been changed to ", directory, "."))])
        {
            Kind = MessageKind.LocationSwitched,
            Directory = directory,
        };
}

/// <param name="CacheWrite1hTokens">
/// The part of <paramref name="CacheWriteTokens"/> written with the one-hour lifetime (Anthropic reports the split); the rest is the
/// five-minute write. It is persisted in the message usage JSON (<c>cache_write_1h</c>, written only when non-zero) and priced at
/// its own rate (2× the input price) by the session cost, which bills the five-minute remainder at the cache-write rate.
/// </param>
public readonly record struct TokenUsage(int InputTokens, int OutputTokens, int CacheReadTokens = 0, int CacheWriteTokens = 0, int CacheWrite1hTokens = 0)
{
    public static TokenUsage Empty => default;
    public static TokenUsage operator +(TokenUsage a, TokenUsage b) =>
        new(a.InputTokens + b.InputTokens, a.OutputTokens + b.OutputTokens,
            a.CacheReadTokens + b.CacheReadTokens, a.CacheWriteTokens + b.CacheWriteTokens,
            a.CacheWrite1hTokens + b.CacheWrite1hTokens);
}
