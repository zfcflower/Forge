using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forge.Plugin.Sdk;

namespace Forge.Scripting;

/// <summary>
/// The tool surface one script run sees. Every call goes to the main program through <see cref="IHostFacade"/>; this
/// module resolves no tool in-process and never decides approval. The names a script may call come from this run's
/// <see cref="ToolDeclaration"/> metadata only, and calls are bounded by a per-run concurrency limit and truncated to
/// the configured size.
/// <para>
/// The same metadata is what a script may read about itself: <see cref="List"/> and <see cref="Describe"/> report the
/// callable names and one tool's side effect, description and argument schema from this run's declarations. That is why
/// the <c>run_code</c> tool definition in the model prompt carries no per-tool schema list: a script looks a tool up by
/// name when it needs it, at no cost to every turn's prompt.
/// </para>
/// </summary>
public sealed class ToolsFacade : IDisposable
{
    /// <summary>The script's own tool on the main side; a script can never call it (no recursion).</summary>
    public const string ReservedToolName = "run_code";

    private const int ListedNames = 40;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    private readonly IHostFacade host;
    private readonly Dictionary<string, ToolDeclaration> callable;
    private readonly SemaphoreSlim slots;
    private readonly int maxResultChars;
    private readonly CancellationToken ct;

    internal ToolsFacade(
        IHostFacade host,
        IReadOnlyList<ToolDeclaration> tools,
        int maxConcurrency,
        int maxResultChars,
        CancellationToken ct)
    {
        this.host = host;
        this.maxResultChars = maxResultChars;
        this.ct = ct;
        slots = new SemaphoreSlim(maxConcurrency, maxConcurrency);

        callable = new Dictionary<string, ToolDeclaration>(tools.Count, StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            if (!string.Equals(tool.Name, ReservedToolName, StringComparison.Ordinal))
            {
                callable[tool.Name] = tool;
            }
        }
    }

    /// <summary>The names this script may call, ordinal-sorted. Read-only: it reports this run's declarations and calls nothing.</summary>
    public IReadOnlyList<string> List()
    {
        var names = new string[callable.Count];
        var index = 0;
        foreach (var name in callable.Keys)
        {
            names[index++] = name;
        }

        Array.Sort(names, StringComparer.Ordinal);
        return names;
    }

    /// <summary>
    /// One callable tool as text: its name, side effect, full description and argument schema. Calls nothing — the answer
    /// comes from this run's declaration, so it is stable for the whole run and costs no main-program round trip.
    /// </summary>
    /// <exception cref="ToolCallException">The name is not callable in this run.</exception>
    public string Describe(string toolName)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        if (!callable.TryGetValue(toolName, out var tool))
        {
            throw new ToolCallException(
                toolName,
                $"Unknown tool '{toolName}'. Available tools: {AvailableNames()}.");
        }

