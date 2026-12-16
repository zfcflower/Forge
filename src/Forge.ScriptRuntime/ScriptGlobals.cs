using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Forge.Plugin.Sdk;
using Forge.Scripting.Tools;
using HarnessMarkers = Forge.Abstractions.HarnessMarkers;
using ToolResult = Forge.Scripting.Tools.ToolResult;

namespace Forge.Scripting;

/// <summary>
/// The globals one script run sees: <c>Tools</c> for inner calls (the only way out of the process), <c>Log</c> for
/// captured output and <c>Cancellation</c> for long loops. The entry point creates exactly one instance per invocation,
/// so a run never reuses another run's facade, log or token.
/// </summary>
public class ScriptGlobals
{
    private readonly Action<object?> log;
    private int blocks;

    /// <summary>Public, and not sealed, so the compiled script type (a separate assembly) can derive from it and see
    /// <c>Tools</c>, <c>Log</c> and <c>Cancellation</c> as its own members, exactly as the old script engine exposed them.</summary>
    public ScriptGlobals(ToolsFacade tools, Action<object?> log, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(log);
        Tools = tools;
        this.log = log;
        Cancellation = cancellation;
    }

    /// <summary>Carries one run's members into the compiled script type. The block counter starts at zero for that
    /// instance, which is why the copy is made once per run.</summary>
    protected ScriptGlobals(ScriptGlobals source)
        : this(source.Tools, source.log, source.Cancellation)
    {
    }

    public ToolsFacade Tools { get; }

    public CancellationToken Cancellation { get; }

    /// <summary>
    /// Appends one output block to the result: a fact line naming the block (<c>[--- log N · call #M: grep src ---]</c> or
    /// <c>[--- log N · expression: hits.Count ---]</c>), its number in print order, and the call it holds when the value is
    /// one a tool call returned. The header is what lets a reader tell two similar results apart, so it names the call
    /// rather than the expression when both are known; the two numbers are labelled differently because one line cannot
    /// carry two bare numerals. A boxed <see cref="ToolResult"/> takes the same header and body as the typed overload.
    /// </summary>
    /// <param name="value">The value to print.</param>
    /// <param name="expression">The argument as the script wrote it, filled in by the compiler.</param>
    public void Log(object? value, [CallerArgumentExpression(nameof(value))] string? expression = null)
    {
        var number = Interlocked.Increment(ref blocks);
        var label = value is ToolResult typed ? Label(in typed, expression) : Label(value, expression);
        log(HarnessMarkers.FactJoin(
                "log " + number.ToString(CultureInfo.InvariantCulture),
                label) +
            "\n" +
            ScriptOutput.FormatLog(value));
    }

    /// <summary>
    /// Appends one output block for a tool result without boxing the struct. The header names the numbered call the
    /// result carries (success or failure), or the argument as the script wrote it; the body is the tool's text on
    /// success, <c>Error: …</c> on failure — the same text <see cref="ToolResult.ToString"/> gives.
    /// </summary>
    /// <param name="result">The result to print.</param>
    /// <param name="expression">The argument as the script wrote it, filled in by the compiler.</param>
    public void Log(in ToolResult result, [CallerArgumentExpression(nameof(result))] string? expression = null)
    {
        var number = Interlocked.Increment(ref blocks);
        log(HarnessMarkers.FactJoin(
                "log " + number.ToString(CultureInfo.InvariantCulture),
                Label(in result, expression)) +
            "\n" +
            ScriptOutput.FormatToolResult(in result));
    }

    /// <summary>The call a value came from (<c>call #4: read src/a.cs</c>), else the argument's own source text
    /// (<c>expression: hits.Count</c>); see <see cref="ToolsFacade.CallLabel(object?)"/> and
    /// <see cref="ToolsFacade.CallLabel(in ToolResult)"/>.</summary>
    private string Label(object? value, string? expression)
    {
        if (Tools.CallLabel(value) is { } direct)
        {
            return direct;
        }

        return "expression: " + Expression(expression);
    }

    private string Label(in ToolResult result, string? expression)
    {
        if (Tools.CallLabel(in result) is { } direct)
        {
            return direct;
        }

        return "expression: " + Expression(expression);
    }

    private static string Expression(string? expression) => string.IsNullOrWhiteSpace(expression)
        ? "(no expression)"
        : ToolCallSubject.OneLine(expression);

    /// <summary>Synchronously parses JSON text into a <see cref="JsonElement"/>.</summary>
    public static JsonElement ParseJson(string json) => ParseJson<JsonElement>(json);

    /// <summary>Synchronously parses JSON text into <typeparamref name="T"/>.</summary>
    public static T ParseJson<T>(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            if (typeof(T) == typeof(JsonElement))
            {
                using var document = JsonDocument.Parse(json);
                return (T)(object)document.RootElement.Clone();
            }

            return JsonSerializer.Deserialize<T>(json, ToolsFacade.JsonOptions)!;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new ToolCallException("json", $"Text is not JSON that fits {typeof(T).Name}: {ex.Message}");
        }
    }
}

/// <summary>
/// Raised for a failed, refused or rejected inner tool call when a script asks for one to be thrown: by
/// <see cref="ToolResult.ValueOrThrow"/>, by <see cref="ToolsFacade.Describe"/> on a name this run cannot call, and by
/// <see cref="ScriptGlobals.ParseJson{T}"/> on text that is not JSON. A plain call never throws — it answers with a
/// <see cref="ToolResult"/>; the main program owns approval and result truncation, so a refusal arrives as the tool
/// result error text and this module never re-derives an approval decision.
/// </summary>
public sealed class ToolCallException(string toolName, string message) : Exception(message)
{
    public string ToolName { get; } = toolName;
}
