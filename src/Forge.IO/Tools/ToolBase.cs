using System.Text.Json;
using System.Text.RegularExpressions;
using Forge.Abstractions;

namespace Forge.IO.Tools;

/// <summary>What kind of argument fault the call made: the sentence the model reads is built from it, so a missing parameter
/// and a misspelled one do not arrive in the same words.</summary>
public enum ToolArgumentFault
{
    /// <summary>The argument was read and refused: out of range, empty, or a value the tool does not accept.</summary>
    Refusal,

    /// <summary>A required parameter the call left out.</summary>
    Missing,

    /// <summary>An argument whose JSON value is not of the parameter's type.</summary>
    WrongType,
}

/// <summary>An argument the model sent is missing, of the wrong type, or out of range; the message is shown to the model.</summary>
public sealed class ToolArgumentException(string message, ToolArgumentFault fault = ToolArgumentFault.Refusal, string? parameter = null, string? received = null) : Exception(message)
{
    public ToolArgumentFault Fault { get; } = fault;

    public string? Parameter { get; } = parameter;

    public string? Received { get; } = received;

    /// <summary>A required parameter the call left out.</summary>
    public static ToolArgumentException Missing(string parameter) =>
        new($"'{parameter}' is required.", ToolArgumentFault.Missing, parameter);

    /// <summary>An argument whose JSON value cannot be read as the parameter's type; <paramref name="received"/> names what arrived.</summary>
    public static ToolArgumentException WrongType(string parameter, string received) =>
        new($"'{parameter}' must be of the parameter's type.", ToolArgumentFault.WrongType, parameter, received);
}

/// <summary>
/// The shared shape of the file and shell tools: a frozen definition (the schema is a constant string so two runs send
/// byte-identical tools), argument parsing from <see cref="JsonDocument"/>, and argument failures turned into error
/// results instead of exceptions. Cancellation is the only thing that escapes.
/// </summary>
public abstract class ToolBase(string name, string description, string schema, ToolSideEffect sideEffect) : ITool
{
    /// <summary>The arguments this tool declares, read once from its own schema: an argument outside it is refused, never ignored.</summary>
    private readonly ToolArguments declared = ToolArguments.FromSchema(schema);

    public ToolDefinition Definition { get; } = new(name, description, schema);

    public ToolSideEffect SideEffect { get; } = sideEffect;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
        }
        catch (JsonException exception)
        {
            return new ToolResult(ToolArgumentError.NotJson(Definition.Name, exception.Message), IsError: true);
        }

        using (document)
        {
            try
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return new ToolResult(
                        ToolArgumentError.NotAnObject(Definition.Name, ToolArgumentError.KindOf(document.RootElement.ValueKind)),
                        IsError: true);
                }

                if (declared.UnknownProperty(document.RootElement, Definition.Name) is { } unknown)
                {
                    return new ToolResult(unknown, IsError: true);
                }

                return await InvokeCoreAsync(document.RootElement, context with { CallId = call.Id }, ct).ConfigureAwait(false);
            }
            catch (ToolArgumentException exception)
            {
                var text = exception.Fault switch
                {
                    ToolArgumentFault.Missing => ToolArgumentError.RequiredArgument(Definition.Name, exception.Parameter!),
                    ToolArgumentFault.WrongType => ToolArgumentError.WrongType(Definition.Name, exception.Parameter!, exception.Received!),
                    _ => ToolArgumentError.Refusal(Definition.Name, exception.Message),
                };
                return new ToolResult(text, IsError: true);
            }
            catch (WorkspacePathException exception)
            {
                return new ToolResult($"{Definition.Name}: {exception.Message}", IsError: true);
            }
            catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException or InvalidOperationException or RegexMatchTimeoutException)
            {
                return new ToolResult($"{Definition.Name} failed: {exception.Message}", IsError: true);
            }
        }
    }

    protected abstract ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, ToolContext context, CancellationToken ct);

    /// <summary>
    /// The workspace root every path in this call is bounded by, with the links of its components resolved. It is the real
    /// path because <see cref="WorkspacePath.Resolve"/> answers with the real path: mixing the two spellings would make
    /// every relative form fail when the workspace itself sits under a link (macOS <c>/var</c>, a Windows junction, a
    /// substituted drive).
    /// </summary>
    protected static string Root(ToolContext context) =>
        WorkspacePath.ResolveRealPath(
            string.IsNullOrWhiteSpace(context.WorkingDirectory) ? Directory.GetCurrentDirectory() : context.WorkingDirectory);
}

