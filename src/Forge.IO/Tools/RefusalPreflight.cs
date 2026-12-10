using System.Text.Json;
using Forge.IO.Paths;

namespace Forge.IO.Tools;

/// <summary>
/// The pre-flight half of the temp-folder refusal the five file writers already make when they run: the same answer, computed
/// from the same arguments, before the approval card exists. A target inside the OS temp folder is refused whatever the user
/// answers, so showing them a card for it is a click that cannot change the outcome.
/// <para>It resolves exactly the path the tool would resolve, with <c>allowOutside</c> on: the call it is judging is the one
/// that has not been approved yet, so <c>ToolContext.OutOfWorkspaceAllowed</c> is still false and resolving with it would only
/// turn every outside path into a resolution error. It treats an unreadable call as "not a refusal": a malformed argument is
/// the tool's own error, reported by the tool with its own wording.</para>
/// </summary>
internal static class RefusalPreflight
{
    /// <summary>
    /// Resolves a target from a call's arguments; null when they do not read (bad JSON, a missing or blank argument, a path
    /// the resolver refuses).
    /// </summary>
    internal static string? Resolve(string argumentsJson, Func<JsonElement, string?> resolve)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            return resolve(document.RootElement);
        }
        catch (Exception exception) when (exception is JsonException or ToolArgumentException or WorkspacePathException
            or ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The refusal text for a resolved target inside an OS temp folder, or null when there is nothing to refuse.</summary>
    internal static string? TempTarget(string toolName, string root, string? target)
    {
        if (target is null || !TemporaryFolders.Swallows(target, root))
        {
            return null;
        }

        return TemporaryRefusal.Text(toolName, FileOps.Display(root, target));
    }
}
