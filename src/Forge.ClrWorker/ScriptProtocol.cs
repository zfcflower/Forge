using Forge.Plugin.Sdk;
using Forge.Scripting;
using Forge.ScriptRuntime;
using Forge.Worker.Contracts;

namespace Forge.ClrWorker;

/// <summary>Maps script compilation contracts between the runtime types and the worker wire DTOs.</summary>
internal static class ScriptProtocol
{
    public static CodeExecutionOptions ToOptions(WorkerExecutionOptions options) => new()
    {
        MaxConcurrentToolCalls = options.MaxConcurrentToolCalls,
        MaxScriptBytes = options.MaxScriptBytes,
        MaxResultBytes = options.MaxResultBytes,
        MaxInnerResultBytes = options.MaxInnerResultBytes,
        MaxDiagnosticBytes = options.MaxDiagnosticBytes,
        MaxDiagnosticCount = options.MaxDiagnosticCount,
        CompilationCacheCapacity = options.CompilationCacheCapacity,
    };

    public static ScriptDescriptor ToDto(ScriptArtifactDescriptor descriptor) => new()
    {
        AssemblyName = descriptor.AssemblyName,
        SourceHash = descriptor.SourceHash,
        CacheKey = descriptor.CacheKey,
        ContractVersion = descriptor.ContractVersion,
        RuntimeVersion = descriptor.RuntimeVersion,
        EntryPointType = descriptor.EntryPointType,
        EntryPointMethod = descriptor.EntryPointMethod,
        GlobalsMvid = descriptor.GlobalsMvid,
        PeSha256 = descriptor.PeSha256,
        PeLength = descriptor.PeLength,
    };

    public static ScriptArtifactDescriptor ToDescriptor(ScriptDescriptor descriptor) => new(
        descriptor.AssemblyName,
        descriptor.SourceHash,
        descriptor.CacheKey,
        descriptor.ContractVersion,
        descriptor.RuntimeVersion,
        descriptor.EntryPointType,
        descriptor.EntryPointMethod,
        descriptor.GlobalsMvid,
        descriptor.PeSha256,
        descriptor.PeLength);
}
