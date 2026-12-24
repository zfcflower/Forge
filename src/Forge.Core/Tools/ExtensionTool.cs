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
        + "installed id; live version keeps running until approved; outcomes Approved, Rejected, or Withdrawn — never resend while "
        + "pending or claim unconfirmed approval; a deleted id+version stays blocked); `\"disable\"` unregisters tools until re-enabled "
        + "in settings; `\"delete\"` asks user confirmation and removes the version permanently (only when asked). "
        + "Use `list` for exact id/version. Before action \"stage\", load skill `authoring-extensions` (if disabled, re-enable in Skills settings) for the required single-file "
        + "C# plugin source structure (`kind: \"plugin\"`, one `.cs` file, never `manifest.json`).";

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
        string.Equals(ActionOf(call.ArgumentsJson, out _), ListAction, StringComparison.Ordinal)
            ? ToolSideEffect.ReadOnly
            : ToolSideEffect.Write;

    public bool RequiresConfirmation(ToolCall call) =>
        string.Equals(ActionOf(call.ArgumentsJson, out _), DeleteAction, StringComparison.Ordinal);

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);

        if (ExtensionTools.RefuseSubAgent(context, Definition.Name) is { } refusal)
        {
            return refusal;
        }

        var action = ActionOf(call.ArgumentsJson, out var problem);
        if (action is null)
        {
            return new ToolResult(problem!, IsError: true);
        }

        return action switch
        {
            ListAction => await ListAsync(ct).ConfigureAwait(false),
            StageAction => await StageAsync(call, context, ct).ConfigureAwait(false),
            DisableAction => await ManageAsync(action, call, ct).ConfigureAwait(false),
            DeleteAction => await ManageAsync(action, call, ct).ConfigureAwait(false),
            _ => new ToolResult(
                ToolArgumentError.Refusal(Name, $"'action' must be \"list\", \"stage\", \"disable\" or \"delete\", not '{action}'"),
                IsError: true),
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

    /// <summary>
    /// The <c>action</c> the call names, or null with <paramref name="problem"/> set to the shared argument-error text when
    /// the arguments cannot be read or name no action at all.
    /// </summary>
    private static string? ActionOf(string argumentsJson, out string? problem)
    {
        problem = null;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                problem = ToolArgumentError.NotAnObject(Name, ToolArgumentError.KindOf(root.ValueKind));
                return null;
            }

            if (!root.TryGetProperty("action", out var action) || action.ValueKind == JsonValueKind.Null)
            {
                problem = ToolArgumentError.RequiredArgument(Name, "action");
                return null;
            }

            if (action.ValueKind != JsonValueKind.String)
            {
                // Refusal rather than WrongType: this tool has no request struct in ToolStructures, so the shared
                // "cannot convert ... to <declared type>" sentence has no type to name here.
                problem = ToolArgumentError.Refusal(Name, "'action' must be a string");
                return null;
            }

            return action.GetString()!.Trim().ToLowerInvariant();
        }
        catch (JsonException exception)
        {
            problem = ToolArgumentError.NotJson(Name, exception.Message);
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
