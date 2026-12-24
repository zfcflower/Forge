using System.Text;
using System.Text.Json;

namespace Forge.Abstractions;

/// <summary>
/// The text of one tool-call argument error, composed in one place: a C#-diagnostic first line naming the request type the
/// caller wrote (or would write in a script), then the request's correct structure as <see cref="ToolStructures"/> states
/// it. The structure line is left out when the request takes no parameters and for a tool with no typed request at all (an
/// MCP or plugin tool, whose arguments come from its own schema).
/// <para>Every sentence is the compiler's own wording on purpose: a model that just failed to write
/// <c>new GrepRequest(Pattern: "…")</c> reads the same sentence it would get from Roslyn, next to the signature it can copy.</para>
/// </summary>
public static class ToolArgumentError
{
    private const string StructurePrefix = "Correct structure: ";

    /// <summary>
    /// An argument the tool's schema does not declare, when the caller named one that is a property of the request
    /// (the PascalCase spelling of a declared parameter is what a model reaches for) or misspelled a parameter.
    /// </summary>
    public static string UnknownArgument(string toolName, string argument, IReadOnlyList<string> declared)
    {
        ArgumentNullException.ThrowIfNull(declared);
        if (declared.Count == 0)
        {
            return Head(toolName, $"'{Request(toolName)}' has no parameters; it takes no arguments");
        }

        if (PropertyOf(argument, declared) is { } parameter)
        {
            return Head(toolName, $"'{argument}' is a property, not a constructor parameter; did you mean '{parameter}'?");
        }

        var suggestion = Suggest(argument, declared);
        var sentence = $"'{Request(toolName)}' does not have a parameter named '{argument}'";
        return Head(toolName, suggestion is null ? sentence : $"{sentence}; did you mean '{suggestion}'?");
    }

    /// <summary>A required parameter the call left out.</summary>
    public static string RequiredArgument(string toolName, string parameter) =>
        Head(toolName, $"there is no argument given that corresponds to the required parameter '{parameter}'");

    /// <summary>
    /// An argument whose JSON value cannot be read as the parameter's type; the expected type is the request's own
    /// declaration of that parameter, so the sentence names the type the caller has to write.
    /// </summary>
    public static string WrongType(string toolName, string parameter, string received) =>
        Head(toolName, $"cannot convert argument '{parameter}' from '{received}' to '{DeclaredType(toolName, parameter)}'");

    /// <summary>How a JSON value reads in an error sentence: <c>a string</c>, <c>an array</c>…</summary>
    public static string KindOf(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Object => "an object",
        JsonValueKind.Array => "an array",
        JsonValueKind.String => "a string",
        JsonValueKind.Number => "a number",
        JsonValueKind.True or JsonValueKind.False => "a boolean",
        JsonValueKind.Null => "null",
        _ => "nothing",
    };

    /// <summary>The arguments are not a JSON object; <paramref name="received"/> names what arrived (an array, a string…).</summary>
    public static string NotAnObject(string toolName, string received) =>
        Head(toolName, $"the arguments are not a JSON object (got {received})");

    /// <summary>The arguments are not JSON at all; <paramref name="message"/> is the parser's own text.</summary>
    public static string NotJson(string toolName, string message) =>
        Head(toolName, $"the arguments are not valid JSON: {message}");

    /// <summary>An argument that was read but refused: out of range, empty, or a value the tool does not accept.</summary>
    public static string Refusal(string toolName, string sentence) => Head(toolName, sentence);

    /// <summary>The request type an argument error names: <c>GrepRequest</c> for <c>grep</c>, the tool name itself when it has none.</summary>
    public static string Request(string toolName)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        var structure = ToolStructures.Of(toolName);
        if (structure is null)
        {
            return toolName;
        }

