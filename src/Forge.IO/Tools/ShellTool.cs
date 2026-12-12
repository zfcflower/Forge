using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.IO.Paths;

namespace Forge.IO.Tools;

/// <summary>
/// Runs one command line in the workspace: as a program plus argument vector when that is what the text means, through the
/// platform shell otherwise, and answers with the exit code, the duration, and both output streams under a byte cap.
/// A non-zero exit code is a normal answer — compilers and tests fail on purpose — so only a command that could not start,
/// a work directory the user did not allow outside the workspace, or a bad argument is an error result.
/// </summary>
public sealed class ShellTool : ToolBase, IToolCallScope, IToolSideEffectResolver
{
    private const string Schema = """
        {"type":"object","properties":{"command":{"type":"string","description":"The command line to run."},"timeoutSeconds":{"type":"integer","description":"Kill the command and its children after this many seconds (1-600; the default is the configured tool timeout, 120 s unless changed; a larger value is capped, and the result says so).","minimum":1},"workdir":{"type":"string","description":"Directory to run in; defaults to the workspace root. A workdir outside the workspace asks the user for that call; `~/…` is your home directory."}},"required":["command"],"additionalProperties":false}
        """;

    /// <summary>
    /// The environment a command needs to behave like one a developer ran: no credentials or pagers waiting on a terminal
    /// that is not there, no interactive git prompts, and no ANSI colour to strip out of captured output. <c>LC_ALL</c> and
    /// <c>LANG</c> are deliberately left alone, so a command's own locale rules still apply.
    /// </summary>
    private static readonly Dictionary<string, string?> ChildEnvironment = new(StringComparer.Ordinal)
    {
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["GIT_PAGER"] = "cat",
        ["PAGER"] = "cat",
        ["TERM"] = "dumb",
        ["NO_COLOR"] = "1",
    };

    /// <summary>The names a tool and a library read the OS temp folder from; all of them move together.</summary>
    private static readonly string[] TempVariables = ["TMPDIR", "TMP", "TEMP"];

    /// <summary>How long a command waits for the workspace before it gives up and says who is holding it.</summary>
    internal static readonly TimeSpan MaxExecutionWait = TimeSpan.FromMinutes(10);

    /// <summary>Names one call's full-output folder; only makes two concurrent commands' logs distinct.</summary>
    private static int fullOutputSequence;

    private readonly IProcessRunner runner;
    private readonly Func<ToolOptions> options;
    private readonly ExecutionGate executionGate;

    /// <summary>A tool with the default resource bounds.</summary>
    public ShellTool(IProcessRunner runner)
        : this(runner, static () => ToolOptions.Default)
    {
    }

    /// <summary>A tool that reads its bounds per call, so a preference change applies without a restart.</summary>
    public ShellTool(IProcessRunner runner, Func<ToolOptions> options)
        : this(runner, options, ExecutionGate.Shared)
    {
    }

