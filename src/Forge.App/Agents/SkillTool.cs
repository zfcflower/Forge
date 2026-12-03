using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Services;
using Forge.App.Skills;

namespace Forge.App.Agents;

/// <summary>
/// <c>skill</c>: the whole <c>SKILL.md</c> of one discovered skill, by name. The composer's <c>/</c> picker only inserts
/// <c>/name</c> into the draft, and the product's own skills are materialized outside the workspace, so this tool is the
/// designed path by which a skill's text reaches the model (<c>read</c> would also open the file, but is not what the prompt points at).
/// <para>
/// The name is resolved against the host's <see cref="SkillSnapshot"/>, never against a path the model supplies: a skill
/// file outside those roots is unreachable, and no argument can walk out of them. Which set the call is checked against is
/// the caller's, read from <see cref="ToolContext"/>: a root session uses its root set, a sub-agent (or an agent session)
/// uses its kind's set. The set is fixed for the host's lifetime - the same bytes the prompt index was built from - while the
/// <c>SKILL.md</c> is read fresh on every call, so editing a skill's text still takes effect at once. Read-only, so it needs
/// no approval.
/// </para>
/// </summary>
internal sealed class SkillTool : ITool
{
    public const string Name = "skill";

    /// <summary>Cap on one skill's text; past this the file is not a playbook any more and the result says it was cut.</summary>
    internal const int MaxTextChars = 64_000;

    private const string SchemaJson =
        """{"type":"object","properties":{"name":{"type":"string","description":"Skill name as the skill index or the / picker lists it."}},"required":["name"],"additionalProperties":false}""";

    private const string Description =
        "Read one skill's full instructions (its SKILL.md) by name. Skills are the playbooks this workspace, the user "
        + "directory and Forge itself provide; the skill index in your prompt lists the names and what each is for. "
        + "Read a skill before following it and follow the text you read, never a skill from memory. "
        + "An unknown name returns the names that are available.";

    private readonly Func<SkillSnapshot?> snapshot;

    /// <param name="snapshot">
    /// The skills of the host this tool belongs to, read per invocation because a reload replaces the snapshot without
    /// replacing the tool; the set is fixed between two builds.
    /// </param>
    public SkillTool(Func<SkillSnapshot?> snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        this.snapshot = snapshot;
        Definition = new ToolDefinition(Name, Description, SchemaJson);
    }

    public ToolDefinition Definition { get; }

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);

        string name;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return ValueTask.FromResult(new ToolResult($"{Name} arguments must be a JSON object.", IsError: true));
            }

            if (!root.TryGetProperty("name", out var element) || element.ValueKind != JsonValueKind.String)
            {
                return ValueTask.FromResult(new ToolResult($"{Name} requires a 'name' string.", IsError: true));
            }

            name = element.GetString()!.Trim();
        }
        catch (JsonException exception)
        {
            return ValueTask.FromResult(new ToolResult($"{Name} arguments are invalid: {exception.Message}", IsError: true));
        }

        if (name.Length == 0)
        {
            return ValueTask.FromResult(new ToolResult($"{Name} requires a 'name' string.", IsError: true));
        }

        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Read(name, context));
    }

    private ToolResult Read(string name, ToolContext context)
    {
        var current = snapshot();
        if (current is null)
        {
            return new ToolResult($"No skill named '{name}' is available. This session has no skill index.", IsError: true);
        }

        if (!current.TryResolve(name, context.AgentDepth, context.AgentName, out var found, out var reason))
        {
            return new ToolResult(reason, IsError: true);
        }

        if (found.Path.Length == 0)
        {
            return new ToolResult($"Skill '{found.Name}' has no file to read.", IsError: true);
        }

        string text;
        try
        {
            text = File.ReadAllText(found.Path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new ToolResult($"Skill '{found.Name}' could not be read: {exception.Message}", IsError: true);
        }

        if (text.Length <= MaxTextChars)
        {
            return new ToolResult(text);
        }

        // A cut that lands inside a surrogate pair would leave a lone surrogate in the result; step back one char then.
        var cut = MaxTextChars;
        if (char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return new ToolResult(
            text[..cut]
            + $"\n\n[… {text.Length - cut} characters truncated; this skill is longer than one {Name} result.]",
            IsError: false);
    }
}
