using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Services;
using Forge.App.Skills;

namespace Forge.App.Agents;

/// <summary>A skill the user invoked directly from the composer (<c>/name args</c>): the full <c>SKILL.md</c> and the words typed after the name.</summary>
internal sealed record SkillInvocation(string Name, string Body, string Arguments, string DisplayText)
{
    /// <summary>The user message content: the skill body followed by the request typed after the skill name.</summary>
    public string MessageText => Arguments.Length == 0 ? Body : Body + "\n\n" + Arguments;
}

/// <summary>
/// <c>skill</c>: the whole <c>SKILL.md</c> of one discovered skill, by name or folder id, plus the folder that owns it so
/// the skill's bundled files are reachable. The composer's <c>/</c> picker inserts
/// <c>/name</c> into the draft (sending it activates the skill as a skill message in the app), and the product's own skills
/// are materialized outside the workspace, so this tool is the designed path by which a skill's text reaches the model
/// when it asks for one itself (<c>read</c> would also open the file, but is not what the prompt points at).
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

    private const string SchemaJson =
        """{"type":"object","properties":{"name":{"type":"string","description":"Skill name or id from the skill index or `/` picker."}},"required":["name"],"additionalProperties":false}""";

    private const string Description =
        "Read a skill's full `SKILL.md` by name or id (from the prompt's skill index). Read before following and follow the text read, never from memory; unknown names list available skills.";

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
                return ValueTask.FromResult(new ToolResult(
                    ToolArgumentError.NotAnObject(Name, ToolArgumentError.KindOf(root.ValueKind)),
                    IsError: true));
            }

            if (!root.TryGetProperty("name", out var element))
            {
                return ValueTask.FromResult(new ToolResult(
                    ToolArgumentError.RequiredArgument(Name, "name"),
                    IsError: true));
            }

            if (element.ValueKind != JsonValueKind.String)
            {
                return ValueTask.FromResult(new ToolResult(
                    ToolArgumentError.WrongType(Name, "name", ToolArgumentError.KindOf(element.ValueKind)),
                    IsError: true));
            }

            name = element.GetString()!.Trim();
        }
        catch (JsonException exception)
        {
            return ValueTask.FromResult(new ToolResult(
                ToolArgumentError.NotJson(Name, exception.Message),
                IsError: true));
        }

        if (name.Length == 0)
        {
            return ValueTask.FromResult(new ToolResult(
                ToolArgumentError.RequiredArgument(Name, "name"),
                IsError: true));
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

        // No cut of its own: the whole SKILL.md comes back and the loop saves anything over the session's inline budget to a
        // retained file whose path stays in the cut note. A private cut was the one place a result could be shortened with
        // nothing to read back - the model saw "truncated" and had no file to ask for.
        // The folder rides the footer rather than the text: a skill folder is the skill, its scripts and templates sit beside
        // SKILL.md, and the footer survives the loop's spill of a long body.
        var folder = System.IO.Path.GetDirectoryName(found.Path) ?? string.Empty;
        return new ToolResult(text)
        {
            Footer = HarnessMarkers.Fact($"skill folder: {folder} · the skill's other files sit beside SKILL.md"),
        };
    }
}
