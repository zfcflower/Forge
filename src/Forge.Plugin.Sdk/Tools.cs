using System.Text.Json;

namespace Forge.Plugin.Sdk;

/// <summary>A result returned by a main-program tool called through <see cref="IHostFacade"/>.
/// <see cref="Index"/> is that call's number within its run, assigned by the main program so a script's log and the
/// run's call ledger name the same call by the same number.</summary>
public sealed record HostToolResult(string Content, bool IsError = false, int Index = 0);

/// <summary>Facade for a script or plugin to call main-program tools. Every call is permission-checked and approved by the
/// main program; the worker process never touches the registry directly.</summary>
public interface IHostFacade
{
    Task<HostToolResult> CallToolAsync(string name, JsonElement arguments, CancellationToken ct);
}