    /// <param name="runner">Starts the processes.</param>
    /// <param name="options">Read per call.</param>
    /// <param name="executionGate">Serializes the commands that are not trivially cheap per workspace; tests pass their own.</param>
    public ShellTool(IProcessRunner runner, Func<ToolOptions> options, ExecutionGate executionGate)
        : base(
            "shell",
            "Run a command in the workspace and return exit code, duration, stdout, and stderr (exit 0 with empty stdout means no output; only startup/policy failures are tool errors). " +
            Dialect() +
            "Use for builds, tests, package managers, and CLIs not covered by built-in tools. Prefer built-in tools (`read`/`write`/`edit`/`ls`/`find`/`grep`/`copy`/`move`/`delete`/`git_*`/`web_fetch`) for bounded, harness-recorded calls; git branch/sync writes require `git_branch`/`git_sync`, other repository writes require a write git tool (`git_commit` where you hold it), pull-request and CI changes are refused for every caller, and git aliases/add-ons are refused. " +
            $"Approval: pure read-only `|` pipelines (no redirection/`~`; no globs on `find`) run anywhere without prompting; other commands prompt only when naming paths outside the workspace (network is open), and non-read-only commands naming the OS temp folder (`/tmp`, `/var/tmp`, `AppData/Local/Temp`) are refused (use `{WorkspaceLayout.ContextDirectory}/{WorkspaceLayout.ScratchFolder}/` instead; the child's `TMPDIR`/`TMP`/`TEMP` already point at this session's folder there, so `mktemp` and the tools that follow it stay inside the workspace). " +
            "Throwaway programs are C# (never python/node/long shell scripts): compute over files in `run_code`, or run a one-file C# app via `dotnet run --file` (skill `csharp-file-apps`, stating its side effects first). " +
            "Non-trivial commands serialize per workspace (queue wait does not count toward `timeoutSeconds`).",
            Schema,
            ToolSideEffect.Execute)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(executionGate);
        this.runner = runner;
        this.options = options;
        this.executionGate = executionGate;
    }

    /// <summary>
    /// The dialect paragraph, written for the shell this machine runs. The platform does not change under a session, so the
    /// paragraph is the same bytes on every turn - the tool description is part of the cached prefix and may not drift.
    /// Which shell actually parsed a command is answered per call by the result's <c>mode:</c> line, not by this text.
    /// </summary>
    private static string Dialect() =>
        OperatingSystem.IsWindows()
            ? "Shell dialect: PowerShell 7 (`pwsh -Command`; `cmd.exe` only when PowerShell 7 is missing). Write PowerShell - `Get-ChildItem`, "
                + "`$env:NAME`, `;`, `|` and `&&` work; POSIX spellings (`export X=1`, `ls -la`, `$VAR`, `/bin/sh` paths, `\\` continuations) are "
                + "errors or wrong commands here. The result's `mode:` line names the dialect that ran; for multi-line scripts or complex "
                + "quoting, write a file and run it. "
            : "Shell dialect: bash (`-c`; `/bin/sh` when bash is missing). Write POSIX shell - `export X=1`, `ls -la`, `$VAR` and `&&` work; "
                + "PowerShell spellings (`$env:NAME`, `Get-ChildItem`) fail here. The result's `mode:` line names the dialect that ran; for "
                + "multi-line scripts or complex quoting, write a file and run it. ";

    public ToolCallScope ScopeOf(ToolCall call, string workingDirectory) => CallScope.OfCommand(workingDirectory, call);

    /// <summary>
    /// A line that only reads (<see cref="ShellPolicy.IsReadOnly"/>) is approved like the read tools - wherever it reads;
    /// every other line is an execution, judged by the paths it names.
    /// </summary>
    public ToolSideEffect Resolve(ToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("command", out var value)
                && value.ValueKind == JsonValueKind.String
                && value.GetString() is { Length: > 0 } command
                && ShellPolicy.IsReadOnly(command, Workdir(document.RootElement))
                    ? ToolSideEffect.ReadOnly
                    : ToolSideEffect.Execute;
        }
        catch (JsonException)
        {
            return ToolSideEffect.Execute;
        }

        static string? Workdir(JsonElement arguments) =>
            arguments.TryGetProperty("workdir", out var workdir) && workdir.ValueKind == JsonValueKind.String ? workdir.GetString() : null;
    }

    protected override async ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
    {
        var bounds = options();
        var command = ToolJson.RequiredString(arguments, "command");
        if (string.IsNullOrWhiteSpace(command))
        {
            throw new ToolArgumentException("'command' is required.");
        }

        // Above the ceiling it is clamped rather than rejected (a model asking for 1000 seconds gets the longest allowed run),
        // and the result declares the value that actually applied; below the floor it is a malformed call, because a run of
        // zero seconds is not a shorter run, it is no command at all.
        var timeout = ToolNumber.Capped(
            "timeoutSeconds",
            ToolJson.OptionalInt(
                arguments,
                "timeoutSeconds",
                bounds.ShellTimeoutSeconds,
                ToolOptions.MinShellTimeoutSeconds,
                int.MaxValue),
            ToolOptions.MaxShellTimeoutSeconds);
        var seconds = timeout.Value;
        var captureBytes = Math.Clamp(bounds.ShellCaptureBytes, 1, ToolOptions.MaxShellCaptureBytes);

        // A line that only reads may read anywhere, the way the read tools do: its work directory may be outside the workspace
        // and it may name a temporary path. Everything else keeps the boundary its approval was decided on.
        var commands = ShellCommandAnalyzer.Analyze(command);
        var requestedWorkdir = ToolJson.OptionalString(arguments, "workdir");
        var readOnly = ShellPolicy.IsReadOnly(command, requestedWorkdir);
        var workingDirectory = ResolveWorkingDirectory(Root(context), requestedWorkdir, context.OutOfWorkspaceAllowed || readOnly);

        // A shell is the one tool whose writes the path guards cannot see: the command text is what gets checked, and naming a
        // temporary path at all is the signal (a write there is lost with the process). This call's child has its temp variables
        // pointed at the session's scratch folder inside the workspace, so `$TMPDIR/x` names a workspace path and only the OS
        // temp folder's own spellings are refused.
        var scratch = ScratchDirectory(context);

        // The complete streams land beside the child's own temporary files, so they are gone when the session is; one folder
        // per call keeps two concurrent commands from interleaving their logs. No scratch (a session without a workspace) falls
        // back to memory only, which is what this tool did for every call before.
        var fullOutputDirectory = scratch is null
            ? null
            : Path.Combine(
                scratch,
                "shell",
                string.Concat(
                    DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture),
                    "-",
                    Interlocked.Increment(ref fullOutputSequence).ToString(CultureInfo.InvariantCulture)));
        if (!readOnly && TemporaryCommand.Names(command, Root(context), tempVariablesInWorkspace: scratch is not null) is { } temporary)
        {
            return new ToolResult(TemporaryRefusal.Text(Definition.Name, temporary), IsError: true);
        }

        if (ShellPolicy.Check(commands, context.Tools, Root(context), out var preferred) is { } refusal)
        {
            return new ToolResult(refusal, IsError: true);
        }

        var direct = CommandLine.TryParseSimple(command, out var argv);
        ProcessRequest request;
        string mode;
        if (direct)
        {
            request = Request(argv[0], Tail(argv));
            mode = "direct";

            // MSBuild answers a held output file by retrying the copy ten times before failing (77 s in production).
            // A sharing violation is detectable in a millisecond, so the build is not started at all.
            if (BuildLockProbe.Find(argv, workingDirectory) is { } locked)
            {
                return new ToolResult(
                    $"{Definition.Name}: not started: '{locked}' is held open by another process (a running build output is the usual "
                    + "cause); close it or build a copy.",
                    IsError: true);
            }
        }
        else
        {
            (request, mode) = Script();
        }

        // The workspace lock keeps builds from fighting over obj/ and bin/; a line that only reads takes no part in that.
        using var lease = readOnly || ShellPolicy.IsCheap(commands) ? null : await EnterWorkspaceAsync(context, command, ct).ConfigureAwait(false);
        if (lease?.Busy is { } busy)
        {
            return new ToolResult(busy, IsError: true);
        }

        var result = await runner.ExecuteAsync(request, ct).ConfigureAwait(false);

        // A direct line has no shell syntax, so the shell reads it the same way; one the OS cannot start is a shell builtin
        // (echo, true, dir) or a script shim (npm.cmd) only the shell resolves. Nothing ran, so running it there is safe.
        if (direct && result.EndReason == ProcessEndReason.NotStarted)
        {
            (request, mode) = Script();
            result = await runner.ExecuteAsync(request, ct).ConfigureAwait(false);
        }

        if (result.EndReason == ProcessEndReason.NotStarted)
        {
            return new ToolResult(result.Stderr.Length > 0 ? result.Stderr : $"{Definition.Name}: '{request.FileName}' did not start.", IsError: true);
        }

        var notes = new List<string>(2);
        if (preferred is { } preferredNote)
        {
            notes.Add(preferredNote);
        }

        if (ShellPolicy.ScriptingHint(commands, command) is { } scripting)
        {
            notes.Add(scripting);
        }

        var root = Root(context);
        var stdout = OutputFold.Squeeze(result.Stdout);
        var stderr = OutputFold.Squeeze(result.Stderr);
        return new ToolResult(Format(
            command, mode, lease?.QueuedNote, notes, timeout.Note, result, seconds, stdout, stderr,
            FullOutputLines(root, result, stdout.Lines, stderr.Lines)));

        (ProcessRequest Request, string Mode) Script()
        {
            var shell = ShellResolver.Resolve(bounds.ShellPath);
            return (Request(shell.FileName, shell.ArgumentsForScript(command)), "script (" + shell.DialectName + ")");
        }

        ProcessRequest Request(string fileName, IReadOnlyList<string> processArguments) => new()
        {
            FileName = fileName,
            Arguments = processArguments,
            WorkingDirectory = workingDirectory,
            Timeout = TimeSpan.FromSeconds(seconds),
            MaxStdoutBytes = captureBytes,
            MaxStderrBytes = captureBytes,
            FullOutputDirectory = fullOutputDirectory,
            Environment = EnvironmentFor(scratch),
            OnOutput = context.Progress,
        };
    }

    /// <summary>
    /// The session's scratch folder for this call, or null when the context has none (a script's nested call, a bridge) or the
    /// file system refused to create it. Null is the plain behaviour: the child inherits the ambient temp folder.
    /// </summary>
    private static string? ScratchDirectory(ToolContext context) =>
        !string.IsNullOrEmpty(context.ScratchDirectory) && SessionScratch.Ensure(context.ScratchDirectory)
            ? context.ScratchDirectory
            : null;

    /// <summary>
    /// The environment of one call: <see cref="ChildEnvironment"/> plus the session's scratch folder as the child's temp root.
    /// A command's temporary files then land in the workspace, where the agent can read them and the session's release deletes
    /// them, instead of in the OS temp folder the write tools refuse to name (<see cref="TemporaryFolders"/>).
    /// </summary>
    private static IReadOnlyDictionary<string, string?> EnvironmentFor(string? scratch)
    {
        if (scratch is null)
        {
            return ChildEnvironment;
        }

        var environment = new Dictionary<string, string?>(ChildEnvironment, StringComparer.Ordinal);
        foreach (var name in TempVariables)
        {
            environment[name] = scratch;
        }

        return environment;
    }

    /// <summary>
    /// Takes the workspace for this command. A free workspace is taken at once; a busy one is waited for with the caller's
    /// parallelism slot handed back, so agents waiting here do not keep others from starting. The lease carries a busy
    /// message instead when the wait ran out.
    /// </summary>
    private async ValueTask<WorkspaceLease> EnterWorkspaceAsync(ToolContext context, string command, CancellationToken ct)
    {
        var workspace = Root(context);
        var holder = Describe(context, command);
        if (executionGate.TryAcquire(workspace, holder, out var immediate))
        {
            return new WorkspaceLease(immediate, null, null);
        }

        var owner = executionGate.HolderOf(workspace) ?? "another command";
        context.Progress?.Invoke("waiting for the workspace: " + owner);
        var started = Stopwatch.GetTimestamp();
        IDisposable? acquired = null;
        try
        {
            await using (context.YieldSlot?.Invoke(ct))
            {
                acquired = await executionGate.AcquireAsync(workspace, holder, MaxExecutionWait, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            acquired?.Dispose();
            throw;
        }

        var waited = Stopwatch.GetElapsedTime(started);
        if (acquired is null)
        {
            return new WorkspaceLease(
                NoLease.Instance,
                null,
                $"{Definition.Name}: the workspace stayed busy for {(int)waited.TotalSeconds}s ({executionGate.HolderOf(workspace) ?? owner}). Nothing was run; try again later.");
        }

        return new WorkspaceLease(
            acquired,
            "queued: waited " + waited.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + "s for " + owner,
            null);
    }

    private static string Describe(ToolContext context, string command)
    {
        var who = context.AgentId ?? context.AgentName ?? "agent";
        var text = command.Length > 60 ? string.Concat(command.AsSpan(0, 60), "...") : command;
        return who + ": " + text.Replace('\n', ' ');
    }

    private sealed class WorkspaceLease(IDisposable inner, string? queuedNote, string? busy) : IDisposable
    {
        public string? QueuedNote { get; } = queuedNote;

        public string? Busy { get; } = busy;

        public void Dispose() => inner.Dispose();
    }

    private sealed class NoLease : IDisposable
    {
        public static readonly NoLease Instance = new();

        public void Dispose()
        {
        }
    }

    private static string ResolveWorkingDirectory(string root, string? requested, bool allowOutside)
    {
        var path = string.IsNullOrWhiteSpace(requested) ? root : WorkspacePath.Resolve(root, requested, rootIsReal: false, allowOutside);
        if (!Directory.Exists(path))
        {
            throw new ToolArgumentException($"workdir '{path}' is not an existing directory.");
        }

        return path;
    }

    private static string[] Tail(IReadOnlyList<string> arguments)
    {
        if (arguments.Count <= 1)
        {
            return [];
        }

        var tail = new string[arguments.Count - 1];
        for (var index = 1; index < arguments.Count; index++)
        {
            tail[index - 1] = arguments[index];
        }

        return tail;
    }

    private static string Format(
        string command,
        string mode,
        string? queuedNote,
        IReadOnlyList<string> notes,
        string? capNote,
        ProcessResult result,
        int timeoutSeconds,
        (string Text, int Lines) stdout,
        (string Text, int Lines) stderr,
        IReadOnlyList<string> fullOutputLines)
    {
        // Every framework line is one fact marker on its own line: the payload the child wrote lives between the stream
        // headers and nowhere else, so the model can tell a command's own `$ ` line from the harness's echo of the command
        // it was given (forge-io R14).
        var text = new StringBuilder(command.Length + result.Stdout.Length + result.Stderr.Length + 256);
        text.Append(HarnessMarkers.Fact("command: " + command)).Append('\n');
        text.Append(HarnessMarkers.Fact("mode: " + mode)).Append('\n');
        if (queuedNote is not null)
        {
            text.Append(HarnessMarkers.Fact(queuedNote)).Append('\n');
        }

        if (capNote is not null)
        {
            // The cap is declared next to the mode because it is the other half of how this run was set up.
            text.Append(HarnessMarkers.Fact(capNote)).Append('\n');
        }

        foreach (var note in notes)
        {
            text.Append(HarnessMarkers.Fact("note: " + note)).Append('\n');
        }

        // The exit code is a fact about the run, not a verdict on the call: a tool that ran and returned 1 still succeeded
        // as a tool, so `exit` never becomes the word `failed` here.
        var milliseconds = (long)Math.Round(result.Duration.TotalMilliseconds);
        var duration = "duration: " + milliseconds.ToString(CultureInfo.InvariantCulture) + "ms";
        if (result.EndReason == ProcessEndReason.TimedOut)
        {
            text.Append(HarnessMarkers.FactJoin(
                "exit: timed out after " + timeoutSeconds.ToString(CultureInfo.InvariantCulture) + "s",
                duration)).Append('\n');
        }
        else
        {
            var exit = "exit: " + result.ExitCode.ToString(CultureInfo.InvariantCulture);
            if (result.Signal is { } signal)
            {
                // A signal death and an ordinary exit code look alike otherwise (SIGKILL surfaces as 137); naming the
                // signal is what tells the model whether the process was killed or chose that code.
                exit += " (" + signal + ")";
            }

            text.Append(HarnessMarkers.FactJoin(exit, duration)).Append('\n');
        }

        AppendStream(text, "stdout", stdout.Text, result.StdoutBytes, result.StdoutTruncated, stdout.Lines, result.StdoutIncomplete);
        AppendStream(text, "stderr", stderr.Text, result.StderrBytes, result.StderrTruncated, stderr.Lines, result.StderrIncomplete);
        foreach (var line in fullOutputLines)
        {
            text.Append(HarnessMarkers.Fact(line)).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>
    /// Where the complete streams landed, one line per file: the answer's byte cap bounds what a model reads now, not what it
    /// may read later, so a cut stream names the file it can `read` or `grep` instead of leaving the rest nowhere. A stream
    /// that arrived whole is not named: the reader already has every byte of it, so the line would point at a copy of text in
    /// its own answer.
    /// </summary>
    private static IReadOnlyList<string> FullOutputLines(string root, ProcessResult result, int stdoutFolded, int stderrFolded)
    {
        List<string>? lines = null;
        Add(result.StdoutFile, result.StdoutTruncated, result.StdoutIncomplete, stdoutFolded);
        Add(result.StderrFile, result.StderrTruncated, result.StderrIncomplete, stderrFolded);
        return lines ?? (IReadOnlyList<string>)[];

        void Add(FullOutputFile? file, bool truncated, bool incomplete, int folded)
        {
            if (file is null || !(truncated || incomplete || folded > 0))
            {
                return;
            }

            lines ??= new List<string>(2);
            var display = FileOps.Display(root, file.Path);
            lines.Add(file.Complete
                ? $"full output: {display}"
                : $"full output: {display} · partial · {file.Bytes.ToString(CultureInfo.InvariantCulture)} bytes kept");
        }
    }

    /// <summary>
    /// One stream under its own fact header: <c>[--- stdout · 412 bytes · truncated ---]</c> and then the child's bytes.
    /// Every note about the stream rides the header, so nothing is appended to a line the command wrote.
    /// </summary>
    private static void AppendStream(StringBuilder text, string name, string content, long bytes, bool truncated, int folded, bool incomplete)
    {
        var header = new StringBuilder(name.Length + 48);
        header.Append(name).Append(" · ").Append(bytes.ToString(CultureInfo.InvariantCulture)).Append(" bytes");
        if (folded > 0)
        {
            header.Append(" · ").Append(folded.ToString(CultureInfo.InvariantCulture)).Append(" identical lines folded");
        }

        if (truncated)
        {
            header.Append(" · truncated");
        }

        if (incomplete)
        {
            // A read error is not the cap: it means the stream stopped short of what the child may have written, and the byte
            // count above is all this run will ever have.
            header.Append(" · cut by a read error");
        }

        text.Append(HarnessMarkers.Fact(header.ToString())).Append('\n');
        if (content.Length == 0)
        {
            return;
        }

        text.Append(content);
        if (content[^1] != '\n')
        {
            text.Append('\n');
        }
    }
}