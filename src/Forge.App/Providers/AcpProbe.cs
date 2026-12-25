using System.Diagnostics;
using System.Globalization;
using Forge.Abstractions;
using Forge.Acp;
using Forge.Acp.Protocol;

namespace Forge.App.Providers;

/// <summary>The outcome of 「测试/刷新模型」 on one ACP provider: the models the agent reported, or why it could not answer.</summary>
/// <param name="Ok">True when the probe read the session's <c>configOptions</c>.</param>
/// <param name="Models">The model values the agent listed, in its order.</param>
/// <param name="Config">The whole option set the probe session reported (kept for the thinking-step source).</param>
/// <param name="Error">The reason the probe failed, when it did.</param>
/// <param name="LoginRequired">True when the failure reads as "not signed in": the UI then shows how to sign in to the agent.</param>
/// <param name="AuthMethods">The sign-in methods the agent advertised in <c>initialize</c>, kept on failure too.</param>
internal sealed record AcpProbeResult(
    bool Ok,
    IReadOnlyList<string> Models,
    IReadOnlyList<AcpConfigOption> Config,
    string? Error,
    bool LoginRequired,
    IReadOnlyList<AcpAuthMethod> AuthMethods);

/// <summary>
/// The probe behind 「测试/刷新模型」 for an ACP provider: it starts the agent, creates one session,
/// reads its <c>configOptions</c>, closes it, and fills <see cref="AcpModelSurface"/> with the model list so the model picker
/// and <c>ThinkingStepsFor</c> have a source. It never probes a model one by one.
/// </summary>
internal static class AcpProbe
{
    /// <summary>The oldest local <c>claude</c> CLI <c>claude-acp</c> accepts through <c>CLAUDE_CODE_EXECUTABLE</c>.</summary>
    public static readonly Version MinimumClaudeCodeVersion = new(2, 1, 327);

    /// <summary>The environment variable that points <c>claude-acp</c> at a local <c>claude</c> executable.</summary>
    public const string ClaudeExecutableVariable = "CLAUDE_CODE_EXECUTABLE";

    public static Task<AcpProbeResult> RunAsync(
        string providerId,
        AcpProviderConfig config,
        string workingDirectory,
        string clientVersion,
        AcpHostPool? pool,
        CancellationToken ct) =>
        RunAsync(providerId, config, workingDirectory, clientVersion, pool, reusePool: true, ct);

