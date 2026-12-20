using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Tools;

/// <summary>
/// <c>extension</c>: list installed extensions, stage a draft, or disable/delete an installed version. One schema and one
/// definition cover the authoring lifecycle; <c>action</c> chooses the operation. Staging still waits on the user's plugin
/// approval card, and deleting asks separately through <see cref="IToolCallConfirmation"/>.
/// </summary>
public sealed class ExtensionTool : ITool, IToolCallConfirmation, IToolSideEffectResolver
{
    public const string Name = ExtensionToolNames.Extension;

    public const string ListAction = "list";
    public const string StageAction = "stage";
    public const string DisableAction = "disable";
    public const string DeleteAction = "delete";

    private const string SchemaJson =
        """{"type":"object","properties":{"action":{"type":"string","enum":["list","stage","disable","delete"],"description":"list installed extensions and drafts; stage a draft; disable or delete an installed version."},"mode":{"type":"string","enum":["create","update"],"description":"stage only: create (default) or update (existing extensionId)."},"extensionId":{"type":"string","description":"Stable extension id (plugin directory name) for stage/disable/delete."},"version":{"type":"string","description":"Draft version for stage, or installed version for disable/delete."},"kind":{"type":"string","enum":["plugin"],"description":"stage only: plugin (C# worker)."},"files":{"type":"object","description":"stage only: relative '/'-separated path -> full text (plugin: one .cs source file; never manifest.json).","additionalProperties":{"type":"string"}},"permissions":{"type":"array","description":"stage only: permissions shown on approval card.","items":{"type":"object","properties":{"kind":{"type":"string","enum":["ReadFile","WriteFile","ExecuteCommand","Network","Database"]},"scope":{"type":"string","description":"Optional path, host, or database scope."}},"required":["kind"],"additionalProperties":false}},"dependencies":{"type":"array","description":"stage only: declared plugin dependencies (metadata only; not restored or resolved at compile time).","items":{"type":"object","properties":{"name":{"type":"string","description":"Exact package id."},"version":{"type":"string","description":"Version or range."}},"required":["name","version"],"additionalProperties":false}}},"required":["action"],"additionalProperties":false}""";

    private const string Description =
        "Manage extensions: `action: \"list\"` lists installed extensions with status, tool names, pending draft flag, and last error; "
        + "`\"stage\"` stages a draft and blocks until the user decides (`mode`: `create` fails if id exists; `update` replaces the "
        + "installed id; live version keeps running until approved; outcomes Approved (live on next model request), Rejected "
        + "(discarded), Withdrawn (card closed early; stays pending — do not resend); never claim unconfirmed approval; a deleted "
        + "id+version stays blocked); `\"disable\"` unregisters tools until re-enabled in settings; `\"delete\"` asks user "
        + "confirmation, removes the version permanently and blocks reusing that id+version (only delete when the user asked). "
        + "Use `list` for exact id/version passed to the other actions."
        + DraftFormat;

    private const string PluginFormat =
        """
        stage plugin: `kind` is "plugin"; `files` contains exactly one `.cs` source file (for example `plugin.cs`) and never `manifest.json`.
        The source is one C# compilation against fixed framework/BCL assemblies plus `Forge.Plugin.Sdk` (no NuGet references are resolved at compile time) that must declare:
        - `using System.Threading; using System.Threading.Tasks; using Forge.Plugin.Sdk;` (add `using System.Text.Json;` for host tool arguments and `using System.Text.Json.Serialization;` for `[JsonPropertyName]`/`[JsonIgnore]`);
        - exactly one top-level public, non-abstract, non-generic `[Plugin]` class with a public parameterless constructor;
        - each tool as a public (instance or static), non-generic method marked `[PluginTool("name", "description", SideEffect = ToolSideEffect.ReadOnly)]` (`Write` or `Execute`; default `Execute`) returning `Task<PluginToolResult>` with signature `(TArgs args, PluginToolContext context, CancellationToken ct)`. `TArgs` is a top-level public, non-abstract, non-generic class or record with at least one public property: schema names are camelCase (`[JsonPropertyName("...")]` overrides; `[JsonIgnore]` skips a property; `[PluginParameter("...")]` sets its description), non-nullable properties are required and `?`/`Nullable<T>` ones optional. Supported property types: string, bool, sbyte/byte/short/ushort/int/uint/long/ulong, float/double/decimal, single-dimensional arrays and List<T>/IList<T>/IReadOnlyList<T>/ICollection<T>/IReadOnlyCollection<T>/IEnumerable<T> of supported types, and top-level public classes/records declared in the same file (max depth 6, 64 properties per type; recursive types are rejected); enums, dictionaries, tuples and other BCL types are not supported. Return `new PluginToolResult(content, IsError: false)`.
        - each command as a public (instance or static), non-generic method marked `[PluginCommand("name", "description")]` returning `Task<PluginCommandResult>` with signature `(string arguments, PluginToolContext context, CancellationToken ct)`. Return `new PluginCommandResult(output, PromptToSend: null, IsError: false)`.
        Tool names must be unique among tools, and command names among commands. Inside a tool or command call main-program tools with `await context.Host.CallToolAsync("tool_name", JsonSerializer.SerializeToElement(new { ... }), ct)` (returns `HostToolResult` with `Content` and `IsError`; each call is permission-checked and approved like a direct call). `context` exposes `RunId`, `SessionId` and `WorkingDirectory`.
        """;

