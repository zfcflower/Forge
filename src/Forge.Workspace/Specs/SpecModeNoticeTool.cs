using System.Text.Json;
using Forge.Abstractions;
using Forge.IO;

namespace Forge.Workspace;

/// <summary>
/// Wraps a file-writing tool (<c>write</c>, <c>edit</c>, <c>patch</c>) and appends the verification mode guidance to its
/// result when the call wrote a Spec document, so the model learns the mode in force at the moment it writes or updates a
/// Spec. The wrapped tool's own call scope and refusal answers are forwarded unchanged.
/// </summary>
public sealed class SpecModeNoticeTool(ITool inner, Func<string, VerificationPolicy?> policyForWorkspace)
    : ITool, IToolCallScope, IToolCallRefusal
{
    private static readonly string[] WriteTools = ["write", "edit", "patch"];

    private static readonly string[] PatchPathMarkers = ["*** Add File:", "*** Update File:", "*** Delete File:", "*** Move to:"];

    public ToolDefinition Definition => inner.Definition;

    public ToolSideEffect SideEffect => inner.SideEffect;

    public ToolCallScope ScopeOf(ToolCall call, string workingDirectory) =>
        inner is IToolCallScope scope ? scope.ScopeOf(call, workingDirectory) : ToolScopes.Of(inner, call, workingDirectory);

    public string? RefusalOf(ToolCall call, ToolContext context) =>
        inner is IToolCallRefusal refusal ? refusal.RefusalOf(call, context) : null;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        var result = await inner.InvokeAsync(call, context, ct).ConfigureAwait(false);
        if (result.IsError
            || !WriteTools.Contains(Definition.Name, StringComparer.Ordinal)
            || policyForWorkspace(context.WorkingDirectory) is not { } policy
            || !WroteSpecDocument(call, context.WorkingDirectory))
        {
            return result;
        }

        return result with
        {
            Blocks = [.. result.Blocks, new TextBlock("\n\n" + VerificationModeGuide.Describe(policy.Mode))],
        };
    }

    /// <summary>True when the call names or patches at least one Spec document that exists after the call.</summary>
    private bool WroteSpecDocument(ToolCall call, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(call.ArgumentsJson) || string.IsNullOrWhiteSpace(workingDirectory))
        {
            return false;
        }

        var written = Definition.Name == "patch" ? PatchPaths(call.ArgumentsJson) : SinglePath(call.ArgumentsJson);
        foreach (var raw in written)
        {
            if (IsSpecFile(raw, workingDirectory))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The paths a patch text writes: its <c>*** Add File</c>, <c>*** Update File</c>, <c>*** Delete File</c> and <c>*** Move to</c> lines.</summary>
    private static IReadOnlyList<string> PatchPaths(string argumentsJson)
    {
        if (ReadString(argumentsJson, "patchText") is not { Length: > 0 } patchText)
        {
            return [];
        }

        var paths = new List<string>();
        foreach (var rawLine in patchText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            // Headers start at column 0; a hunk line (` `, `+`, `-`) quoting patch syntax is never a header.
            var line = rawLine.TrimEnd();
            string? path = null;
            foreach (var marker in PatchPathMarkers)
            {
                if (line.StartsWith(marker, StringComparison.Ordinal))
                {
                    path = line[marker.Length..].Trim();
                    break;
                }
            }

            if (path is { Length: > 0 })
            {
                paths.Add(path);
            }
        }

        return paths;
    }

    private static IReadOnlyList<string> SinglePath(string argumentsJson) =>
        ReadString(argumentsJson, "path") is { Length: > 0 } path ? [path] : [];

    private static string? ReadString(string argumentsJson, string name)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty(name, out var element)
                || element.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return element.GetString()?.Trim();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsSpecFile(string raw, string workingDirectory)
    {
        string full;
        try
        {
            var root = WorkspacePath.Normalize(workingDirectory);
            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('~'))
            {
                return false;
            }

            full = WorkspacePath.Normalize(Path.IsPathRooted(trimmed) ? trimmed : Path.Combine(root, trimmed));
            if (!WorkspacePath.IsUnder(full, root) || !File.Exists(full))
            {
                return false;
            }
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        string text;
        try
        {
            text = File.ReadAllText(full);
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