    /// <summary>
    /// Runs one probe session through <paramref name="pool"/> (reusing the provider's warm shared host when matching, or
    /// creating a transient host for an unsaved draft edit without disturbing the live provider).
    /// </summary>
    internal static async Task<AcpProbeResult> RunAsync(
        string providerId,
        AcpProviderConfig config,
        string workingDirectory,
        string clientVersion,
        AcpHostPool? pool,
        bool reusePool,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        if (string.Equals(config.AgentId, AcpAgentIds.ClaudeCode, StringComparison.Ordinal)
            && config.Environment.TryGetValue(ClaudeExecutableVariable, out var local)
            && !string.IsNullOrWhiteSpace(local))
        {
            var tooOld = await CheckClaudeExecutableAsync(local!, ct).ConfigureAwait(false);
            if (tooOld is not null)
            {
                return new AcpProbeResult(false, [], [], tooOld, LoginRequired: false, []);
            }
        }

        var hostOptions = new AcpHostOptions
        {
            ProviderId = providerId,
            Command = config.Command,
            Arguments = config.Arguments,
            Environment = config.Environment,
            DataDirectory = config.DataDirectory,
            AgentId = config.AgentId,
            AgentVersion = config.AgentVersion,
            ClientVersion = clientVersion,
            HostWorkingDirectory = workingDirectory,
        };

        AcpHost? host = null;
        var ownsHost = false;
        try
        {
            if (pool is not null && reusePool)
            {
                host = pool.GetOrCreate(hostOptions);
            }
            else if (pool is not null && pool.TryGetMatching(hostOptions, out var existing) && existing is not null)
            {
                host = existing;
            }
            else
            {
                host = pool is not null ? pool.CreateTransientHost(hostOptions) : new AcpHost(hostOptions);
                ownsHost = true;
            }

            var options = await host.ProbeAsync(workingDirectory, ct).ConfigureAwait(false);
            var models = AcpSessionConfig.Find(options, "model")?.Values.Select(static value => value.Value).ToList() ?? [];
            AcpModelSurface.Shared.Set(providerId, models, options);
            var loginRequired = models.Count == 0 && host.AuthMethods.Count > 0;
            return new AcpProbeResult(true, models, options, null, LoginRequired: loginRequired, host.AuthMethods);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var message = exception.Message;
            var login = exception is AcpAuthenticationRequiredException || LooksSignedOut(message);
            return new AcpProbeResult(false, [], [], message, login, host?.AuthMethods ?? []);
        }
        finally
        {
            if (ownsHost && host is not null)
            {
                await host.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Checks a local <c>claude</c> named through <see cref="ClaudeExecutableVariable"/>: the adapter requires 2.1.327 or
    /// newer, and an older build is refused with its version and the requirement in the message.
    /// Returns null when the executable is acceptable (or its version cannot be read: the adapter's own error then stands).
    /// </summary>
    internal static async Task<string?> CheckClaudeExecutableAsync(string path, CancellationToken ct)
    {
        var resolved = AcpInstaller.LocateOnPath(path) ?? (System.IO.File.Exists(path) ? path : null);
        if (resolved is null)
        {
            return $"CLAUDE_CODE_EXECUTABLE points at '{path}', which does not exist.";
        }

        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(resolved)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                },
            };
            ct.ThrowIfCancellationRequested();
            process.StartInfo.ArgumentList.Add("--version");
            if (!process.Start())
            {
                return null;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var stdout = ReadCappedAsync(process.StandardOutput, timeout.Token);
            var stderr = ReadCappedAsync(process.StandardError, timeout.Token);
            try
            {
                try
                {
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                    var output = await stdout.ConfigureAwait(false);
                    _ = await stderr.ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();

                    var version = ParseVersion(output);
                    if (version is not null && version < MinimumClaudeCodeVersion)
                    {
                        return string.Create(
                            CultureInfo.InvariantCulture,
                            $"CLAUDE_CODE_EXECUTABLE is {version}; claude-acp requires {MinimumClaudeCodeVersion} or newer.");
                    }

                    return null;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // A wrapper that will not answer in five seconds is left alone: the adapter reports its own startup error.
                    return null;
                }
            }
            finally
            {
                // Every exit path (answer, timeout, outer cancel) stops the child and observes both pipe readers.
                if (!process.HasExited)
                {
                    KillQuietly(process);
                }

                await ObserveAsync(stdout).ConfigureAwait(false);
                await ObserveAsync(stderr).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    /// <summary>Reads at most a small prefix of a version answer; both pipes are drained so neither can block the child.</summary>
    private static async Task<string> ReadCappedAsync(StreamReader reader, CancellationToken ct)
    {
        const int cap = 4096;
        var buffer = new char[cap];
        var read = 0;
        while (read < cap)
        {
            var chunk = await reader.ReadAsync(buffer.AsMemory(read, cap - read), ct).ConfigureAwait(false);
            if (chunk == 0)
            {
                break;
            }

            read += chunk;
        }

        return new string(buffer, 0, read);
    }

    /// <summary>Observes a pipe reader after the child was stopped: the cancelled read or closed pipe has no answer left.</summary>
    private static async Task ObserveAsync(Task reader)
    {
        try
        {
            await reader.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException)
        {
            // The five-second budget or the child exit ended this read and the result is discarded with the process.
        }
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // The version check is already past its five-second budget and its answer is "unknown"; a child that exited on
            // its own or cannot be killed has nothing left to stop.
        }
    }

    /// <summary>The first three-part version in a <c>--version</c> answer, or null.</summary>
    internal static Version? ParseVersion(string text)
    {
        foreach (var token in text.Split([' ', '\t', '\r', '\n', '(', ')', 'v'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (Version.TryParse(token, out var parsed) && parsed.Major >= 0)
            {
                return new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build));
            }
        }

        return null;
    }

    private static bool LooksSignedOut(string message)
    {
        var text = message.ToLowerInvariant();
        return text.Contains("authenticat", StringComparison.Ordinal)
            || text.Contains("auth required", StringComparison.Ordinal)
            || text.Contains("authorization", StringComparison.Ordinal)
            || text.Contains("unauthorized", StringComparison.Ordinal)
            || text.Contains("login", StringComparison.Ordinal)
            || text.Contains("log in", StringComparison.Ordinal)
            || text.Contains("logged in", StringComparison.Ordinal)
            || text.Contains("sign in", StringComparison.Ordinal)
            || text.Contains("signed in", StringComparison.Ordinal)
            || text.Contains("credential", StringComparison.Ordinal)
            || text.Contains("api key", StringComparison.Ordinal)
            || text.Contains("oauth", StringComparison.Ordinal);
    }
}
