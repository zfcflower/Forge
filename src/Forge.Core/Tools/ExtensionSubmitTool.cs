using System.Text;
using Forge.Abstractions;

namespace Forge.Core.Tools;

/// <summary>
/// <c>extension_stage</c>: stage one draft and wait for the user's decision, whether that is a new extension or a new version
/// of an installed one. The tool can never make an extension live by itself - <see cref="IExtensionAuthoring.SubmitAsync"/>
/// owns the approval card and the commit in the app - so the only way past this tool is a user decision, and the result text
/// says what that decision was.
/// <para>Create and update are one tool with a <c>mode</c>: the arguments are byte for byte the same, so two definitions spent
/// a second copy of the whole schema on every request to say which of two intents the model meant. The intents still differ,
/// and the app still enforces each against the installed versions (create fails on an existing id, update on a missing one),
/// so the merge costs no check.</para>
/// </summary>
public sealed class ExtensionSubmitTool : ITool
{
    private const string SchemaJson =
        """{"type":"object","properties":{"mode":{"type":"string","enum":["create","update"],"description":"create (default) or update (existing extensionId)."},"extensionId":{"type":"string","description":"Stable extension id (plugin directory name)."},"version":{"type":"string","description":"Draft version (deleted id+version stays blocked)."},"kind":{"type":"string","enum":["plugin","workflow"],"description":"plugin (C# worker) or workflow (host workflow.json)."},"files":{"type":"object","description":"Relative '/'-separated path -> full text (plugin: one .cs; workflow: workflow.json; never manifest.json).","additionalProperties":{"type":"string"}},"permissions":{"type":"array","description":"Permissions shown on approval card.","items":{"type":"object","properties":{"kind":{"type":"string","enum":["ReadFile","WriteFile","ExecuteCommand","Network","Database"]},"scope":{"type":"string","description":"Optional path, host, or database scope."}},"required":["kind"],"additionalProperties":false}},"dependencies":{"type":"array","description":"NuGet dependencies for a plugin.","items":{"type":"object","properties":{"name":{"type":"string","description":"Exact package id."},"version":{"type":"string","description":"Version or range."}},"required":["name","version"],"additionalProperties":false}},"tool":{"type":"object","description":"workflow only: exposed tool (omit for plugin).","properties":{"name":{"type":"string","description":"Callable tool name."},"description":{"type":"string","description":"1–2 sentences on when to call it."},"inputSchema":{"type":"object","description":"Arguments JSON Schema (bound as $input)."}},"required":["name","description","inputSchema"],"additionalProperties":false}},"required":["extensionId","version","kind","files"],"additionalProperties":false}""";

    private const string Description =
        "Stage an extension draft and block until the user decides. `mode`: `create` (default; fails if id exists) or `update` "
        + "(replaces installed id from `extension_list`; live version keeps running until approved). Outcomes: Approved (live on "
        + "next model request), Rejected (discarded), Withdrawn (card closed early; stays pending — do not resend). Never claim "
        + "unconfirmed approval; never include `manifest.json` (auto-generated); deleted id+version stays blocked (use a new version)."
        + DraftFormat;

    private const string PluginFormat =
        "plugin: `files` has one `.cs` file defining a public `Forge.Plugin.Sdk.IPlugin` with a public parameterless ctor (`Info` -> `PluginInfo(id, version, description)`; `Register(IRegistrationContext)` calls `context.AddTool`/`context.RequirePermission`). Omit `tool`.";

    private const string WorkflowFormat =
        """
        workflow: `files` has `workflow.json` and `tool` defines the exposed tool. Format: {"version":1,"steps":[{"id":"fetch","tool":"read","args":{"path":"README.md"},"after":[]}]}. Omit `after` for sequential, `after:[]` for parallel, or list step ids. Bind outputs with {"$ref":"$.steps.<step-id>.json.field"} (or .content/.isError/.status) and inputs with {"$ref":"$input.field"}.
        """;

    private const string DraftFormat = "\n\n" + PluginFormat + "\n\n" + WorkflowFormat;

    private readonly IExtensionAuthoring authoring;

    public ExtensionSubmitTool(IExtensionAuthoring authoring)
    {
        ArgumentNullException.ThrowIfNull(authoring);
        this.authoring = authoring;
        Definition = new ToolDefinition(ExtensionToolNames.Stage, Description, SchemaJson);
    }

    public ToolDefinition Definition { get; }

    public ToolSideEffect SideEffect => ToolSideEffect.Write;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);

        if (ExtensionTools.RefuseSubAgent(context, Definition.Name) is { } refusal)
        {
            return refusal;
        }

        var draft = ExtensionDraftReader.Read(call.ArgumentsJson, out var error);
        if (draft is null)
        {
            return new ToolResult($"{Definition.Name}: {error}", IsError: true);
        }

        ExtensionSubmitResult result;
        try
        {
            result = await authoring.SubmitAsync(draft, context, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ToolResult($"{Definition.Name} failed: {exception.Message}", IsError: true);
        }

        return Report(draft, result);
    }

    private static ToolResult Report(ExtensionDraft draft, ExtensionSubmitResult result)
    {
        switch (result.Outcome)
        {
            case ExtensionSubmitOutcome.Approved:
            {
                var builder = new StringBuilder(192);
                builder.Append("Approved: extension '").Append(draft.Id).Append("' version '").Append(draft.Version)
                    .Append("' is live");
                if (result.ToolNames.Count == 0)
                {
                    builder.Append(" and registered no tool (see extension_list)");
                }
                else
                {
                    builder.Append(" and registered ");
                    AppendNames(builder, result.ToolNames);
                }

                builder.Append(". Its tools can be called from your next model request.");
                return new ToolResult(Append(builder, result.Message));
            }

            case ExtensionSubmitOutcome.Rejected:
            {
                var builder = new StringBuilder(192);
                builder.Append("The user rejected extension '").Append(draft.Id).Append("' version '").Append(draft.Version)
                    .Append("'. The draft was discarded and any live version is unchanged. ")
                    .Append("Do not resend the same draft: ask the user what to change first.");
                return new ToolResult(Append(builder, result.Message));
            }

            case ExtensionSubmitOutcome.Withdrawn:
            {
                var builder = new StringBuilder(192);
                builder.Append("The approval for extension '").Append(draft.Id).Append("' version '").Append(draft.Version)
                    .Append("' was withdrawn before the user decided. This is not a rejection: the draft is kept pending ")
                    .Append("and the user can still decide later; do not resend the same draft.");
                return new ToolResult(Append(builder, result.Message));
            }

            case ExtensionSubmitOutcome.Invalid:
                var reason = string.IsNullOrWhiteSpace(result.Message)
                    ? $"extension '{draft.Id}' version '{draft.Version}' was not accepted and no reason was reported."
                    : result.Message;
                return new ToolResult(reason, IsError: true);

            default:
                return new ToolResult(
                    $"extension '{draft.Id}' version '{draft.Version}': the host returned the unknown outcome '{result.Outcome}'.",
                    IsError: true);
        }
    }

    private static string Append(StringBuilder builder, string? detail) =>
        string.IsNullOrWhiteSpace(detail) ? builder.ToString() : builder.Append('\n').Append(detail).ToString();

    private static void AppendNames(StringBuilder builder, IReadOnlyList<string> names)
    {
        for (var index = 0; index < names.Count; index++)
        {
            if (index > 0)
            {
                builder.Append(index == names.Count - 1 ? " and " : ", ");
            }

            builder.Append('\'').Append(names[index]).Append('\'');
        }
    }
}
