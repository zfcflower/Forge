using Forge.Plugin.Sdk;

namespace Forge.RunCodeHost;

/// <summary>Budgets and live execution bounds of the <c>run_code</c> proxy.</summary>
public sealed record RunCodeProxyOptions
{
    public TimeSpan DefaultTimeout { get; init; } = TimeSpan.FromSeconds(180);

    public TimeSpan MaxTimeout { get; init; } = TimeSpan.FromSeconds(600);

    /// <summary>The execution bounds used when <see cref="ExecutionProvider"/> is null.</summary>
    public CodeExecutionOptions Execution { get; init; } = new();

    /// <summary>
    /// The execution bounds read on every use instead of <see cref="Execution"/>: the <c>run_code</c> description and the
    /// script request then follow a settings change without rebuilding the tool. A provider that returns null is treated as
    /// a misconfiguration, not as "no bounds".
    /// </summary>
    public Func<CodeExecutionOptions>? ExecutionProvider { get; init; }
}

/// <summary>Validation and clamping of the trusted <c>run_code</c> bounds.</summary>
public static class RunCodeProxyOptionsExtensions
{
    /// <summary>The bounds with every non-positive one raised to the smallest usable value (the cache capacity to zero).
    /// Returns the same instance when nothing is out of range.</summary>
    public static CodeExecutionOptions Clamped(this CodeExecutionOptions execution)
    {
        ArgumentNullException.ThrowIfNull(execution);
        if (execution.MaxConcurrentToolCalls > 0 && execution.MaxScriptBytes > 0 && execution.MaxResultBytes > 0
            && execution.MaxInnerResultBytes > 0 && execution.MaxDiagnosticBytes > 0
            && execution.MaxDiagnosticCount > 0 && execution.CompilationCacheCapacity >= 0)
        {
            return execution;
        }

        return execution with
        {
            MaxConcurrentToolCalls = Math.Max(1, execution.MaxConcurrentToolCalls),
            MaxScriptBytes = Math.Max(1, execution.MaxScriptBytes),
            MaxResultBytes = Math.Max(1, execution.MaxResultBytes),
            MaxInnerResultBytes = Math.Max(1, execution.MaxInnerResultBytes),
            MaxDiagnosticBytes = Math.Max(1, execution.MaxDiagnosticBytes),
            MaxDiagnosticCount = Math.Max(1, execution.MaxDiagnosticCount),
            CompilationCacheCapacity = Math.Max(0, execution.CompilationCacheCapacity),
        };
    }

    /// <summary>Rejects invalid configured values when the tool is created instead of silently clamping them.</summary>
    public static RunCodeProxyOptions Validated(this RunCodeProxyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.DefaultTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), options.DefaultTimeout, "DefaultTimeout must be positive.");
        }

        if (options.MaxTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), options.MaxTimeout, "MaxTimeout must be positive.");
        }

        if (options.MaxTimeout < options.DefaultTimeout)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), options.MaxTimeout, "MaxTimeout must not be shorter than DefaultTimeout.");
        }

        var execution = options.ExecutionProvider is { } provider
            ? provider() ?? throw new ArgumentException(
                "ExecutionProvider returned null; the run_code execution bounds are never optional.", nameof(options))
            : options.Execution;
        ArgumentNullException.ThrowIfNull(execution);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(execution.MaxConcurrentToolCalls, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(execution.MaxScriptBytes, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(execution.MaxResultBytes, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(execution.MaxInnerResultBytes, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(execution.MaxDiagnosticBytes, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(execution.MaxDiagnosticCount, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(execution.CompilationCacheCapacity, 0);
        return options;
    }
}