    private const string DraftFormat = "\n\n" + PluginFormat;

    private readonly IExtensionAuthoring authoring;

    public ExtensionTool(IExtensionAuthoring authoring)
    {
        ArgumentNullException.ThrowIfNull(authoring);
        this.authoring = authoring;
        Definition = new ToolDefinition(Name, Description, SchemaJson);
    }

    public ToolDefinition Definition { get; }

    public ToolSideEffect SideEffect => ToolSideEffect.Write;

    public ToolSideEffect Resolve(ToolCall call) =>
        string.Equals(ActionOf(call.ArgumentsJson), ListAction, StringComparison.Ordinal)
            ? ToolSideEffect.ReadOnly
            : ToolSideEffect.Write;

    public bool RequiresConfirmation(ToolCall call) =>
        string.Equals(ActionOf(call.ArgumentsJson), DeleteAction, StringComparison.Ordinal);

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);

        if (ExtensionTools.RefuseSubAgent(context, Definition.Name) is { } refusal)
        {
            return refusal;
        }

        var action = ActionOf(call.ArgumentsJson);
        if (action is null)
        {
            return new ToolResult($"{Name}: arguments are not valid JSON.", IsError: true);
        }

        return action switch
        {
            ListAction => await ListAsync(ct).ConfigureAwait(false),
            StageAction => await StageAsync(call, context, ct).ConfigureAwait(false),
            DisableAction => await ManageAsync(action, call, ct).ConfigureAwait(false),
            DeleteAction => await ManageAsync(action, call, ct).ConfigureAwait(false),
            "" => new ToolResult($"{Name} requires an 'action' string (list, stage, disable or delete).", IsError: true),
            _ => new ToolResult($"{Name}: 'action' must be \"list\", \"stage\", \"disable\" or \"delete\", not '{action}'.", IsError: true),
        };
    }

    private async ValueTask<ToolResult> ListAsync(CancellationToken ct)
    {
        IReadOnlyList<ExtensionSummary> items;
        try
        {
            items = await authoring.ListAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ToolResult($"{Name} failed: {exception.Message}", IsError: true);
        }

        if (items.Count == 0)
        {
            return new ToolResult("No extensions are installed and no draft is waiting for approval.");
        }

        var pending = 0;
        for (var index = 0; index < items.Count; index++)
        {
            if (items[index].HasPendingDraft)
            {
                pending++;
            }
        }

        var builder = new StringBuilder(items.Count * 96 + 64);
        builder.Append(items.Count).Append(items.Count == 1 ? " extension" : " extensions");
        if (pending > 0)
        {
            builder.Append(", ").Append(pending).Append(pending == 1 ? " with a pending draft" : " with pending drafts");
        }

        builder.Append(":\n");
        for (var index = 0; index < items.Count; index++)
        {
            Append(builder, items[index]);
            builder.Append('\n');
        }

        return new ToolResult(builder.ToString().TrimEnd('\n'));
    }

    private async ValueTask<ToolResult> StageAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        var draft = ExtensionDraftReader.Read(call.ArgumentsJson, out var error);
        if (draft is null)
        {
            return new ToolResult($"{Name}: {error}", IsError: true);
        }

        ExtensionSubmitResult result;
        try
        {
            result = await authoring.SubmitAsync(draft, context, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ToolResult($"{Name} failed: {exception.Message}", IsError: true);
        }

        return Report(draft, result);
    }

    private async ValueTask<ToolResult> ManageAsync(string action, ToolCall call, CancellationToken ct)
    {
        if (!ExtensionDraftReader.TryReadIdAndVersion(call.ArgumentsJson, out var id, out var version, out var error))
        {
            return new ToolResult($"{Name}: {error}", IsError: true);
        }

        try
        {
            var text = string.Equals(action, DeleteAction, StringComparison.Ordinal)
                ? await authoring.DeleteAsync(id, version, ct).ConfigureAwait(false)
                : await authoring.DisableAsync(id, version, ct).ConfigureAwait(false);
            return new ToolResult(text);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ToolResult($"{Name} failed: {exception.Message}", IsError: true);
        }
    }

    private static string? ActionOf(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return root.TryGetProperty("action", out var action)
                && action.ValueKind == JsonValueKind.String
                && action.GetString() is { } text
                    ? text.Trim().ToLowerInvariant()
                    : string.Empty;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void Append(StringBuilder builder, ExtensionSummary item)
    {
        builder.Append("- ").Append(item.Id).Append(' ').Append(item.Version)
            .Append(" [").Append(item.Status).Append("] tools: ");
        if (item.ToolNames.Count == 0)
        {
            builder.Append("none");
        }
        else
        {
            for (var index = 0; index < item.ToolNames.Count; index++)
            {
                if (index > 0)
                {
                    builder.Append(", ");
                }

                builder.Append(item.ToolNames[index]);
            }
        }

        if (item.HasPendingDraft)
        {
            builder.Append("; pending draft");
        }

        if (!string.IsNullOrWhiteSpace(item.Error))
        {
            builder.Append("; error: ").Append(item.Error);
        }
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
                    builder.Append(" and registered no tool (see `extension` action \"list\")");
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
