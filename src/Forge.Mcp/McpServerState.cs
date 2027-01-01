namespace Forge.Mcp;

public enum McpServerStatus
{
    Stopped,
    Starting,
    Ready,
    Failed,
}

public sealed record McpServerState(
    string Name,
    McpServerStatus Status,
    bool Enabled,
    string? LastError = null,
    string? StderrTail = null,
    DateTimeOffset? ReadyAt = null,
    int ConsecutiveFailures = 0,
    bool NeedsSignIn = false)
{
    public bool IsReady => Status == McpServerStatus.Ready;
}

/// <summary>
/// What the settings page's test found: how long a connect plus tool listing took, what the server exposes and what went
/// wrong. Always returned — a test button has something to say even when the server refuses to start.
/// </summary>
public sealed record McpServerProbe(
    string Name,
    McpServerStatus Status,
    TimeSpan Elapsed,
    IReadOnlyList<McpToolAdapter> Tools,
    McpServerCapabilities Capabilities,
    string? Error = null,
    string? StderrTail = null)
{
    public bool IsReady => Status == McpServerStatus.Ready;
}

public sealed class McpServerManagerOptions
{
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The first wait before a failed server is retried; each further retry doubles it up to <see cref="MaxReconnectDelay"/>.</summary>
    public TimeSpan InitialReconnectDelay { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Cap of the exponential reconnect wait; the default 60 s lets the five default attempts wait 3/6/12/24/48 s.</summary>
    public TimeSpan MaxReconnectDelay { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Zero or negative gives up after the first failure instead of retrying.</summary>
    public int MaxReconnectAttempts { get; init; } = 5;

    /// <summary>
    /// How long a connection must have stayed Ready before a drop starts the backoff over. A server that connects and
    /// dies again inside this window keeps climbing the backoff instead of being restarted at the first delay every time.
    /// </summary>
    public TimeSpan StableConnectionDuration { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Head-kept cap on one tool result: a memory guard rather than the context's boundary. The agent loop spills anything past
    /// its own (much smaller) threshold into a stored artifact that the model can read back, so this cap is set far above that
    /// threshold to keep the loop - the one cutter that keeps what it cuts - the only place text is dropped.
    /// </summary>
    public int MaxResultChars { get; init; } = 4 * 1024 * 1024;

    /// <summary>
    /// A tool whose <c>inputSchema</c> is longer than this (compact JSON characters) is not offered to the model: every request
    /// carries every offered schema, so one pathological server could otherwise fill the context window on its own. The skip is
    /// recorded on the server's <see cref="McpServerState.LastError"/>. Zero or negative disables the check.
    /// </summary>
    public int MaxToolSchemaChars { get; init; } = 64 * 1024;

    /// <summary>A tool description longer than this is cut (with an ellipsis) before it reaches the model; zero or negative keeps it whole.</summary>
    public int MaxToolDescriptionChars { get; init; } = 4 * 1024;

    public IReadOnlyList<McpRoot> Roots { get; init; } = [];

    /// <summary>Fallback working directory for stdio servers whose config sets no <c>cwd</c>.</summary>
    public string? DefaultWorkingDirectory { get; init; }

    public string ClientName { get; init; } = "forge";

    public int StderrCapacityChars { get; init; } = 8192;

    /// <summary>
    /// The stderr capture worth keeping for a requested tail of <paramref name="lines"/> lines: 256 characters a line,
    /// never under the 8 KB default and never over 512 KB — a capture smaller than the requested line count could never
    /// show them.
    /// </summary>
    public static int StderrCapacityForLines(int lines) => Math.Clamp(lines * 256, 8192, 512 * 1024);

    /// <summary>Replaces the built-in transport creation (a custom socket).</summary>
    public Func<McpServerConfig, IMcpTransport>? TransportFactory { get; init; }

    /// <summary>
    /// The client every HTTP server's transport uses (the host routes it through its network stack: resolver and proxy).
    /// Not owned by the manager. Null keeps the transport's own shared client.
    /// </summary>
    public HttpClient? HttpClient { get; init; }

    /// <summary>Encrypted token persistence for OAuth; null disables OAuth entirely (stdio-only setups).</summary>
    public IMcpTokenStore? TokenStore { get; init; }

    /// <summary>The browser side of the OAuth sign-in; required with <see cref="TokenStore"/> for the interactive flow.</summary>
    public IMcpOAuthUi? OAuthUi { get; init; }

    /// <summary>Clock for token lifetimes, the sign-in timeout, reconnect delays and the stable-connection window.</summary>
    public TimeProvider? TimeProvider { get; init; }
}
