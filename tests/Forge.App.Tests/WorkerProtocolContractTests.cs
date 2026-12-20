using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Forge.Worker.Contracts;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Guards the hand-maintained protocol schema from drifting away from the wire DTOs: every public property of each
/// message type must be listed under its own schema line, and the contract hash must be derived from that schema.
/// </summary>
public sealed class WorkerProtocolContractTests
{
    private static readonly (string Prefix, Type Type)[] SchemaTypes =
    [
        ("worker.envelope", typeof(WorkerEnvelope)),
        ("worker.hello", typeof(WorkerHelloRequest)),
        ("worker.hello.response", typeof(WorkerHelloResponse)),
        ("script.compile", typeof(CompileScriptRequest)),
        ("script.compile.response", typeof(CompileScriptResponse)),
        ("script.descriptor", typeof(ScriptDescriptor)),
        ("script.execute", typeof(ExecuteScriptRequest)),
        ("script.execute.context", typeof(WorkerCallContext)),
        ("script.execute.tool", typeof(WorkerToolDeclaration)),
        ("script.execute.options", typeof(WorkerExecutionOptions)),
        ("script.execute.response", typeof(ExecuteScriptResponse)),
        ("host.tool_call", typeof(ToolCallPayload)),
        ("host.tool_call.response", typeof(ToolCallResponse)),
        ("plugin.compile", typeof(CompilePluginRequest)),
        ("plugin.compile.permission", typeof(WorkerPermissionSpec)),
        ("plugin.compile.response", typeof(CompilePluginResponse)),
        ("plugin.compile.diagnostic", typeof(WorkerDiagnostic)),
        ("plugin.manifest", typeof(PluginManifest)),
        ("plugin.manifest.tool", typeof(PluginToolManifest)),
        ("plugin.manifest.command", typeof(PluginCommandManifest)),
        ("plugin.load", typeof(LoadPluginRequest)),
        ("plugin.load.response", typeof(LoadPluginResponse)),
        ("plugin.invoke_tool", typeof(ExecutePluginToolRequest)),
        ("plugin.invoke_tool.response", typeof(ExecutePluginToolResponse)),
        ("plugin.invoke_command", typeof(ExecutePluginCommandRequest)),
        ("plugin.invoke_command.response", typeof(ExecutePluginCommandResponse)),
    ];

    [Fact]
    public void The_contract_schema_lists_every_public_wire_property()
    {
        var schema = ParseSchema(WorkerProtocol.SchemaText);
        foreach (var (prefix, type) in SchemaTypes)
        {
            Assert.True(schema.TryGetValue(prefix, out var listed), $"The schema is missing the '{prefix}' line.");
            var actual = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(static property => JsonNamingPolicy.CamelCase.ConvertName(property.Name))
                .OrderBy(static name => name, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(listed.OrderBy(static name => name, StringComparer.Ordinal).ToArray(), actual);
        }
    }

    [Fact]
    public void The_contract_hash_is_the_sha256_of_the_versioned_schema()
    {
        var expected = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(WorkerProtocol.Version + "\n" + WorkerProtocol.SchemaText)));
        Assert.Equal(expected, WorkerProtocol.ContractHash);
    }

    private static Dictionary<string, string[]> ParseSchema(string schema)
    {
        var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var raw in schema.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = raw.IndexOf(':', StringComparison.Ordinal);
            Assert.True(colon > 0, $"The schema line '{raw}' has no prefix.");
            var fields = raw[(colon + 1)..]
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.True(result.TryAdd(raw[..colon], fields), $"The schema declares '{raw[..colon]}' twice.");
        }

        return result;
    }
}
