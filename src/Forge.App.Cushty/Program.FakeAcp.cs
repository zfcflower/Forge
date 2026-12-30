using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace Forge.App.Cushty;

internal static partial class Program
{
    private static bool IsFakeAcpAgent(string[] args) =>
        args.Any(static arg => string.Equals(arg, "--fake-acp-agent", StringComparison.OrdinalIgnoreCase));

    private static async Task<int> RunFakeAcpAgentAsync()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false);
        var output = Console.OpenStandardOutput();
        var writeGate = new SemaphoreSlim(1, 1);
        var sessions = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var sessionSequence = 0;

        async Task WriteAsync(string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json + "\n");
            await writeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await output.WriteAsync(bytes).ConfigureAwait(false);
                await output.FlushAsync().ConfigureAwait(false);
            }
            finally
            {
                writeGate.Release();
            }
        }

        while (await input.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                continue;
            }

            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("method", out var methodElement)
                    || methodElement.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var method = methodElement.GetString() ?? string.Empty;
                var hasId = root.TryGetProperty("id", out var idElement);
                var idJson = hasId ? idElement.GetRawText() : "null";
                var parameters = root.TryGetProperty("params", out var paramsElement) ? paramsElement : default;

                switch (method)
                {
                    case "initialize":
                        await WriteAsync(
                            "{\"jsonrpc\":\"2.0\",\"id\":" + idJson
                            + ",\"result\":{\"protocolVersion\":1,\"agentCapabilities\":{\"loadSession\":true,"
                            + "\"sessionCapabilities\":{\"resume\":{}}},\"authMethods\":[]}}").ConfigureAwait(false);
                        break;

                    case "session/new":
                        var newSessionId = "fake-acp-s-" + Interlocked.Increment(ref sessionSequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
                        sessions[newSessionId] = "acp-model-a";
                        await WriteAsync(
                            "{\"jsonrpc\":\"2.0\",\"id\":" + idJson
                            + ",\"result\":{\"sessionId\":" + JsonQuote(newSessionId)
                            + ",\"configOptions\":" + FakeAcpConfigOptions("acp-model-a") + "}}").ConfigureAwait(false);
                        break;

                    case "session/load":
                    case "session/resume":
                        var loadedId = JsonString(parameters, "sessionId") ?? "fake-acp-s-1";
                        var loadedModel = sessions.GetOrAdd(loadedId, "acp-model-a");
                        await WriteAsync(
                            "{\"jsonrpc\":\"2.0\",\"id\":" + idJson
                            + ",\"result\":{\"sessionId\":" + JsonQuote(loadedId)
                            + ",\"configOptions\":" + FakeAcpConfigOptions(loadedModel) + "}}").ConfigureAwait(false);
                        break;

                    case "session/set_config_option":
                        var configSessionId = JsonString(parameters, "sessionId") ?? "fake-acp-s-1";
                        var configId = JsonString(parameters, "configId");
                        var value = JsonString(parameters, "value");
                        if (string.Equals(configId, "model", StringComparison.Ordinal)
                            && value is "acp-model-a" or "acp-model-b")
                        {
                            sessions[configSessionId] = value;
                        }

                        var currentModel = sessions.GetOrAdd(configSessionId, "acp-model-a");
                        await WriteAsync(
                            "{\"jsonrpc\":\"2.0\",\"id\":" + idJson
                            + ",\"result\":{\"configOptions\":" + FakeAcpConfigOptions(currentModel) + "}}").ConfigureAwait(false);
                        break;

                    case "session/close":
                        if (JsonString(parameters, "sessionId") is { Length: > 0 } closingId)
                        {
                            sessions.TryRemove(closingId, out _);
                        }

                        await WriteAsync("{\"jsonrpc\":\"2.0\",\"id\":" + idJson + ",\"result\":{}}").ConfigureAwait(false);
                        break;

                    case "session/cancel":
                        break;

                    case "session/prompt":
                        var promptSessionId = JsonString(parameters, "sessionId") ?? "fake-acp-s-1";
                        var promptText = ReadPromptText(parameters);
                        var reply = promptText.Contains("Reply with only the title", StringComparison.Ordinal)
                            ? "ACP Fake Title"
                            : "fake acp reply";
                        _ = Task.Run(async () =>
                        {
                            await WriteAsync(
                                "{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":{\"sessionId\":"
                                + JsonQuote(promptSessionId)
                                + ",\"update\":{\"sessionUpdate\":\"agent_message_chunk\",\"content\":{\"type\":\"text\",\"text\":"
                                + JsonQuote(reply) + "}}}}").ConfigureAwait(false);
                            await WriteAsync(
                                "{\"jsonrpc\":\"2.0\",\"id\":" + idJson
                                + ",\"result\":{\"stopReason\":\"end_turn\",\"usage\":{\"inputTokens\":12,\"outputTokens\":4,"
                                + "\"thoughtTokens\":0,\"cachedReadTokens\":0}}}").ConfigureAwait(false);
                        });
                        break;

                    default:
                        if (hasId)
                        {
                            await WriteAsync(
                                "{\"jsonrpc\":\"2.0\",\"id\":" + idJson
                                + ",\"error\":{\"code\":-32601,\"message\":" + JsonQuote($"The fake ACP agent has no '{method}'.") + "}}").ConfigureAwait(false);
                        }

                        break;
                }
            }
        }

        return 0;
    }

    private static string FakeAcpConfigOptions(string currentModel) =>
        "[{\"id\":\"model\",\"name\":\"Model\",\"category\":\"model\",\"type\":\"select\",\"currentValue\":"
        + JsonQuote(currentModel)
        + ",\"options\":[{\"value\":\"acp-model-a\",\"name\":\"acp-model-a\"},"
        + "{\"value\":\"acp-model-b\",\"name\":\"acp-model-b\"}]}]";

    private static string JsonQuote(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\b':
                    builder.Append("\\b");
                    break;
                case '\f':
                    builder.Append("\\f");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (ch < 0x20)
                    {
                        builder.Append("\\u").Append(((int)ch).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(ch);
                    }

                    break;
            }
        }

        builder.Append('"');
        return builder.ToString();
    }

    private static string? JsonString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string ReadPromptText(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("prompt", out var prompt)
            || prompt.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var block in prompt.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object
                && string.Equals(JsonString(block, "type"), "text", StringComparison.Ordinal)
                && JsonString(block, "text") is { Length: > 0 } text)
            {
                if (builder.Length > 0)
                {
                    builder.Append('\n');
                }

                builder.Append(text);
            }
        }

        return builder.ToString();
    }
}