        var schema = string.IsNullOrWhiteSpace(tool.InputSchemaJson) ? "{}" : tool.InputSchemaJson.Trim();
        var description = string.IsNullOrWhiteSpace(tool.Description) ? "(no description)" : tool.Description.Trim();
        return new StringBuilder(description.Length + schema.Length + 64)
            .Append(tool.Name)
            .Append(" [")
            .Append(SideEffectToken(tool.SideEffect))
            .Append("] ")
            .Append(description)
            .Append("\nargs=")
            .Append(schema)
            .ToString();
    }

    private static string SideEffectToken(ToolSideEffect sideEffect) => sideEffect switch
    {
        ToolSideEffect.ReadOnly => "read-only",
        ToolSideEffect.Write => "write",
        _ => "execute",
    };

    private static readonly JsonElement EmptyObjectElement = ParseEmptyObject();

    private static JsonElement ParseEmptyObject()
    {
        using var doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }

    public Task<string> Call(string toolName)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        return CallElementAsync(toolName, EmptyObjectElement);
    }

    public Task<string> Call(string toolName, object? arguments)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        ValidateToolName(toolName);
        return InvokeElementAsync(toolName, ToArgumentsElement(toolName, arguments));
    }

    public Task<T> Call<T>(string toolName)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        return DeserializeCallAsync<T>(toolName, CallElementAsync(toolName, EmptyObjectElement));
    }

    public Task<T> Call<T>(string toolName, object? arguments)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        ValidateToolName(toolName);
        return DeserializeCallAsync<T>(toolName, InvokeElementAsync(toolName, ToArgumentsElement(toolName, arguments)));
    }

    /// <summary>Invokes a main-program tool by name and returns its text result; the arguments must be a JSON object.</summary>
    public async Task<string> CallJson(string toolName, string? argumentsJson)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        ValidateToolName(toolName);
        var arguments = ParseArguments(toolName, argumentsJson);
        return await InvokeElementAsync(toolName, arguments).ConfigureAwait(false);
    }

    private async Task<string> CallElementAsync(string toolName, JsonElement arguments)
    {
        ValidateToolName(toolName);
        return await InvokeElementAsync(toolName, arguments).ConfigureAwait(false);
    }

    private void ValidateToolName(string toolName)
    {
        if (string.Equals(toolName, ReservedToolName, StringComparison.Ordinal))
        {
            throw new ToolCallException(
                toolName,
                $"{ReservedToolName} cannot call itself; call the underlying tools directly.",
                denied: true);
        }

        if (!callable.ContainsKey(toolName))
        {
            throw new ToolCallException(
                toolName,
                $"Unknown tool '{toolName}'. Available tools: {AvailableNames()}.");
        }
    }

    private async Task<string> InvokeElementAsync(string toolName, JsonElement arguments)
    {
        ct.ThrowIfCancellationRequested();
        await slots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            HostToolResult result;
            try
            {
                result = await host.CallToolAsync(toolName, arguments, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new ToolCallException(toolName, $"The call to '{toolName}' failed in the host: {ex.GetType().Name}: {ex.Message}");
            }

            var content = TextBounds.Truncate(result.Content ?? string.Empty, maxResultChars, "tool result");
            if (result.IsError)
            {
                throw new ToolCallException(toolName, content);
            }

            return content;
        }
        finally
        {
            slots.Release();
        }
    }

    public Task<T> CallJson<T>(string toolName, string? argumentsJson) =>
        DeserializeCallAsync<T>(toolName, CallJson(toolName, argumentsJson));

    private static async Task<T> DeserializeCallAsync<T>(string toolName, Task<string> callTask)
    {
        var text = await callTask.ConfigureAwait(false);
        if (typeof(T) == typeof(string))
        {
            return (T)(object)text;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(text, JsonOptions)!;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new ToolCallException(
                toolName,
                $"The result of '{toolName}' is not JSON that fits {typeof(T).Name}: {ex.Message}. Use CallJson and parse it yourself.");
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Scripts call it as Tools.Json(...), where Tools is an instance property; static would not compile.")]
    public JsonElement Json(string json) => Json<JsonElement>(json);

    /// <summary>
    /// Parses JSON text into <typeparamref name="T"/>, exactly as <c>Tools.Json&lt;T&gt;(text)</c> in the tool description and
    /// the built-in skills promise. It stays an instance member (CA1822 suppressed below): a script reaches the facade through
    /// <see cref="ScriptGlobals.Tools"/>, so a static member would be CS0176 for every script that calls it the documented way.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Scripts call it as Tools.Json<T>(...), where Tools is an instance property; static would not compile.")]
    public T Json<T>(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            if (typeof(T) == typeof(JsonElement))
            {
                using var document = JsonDocument.Parse(json);
                return (T)(object)document.RootElement.Clone();
            }

            return JsonSerializer.Deserialize<T>(json, JsonOptions)!;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new ToolCallException("json", $"Text is not JSON that fits {typeof(T).Name}: {ex.Message}");
        }
    }

    private static JsonElement ParseArguments(string toolName, string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return EmptyObjectElement;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new ToolCallException(toolName, $"Arguments for '{toolName}' must be a JSON object.");
            }

            return document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new ToolCallException(toolName, $"Arguments for '{toolName}' are not valid JSON: {ex.Message}");
        }
    }

    private string AvailableNames()
    {
        var names = new StringBuilder(128);
        var sorted = List();
        var shown = 0;
        foreach (var name in sorted)
        {
            if (shown >= ListedNames)
            {
                names.Append(", ...");
                break;
            }

            if (shown > 0)
            {
                names.Append(", ");
            }

            names.Append(name);
            shown++;
        }

        return names.Length == 0 ? "(none)" : names.ToString();
    }

    private static JsonElement ToArgumentsElement(string toolName, object? arguments)
    {
        try
        {
            JsonElement element = arguments switch
            {
                null => EmptyObjectElement,
                string text => ParseArguments(toolName, text),
                JsonElement existing => existing.Clone(),
                JsonDocument document => document.RootElement.Clone(),
                JsonNode node => JsonSerializer.SerializeToElement(node, JsonOptions),
                var other => JsonSerializer.SerializeToElement(other, other.GetType(), JsonOptions),
            };
            if (element.ValueKind != JsonValueKind.Object)
            {
                throw new ToolCallException(toolName, $"Arguments for '{toolName}' must be a JSON object.");
            }

            return element;
        }
        catch (ToolCallException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            throw new ToolCallException(
                toolName,
                string.Create(CultureInfo.InvariantCulture, $"arguments for '{toolName}' cannot be serialized to JSON: {ex.Message}"));
        }
    }

    /// <summary>Releases the tool-call concurrency slots. The harness owns one facade per run and disposes it once the
    /// run has settled; a run abandoned to a still-running script is deliberately not disposed, exactly like its token
    /// source, because that script still calls tools through this facade.</summary>
    public void Dispose() => slots.Dispose();
}
