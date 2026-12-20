// These script execution contracts live in the AOT-safe Forge.Script.Contracts assembly but keep the Forge.Plugin.Sdk
// namespace so script hosts, plugins and tests that already import it stay source-compatible.
namespace Forge.Plugin.Sdk;

/// <summary>Execution limits are supplied by trusted host configuration, not by script or plugin source.</summary>
public sealed record CodeExecutionOptions
{
    public int MaxConcurrentToolCalls { get; init; } = 8;

    /// <summary>The script source is bounded in UTF-8 bytes.</summary>
    public int MaxScriptBytes { get; init; } = 100_000;

    /// <summary>A hard transport bound on the script's result, measured in UTF-8 bytes. A larger result is truncated at a
    /// UTF-8 scalar boundary with a note inside the script runtime before it returns, so bytes beyond the cap are not
    /// recoverable. What enters the conversation is still bounded by the agent loop's spill (head+tail view plus retained
    /// file), like any other tool result; that retained file holds the transport-capped result.</summary>
    public int MaxResultBytes { get; init; } = 1_000_000;

    /// <summary>The UTF-8 byte prefix bound on what one inner tool call may return into the script. A longer result is cut on a
    /// UTF-8 scalar boundary to at most this many bytes and a bracketed truncation note is appended, so the returned string can
    /// exceed the bound by that note. Never below the number the file tools cap themselves with (<c>read</c>'s own result,
    /// <c>grep</c>'s <c>totalBytes</c>): the App raises a smaller configured value to the session's inline byte budget, because
    /// otherwise the same text is cut twice. The default here bounds a run that has no session settings at all.</summary>
    public int MaxInnerResultBytes { get; init; } = 32_000;

    /// <summary>Diagnostic text is bounded in UTF-8 bytes.</summary>
    public int MaxDiagnosticBytes { get; init; } = 4_000;

    public int MaxDiagnosticCount { get; init; } = 12;

    public int CompilationCacheCapacity { get; init; } = 64;
}

/// <summary>The content, failure flag and termination request of one script run.</summary>
public sealed record CodeExecutionResult(string Content, bool IsError = false, bool RequiresTermination = false);
