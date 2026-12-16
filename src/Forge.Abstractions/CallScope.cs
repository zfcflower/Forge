using System.Text.Json;

namespace Forge.Abstractions;

/// <summary>
/// The workspace boundary of one file or shell call, answered from its arguments alone: an argument that can only mean something
/// outside the workspace (an absolute path outside it, a home path, a <c>..</c> that escapes) makes the whole call an outside
/// call, so the approval policy asks the user once. Nothing here touches the disk - a plain relative path is inside, and a link
/// inside the workspace that points outside is left to the tool's own containment check.
/// <para>Shared vocabulary: the file and shell tools (<c>Forge.IO</c>) and the ACP provider's permission bridge judge an outside
/// boundary with this one implementation, so the two paths can never drift apart into different answers.</para>
/// </summary>
public static class CallScope
{
    /// <summary>What makes an argument a pattern rather than a path.</summary>
    private static readonly char[] Wildcards = ['*', '?', '[', '{'];

    /// <summary>The scope of a call from the path arguments it names (<c>path</c>, <c>from</c>, <c>to</c>, …).</summary>
    public static ToolCallScope Of(string workingDirectory, ToolCall call, params string[] pathNames)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(pathNames);
        var values = Values(call.ArgumentsJson, pathNames);
        return values is null ? ToolCallScope.OutsideWorkspace : Of(workingDirectory, values);
    }

    /// <summary>
    /// Outside when any value names a path outside the workspace; blank values are skipped. A leading <c>~</c> is expanded the
    /// way the file tools expand it, so the judgement is the real home directory rather than a keyword; a form the tools refuse
    /// (<c>~user</c>, or no home directory) is left to the tool - the call cannot do anything, so there is nothing to approve.
    /// </summary>
    public static ToolCallScope Of(string workingDirectory, IEnumerable<string> values) =>
        Judge(workingDirectory, values, expandHome: true);

    /// <summary>
    /// The scope of one <c>shell</c> call: its work directory plus every piece of the command line that can stand alone as a path.
    /// Unlike the file tools, a shell does expand <c>~</c>, so a home path is an outside path here.
    /// </summary>
    public static ToolCallScope OfCommand(string workingDirectory, ToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
        }
        catch (JsonException)
        {
            return ToolCallScope.OutsideWorkspace;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return ToolCallScope.OutsideWorkspace;
            }

            var values = new List<string>(16);
            if (Text(document.RootElement, "workdir") is { Length: > 0 } workdir)
            {
                values.Add(workdir);
            }

            if (Text(document.RootElement, "command") is { Length: > 0 } command)
            {
                // A one-file C# app is judged by its command line like any other program: what it does at run time is not in the
                // text, and a boundary that cannot be read is not asked about (the user's call: a write whose reach costs too
                // much to judge is not restricted). A path the line names outside the workspace still asks.
                ToolScopes.AddShellFragments(command, values);
            }

            return Judge(workingDirectory, values, expandHome: false);
        }
    }

    private static ToolCallScope Judge(string workingDirectory, IEnumerable<string> values, bool expandHome)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return ToolCallScope.OutsideWorkspace;
        }

        foreach (var value in values)
        {
            var trimmed = value.AsSpan().Trim();
            if (trimmed.IsEmpty)
            {
                continue;
            }

            var candidate = value;
            if (expandHome && trimmed[0] == '~')
            {
                try
                {
                    candidate = HomePath.Expand(value);
                }
                catch (ArgumentException)
                {
                    // The tool answers with the error; a card would ask the user to approve a call that cannot run.
                    continue;
                }
            }

            if (ToolScopes.NamesOutside(candidate, workingDirectory))
            {
                return ToolCallScope.OutsideWorkspace;
            }
        }

        return ToolCallScope.InsideWorkspace;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The named arguments as strings; a glob is reduced to the literal directory it starts from. Null when the JSON is unreadable.</summary>
    private static List<string>? Values(string? json, string[] pathNames)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var values = new List<string>(2);
            foreach (var name in pathNames)
            {
                if (document.RootElement.TryGetProperty(name, out var value))
                {
                    Collect(value, values);
                }
            }

            return values;
        }
    }

    private static void Collect(JsonElement value, List<string> into)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                if (value.GetString() is { } text)
                {
                    into.Add(LiteralPrefix(text));
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { } element)
                    {
                        into.Add(LiteralPrefix(element));
                    }
                }

                break;
        }
    }

    /// <summary>
    /// The literal part a pattern starts from: the text before its first wildcard, cut back to the last separator
    /// (<c>src/**/*.cs</c> → <c>src</c>); empty when the pattern starts at the workspace root.
    /// </summary>
    private static string LiteralPrefix(string pattern)
    {
        var wildcard = pattern.AsSpan().IndexOfAny(Wildcards);
        if (wildcard < 0)
        {
            return pattern;
        }

        if (wildcard == 0)
        {
            return string.Empty;
        }

        var separator = pattern.LastIndexOfAny(['/', '\\'], wildcard - 1);
        return separator < 0 ? pattern[..wildcard] : pattern[..separator];
    }
}
