using System.Security.Cryptography;
using System.Text;

namespace Forge.Worker.Contracts;

/// <summary>
/// Wire identity and operation names shared by the NativeAOT control plane and <c>Forge.ClrWorker</c>. The contract is
/// deliberately independent of <c>Forge.Plugin.Sdk</c> and Roslyn so the AOT application can reference it without
/// carrying any JIT-side dependency or assembly resolution.
/// </summary>
public static class WorkerProtocol
{
    public const string Version = "forge-clrworker/v4";

    public const string ModeScript = "script";

    public const string ModePlugin = "plugin";

    public const string ModeCompile = "compile";

    /// <summary>Largest single frame (header + payload bytes) accepted on the worker channel.</summary>
    public const int DefaultMaxFrameBytes = 8 * 1024 * 1024;

    public const string KindRequest = "request";

    public const string KindResponse = "response";

    public const string KindError = "error";

    public const string KindCancel = "cancel";

    public const string OperationHello = "worker.hello";

    public const string OperationExecuteScript = "script.execute";

    public const string OperationCompileScript = "script.compile";

    public const string OperationHostToolCall = "host.tool_call";

    public const string OperationCompilePlugin = "plugin.compile";

    public const string OperationLoadPlugin = "plugin.load";

    public const string OperationInvokePluginTool = "plugin.invoke_tool";

    public const string OperationInvokePluginCommand = "plugin.invoke_command";

    /// <summary>
    /// Canonical description of every envelope and payload member. It is part of <see cref="ContractHash"/>: changing a
    /// message shape must update this text (and bump <see cref="Version"/> when the change is incompatible), so an AOT
    /// host started with a stale worker build refuses the handshake instead of failing halfway through a script.
    /// </summary>
    private const string Schema =
        """
        worker.envelope: kind,type,id,errorCode,errorMessage
        worker.hello: protocolVersion,contractHash,mode,processId,runtimeVersion
        worker.hello.response: accepted,reason
        script.compile: code,options
        script.compile.response: ok,image,descriptor,error
        script.descriptor: assemblyName,sourceHash,cacheKey,contractVersion,runtimeVersion,entryPointType,entryPointMethod,globalsMvid,peSha256,peLength
        script.execute: image,descriptor,context,timeoutMilliseconds,tools,options
        script.execute.context: runId,sessionId,workingDirectory,depth,pluginChain,rootRunId
        script.execute.tool: name,description,inputSchemaJson,sideEffect
        script.execute.options: maxConcurrentToolCalls,maxScriptBytes,maxResultBytes,maxInnerResultBytes,maxDiagnosticBytes,maxDiagnosticCount,compilationCacheCapacity
        script.execute.response: content,isError,requiresTermination
        host.tool_call: runId,toolName,arguments
        host.tool_call.response: content,isError,index
        plugin.compile: pluginId,version,source,permissions
        plugin.compile.permission: kind,scope
        plugin.compile.response: success,errorText,diagnostics,manifest,assembly
        plugin.compile.diagnostic: severity,code,message,line,column
        plugin.manifest: schemaVersion,pluginId,version,entryTypeName,assemblySha256,tools,commands,permissions
        plugin.manifest.tool: name,description,inputSchemaJson,sideEffect,methodName,argTypeName
        plugin.manifest.command: name,description,methodName
        plugin.load: manifest,assembly
        plugin.load.response: pluginId,version
        plugin.invoke_tool: toolName,argumentsJson,context,timeoutMilliseconds
        plugin.invoke_tool.response: content,isError,requiresTermination
        plugin.invoke_command: commandName,arguments,context,timeoutMilliseconds
        plugin.invoke_command.response: output,promptToSend,isError,requiresTermination
        """;

    internal static string SchemaText => Schema;

    public static string ContractHash { get; } = Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(Version + "\n" + Schema)));

    /// <summary>
    /// Validates a pipe name the same way the IPC transport does: bounded so Linux/macOS Unix socket paths fit, and free
    /// of path separators or drive punctuation.
    /// </summary>
    public static string ValidatePipeName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 108)
        {
            throw new ArgumentException("Pipe name too long (max 108 chars for Unix domain sockets).", nameof(name));
        }

        foreach (var c in name)
        {
            if (c is '/' or '\\' or ':')
            {
                throw new ArgumentException("Pipe name must not contain path separators or ':'.", nameof(name));
            }
        }

        return name;
    }
}