        var open = structure.IndexOf('(', StringComparison.Ordinal);
        return open < 0 ? structure : structure[..open];
    }

    /// <summary>The first line for <paramref name="toolName"/>, plus the folded structure line when the request has parameters.</summary>
    private static string Head(string toolName, string sentence)
    {
        // Roslyn's diagnostics carry no closing period; the trailing dot the tools used to end a sentence with is dropped so
        // the first line reads like the compiler's own.
        sentence = sentence.TrimEnd('.');
        var structure = ToolStructures.Of(toolName);
        if (structure is null)
        {
            return $"{toolName}: {sentence}";
        }

        var open = structure.IndexOf('(', StringComparison.Ordinal);
        var head = $"{structure[..open]}: {sentence}";
        var parameters = structure[(open + 1)..^1];
        return parameters.Length == 0
            ? head
            : new StringBuilder(head.Length + structure.Length + 64)
                .Append(head)
                .Append('\n')
                .Append(StructureLine(structure))
                .ToString();
    }

    /// <summary>
    /// <c>Correct structure: XRequest(…)</c> on one line while it fits, otherwise one parameter per line: a request like
    /// <c>SpecEditRequest</c> carries fifteen parameters, and a signature that wraps past the line is what keeps the error
    /// itself readable. Composed here so a runtime argument error and a compile-time request-constructor error state the
    /// request the same way.
    /// </summary>
    public static string StructureLine(string structure)
    {
        if (StructurePrefix.Length + structure.Length <= 140)
        {
            return StructurePrefix + structure;
        }

        var open = structure.IndexOf('(', StringComparison.Ordinal);
        var builder = new StringBuilder(structure.Length + 64);
        builder.Append(StructurePrefix).Append(structure[..(open + 1)]).Append('\n');
        var parameters = SplitTopLevel(structure[(open + 1)..^1]);
        for (var index = 0; index < parameters.Count; index++)
        {
            builder.Append("    ").Append(parameters[index]);
            builder.Append(index == parameters.Count - 1 ? ")\n" : ",\n");
        }

        return builder.ToString().TrimEnd('\n');
    }

    private static List<string> SplitTopLevel(string parameters)
    {
        var list = new List<string>();
        var depth = 0;
        var start = 0;
        for (var index = 0; index < parameters.Length; index++)
        {
            var character = parameters[index];
            if (character is '<' or '(' or '[')
            {
                depth++;
            }
            else if (character is '>' or ')' or ']')
            {
                depth--;
            }
            else if (character == ',' && depth == 0)
            {
                list.Add(parameters[start..index].Trim());
                start = index + 1;
            }
        }

        if (start < parameters.Length)
        {
            list.Add(parameters[start..].Trim());
        }

        return list;
    }

    /// <summary>The declared type text of <paramref name="parameter"/> in the request's structure, e.g. <c>int?</c>.</summary>
    private static string DeclaredType(string toolName, string parameter)
    {
        var structure = ToolStructures.Of(toolName);
        if (structure is not null)
        {
            var open = structure.IndexOf('(', StringComparison.Ordinal);
            foreach (var declared in SplitTopLevel(structure[(open + 1)..^1]))
            {
                var equals = declared.IndexOf('=', StringComparison.Ordinal);
                var declaration = equals < 0 ? declared : declared[..equals].TrimEnd();
                var space = declaration.LastIndexOf(' ');
                if (space > 0 && string.Equals(Bare(declaration[(space + 1)..]), Bare(parameter), StringComparison.Ordinal))
                {
                    return declaration[..space];
                }
            }
        }

        return "the parameter's type";
    }

    /// <summary>
    /// The declared parameter the caller's argument is the PascalCase spelling of, or null: <c>Pattern</c> is the property
    /// <c>pattern</c> fills, which is what a model writes when it reaches for an object initializer.
    /// </summary>
    private static string? PropertyOf(string argument, IReadOnlyList<string> declared)
    {
        if (argument.Length == 0 || !char.IsUpper(argument[0]))
        {
            return null;
        }

        foreach (var name in declared)
        {
            if (string.Equals(Pascal(name), argument, StringComparison.Ordinal))
            {
                return name;
            }
        }

        return null;
    }

    /// <summary>
    /// The declared parameter closest to <paramref name="argument"/>, when one is close enough to be the intended name and
    /// no second candidate ties it; null otherwise. A suggestion that is a guess reads worse than none.
    /// </summary>
    private static string? Suggest(string argument, IReadOnlyList<string> declared)
    {
        string? best = null;
        var bestDistance = int.MaxValue;
        var tied = false;
        foreach (var name in declared)
        {
            var distance = Distance(argument, name);
            if (distance < bestDistance)
            {
                best = name;
                bestDistance = distance;
                tied = false;
            }
            else if (distance == bestDistance)
            {
                tied = true;
            }
        }

        return best is not null && !tied && bestDistance <= Math.Max(1, Math.Min(3, best.Length / 3))
            ? best
            : null;
    }

    private static string Pascal(string name)
    {
        var bare = name.StartsWith('@') ? name[1..] : name;
        return bare.Length == 0 ? bare : char.ToUpperInvariant(bare[0]) + bare[1..];
    }

    private static string Bare(string name) => name.StartsWith('@') ? name[1..] : name;

    /// <summary>Ordinal case-insensitive edit distance, the cost model a spelling suggestion needs.</summary>
    private static int Distance(string left, string right)
    {
        left = Bare(left).ToLowerInvariant();
        right = Bare(right).ToLowerInvariant();
        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var column = 0; column <= right.Length; column++)
        {
            previous[column] = column;
        }

        for (var row = 1; row <= left.Length; row++)
        {
            current[0] = row;
            for (var column = 1; column <= right.Length; column++)
            {
                var cost = left[row - 1] == right[column - 1] ? 0 : 1;
                current[column] = Math.Min(
                    Math.Min(current[column - 1] + 1, previous[column] + 1),
                    previous[column - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[right.Length];
    }
}