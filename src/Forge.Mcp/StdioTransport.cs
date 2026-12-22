using System.Buffers;
using System.Diagnostics;
using System.Text;

namespace Forge.Mcp;

public sealed class McpStdioOptions
{
    public required string Command { get; init; }

    public IReadOnlyList<string> Args { get; init; } = [];

    public IReadOnlyDictionary<string, string>? Env { get; init; }

    public string? WorkingDirectory { get; init; }

    public int StderrCapacityChars { get; init; } = 8192;

    /// <summary>Largest stdout line kept in memory; a longer line without a newline keeps only its tail.</summary>
    public int MaxStdoutLineBytes { get; init; } = 8 * 1024 * 1024;

    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan KillTimeout { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>Launches the server as a child process and exchanges newline-delimited JSON over its pipes.</summary>
public sealed class StdioTransport : IMcpTransport
{
    private static readonly byte[] Newline = [(byte)'\n'];
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private const int MaxPollutionEntryBytes = 4096;

    /// <summary>How long a stdout end-of-stream waits for the child to be observed as exited before it is reported as a
    /// broken pipe. On Unix the child's pipes close during <c>exit</c>, while the parent only learns the exit code when
    /// the process is reaped afterwards, so without this window the exit code is lost to a "closed its standard output".</summary>
    private static readonly TimeSpan ExitNoticeWindow = TimeSpan.FromMilliseconds(500);

    private readonly McpStdioOptions options;
    private readonly BoundedLog stderrLog;
    private readonly BoundedLog stdoutPollution;
    private readonly int stdoutLineBytes;
    private readonly int stderrLineBytes;
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private readonly Lock gate = new();
    private Run? run;
    private bool disposed;

    public StdioTransport(McpStdioOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Command);
        this.options = options;
        stderrLog = new BoundedLog(options.StderrCapacityChars);
        stdoutPollution = new BoundedLog(Math.Clamp(options.StderrCapacityChars, 512, 8192));
        stdoutLineBytes = Math.Clamp(options.MaxStdoutLineBytes, 1024, 256 * 1024 * 1024);
        stderrLineBytes = Math.Clamp(options.StderrCapacityChars, 256, 1024 * 1024);
    }

    public StdioTransport(
        string command,
        IEnumerable<string>? args = null,
        IReadOnlyDictionary<string, string>? env = null,
        string? workingDirectory = null)
        : this(new McpStdioOptions
        {
            Command = command,
            Args = args is null ? [] : [.. args],
            Env = env,
            WorkingDirectory = workingDirectory,
        })
    {
    }

    public string Name => options.Command;

    public bool IsConnected
    {
        get
        {
            lock (gate)
            {
                return run is { Exited: false };
            }
        }
    }

    public string StderrTail => stderrLog.Tail;

    public IReadOnlyList<string> StderrLines => stderrLog.Snapshot();

    /// <summary>Lines the server wrote to stdout that were not JSON-RPC messages, newest last.</summary>
    public IReadOnlyList<string> StdoutPollution => stdoutPollution.Snapshot();

    public string StdoutPollutionTail => stdoutPollution.Tail;

    public int? ProcessId
    {
        get
        {
            lock (gate)
            {
                return run?.ProcessId;
            }
        }
    }

    public event Action<ReadOnlyMemory<byte>>? MessageReceived;

    public event Action<Exception?>? Closed;

    public async Task StartAsync(CancellationToken ct)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (run is { Exited: false })
            {
                return;
            }
        }

        await StopCoreAsync(notify: false, CancellationToken.None).ConfigureAwait(false);

