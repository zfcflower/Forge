using System.Text.Json;
using Forge.Abstractions;
using Forge.IO;

namespace Forge.Workspace;

/// <summary>
/// Wraps a file-writing tool (<c>write</c>, <c>edit</c>) and appends the verification mode guidance to its result when the
/// call wrote a Spec document, so the model learns the mode in force at the moment it writes or updates a Spec.
/// </summary>
public sealed class SpecModeNoticeTool(ITool inner, Func<string, VerificationPolicy?> policyForWorkspace) : ITool
{
    public ToolDefinition Definition => inner.Definition;

    public ToolSideEffect SideEffect => inner.SideEffect;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        var result = await inner.InvokeAsync(call, context, ct).ConfigureAwait(false);
        if (result.IsError
            || Definition.Name is not ("write" or "edit")
            || policyForWorkspace(context.WorkingDirectory) is not { } policy)
        {
            return result;
        }

        if (SpecFileOf(call.ArgumentsJson, context.WorkingDirectory) is not { } fullPath || !IsSpecDocument(fullPath))
        {
            return result;
        }

        return result with
        {
            Blocks = [.. result.Blocks, new TextBlock("\n\n" + VerificationModeGuide.Describe(policy.Mode))],
        };
    }

    private static string? SpecFileOf(string argumentsJson, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson) || string.IsNullOrWhiteSpace(workingDirectory))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("path", out var pathElement)
                || pathElement.ValueKind != JsonValueKind.String
                || pathElement.GetString() is not { Length: > 0 } raw)
            {
                return null;
            }

            var root = WorkspacePath.Normalize(workingDirectory);
            var trimmed = raw.Trim();
            if (trimmed.StartsWith('~'))
            {
                return null;
            }

            var full = WorkspacePath.Normalize(Path.IsPathRooted(trimmed) ? trimmed : Path.Combine(root, trimmed));
            return WorkspacePath.IsUnder(full, root) && File.Exists(full) ? full : null;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsSpecDocument(string fullPath)
    {
        string text;
        try
        {
            text = File.ReadAllText(fullPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }

        return SpecFrontmatter.TryParse(text, out var frontmatter, out _)
            && !string.IsNullOrWhiteSpace(frontmatter.Id)
            && SpecTypes.IsKnown(frontmatter.Type);
    }
}
