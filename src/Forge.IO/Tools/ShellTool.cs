using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Logging;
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
    public const string Name = "shell";

    private const string Schema = """
        {"type":"object","properties":{"command":{"type":"string","description":"Command line to run."},"timeoutSeconds":{"type":"integer","description":"Kill command and children after N seconds (default 120s or configured, max 600s).","minimum":1},"workdir":{"type":"string","description":"Working directory (default: workspace root; outside workspace prompts)."},"background":{"type":"boolean","description":"Run the command in the background and return immediately; you will be notified when it finishes. Do not poll for completion."}},"required":["command"],"additionalProperties":false}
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
            "Run a command; returns exit code, duration, stdout, stderr (exit 0 + empty stdout = no output; a non-zero exit is never an error - errors are startup/policy failures, a workspace busy past the 10-minute queue cap, a build output held open by another process, a missing `workdir`, or a context without background jobs). " +
            Dialect() +
            "Use for builds, tests, package managers and CLIs; prefer built-in tools when held (`read`/`write`/`edit`/`patch`/`ls`/`find`/`grep`/`repo_map`/`git_status`/`git_log`/`git_diff`/`web_fetch`; script-only tools such as `copy`/`move`/`delete`/`git_branch`/`git_sync`/`git_fetch` are reached through `run_code` when it is active). " +
            "Git: reads are open (a `git -c …` line is not a read); writes: branch/checkout/switch → `git_branch`, pull/push/rebase/merge → `git_sync`, commit → `git_commit` when held (it stages the paths it commits itself); `git add` stays allowed while `git_branch`/`git_sync` is held, and every other write needs those two held - `git add` is how a resolved conflict is staged before `git_sync continue`; aliases and `gh`/`glab` PR/CI writes are refused. " +
            $"Approval: read-only `|` pipelines (no redirection/`~`/`find` globs) never prompt; others prompt only for out-of-workspace paths (network open); OS temp targets (`/tmp`, `/var/tmp`, `AppData/Local/Temp`) are refused on a command that can write (a read-only line may read them) — use `{WorkspaceLayout.ContextDirectory}/{WorkspaceLayout.ScratchFolder}/<session-id>/`. " +
            "Non-trivial commands serialize per workspace (queue wait excluded from `timeoutSeconds`) and a backgrounded one holds that place until it finishes, so start no second build or test in the same workspace meanwhile. Long commands (full build, test suite, watcher, server, slow fetch) take `background: true`: the call returns at once and the result arrives as a <background-result>; the transcript segment opens its live details and cancel action; a session holds at most 16 background jobs at a time.",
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
            ? "Dialect: PowerShell 7 (`pwsh -Command`; `cmd.exe` fallback), not POSIX (`export`, `ls -la`, `$VAR`, `/bin/sh`); "
                + "`[--- mode: direct ---]` means no shell parsed the line, `[--- mode: script (pwsh|cmd) ---]` names the shell that did; write multi-line or nested-quoted commands to a file first. "
            : "Dialect: bash (`-c`; `/bin/sh` fallback), not PowerShell (`$env:NAME`, `Get-ChildItem`); "
                + "`[--- mode: direct ---]` means no shell parsed the line, `[--- mode: script (bash|sh) ---]` names the shell that did; write multi-line or nested-quoted commands to a file first. ";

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

    protected override ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
    {
        var bounds = options();
        var command = ToolJson.RequiredString(arguments, "command");
        if (string.IsNullOrWhiteSpace(command))
        {
            throw ToolArgumentException.Missing("command");
        }

        var background = ToolJson.OptionalBool(arguments, "background", false);
        if (background && context.BackgroundJobs is null)
        {
            return ValueTask.FromResult<ToolResult>(new ToolResult("Background shell jobs are not available in this context.", IsError: true));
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
        var requestedWorkdir = ToolJson.OptionalString(arguments, "workdir");
        return InvokeAsync(command, background, requestedWorkdir, timeout, context, false, ct);
    }

    /// <summary>
    /// Runs a command the user typed directly in the composer (<c>/shell</c>): the user's own action is not subject to the
    /// model's tool whitelist or the model-facing shell policy, mirroring a command typed in the terminal. The workspace
    /// execution gate, timeout, capture bounds and scratch environment still apply; the result is the same formatted tool
    /// result the model path returns.
    /// </summary>
    public ValueTask<ToolResult> RunUserCommandAsync(string command, ToolContext context, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentNullException.ThrowIfNull(context);
        var bounds = options();
        var timeout = ToolNumber.Capped(
            "timeoutSeconds",
            Math.Clamp(bounds.ShellTimeoutSeconds, ToolOptions.MinShellTimeoutSeconds, ToolOptions.MaxShellTimeoutSeconds),
            ToolOptions.MaxShellTimeoutSeconds);
        return InvokeAsync(command, false, null, timeout, context, true, ct);
    }

    private async ValueTask<ToolResult> InvokeAsync(
        string command,
        bool background,
        string? requestedWorkdir,
        ToolNumber timeout,
        ToolContext context,
        bool userInitiated,
        CancellationToken ct)
    {
        var bounds = options();
        var seconds = timeout.Value;
        var budget = context.Budget is { Spills: true } activeBudget
            ? activeBudget
            : OutputBudget.Create(Math.Clamp(bounds.ReadMaxBytes, ToolOptions.MinReadMaxBytes, ToolOptions.MaxReadMaxBytes));

        // A line that only reads may read anywhere, the way the read tools do: its work directory may be outside the workspace
        // and it may name a temporary path. Everything else keeps the boundary its approval was decided on.
        var commands = ShellCommandAnalyzer.Analyze(command);
        var readOnly = ShellPolicy.IsReadOnly(command, requestedWorkdir);
        var workingDirectory = ResolveWorkingDirectory(Root(context), requestedWorkdir, context.OutOfWorkspaceAllowed || readOnly);

        // A shell is the one tool whose writes the path guards cannot see: the command text is what gets checked, and naming a
        // temporary path at all is the signal (a write there is lost with the process). This call's child has its temp variables
        // pointed at the session's scratch folder inside the workspace, so `$TMPDIR/x` names a workspace path and only the OS
        // temp folder's own spellings are refused.
        var scratch = ScratchDirectory(context);

        // A stream that outgrows the inline budget is streamed to a retained tool-output file (the same location the loop's
        // spill uses); without a store it falls back to the session scratch folder, and with neither it stays in memory.
        var (stdoutOutputPath, stderrOutputPath, outputPathProblem) = FullOutputPaths(context, scratch);
        if (!readOnly && !userInitiated
            && TemporaryCommand.Names(command, Root(context), tempVariablesInWorkspace: scratch is not null) is { } temporary)
        {
            return new ToolResult(TemporaryRefusal.Text(Definition.Name, temporary), IsError: true);
        }

        string? preferred = null;
        if (!userInitiated)
        {
            if (ShellPolicy.Check(commands, context.Tools, Root(context), out var preferredNote) is { } refusal)
            {
                return new ToolResult(refusal, IsError: true);
            }

            preferred = preferredNote;
        }

        var direct = CommandLine.TryParseSimple(command, out var argv);
        ProcessRequest request;
        string mode;
        if (direct)
        {
            request = Request(argv[0], Tail(argv), context);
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
            (request, mode) = Script(context);
        }

        if (background)
        {
            if (context.BackgroundJobs is null)
            {
                return new ToolResult("Background commands are not available in this context.", IsError: true);
            }

            ct.ThrowIfCancellationRequested();
            var handle = await context.BackgroundJobs.StartAsync(
                BackgroundJobKinds.Shell,
                command,
                context.CallId,
                async (reportOutput, jobToken) =>
                {
                    var jobContext = context with { Progress = reportOutput, YieldSlot = null, BackgroundJobs = null };
                    var completed = await ExecuteAsync(jobContext, jobToken, includeCommand: false).ConfigureAwait(false);
                    return new BackgroundJobResult(completed.IsError, completed.Content, completed.Footer, completed.SelfBounded);
                }).ConfigureAwait(false);
            return new ToolResult(
                $"Command running in the background (shell ID: {handle.Id}). You will receive a <background-result kind=\"shell\" id=\"{handle.Id}\"> when it finishes; do not poll for completion.");
        }

        return await ExecuteAsync(context, ct).ConfigureAwait(false);

        async ValueTask<ToolResult> ExecuteAsync(ToolContext runningContext, CancellationToken token, bool includeCommand = true)
        {
            // The live progress sink belongs to the context this execution runs under: a background job hands its own
            // tail reporter in place of the foreground tool's progress, which has already returned to the model.
            var currentRequest = request with { OnOutput = runningContext.Progress };
            var currentMode = mode;

            // The workspace lock keeps builds from fighting over obj/ and bin/; a line that only reads takes no part in that.
            using var lease = readOnly || ShellPolicy.IsCheap(commands)
                ? null
                : await EnterWorkspaceAsync(runningContext, command, token).ConfigureAwait(false);
            if (lease?.Busy is { } busy)
            {
                return new ToolResult(busy, IsError: true);
            }

            var result = await runner.ExecuteAsync(currentRequest, token).ConfigureAwait(false);

            // A direct line has no shell syntax, so the shell reads it the same way; one the OS cannot start is a shell builtin
            // (echo, true, dir) or a script shim (npm.cmd) only the shell resolves. Nothing ran, so running it there is safe.
            if (direct && result.EndReason == ProcessEndReason.NotStarted)
            {
                (currentRequest, currentMode) = Script(runningContext);
                result = await runner.ExecuteAsync(currentRequest, token).ConfigureAwait(false);
            }

            if (result.EndReason == ProcessEndReason.NotStarted)
            {
                return new ToolResult(
                    result.Stderr.Length > 0
                        ? result.Stderr
                        : $"{Definition.Name}: '{currentRequest.FileName}' did not start.",
                    IsError: true);
            }

            var notes = new List<string>(2);
            if (preferred is { } preferredNote)
            {
                notes.Add(preferredNote);
            }

            if (!userInitiated && ShellPolicy.ScriptingHint(commands, command) is { } scripting)
            {
                notes.Add(scripting);
            }

            var stdoutFolded = OutputFold.Squeeze(result.Stdout);
            var stderrFolded = OutputFold.Squeeze(result.Stderr);
            var stdout = new StreamView(
                "stdout", result.Stdout, stdoutFolded.Text, result.StdoutBytes, result.StdoutTruncated,
                result.StdoutIncomplete, stdoutFolded.Lines, result.StdoutFile, stdoutOutputPath);
            var stderr = new StreamView(
                "stderr", result.Stderr, stderrFolded.Text, result.StderrBytes, result.StderrTruncated,
                result.StderrIncomplete, stderrFolded.Lines, result.StderrFile, stderrOutputPath);
            var header = Header(command, currentMode, lease?.QueuedNote, notes, timeout.Note, result, seconds, includeCommand);

            // A small answer takes the unchanged whole-stream format. The lower bound contains only text the whole format
            // must carry (facts, headers and stream payloads); brackets, separators and saved-output lines only add, so a
            // lower bound above the budget can skip building the whole string without misclassifying a near-budget answer.
            var lowerBytes = OutputText.ByteCount(header)
                + OutputText.ByteCount(stdout.Display)
                + OutputText.ByteCount(stderr.Display);
            var lowerLines = OutputText.LineCount(header)
                + OutputText.LineCount(stdout.Display)
                + OutputText.LineCount(stderr.Display);
            if (lowerBytes <= budget.InlineBytes && lowerLines <= budget.MaxLines)
            {
                var whole = Format(header, stdout, stderr);
                if (!OutputText.Exceeds(whole, budget.InlineBytes, budget.MaxLines))
                {
                    return new ToolResult(whole) { SelfBounded = true };
                }
            }

            var bounded = await FormatBoundedAsync(header, stdout, stderr, budget, outputPathProblem, token)
                .ConfigureAwait(false);
            // The bounded result names the retained files for anything cut, so the loop normally skips it. If an extreme
            // header or tiny budget still pushed it over, it is not marked self-bounded and the loop saves/previews it.
            return new ToolResult(bounded)
            {
                SelfBounded = !OutputText.Exceeds(bounded, budget.InlineBytes, budget.MaxLines),
            };
        }

        (ProcessRequest Request, string Mode) Script(ToolContext runningContext)
        {
            var shell = ShellResolver.Resolve(bounds.ShellPath);
            return (Request(shell.FileName, shell.ArgumentsForScript(command), runningContext), "script (" + shell.DialectName + ")");
        }

        ProcessRequest Request(string fileName, IReadOnlyList<string> processArguments, ToolContext runningContext) => new()
        {
            FileName = fileName,
            Arguments = processArguments,
            WorkingDirectory = workingDirectory,
            Timeout = TimeSpan.FromSeconds(seconds),
            MaxStdoutBytes = budget.InlineBytes,
            MaxStderrBytes = budget.InlineBytes,
            StdoutOutputPath = stdoutOutputPath,
            StderrOutputPath = stderrOutputPath,
            Environment = EnvironmentFor(scratch),
            OnOutput = runningContext.Progress,
        };
    }

    private static (string? Stdout, string? Stderr, string? Problem) FullOutputPaths(ToolContext context, string? scratch)
    {
        if (context.ToolOutputs is { } outputs)
        {
            try
            {
                return (outputs.CreatePath(), outputs.CreatePath(), null);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                ForgeLog.Warn("shell.output", $"retained full-output paths could not be created: {exception.Message}", exception);
                return (null, null, FirstLine(exception));
            }
        }

        if (scratch is not null)
        {
            var directory = Path.Combine(
                scratch,
                "shell",
                string.Concat(
                    DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture),
                    "-",
                    Interlocked.Increment(ref fullOutputSequence).ToString(CultureInfo.InvariantCulture)));
            return (GeneratedPath(directory), GeneratedPath(directory), null);
        }

        return (null, null, null);

        static string GeneratedPath(string directory) =>
            Path.Combine(directory, "tool_" + RandomNumberGenerator.GetHexString(12).ToLowerInvariant());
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

    private sealed record StreamView(
        string Name,
        string Raw,
        string Display,
        long TotalBytes,
        bool Truncated,
        bool Incomplete,
        int Folded,
        FullOutputFile? File,
        string? OutputPath);

    /// <summary>Longest command echo kept in the header facts; a larger command is elided to fit.</summary>
    private const int MaxEchoedCommandBytes = 4 * 1024;

    /// <summary>Bytes kept free for a stream's path/failure line or cut note beyond its preview quota.</summary>
    private const int StreamNoteSlackBytes = 64;

    /// <summary>Lines kept free for a stream's path/failure line or the blank lines and note around a cut preview.</summary>
    private const int StreamNoteLines = 4;

    /// <summary>
    /// The run's facts (command, dialect, notes, exit and duration). Every framework line is one fact marker on its own
    /// line: the payload the child wrote lives between the stream headers and nowhere else, so the model can tell a
    /// command's own <c>$ </c> line from the harness's echo of the command it was given.
    /// </summary>
    private static string Header(
        string command,
        string mode,
        string? queuedNote,
        IReadOnlyList<string> notes,
        string? capNote,
        ProcessResult result,
        int timeoutSeconds,
        bool includeCommand)
    {
        var text = new StringBuilder(256 + (includeCommand ? Math.Min(command.Length, MaxEchoedCommandBytes) : 0));
        if (includeCommand)
        {
            // A background receipt already carries the command in its <background-result command="..."> attribute; repeating
            // it in the body would store the same text twice in history. A huge command is elided here so its echo cannot
            // consume the whole output budget on its own; the shell policy already saw the complete text. The bound is
            // measured on the fact after sanitization, because marker-like bracket runs expand in HarnessMarkers.Fact.
            text.Append(EchoedCommandFact(command)).Append('\n');
        }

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

        return text.ToString();
    }

    private static string EchoedCommandFact(string command)
    {
        static int FactBytes(string echo) => OutputText.ByteCount(HarnessMarkers.Fact("command: " + echo));

        var whole = HarnessMarkers.Fact("command: " + command);
        if (OutputText.ByteCount(whole) <= MaxEchoedCommandBytes)
        {
            return whole;
        }

        var low = 0;
        var high = Math.Min(OutputText.ByteCount(command), MaxEchoedCommandBytes);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            var prefixLength = OutputText.PrefixWithinBytes(command.AsSpan(), middle, out _);
            var candidate = string.Concat(command.AsSpan(0, prefixLength), "…");
            if (FactBytes(candidate) <= MaxEchoedCommandBytes)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        var length = OutputText.PrefixWithinBytes(command.AsSpan(), low, out _);
        return HarnessMarkers.Fact("command: " + string.Concat(command.AsSpan(0, length), "…"));
    }

    /// <summary>The unchanged whole-result format for an answer that already fits the budget.</summary>
    private static string Format(string header, StreamView stdout, StreamView stderr)
    {
        var text = new StringBuilder(header.Length + stdout.Display.Length + stderr.Display.Length + 128);
        text.Append(header);
        AppendStream(text, stdout);
        AppendStream(text, stderr);
        AppendFullOutputLine(text, stdout);
        AppendFullOutputLine(text, stderr);
        return text.ToString();
    }

    /// <summary>
    /// The bounded OpenCode-shaped answer when the whole text overflows: the run facts stay at the top, each stream keeps a
    /// head and tail within the shared budget, and a cut stream names the retained file that holds all of it. A complete
    /// stream that only overflows because the two streams together exceed the budget is saved first, so the path in the cut
    /// note is real and `read` can page the rest. Each stream's actual note/path cost is reserved before content quotas are
    /// divided, so the bounded answer stays inside the same budget the loop enforces.
    /// </summary>
    private static async Task<string> FormatBoundedAsync(
        string header,
        StreamView stdout,
        StreamView stderr,
        OutputBudget budget,
        string? pathProblem,
        CancellationToken ct)
    {
        var prefix = string.Concat(
            header,
            HarnessMarkers.Fact(StreamHeader(stdout)), "\n",
            HarnessMarkers.Fact(StreamHeader(stderr)), "\n");
        var active = new List<StreamView>(2);
        if (stdout.Display.Length > 0)
        {
            active.Add(stdout);
        }

        if (stderr.Display.Length > 0)
        {
            active.Add(stderr);
        }

        if (active.Count == 0)
        {
            return prefix;
        }

        var prefixBytes = OutputText.ByteCount(prefix);
        var prefixLines = OutputText.LineCount(prefix);
        var byteDesired = new long[active.Count];
        var lineDesired = new long[active.Count];
        for (var index = 0; index < active.Count; index++)
        {
            byteDesired[index] = Math.Max(1, OutputText.ByteCount(active[index].Display));
            lineDesired[index] = Math.Max(1, OutputText.LineCount(active[index].Display));
        }

        var needsNote = new bool[active.Count];
        int[] byteQuota = new int[active.Count];
        int[] lineQuota = new int[active.Count];
        for (var index = 0; index < active.Count; index++)
        {
            needsNote[index] = active[index].Truncated;
        }

        for (var pass = 0; pass <= active.Count + 1; pass++)
        {
            var reserveBytes = 0;
            var reserveLines = 0;
            for (var index = 0; index < active.Count; index++)
            {
                if (!needsNote[index])
                {
                    continue;
                }

                var saved = PlannedSavedText(active[index], pathProblem);
                reserveBytes += OutputText.ByteCount(saved) + StreamNoteSlackBytes;
                reserveLines += StreamNoteLines;
            }

            // Each rendered block gets a newline after it unless it already ends in one; reserving one byte per block keeps
            // that separator inside the budget. A block that already ends in a newline simply leaves the byte unused.
            var poolBytes = Math.Max(0, budget.InlineBytes - prefixBytes - reserveBytes - active.Count);
            var poolLines = Math.Max(0, budget.MaxLines - prefixLines - reserveLines);
            byteQuota = Allocate(byteDesired, poolBytes);
            lineQuota = Allocate(lineDesired, poolLines);
            var changed = false;
            for (var index = 0; index < active.Count; index++)
            {
                var needed = active[index].Truncated
                    || byteDesired[index] > byteQuota[index]
                    || lineDesired[index] > lineQuota[index];
                if (needed != needsNote[index])
                {
                    needsNote[index] = needed;
                    changed = true;
                }
            }

            if (!changed)
            {
                break;
            }
        }

        var result = new StringBuilder(prefix.Length + Math.Min(budget.InlineBytes, 64 * 1024));
        result.Append(prefix);
        for (var index = 0; index < active.Count; index++)
        {
            var block = await RenderStreamAsync(active[index], byteQuota[index], lineQuota[index], pathProblem, ct)
                .ConfigureAwait(false);
            if (block.Length == 0)
            {
                continue;
            }

            result.Append(block);
            if (block[^1] != '\n')
            {
                result.Append('\n');
            }
        }

        return result.ToString();
    }

    private static async Task<string> RenderStreamAsync(
        StreamView stream,
        int contentBytes,
        int contentLines,
        string? pathProblem,
        CancellationToken ct)
    {
        var fits = contentBytes > 0 && contentLines > 0
            && !OutputText.Exceeds(stream.Display, contentBytes, contentLines);
        if (fits && !stream.Truncated)
        {
            return stream.Display;
        }

        var file = stream.File;
        string? failure = null;
        if (file is null && !stream.Truncated && !fits)
        {
            if (stream.OutputPath is null)
            {
                failure = pathProblem ?? "no output store is configured";
            }
            else
            {
                try
                {
                    var bytes = Encoding.UTF8.GetBytes(stream.Raw);
                    await WriteCompleteStreamAsync(stream.OutputPath, bytes, ct).ConfigureAwait(false);
                    file = new FullOutputFile(stream.OutputPath, bytes.Length, !stream.Incomplete);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
                {
                    ForgeLog.Warn("shell.output", $"the complete '{stream.Name}' output could not be saved: {exception.Message}", exception);
                    failure = FirstLine(exception);
                }
            }
        }

        string saved;
        if (file is not null)
        {
            saved = FullOutputNote(file, stream.Incomplete);
        }
        else
        {
            failure ??= pathProblem ?? (stream.OutputPath is null ? "no output store is configured" : "the output file could not be created");
            saved = OutputSpill.SaveFailedMarker + failure;
        }

        if (fits)
        {
            // The capture cap cut this stream even though its bounded preview fits: keep the preview and name the complete file.
            var body = stream.Display.TrimEnd('\n');
            return body.Length == 0
                ? HarnessMarkers.Fact(saved)
                : body + "\n" + HarnessMarkers.Fact(saved);
        }

        return OutputSpill.Preview(
            stream.Display,
            Math.Max(1, contentBytes),
            Math.Max(1, contentLines),
            saved,
            countLines: false);
    }

    private static async Task WriteCompleteStreamAsync(string path, byte[] bytes, CancellationToken ct)
    {
        var created = false;
        try
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
            }

            await using (var file = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read,
                4096,
                FileOptions.Asynchronous))
            {
                created = true;
                await file.WriteAsync(bytes, ct).ConfigureAwait(false);
                await file.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            // Only a file this call created is removed: a CreateNew collision or an unusable path must not delete an
            // existing file the caller never owned.
            if (created)
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    ForgeLog.Warn("shell.output", $"partial output '{path}' could not be removed: {cleanup.Message}", cleanup);
                }
            }

            throw;
        }
    }

    private static string PlannedSavedText(StreamView stream, string? pathProblem)
    {
        if (stream.File is { } file)
        {
            return FullOutputNote(file, stream.Incomplete);
        }

        if (stream.Truncated || stream.OutputPath is null)
        {
            return OutputSpill.SaveFailedMarker + (pathProblem
                ?? (stream.OutputPath is null ? "no output store is configured" : "the output file could not be created"));
        }

        return FullOutputNote(
            new FullOutputFile(stream.OutputPath, OutputText.ByteCount(stream.Raw), !stream.Incomplete),
            stream.Incomplete);
    }

    /// <summary>Divides <paramref name="pool"/> among streams by need: a stream that fits within its fair share keeps its whole
    /// need, and the remainder goes to the larger ones. With at most two streams this is a few integer operations.</summary>
    private static int[] Allocate(long[] desired, int pool)
    {
        var result = new int[desired.Length];
        if (pool <= 0)
        {
            return result;
        }

        var order = new int[desired.Length];
        for (var index = 0; index < order.Length; index++)
        {
            order[index] = index;
        }

        var total = 0L;
        foreach (var need in desired)
        {
            total += need;
        }

        if (total <= pool)
        {
            for (var index = 0; index < desired.Length; index++)
            {
                result[index] = (int)Math.Min(desired[index], int.MaxValue);
            }

            return result;
        }

        Array.Sort(order, (left, right) => desired[left].CompareTo(desired[right]));
        var remaining = pool;
        for (var rank = 0; rank < order.Length; rank++)
        {
            var index = order[rank];
            var fair = remaining / (order.Length - rank);
            if (desired[index] <= fair)
            {
                result[index] = (int)desired[index];
                remaining -= result[index];
                continue;
            }

            // Larger streams than a fair share split what remains; no stream receives more than what is left.
            for (var rest = rank; rest < order.Length; rest++)
            {
                var target = order[rest];
                var share = remaining > 0 ? Math.Min(remaining, Math.Max(1, remaining / (order.Length - rest))) : 0;
                result[target] = share;
                remaining -= share;
            }

            break;
        }

        return result;
    }

    private static string StreamHeader(StreamView stream)
    {
        var header = new StringBuilder(stream.Name.Length + 48);
        header.Append(stream.Name).Append(" · ").Append(stream.TotalBytes.ToString(CultureInfo.InvariantCulture)).Append(" bytes");
        if (stream.Folded > 0)
        {
            header.Append(" · ").Append(stream.Folded.ToString(CultureInfo.InvariantCulture)).Append(" identical lines folded");
        }

        if (stream.Truncated)
        {
            header.Append(" · truncated");
        }

        if (stream.Incomplete)
        {
            // A read error is not the cap: it means the stream stopped short of what the child may have written, and the byte
            // count above is all this run will ever have.
            header.Append(" · cut by a read error");
        }

        return header.ToString();
    }

    private static string FullOutputNote(FullOutputFile file, bool incomplete)
    {
        return file.Complete && !incomplete
            ? "full output saved to " + file.Path
            : "full output saved to " + file.Path + " · partial · "
                + file.Bytes.ToString(CultureInfo.InvariantCulture) + " bytes kept";
    }

    private static void AppendFullOutputLine(StringBuilder text, StreamView stream)
    {
        if (stream.File is not { } file || !(stream.Truncated || stream.Incomplete || stream.Folded > 0))
        {
            return;
        }

        text.Append(HarnessMarkers.Fact(FullOutputNote(file, stream.Incomplete))).Append('\n');
    }

    /// <summary>
    /// One stream under its own fact header: <c>[--- stdout · 412 bytes · truncated ---]</c> and then the child's bytes.
    /// Every note about the stream rides the header, so nothing is appended to a line the command wrote.
    /// </summary>
    private static void AppendStream(StringBuilder text, StreamView stream)
    {
        text.Append(HarnessMarkers.Fact(StreamHeader(stream))).Append('\n');
        if (stream.Display.Length == 0)
        {
            return;
        }

        text.Append(stream.Display);
        if (stream.Display[^1] != '\n')
        {
            text.Append('\n');
        }
    }

    private static string FirstLine(Exception exception)
    {
        var message = exception.Message;
        var newline = message.IndexOfAny(['\r', '\n']);
        return newline < 0 ? message : message[..newline];
    }
}