        var resolvedCommand = ResolveExecutable(options.Command, options.Env);
        var needsShellShim = OperatingSystem.IsWindows() &&
            (resolvedCommand.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
             resolvedCommand.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));
        var startInfo = new ProcessStartInfo
        {
            FileName = needsShellShim ? "cmd.exe" : resolvedCommand,
            WorkingDirectory = options.WorkingDirectory ?? Environment.CurrentDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
        };

        // A Forge that dies without unwinding (a crash, Task Manager, kill -9) must not leave the server behind: the OS
        // reclaims it. macOS has no parent-death equivalent, so a crash there still leaves it running.
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            startInfo.KillOnParentExit = true;
        }

        if (needsShellShim)
        {
            startInfo.Arguments = BuildBatchCommandLine(resolvedCommand, options.Args);
        }
        else
        {
            foreach (var argument in options.Args)
            {
                startInfo.ArgumentList.Add(argument);
            }
        }

        if (options.Env is { Count: > 0 } environment)
        {
            foreach (var (key, value) in environment)
            {
                startInfo.Environment[key] = value;
            }
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var current = new Run(process);
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            process.Dispose();
            throw new McpTransportException($"Failed to start MCP server process '{options.Command}': {ex.Message}", ex);
        }

        lock (gate)
        {
            run = current;
        }

        // The pump loops belong to the run's own lifetime (current.Cancel stops them), not to the caller's start token:
        // a start token that fires in this window must not leave a live process without readers, so None is explicit.
        current.StdoutTask = Task.Run(() => ReadStdoutAsync(current), CancellationToken.None);
        current.StderrTask = Task.Run(() => ReadStderrAsync(current), CancellationToken.None);
        current.ExitTask = Task.Run(() => MonitorExitAsync(current), CancellationToken.None);
        ct.ThrowIfCancellationRequested();
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken ct, long? requestId = null)
    {
        Run current;
        lock (gate)
        {
            current = run ?? throw new McpConnectionClosedException($"MCP server process '{options.Command}' is not running.");
        }

        if (current.Exited)
        {
            throw new McpConnectionClosedException($"MCP server process '{options.Command}' has exited.");
        }

        try
        {
            await sendLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            throw new McpConnectionClosedException($"MCP server process '{options.Command}' was shut down.");
        }

        try
        {
            var stdin = current.Process.StandardInput.BaseStream;
            await stdin.WriteAsync(payload, ct).ConfigureAwait(false);
            await stdin.WriteAsync(Newline, ct).ConfigureAwait(false);
            await stdin.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw new McpConnectionClosedException($"Failed to write to MCP server process '{options.Command}'.", ex);
        }
        finally
        {
            try
            {
                sendLock.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public Task StopAsync(CancellationToken ct) => StopCoreAsync(notify: true, ct);

    private async Task StopCoreAsync(bool notify, CancellationToken ct)
    {
        Run? current;
        lock (gate)
        {
            current = run;
            run = null;
        }

        if (current is null)
        {
            return;
        }

        current.Graceful = true;

        var sendHeld = false;
        try
        {
            sendHeld = await sendLock.WaitAsync(options.ShutdownTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
        }

        try
        {
            var stdin = current.Process.StandardInput.BaseStream;
            await stdin.FlushAsync(ct).ConfigureAwait(false);
            current.Process.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            // Closing a child's stdin during shutdown: a broken pipe is what the close is for.
        }
        finally
        {
            if (sendHeld)
            {
                try
                {
                    sendLock.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        if (!await WaitForExitAsync(current, options.ShutdownTimeout).ConfigureAwait(false))
        {
            try
            {
                current.Process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception or AggregateException)
            {
                // The child is being killed anyway, and InvalidOperation means it is already gone.
            }

            await WaitForExitAsync(current, options.KillTimeout).ConfigureAwait(false);
        }

        current.Cancel();
        try
        {
            // None is explicit: the caller's stop token must not cut the bounded wait for a killed child's exit task,
            // or the closed/disposed bookkeeping below would be skipped on an impatient cancel.
            await current.ExitTask.WaitAsync(options.KillTimeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The wait for a killed child's exit task: the timeout above already ended this wait.
        }

        if (notify)
        {
            RaiseClosed(current, null, fromOwner: true);
        }
        else
        {
            Interlocked.Exchange(ref current.ClosedRaised, 1);
        }

        current.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
        }

        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        sendLock.Dispose();
    }

    private async Task ReadStdoutAsync(Run current)
    {
        var stream = current.Process.StandardOutput.BaseStream;
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        var line = new TailLineBuffer(stdoutLineBytes);
        var token = current.Token;
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, 16 * 1024), token).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                var start = 0;
                while (start < read)
                {
                    var rel = buffer.AsSpan(start, read - start).IndexOf((byte)'\n');
                    if (rel < 0)
                    {
                        break;
                    }

                    if (line.Length == 0)
                    {
                        // Fast path: complete line sits contiguously in the read buffer, avoiding TailLineBuffer copy.
                        if (rel > 0)
                        {
                            Deliver(buffer.AsMemory(start, rel));
                        }
                    }
                    else
                    {
                        line.Append(buffer.AsSpan(start, rel));
                        Deliver(line.Memory);
                        line.Clear();
                    }

                    start += rel + 1;
                }

                if (start < read)
                {
                    line.Append(buffer.AsSpan(start, read - start));
                }
            }

            if (line.Length > 0)
            {
                Deliver(line.Memory);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The stdout pump ends when the pipe closes, which is the shutdown path rather than a failure.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            // Report a broken stdout only when the child is really still alive: a child that exited closes its pipes
            // before the parent can observe the exit, and then <see cref="MonitorExitAsync"/> owns the (more useful)
            // "exited with code N" notice.
            if (!HasExited(current) && !await WaitForExitAsync(current, ExitNoticeWindow).ConfigureAwait(false))
            {
                RaiseClosed(
                    current,
                    current.Graceful
                        ? null
                        : new McpConnectionClosedException($"MCP server process '{options.Command}' closed its standard output."));
            }
        }
    }

    private static bool HasExited(Run current)
    {
        try
        {
            return current.Process.HasExited;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return true;
        }
    }

    private void Deliver(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length == 0)
        {
            return;
        }

        var span = payload.Span;
        if (!System.Text.Unicode.Utf8.IsValid(span))
        {
            RecordPollution(span);
            return;
        }

        var handler = MessageReceived;
        if (handler is null)
        {
            return;
        }

        if (!TransportDispatch.Dispatch(payload, handler))
        {
            RecordPollution(span);
        }
    }

    private void RecordPollution(ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPollutionEntryBytes)
        {
            payload = payload[^MaxPollutionEntryBytes..];
        }

        string text;
        try
        {
            text = StrictUtf8.GetString(payload);
        }
        catch (DecoderFallbackException)
        {
            text = Utf8.GetString(payload);
        }

        var entry = "[stdout] " + text;
        stdoutPollution.Add(entry);
        stderrLog.Add(entry);
    }

    private async Task ReadStderrAsync(Run current)
    {
        var stream = current.Process.StandardError.BaseStream;
        var buffer = new byte[8 * 1024];
        var line = new TailLineBuffer(stderrLineBytes);
        var token = current.Token;
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                var start = 0;
                for (var i = 0; i < read; i++)
                {
                    if (buffer[i] != (byte)'\n')
                    {
                        continue;
                    }

                    line.Append(buffer.AsSpan(start, i - start));
                    start = i + 1;
                    if (line.Length > 0)
                    {
                        stderrLog.Add(DecodeLine(line.Memory.Span));
                        line.Clear();
                    }
                }

                if (start < read)
                {
                    line.Append(buffer.AsSpan(start, read - start));
                }
            }

            if (line.Length > 0)
            {
                stderrLog.Add(DecodeLine(line.Memory.Span));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The stderr pump ends with the same close as stdout, and its tail is diagnostics only.
        }
    }

    private static string DecodeLine(ReadOnlySpan<byte> line)
    {
        var end = line.Length;
        while (end > 0 && line[end - 1] is (byte)'\r' or (byte)'\n')
        {
            end--;
        }

        return Utf8.GetString(line[..end]);
    }

    private async Task MonitorExitAsync(Run current)
    {
        try
        {
            await current.Process.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // The process went away before the wait could register: the exit it wanted has already happened.
        }

        current.Exited = true;
        try
        {
            await Task.WhenAll(current.StdoutTask, current.StderrTask).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The pumps swallow their own failures; an AggregateException here can only be the cancellation from the close above.
        }

        if (current.Graceful)
        {
            RaiseClosed(current, null);
            return;
        }

        var code = TryGetExitCode(current);
        RaiseClosed(current, new McpConnectionClosedException(
            code is null
                ? $"MCP server process '{options.Command}' exited."
                : $"MCP server process '{options.Command}' exited with code {code}."));
    }

    private static int? TryGetExitCode(Run current)
    {
        try
        {
            return current.Process.ExitCode;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    private static async Task<bool> WaitForExitAsync(Run current, TimeSpan timeout)
    {
        if (current.Exited)
        {
            return true;
        }

        try
        {
            using var cts = new CancellationTokenSource(timeout);
            await current.Process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return current.Exited;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return true;
        }
    }

    /// <summary>
    /// A run that has already been replaced must not report a close to the current client, and it must not
    /// consume the one-shot flag either: the owner of the run is the only one that may report that close.
    /// </summary>
    private void RaiseClosed(Run current, Exception? error, bool fromOwner = false)
    {
        if (!fromOwner)
        {
            lock (gate)
            {
                if (!ReferenceEquals(run, current))
                {
                    return;
                }
            }
        }

        if (Interlocked.Exchange(ref current.ClosedRaised, 1) != 0)
        {
            return;
        }

        Closed?.Invoke(error);
    }

    private sealed class Run : IDisposable
    {
        private readonly CancellationTokenSource cts = new();

        public Run(Process process) => Process = process;

        public Process Process { get; }

        public int ProcessId => Process.Id;

        public volatile bool Exited;

        public volatile bool Graceful;

        public int ClosedRaised;

        public Task StdoutTask { get; set; } = Task.CompletedTask;

        public Task StderrTask { get; set; } = Task.CompletedTask;

        public Task ExitTask { get; set; } = Task.CompletedTask;

        public CancellationToken Token => cts.Token;

        public void Cancel()
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            cts.Dispose();
            // Process.Dispose leaves the streams the readers used open, and on Windows their overlapped pipe handles root
            // themselves once read, so they would never be finalized: they are closed here.
            Process.StandardOutput.Dispose();
            Process.StandardError.Dispose();
            Process.Dispose();
        }
    }

    private const string BatchLiteralCharacters = "#$*+-./:?@\\_";

    /// <summary>
    /// Wraps a Windows <c>.cmd</c>/<c>.bat</c> launch in <c>cmd.exe /e:ON /v:OFF /d /s /c "…"</c> with strict argument
    /// escaping so metacharacters (<c>&amp;</c>, <c>|</c>, <c>%</c>, <c>^</c>, etc.) are passed literally rather than
    /// interpreted by <c>cmd.exe</c>.
    /// </summary>
    internal static string BuildBatchCommandLine(string script, IReadOnlyList<string>? arguments)
    {
        if (script.AsSpan().IndexOfAny('"', '^', '%') >= 0 || script.EndsWith('\\'))
        {
            throw new McpTransportException(
                $"Batch MCP server '{script}' cannot be launched: its path contains a quote, caret or percent or ends with a backslash.");
        }

        var builder = new StringBuilder(64 + script.Length + ((arguments?.Count ?? 0) * 8));
        builder.Append("/e:ON /v:OFF /d /s /c \"");
        builder.Append('"').Append(script).Append('"');
        if (arguments is not null)
        {
            foreach (var argument in arguments)
            {
                if (argument.AsSpan().IndexOfAny('\r', '\n') >= 0)
                {
                    throw new McpTransportException(
                        $"Batch MCP server '{script}' cannot receive an argument containing a line break.");
                }

                builder.Append(' ');
                AppendBatchArgument(builder, argument);
            }
        }

        builder.Append('"');
        return builder.ToString();
    }

    private static void AppendBatchArgument(StringBuilder builder, string argument)
    {
        var quote = BatchArgumentNeedsQuotes(argument);
        if (quote)
        {
            builder.Append('"');
        }

        var backslashes = 0;
        foreach (var character in argument)
        {
            if (character == '\\')
            {
                backslashes++;
            }
            else
            {
                if (character == '"')
                {
                    builder.Append('\\', backslashes);
                    builder.Append('"');
                }
                else if (character == '%')
                {
                    builder.Append("%%cd:~,");
                }

                backslashes = 0;
            }

            builder.Append(character);
        }

        if (quote)
        {
            builder.Append('\\', backslashes);
            builder.Append('"');
        }
    }

    private static bool BatchArgumentNeedsQuotes(string argument)
    {
        if (argument.Length == 0 || argument[^1] == '\\')
        {
            return true;
        }

        foreach (var character in argument)
        {
            if (char.IsControl(character))
            {
                return true;
            }

            if (character < 128 && !(char.IsAsciiLetterOrDigit(character) || BatchLiteralCharacters.Contains(character)))
            {
                return true;
            }
        }

        return false;
    }

    private static readonly string[] DefaultWindowsExtensions = [".exe", ".cmd", ".bat", ".com", string.Empty];
    private static readonly string[] PosixExtensions = [string.Empty];

    /// <summary>
    /// Resolves bare commands like <c>npx</c> or <c>uvx</c> on PATH (and common user tool directories).
    /// On Windows <c>CreateProcessW</c> with <c>UseShellExecute=false</c> only resolves <c>.exe</c>, so npm's
    /// <c>npx.cmd</c> shim would fail unless located via <c>PATHEXT</c> first.
    /// </summary>
    internal static string ResolveExecutable(string command, IReadOnlyDictionary<string, string>? env = null)
    {
        var path = GetEnvValue(env, "PATH") ?? Environment.GetEnvironmentVariable("PATH");
        var extensions = OperatingSystem.IsWindows() ? GetWindowsExtensions(env) : PosixExtensions;
        return LocateExecutable(command, path, extensions, File.Exists) ?? command;
    }

    internal static string? LocateExecutable(
        string command,
        string? path,
        IReadOnlyList<string> extensions,
        Func<string, bool> fileExists)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        var name = command.Trim();
        if (HasDirectoryComponent(name))
        {
            return ProbeExecutable(name, extensions, fileExists);
        }

        foreach (var directory in (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = directory.Trim().Trim('"');
            if (trimmed.Length > 0 && ProbeExecutable(Path.Combine(trimmed, name), extensions, fileExists) is { } found)
            {
                return found;
            }
        }

        foreach (var extraDirectory in GetExtraToolDirectories())
        {
            if (ProbeExecutable(Path.Combine(extraDirectory, name), extensions, fileExists) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static bool HasDirectoryComponent(string name) =>
        Path.IsPathRooted(name)
        || name.Contains(Path.DirectorySeparatorChar)
        || name.Contains(Path.AltDirectorySeparatorChar);

    private static string? ProbeExecutable(string candidate, IReadOnlyList<string> extensions, Func<string, bool> fileExists)
    {
        var existingExt = Path.GetExtension(candidate);
        if (existingExt.Length > 0)
        {
            foreach (var extension in extensions)
            {
                if (extension.Length > 0 && string.Equals(existingExt, extension, StringComparison.OrdinalIgnoreCase))
                {
                    return fileExists(candidate) ? candidate : null;
                }
            }
        }

        foreach (var extension in extensions)
        {
            var path = candidate + extension;
            if (fileExists(path))
            {
                return path;
            }
        }

        return null;
    }

    private static IReadOnlyList<string> GetWindowsExtensions(IReadOnlyDictionary<string, string>? env)
    {
        var pathExt = GetEnvValue(env, "PATHEXT") ?? Environment.GetEnvironmentVariable("PATHEXT");
        if (string.IsNullOrWhiteSpace(pathExt))
        {
            return DefaultWindowsExtensions;
        }

        var list = new List<string>(8);
        foreach (var part in pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var ext = part.StartsWith('.') ? part.ToLowerInvariant() : "." + part.ToLowerInvariant();
            if (!list.Contains(ext, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(ext);
            }
        }

        if (list.Count == 0)
        {
            return DefaultWindowsExtensions;
        }

        list.Add(string.Empty);
        return list;
    }

    private static string? GetEnvValue(IReadOnlyDictionary<string, string>? env, string name)
    {
        if (env is not { Count: > 0 })
        {
            return null;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var pair in env)
        {
            if (string.Equals(pair.Key, name, comparison))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private static IEnumerable<string> GetExtraToolDirectories()
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        string?[] candidates = OperatingSystem.IsWindows()
            ? [
                CombineIfPresent(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"),
                CombineIfPresent(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "pnpm"),
                CombineIfPresent(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"),
                CombineIfPresent(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cargo", "bin"),
                CombineIfPresent(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bun", "bin"),
                CombineIfPresent(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "shims"),
            ]
            : [
                CombineIfPresent(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"),
                CombineIfPresent(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cargo", "bin"),
                CombineIfPresent(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".npm-global", "bin"),
                CombineIfPresent(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bun", "bin"),
                "/opt/homebrew/bin",
                "/usr/local/bin",
            ];

        foreach (var directory in candidates)
        {
            if (!string.IsNullOrEmpty(directory) && seen.Add(directory) && Directory.Exists(directory))
            {
                yield return directory;
            }
        }
    }

    private static string? CombineIfPresent(string root, params string[] parts)
    {
        if (string.IsNullOrEmpty(root))
        {
            return null;
        }

        var current = root;
        foreach (var part in parts)
        {
            current = Path.Combine(current, part);
        }

        return current;
    }
}
