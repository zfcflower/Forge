using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Mcp;

/// <summary>
/// <c>mcp_resource</c>: lets the agent list and read resources exposed by ready MCP servers. Offered only while at
/// least one ready server advertises the <c>resources</c> capability. Read-only.
/// </summary>
public sealed class McpResourceTool : ITool
{
    public const string Name = "mcp_resource";

    private const int DefaultMaxResultChars = 4 * 1024 * 1024;

    private const string Description =
        "List or read resources exposed by connected MCP servers. Use action=\"list\" (with optional server name) to discover resource URIs, or action=\"read\" with server and uri to fetch a resource's content. Read-only.";

    private const string SchemaJson =
        """{"type":"object","properties":{"action":{"type":"string","enum":["list","read"],"description":"Whether to list available resources or read one resource."},"server":{"type":"string","description":"Configured MCP server name. Optional for list (omit to list all resource-capable servers); required for read."},"uri":{"type":"string","description":"Resource URI to read (required when action is read)."}},"required":["action"],"additionalProperties":false}""";

    private readonly McpServerManager manager;
    private readonly int maxResultChars;

    public McpResourceTool(McpServerManager manager, int maxResultChars = DefaultMaxResultChars)
    {
        ArgumentNullException.ThrowIfNull(manager);
        this.manager = manager;
        this.maxResultChars = maxResultChars <= 0 ? int.MaxValue : maxResultChars;
        Definition = new ToolDefinition(Name, Description, SchemaJson);
    }

    public ToolDefinition Definition { get; }

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        var (action, server, uri, error) = ReadArguments(call.ArgumentsJson);
        if (error is not null)
        {
            return new ToolResult(error, IsError: true);
        }

        try
        {
            return action switch
            {
                "list" => await ListAsync(server, ct).ConfigureAwait(false),
                "read" => await ReadAsync(server, uri, ct).ConfigureAwait(false),
                _ => new ToolResult(
                    ToolArgumentError.Refusal(Name, "\"action\" must be \"list\" or \"read\"."), IsError: true),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (McpException exception)
        {
            return new ToolResult($"{Name} failed: {exception.Message}", IsError: true);
        }
    }

    private async Task<ToolResult> ListAsync(string? serverName, CancellationToken ct)
    {
        IReadOnlyList<string> targets;
        if (!string.IsNullOrWhiteSpace(serverName))
        {
            targets = [serverName];
        }
        else
        {
            targets = manager.ReadyResourceServers();
            if (targets.Count == 0)
            {
                return new ToolResult("No connected MCP server advertises resources.");
            }
        }

        var builder = new StringBuilder(256);
        var total = 0;
        var hadError = false;
        var singleServer = !string.IsNullOrWhiteSpace(serverName);
        foreach (var target in targets)
        {
            IReadOnlyList<McpResourceInfo> resources;
            try
            {
                resources = await manager.ListResourcesAsync(target, ct).ConfigureAwait(false);
            }
            catch (McpException exception) when (!singleServer)
            {
                hadError = true;
                builder.Append("- [").Append(target).Append("] error: ").Append(exception.Message).Append('\n');
                continue;
            }

            foreach (var resource in resources)
            {
                total++;
                builder.Append("- [").Append(target).Append("] ").Append(resource.Uri);
                if (!string.IsNullOrWhiteSpace(resource.Name) && !string.Equals(resource.Name, resource.Uri, StringComparison.Ordinal))
                {
                    builder.Append(" (").Append(resource.Name).Append(')');
                }

                if (!string.IsNullOrWhiteSpace(resource.MimeType))
                {
                    builder.Append(" · ").Append(resource.MimeType);
                }

                if (!string.IsNullOrWhiteSpace(resource.Description))
                {
                    builder.Append(": ").Append(resource.Description.Trim());
                }

                builder.Append('\n');
            }
        }

        if (total == 0 && !hadError)
        {
            return new ToolResult("No MCP resources available.");
        }

        return new ToolResult(Truncate(builder.ToString().TrimEnd()));
    }

    private async Task<ToolResult> ReadAsync(string? serverName, string? uri, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(serverName))
        {
            return new ToolResult(
                ToolArgumentError.Refusal(Name, "\"server\" is required when action is \"read\"."), IsError: true);
        }

        if (string.IsNullOrWhiteSpace(uri))
        {
            return new ToolResult(
                ToolArgumentError.Refusal(Name, "\"uri\" is required when action is \"read\"."), IsError: true);
        }

        var result = await manager.ReadResourceAsync(serverName, uri, ct).ConfigureAwait(false);
        return new ToolResult(Truncate(result.Text));
    }

    private string Truncate(string text)
    {
        if (text.Length <= maxResultChars)
        {
            return text;
        }

        var keep = maxResultChars;
        if (keep > 0 && char.IsHighSurrogate(text[keep - 1]))
        {
            keep--;
        }

        var builder = new StringBuilder(keep + 64);
        builder.Append(text, 0, keep);
        builder.Append('\n').Append(HarnessMarkers.Fact(
            "output truncated by the memory guard · "
            + (text.Length - keep).ToString(System.Globalization.CultureInfo.InvariantCulture)
            + " characters were never received and cannot be read back"));
        return builder.ToString();
    }

    private static (string? Action, string? Server, string? Uri, string? Error) ReadArguments(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return (null, null, null, ToolArgumentError.RequiredArgument(Name, "action"));
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null, null, ToolArgumentError.NotAnObject(Name, ToolArgumentError.KindOf(root.ValueKind)));
            }

            var action = ReadString(root, "action");
            if (string.IsNullOrEmpty(action))
            {
                return (null, null, null, ToolArgumentError.RequiredArgument(Name, "action"));
            }

            return (action, ReadString(root, "server"), ReadString(root, "uri"), null);
        }
        catch (JsonException exception)
        {
            return (null, null, null, ToolArgumentError.NotJson(Name, exception.Message));
        }
    }

    private static string? ReadString(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim()
            : null;
}
