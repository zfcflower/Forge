using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Forge.Logging;

namespace Forge.Acp.Protocol;

/// <summary>
/// The process of an ACP agent: its standard output carries the protocol, its standard error is drained into a bounded tail
/// and into the log, and its input is the transport's write side.
/// <para>
/// The design follows CodeAlta's <c>AcpProcess</c> (BSD-2-Clause; see <c>THIRD_PARTY_NOTICES.md</c>). Lines are read as
/// bytes on one pump and handed to the transport before the read buffer is reused, so a large result is parsed without a
/// detour through a string; the standard error is read to its end so a chatty agent never blocks on a full pipe. A line is
/// capped at <see cref="AcpLinePump.MaxLineBytes"/>: past it the protocol is broken, and the connection is failed with a
/// message that says so instead of letting the heap grow at the agent's chosen rate.
/// </para>
/// </summary>
internal sealed class AcpProcess : IAsyncDisposable
{
    /// <summary>How long a killed process may take to end before the wait is abandoned.</summary>
    private static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(10);

    private const int ErrorTailLines = 40;
    private const int ErrorLineChars = 1000;

    private readonly Process process;
    private readonly string label;
    private readonly Queue<string> errorTail = new();
    private readonly Lock errorGate = new();
    private int disposed;

    private AcpProcess(Process process, string label)
    {
        this.process = process;
        this.label = label;
    }

    public Stream StandardInput => process.StandardInput.BaseStream;

    public bool HasExited
    {
        get
        {
            try
            {
                return process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    public int? ExitCode
    {
        get
        {
            try
            {
                return process.HasExited ? process.ExitCode : null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }

    /// <summary>The last lines the agent wrote to its standard error, oldest first.</summary>
    public string ErrorTail
    {
        get
        {
            lock (errorGate)
            {
                return string.Join('\n', errorTail);
            }
        }
    }

    /// <param name="fileName">The executable to start.</param>
    /// <param name="arguments">Arguments passed after it.</param>
    /// <param name="workingDirectory">The session's working directory (the agent's cwd).</param>
    /// <param name="environment">Extra environment variables for the child; a null value removes one the parent had.</param>
    /// <param name="label">The agent's name for log lines and messages.</param>
    public static AcpProcess Start(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string?>? environment,
        string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        var startInfo = new ProcessStartInfo(AcpExecutable.LocateOnPath(fileName) ?? fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment ?? new Dictionary<string, string?>())
        {
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            if (value is null)
            {
                startInfo.Environment.Remove(name);
            }
            else
            {
                startInfo.Environment[name] = value;
            }
        }

        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"The ACP agent '{fileName}' did not start.");
        return new AcpProcess(process, label);
    }

    /// <summary>
    /// Reads both outputs to their end: every complete line of the protocol goes to <paramref name="onLine"/> on this pump,
    /// and <paramref name="onEnd"/> receives the read error (or null at the end of the output) exactly once, after the last line.
    /// </summary>
    public async Task PumpAsync(
        Action<ReadOnlyMemory<byte>> onLine,
        Action<Exception?> onEnd,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onLine);
        ArgumentNullException.ThrowIfNull(onEnd);

        var errors = PumpErrorsAsync();
        Exception? error = null;
        try
        {
            await PumpOutputAsync(onLine, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException or AcpProtocolException)
        {
            error = exception;
        }
        finally
        {
            onEnd(error);
            try
            {
                await errors.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
            {
                // The process ended: the tail it managed to write is all there is.
            }
        }
    }

    /// <summary>Waits a little for the process to end and returns its exit code with the standard error tail.</summary>
    public (int? ExitCode, string ErrorTail) DescribeExit(TimeSpan wait)
    {
        try
        {
            if (!HasExited)
            {
                process.WaitForExit(wait);
            }
        }
        catch (InvalidOperationException)
        {
        }

        return (ExitCode, ErrorTail);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await process.StandardInput.BaseStream.FlushAsync().ConfigureAwait(false);
            process.StandardInput.Close();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Its input was already gone.
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or Win32Exception)
        {
            ForgeLog.Warn("acp", $"the {label} process could not be killed: {exception.Message}");
        }

        try
        {
            using var timeout = new CancellationTokenSource(ExitGrace);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ForgeLog.Warn("acp", $"the {label} process did not exit in time after it was killed.");
        }
        catch (InvalidOperationException)
        {
        }

        process.Dispose();
    }

    private Task PumpOutputAsync(Action<ReadOnlyMemory<byte>> onLine, CancellationToken cancellationToken) =>
        AcpLinePump.ReadAsync(process.StandardOutput.BaseStream, onLine, cancellationToken);

    private async Task PumpErrorsAsync()
    {
        try
        {
            while (await process.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
            {
                ForgeLog.Info("acp", $"{label}: {(line.Length > ErrorLineChars ? line[..ErrorLineChars] : line)}");
                lock (errorGate)
                {
                    errorTail.Enqueue(line.Length > ErrorLineChars ? line[..ErrorLineChars] : line);
                    while (errorTail.Count > ErrorTailLines)
                    {
                        errorTail.Dequeue();
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The process ended.
        }
    }
}
