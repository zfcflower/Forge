using System.Text.Json.Serialization;

namespace Forge.Worker.Contracts;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true,
    WriteIndented = false)]
[JsonSerializable(typeof(WorkerEnvelope))]
[JsonSerializable(typeof(WorkerHelloRequest))]
[JsonSerializable(typeof(WorkerHelloResponse))]
[JsonSerializable(typeof(WorkerCallContext))]
[JsonSerializable(typeof(WorkerToolDeclaration))]
[JsonSerializable(typeof(WorkerExecutionOptions))]
[JsonSerializable(typeof(ExecuteScriptRequest))]
[JsonSerializable(typeof(ExecuteScriptResponse))]
[JsonSerializable(typeof(CompileScriptRequest))]
[JsonSerializable(typeof(CompileScriptResponse))]
[JsonSerializable(typeof(ScriptDescriptor))]
[JsonSerializable(typeof(ToolCallResponse))]
[JsonSerializable(typeof(WorkerPermissionSpec))]
[JsonSerializable(typeof(PluginToolManifest))]
[JsonSerializable(typeof(PluginCommandManifest))]
[JsonSerializable(typeof(PluginManifest))]
[JsonSerializable(typeof(WorkerDiagnostic))]
[JsonSerializable(typeof(CompilePluginRequest))]
[JsonSerializable(typeof(CompilePluginResponse))]
[JsonSerializable(typeof(LoadPluginRequest))]
[JsonSerializable(typeof(LoadPluginResponse))]
[JsonSerializable(typeof(ExecutePluginToolRequest))]
[JsonSerializable(typeof(ExecutePluginToolResponse))]
[JsonSerializable(typeof(ExecutePluginCommandRequest))]
[JsonSerializable(typeof(ExecutePluginCommandResponse))]
[JsonSerializable(typeof(byte[]))]
[JsonSerializable(typeof(List<string>))]
public sealed partial class WorkerJsonContext : JsonSerializerContext;
