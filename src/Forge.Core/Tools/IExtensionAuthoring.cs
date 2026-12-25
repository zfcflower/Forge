using Forge.Abstractions;

namespace Forge.Core.Tools;

/// <summary>Extension forms an agent can author: <c>plugin</c> (declarative C#, compiled by the CLR worker).</summary>
public static class ExtensionDraftKinds
{
    public const string Plugin = "plugin";
}

/// <summary>A permission the extension asks for; <see cref="Kind"/> is a <c>PermissionKind</c> name such as <c>ReadFile</c>.</summary>
public sealed record ExtensionPermissionDraft(string Kind, string? Scope = null);

public sealed record ExtensionDependencyDraft(string Name, string Version);

/// <summary>
/// What <c>extension</c> action <c>stage</c> submits. <see cref="Files"/> maps relative paths to full text; the
/// manifest is generated from the structured fields, never written by the agent. <see cref="IsUpdate"/> states the agent's
/// intent: create fails when the id already exists, update fails when it does not.
/// </summary>
public sealed record ExtensionDraft(
    string Id,
    string Version,
    string Kind,
    IReadOnlyDictionary<string, string> Files,
    IReadOnlyList<ExtensionPermissionDraft> Permissions,
    IReadOnlyList<ExtensionDependencyDraft> Dependencies,
    bool IsUpdate);

public enum ExtensionSubmitOutcome
{
    /// <summary>The plugin is installed and switched on; its tools are registered from the next model request.</summary>
    Installed,

    /// <summary>The draft never reached the plugin registry: validation or compile errors, or a host failure.</summary>
    Invalid,
}

/// <summary>
/// <see cref="Message"/> is model-facing text: the diagnostics of a draft that did not install. <see cref="Enabled"/> is false
/// when the new version was installed into a plugin the user has switched off: it registers no tool until it is switched on.
/// </summary>
public sealed record ExtensionSubmitResult(
    ExtensionSubmitOutcome Outcome,
    string Message,
    IReadOnlyList<string> ToolNames,
    bool Enabled = true);

/// <summary>One installed extension as <c>extension</c> action <c>list</c> reports it.</summary>
public sealed record ExtensionSummary(
    string Id,
    string Version,
    string Status,
    IReadOnlyList<string> ToolNames,
    string? Error = null);

/// <summary>
/// The only extension capability Core holds. Implemented by the app: <see cref="SubmitAsync"/> compiles and installs the
/// draft as the plugin's active version, switched on; the user switches a plugin off and removes it from the extensions
/// settings, never the agent.
/// </summary>
public interface IExtensionAuthoring
{
    Task<IReadOnlyList<ExtensionSummary>> ListAsync(CancellationToken ct);

    Task<ExtensionSubmitResult> SubmitAsync(ExtensionDraft draft, ToolContext context, CancellationToken ct);

    /// <summary>Returns model-facing text describing the result; failures are text too, not exceptions.</summary>
    Task<string> DisableAsync(string id, string version, CancellationToken ct);

    /// <summary>Returns model-facing text. The confirmation happens before this call, as the tool's own approval.</summary>
    Task<string> DeleteAsync(string id, string version, CancellationToken ct);
}

/// <summary>Names of the extension tools; the app's approval policy allows the tool without asking, and
/// <c>extension</c> asks for itself on a delete.</summary>
public static class ExtensionToolNames
{
    public const string Extension = "extension";

    /// <summary>The tool installs, switches off or lists extensions, so it needs no tool-call approval of its own. Its
    /// delete action keeps its confirmation through <see cref="IToolCallConfirmation"/>, which is per call: the tool has one
    /// name for four actions, and only one of them may remove anything for good.</summary>
    public static IReadOnlyList<string> AllowedWithoutAsking { get; } = [Extension];
}

/// <summary>Factory for the extension tool. It is for the root agent only: no built-in agent lists it.</summary>
public static class ExtensionTools
{
    /// <summary>Defense in depth: the tool surface already hides this tool from sub-agents; a call from depth &gt; 0 still gets an error result and never reaches authoring.</summary>
    internal static ToolResult? RefuseSubAgent(ToolContext context, string toolName) =>
        context.AgentDepth > 0
            ? new ToolResult($"{toolName}: only the root agent may manage extensions.", IsError: true)
            : null;

    /// <summary>
    /// Builds the extension tool over one <paramref name="authoring"/> implementation. It is created once per host and
    /// registered as an external tool; nothing here can approve an extension without the user.
    /// </summary>
    public static IReadOnlyList<ITool> Create(IExtensionAuthoring authoring)
    {
        ArgumentNullException.ThrowIfNull(authoring);
        return [new ExtensionTool(authoring)];
    }
}
