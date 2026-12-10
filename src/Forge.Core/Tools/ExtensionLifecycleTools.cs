using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Tools;

/// <summary>
/// <c>extension_manage</c>: switch an installed version off, or remove it for good. Two intents and one schema - the arguments
/// are the same id and version - so one tool with an <c>operation</c> sends one definition instead of two.
/// <para>What it does not merge is the confirmation: removing an extension is irreversible and the app asks the user for that
/// very call (<see cref="IToolCallConfirmation"/>), while switching one off is undoable from settings and needs no card. A
/// name-keyed approval rule cannot express that once the two share a name, so the tool answers it per call.</para>
/// </summary>
public sealed class ExtensionManageTool : ITool, IToolCallConfirmation
{
    public const string Name = ExtensionToolNames.Manage;

    public const string DisableOperation = "disable";

    public const string DeleteOperation = "delete";

    private const string SchemaJson =
        """{"type":"object","properties":{"operation":{"type":"string","enum":["disable","delete"],"description":"disable (the default) switches the version off and keeps the approval, so the user can enable it again; delete removes it for good and asks the user first."},"extension_id":{"type":"string","description":"Extension id from extension_list."},"version":{"type":"string","description":"Installed version from extension_list."}},"required":["extension_id","version"],"additionalProperties":false}""";

    private const string Description =
        "Manage one installed extension version. `operation: \"disable\"` (the default) unregisters its tools until the user enables "
        + "it again in settings; `operation: \"delete\"` removes it for good, and the user is asked to confirm that call, after "
        + "which the same id and version stay blocked so a later draft needs a new version. Takes the id and version exactly as "
        + "extension_list reports them. Only delete when the user asked for it.";

    private readonly IExtensionAuthoring authoring;

    public ExtensionManageTool(IExtensionAuthoring authoring)
    {
        ArgumentNullException.ThrowIfNull(authoring);
        this.authoring = authoring;
        Definition = new ToolDefinition(Name, Description, SchemaJson);
    }

    public ToolDefinition Definition { get; }

    public ToolSideEffect SideEffect => ToolSideEffect.Write;

    /// <summary>Deleting asks; disabling does not. A call whose arguments cannot be read forces nothing - the tool reports it.</summary>
    public bool RequiresConfirmation(ToolCall call) =>
        string.Equals(OperationOf(call.ArgumentsJson), DeleteOperation, StringComparison.Ordinal);

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);

        if (ExtensionTools.RefuseSubAgent(context, Definition.Name) is { } refusal)
        {
            return refusal;
        }

        if (!ExtensionDraftReader.TryReadIdAndVersion(call.ArgumentsJson, out var id, out var version, out var error))
        {
            return new ToolResult($"{Name}: {error}", IsError: true);
        }

        var operation = OperationOf(call.ArgumentsJson);
        if (!string.Equals(operation, DisableOperation, StringComparison.Ordinal)
            && !string.Equals(operation, DeleteOperation, StringComparison.Ordinal))
        {
            return new ToolResult(
                $"{Name}: 'operation' must be \"{DisableOperation}\" or \"{DeleteOperation}\", not '{operation}'.", IsError: true);
        }

        try
        {
            var text = string.Equals(operation, DeleteOperation, StringComparison.Ordinal)
                ? await authoring.DeleteAsync(id, version, ct).ConfigureAwait(false)
                : await authoring.DisableAsync(id, version, ct).ConfigureAwait(false);
            return new ToolResult(text);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ToolResult($"{Name} failed: {exception.Message}", IsError: true);
        }
    }

    /// <summary>The <c>operation</c> as written, empty when absent; unknown values are the caller's refusal to report.</summary>
    private static string OperationOf(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("operation", out var operation)
                && operation.ValueKind == JsonValueKind.String
                && operation.GetString() is { } text
                && !string.IsNullOrWhiteSpace(text)
                    ? text.Trim().ToLowerInvariant()
                    : DisableOperation;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }
}
