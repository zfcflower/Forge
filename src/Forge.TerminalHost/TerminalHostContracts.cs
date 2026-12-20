namespace Forge.TerminalHost;

/// <summary>
/// Request to start one terminal. <see cref="WorkingDirectory"/> must be an existing absolute path;
/// a null or empty <see cref="Shell"/> means the platform default, and a null <see cref="Arguments"/>
/// means that shell's default arguments. <see cref="Environment"/> entries are applied last on top of
/// the host environment and the terminal defaults.
/// </summary>
public sealed record TerminalStartOptions(
    string WorkingDirectory,
    int Columns,
    int Rows,
    string? Shell = null,
    IReadOnlyList<string>? Arguments = null,
    IReadOnlyDictionary<string, string>? Environment = null);

/// <summary>One started terminal: its host-assigned id, the shell's process id and the resolved shell path.</summary>
public sealed record TerminalStartResult(string TerminalId, int ProcessId, string Shell);

/// <summary>
/// One PTY read delivered to the listener. <see cref="Sequence"/> numbers chunks in order per terminal.
/// <see cref="Data"/> is a view over the reader's pooled buffer and is only valid until the listener's
/// callback completes; a listener that retains the bytes must copy them.
/// </summary>
public readonly record struct TerminalOutput(string TerminalId, long Sequence, ReadOnlyMemory<byte> Data);

/// <summary>The terminal's process tree is gone and its output has drained; this is the last event for the id.</summary>
public readonly record struct TerminalExit(string TerminalId, int ExitCode);

/// <summary>
/// Receives one terminal's events. Output callbacks are awaited one chunk at a time on the terminal's reader
/// thread, so a slow callback stops that terminal from being read and back-pressures the PTY; chunks and the
/// exit event are delivered in order. Callbacks are not invoked once the host starts disposing.
/// </summary>
public interface ITerminalHostListener
{
    ValueTask OnOutputAsync(TerminalOutput output, CancellationToken ct);
    ValueTask OnExitAsync(TerminalExit exit, CancellationToken ct);
}