/// <summary>Reads tool arguments without reflection: every accessor names the parameter in its error message.</summary>
public static class ToolJson
{
    public static string RequiredString(JsonElement arguments, string name)
    {
        var value = OptionalString(arguments, name);
        if (string.IsNullOrEmpty(value))
        {
            throw ToolArgumentException.Missing(name);
        }

        return value;
    }

    /// <summary>A parameter that takes one string or an array of strings; the answer is always a list.</summary>
    public static List<string> RequiredStrings(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            throw ToolArgumentException.Missing(name);
        }

        var list = new List<string>();
        if (value.ValueKind == JsonValueKind.String)
        {
            list.Add(value.GetString() ?? string.Empty);
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    throw ToolArgumentException.WrongType(name, ToolArgumentError.KindOf(item.ValueKind));
                }

                list.Add(item.GetString() ?? string.Empty);
            }
        }
        else
        {
            throw ToolArgumentException.WrongType(name, ToolArgumentError.KindOf(value.ValueKind));
        }

        if (list.Count == 0 || list.Any(string.IsNullOrWhiteSpace))
        {
            throw new ToolArgumentException($"'{name}' must name at least one path, and no path may be empty.");
        }

        return list;
    }

    /// <summary>
    /// An optional list of strings: absent or null means "not given" (null), a single string counts as a list of one. A
    /// blank entry and an empty array are refused rather than ignored - a list of paths with a hole in it is a malformed
    /// call, not an omission, and the tools that take lists act on every entry.
    /// </summary>
    public static List<string>? OptionalStrings(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() is { } one && !string.IsNullOrWhiteSpace(one) ? [one] : null;
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw ToolArgumentException.WrongType(name, ToolArgumentError.KindOf(value.ValueKind));
        }

        var list = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw ToolArgumentException.WrongType(name, ToolArgumentError.KindOf(value.ValueKind));
            }

            var text = item.GetString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new ToolArgumentException($"'{name}' must not contain an empty path.");
            }

            list.Add(text);
        }

        return list.Count == 0
            ? throw new ToolArgumentException($"'{name}' must name at least one path.")
            : list;
    }

    public static string? OptionalString(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw ToolArgumentException.WrongType(name, ToolArgumentError.KindOf(value.ValueKind));
        }

        return value.GetString();
    }

    /// <summary>
    /// An optional path that defaults to the workspace root. Absent, null and blank all mean "no path": these schemas say
    /// "default the root", and a model that fills an unused optional string with <c>""</c> is saying exactly that - the
    /// reading <c>shell</c> already gives <c>workdir</c>. Passing the blank through instead failed on the argument guard in
    /// <see cref="WorkspacePath.Resolve"/>, which exists for a caller that forgot a path, not for tool input.
    /// </summary>
    public static string OptionalPath(JsonElement arguments, string name) =>
        OptionalString(arguments, name) is { } value && !string.IsNullOrWhiteSpace(value) ? value : ".";

    public static int OptionalInt(JsonElement arguments, string name, int fallback, int minimum, int maximum)
    {
        if (!arguments.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return fallback;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
        {
            throw ToolArgumentException.WrongType(name, ToolArgumentError.KindOf(value.ValueKind));
        }

        if (number < minimum || number > maximum)
        {
            // A ceiling of int.MaxValue is the parse limit, not a contract: the tool clamps the real budget itself
            // (ToolNumber), so naming 2147483647 here would teach the model a bound that means nothing.
            throw new ToolArgumentException(maximum == int.MaxValue
                ? $"'{name}' is {number}; it must be at least {minimum}."
                : $"'{name}' is {number}; it must be between {minimum} and {maximum}.");
        }

        return number;
    }

    public static long OptionalLong(JsonElement arguments, string name, long fallback, long minimum, long maximum)
    {
        if (!arguments.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return fallback;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number))
        {
            throw ToolArgumentException.WrongType(name, ToolArgumentError.KindOf(value.ValueKind));
        }

        if (number < minimum || number > maximum)
        {
            throw new ToolArgumentException(maximum == long.MaxValue
                ? $"'{name}' is {number}; it must be at least {minimum}."
                : $"'{name}' is {number}; it must be between {minimum} and {maximum}.");
        }

        return number;
    }

    public static bool OptionalBool(JsonElement arguments, string name, bool fallback)
    {
        if (!arguments.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return fallback;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw ToolArgumentException.WrongType(name, ToolArgumentError.KindOf(value.ValueKind)),
        };
    }
}
