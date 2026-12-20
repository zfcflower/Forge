using System.Globalization;
using System.Reflection;
using System.Text;
using Forge.Plugin.Sdk;
using HarnessMarkers = Forge.Abstractions.HarnessMarkers;
using OutputText = Forge.Abstractions.OutputText;

namespace Forge.Scripting;

/// <summary>
/// The entry point a compiled script image exposes: <c>Task&lt;object?&gt; (ScriptGlobals, CancellationToken)</c>. The
/// compiler emits exactly this signature and the descriptor names its type and method, so a worker can bind it
/// without knowing anything about Roslyn.
/// </summary>
public delegate Task<object?> ScriptEntryPoint(ScriptGlobals globals, CancellationToken ct);

/// <summary>Everything one run needs that is not code: the tool metadata of this run, its bounds and its budget.</summary>
public sealed record ScriptRunSettings(
    IReadOnlyList<ToolDeclaration> Tools,
    CodeExecutionOptions Options,
    int TimeoutMilliseconds);

/// <summary>
/// The run loop of one script, host-free: it builds this run's facade, globals and token, starts the entry point off the
/// calling thread, waits <em>under</em> the budget and turns the outcome into a <see cref="CodeExecutionResult"/>. It
/// resolves no tool, evaluates no approval, and loads nothing; the caller supplies the entry point and the facade.
/// <para>
/// Cancellation is cooperative for the script but never blocking for the caller: the budget is enforced by waiting on
/// the script, so a synchronous infinite loop cannot hold the caller. A script still running after the budget or the
/// caller's token ends the wait is <em>abandoned</em>, not stopped, and the result has
/// <see cref="CodeExecutionResult.RequiresTermination"/> set: the worker process must be killed, and it is never
/// reused. An abandoned run keeps its thread and its token source alive on purpose, so its next callback sees the
/// cancellation instead of a disposed object.
/// </para>
/// </summary>
public static class ScriptHarness
{
    /// <summary>
    /// How long a script gets to unwind once cancellation has ended the wait. Inside this window it stopped on its own;
    /// outside it, it was abandoned and the worker must be terminated.
    /// </summary>
    public static readonly TimeSpan AbandonmentGrace = TimeSpan.FromMilliseconds(1000);

    private static readonly Dictionary<Type, PropertyInfo> ResultProperties = [];

    /// <summary>Validates the settings a caller hands to one run; an invalid configuration throws.</summary>
    public static ScriptRunSettings Validate(ScriptRunSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var options = settings.Options ??
            throw new ArgumentNullException(nameof(settings), "The run carries no execution options.");
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxConcurrentToolCalls, 1, nameof(options.MaxConcurrentToolCalls));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxScriptBytes, 1, nameof(options.MaxScriptBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxResultBytes, 1, nameof(options.MaxResultBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxInnerResultBytes, 1, nameof(options.MaxInnerResultBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxDiagnosticBytes, 1, nameof(options.MaxDiagnosticBytes));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxDiagnosticCount, 1, nameof(options.MaxDiagnosticCount));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.CompilationCacheCapacity, 0, nameof(options.CompilationCacheCapacity));
        ArgumentOutOfRangeException.ThrowIfLessThan(settings.TimeoutMilliseconds, 1, "settings.TimeoutMilliseconds");
        ValidateTools(settings.Tools);
        return settings;
    }

    /// <summary>Validates tool metadata: the list is required, entries are non-null, names are non-blank and the side
    /// effect is a defined value. An empty list is allowed for a pure-computation script.</summary>
    public static void ValidateTools(IReadOnlyList<ToolDeclaration>? tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        foreach (var tool in tools)
        {
            if (tool is null)
            {
                throw new ArgumentException("Tool metadata entries must not be null.", nameof(tools));
            }

            if (string.IsNullOrWhiteSpace(tool.Name))
            {
                throw new ArgumentException("Tool names must not be blank.", nameof(tools));
            }

            if (tool.SideEffect is not (ToolSideEffect.ReadOnly or ToolSideEffect.Write or ToolSideEffect.Execute))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(tools),
                    tool.SideEffect,
                    $"Tool '{tool.Name}' carries an undefined side effect.");
            }
        }
    }

    /// <summary>
    /// Runs the already-loaded entry point once. Cancellation requested before the run throws
    /// <see cref="OperationCanceledException"/> without starting any script code; cancellation during the run returns a
    /// normal error result.
    /// </summary>
    public static async Task<CodeExecutionResult> RunAsync(
        ScriptEntryPoint entry,
        IHostFacade host,
        ScriptRunSettings settings,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(host);
        Validate(settings);

        var options = settings.Options;
        ct.ThrowIfCancellationRequested();

        // The log is part of the result and shares its transport bound: what reaches the conversation is bounded by the agent
        // loop's spill (head+tail view plus retained file), so a long log is kept whole instead of being cut where nobody can
        // read on.
        var log = new ScriptLog(options.MaxResultBytes);
        var timeout = TimeSpan.FromMilliseconds(settings.TimeoutMilliseconds);
        var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var runToken = runCts.Token;
        ScriptRunOutcome outcome;
        ToolsFacade? facade = null;
        try
        {
            runCts.CancelAfter(timeout);
            facade = new ToolsFacade(
                host,
                settings.Tools,
                options.MaxConcurrentToolCalls,
                options.MaxInnerResultBytes,
                runToken);
            var globals = new ScriptGlobals(facade, log.Write, runToken);
            outcome = await StartAsync(entry, globals, runToken).ConfigureAwait(false);
        }
        catch
        {
            // No outcome came back, so no script code can still be calling tools through the facade.
            facade?.Release();
            runCts.Dispose();
            throw;
        }

        if (outcome.Abandoned)
        {
            // The abandoned script still holds the token and the facade; disposing either would make its next callback or
            // tool call fail with ObjectDisposedException instead of the cancellation it should see. The host kills the
            // process anyway.
            return new CodeExecutionResult(
                Compose(AbandonedMessage(ct.IsCancellationRequested, timeout), log, options.MaxResultBytes),
                IsError: true,
                RequiresTermination: true);
        }

        facade!.Release();
        runCts.Dispose();

        if (outcome.Error is null)
        {
            // A null answer carries no value at all, so it is told apart from "the script returned the word null": the head and
            // its `null` line are what an answer looks like, and a script that has none must not spell one.
            return new CodeExecutionResult(Compose(
                outcome.Value is null ? null : ScriptOutput.Format(outcome.Value),
                log,
                options.MaxResultBytes));
        }

        var stopped = runToken.IsCancellationRequested
            ? StoppedMessage(ct.IsCancellationRequested, timeout)
            : "The script threw " + ScriptOutput.Describe(outcome.Error);
        return new CodeExecutionResult(Compose(stopped, log, options.MaxResultBytes), IsError: true);
    }

    /// <summary>
    /// Starts the script off the calling thread and waits under the run token. Waiting - not the script - is what
    /// the budget ends, so a synchronous infinite loop cannot hold the caller; a script that does not stop within the
    /// grace window is left abandoned and observed so its late exception does not go unhandled.
    /// </summary>
    private static async Task<ScriptRunOutcome> StartAsync(
        ScriptEntryPoint entry,
        ScriptGlobals globals,
        CancellationToken runToken)
    {
        Func<Task<object?>> start = () => entry(globals, runToken);
        var execution = Task.Run(start, CancellationToken.None);

        var (outcome, error) = await WaitUnderBudgetAsync(execution, runToken).ConfigureAwait(false);
        if (outcome != WaitOutcome.Completed)
        {
            return new ScriptRunOutcome(null, error, Abandoned: outcome == WaitOutcome.Abandoned);
        }

        var value = await execution.ConfigureAwait(false);

        // A script whose last expression is a task: await it under the same budget, then take its result.
        if (value is Task pending)
        {
            (outcome, error) = await WaitUnderBudgetAsync(pending, runToken).ConfigureAwait(false);
            if (outcome != WaitOutcome.Completed)
            {
                return new ScriptRunOutcome(null, error, Abandoned: outcome == WaitOutcome.Abandoned);
            }

            value = ResultOf(pending);
        }

        return new ScriptRunOutcome(value, null, Abandoned: false);
    }

    /// <summary>
    /// Waits for <paramref name="task"/> under the run token. When the token ends the wait, the task is given a bounded
    /// grace window to unwind on its own: only a task that is still running when the window closes is abandoned, and an
    /// abandoned task is never described as stopped.
    /// </summary>
    private static async Task<(WaitOutcome Outcome, Exception? Error)> WaitUnderBudgetAsync(
        Task task,
        CancellationToken runToken)
    {
        try
        {
            await task.WaitAsync(runToken).ConfigureAwait(false);
            return (WaitOutcome.Completed, null);
        }
        catch (OperationCanceledException ex) when (runToken.IsCancellationRequested && !task.IsCompleted)
        {
            var stopped = await StopsWithinAsync(task, AbandonmentGrace).ConfigureAwait(false);
            Observe(task);
            return stopped ? (WaitOutcome.Stopped, ex) : (WaitOutcome.Abandoned, ex);
        }
        catch (Exception ex)
        {
            return (WaitOutcome.Stopped, ex);
        }
    }

    private static async Task<bool> StopsWithinAsync(Task task, TimeSpan grace)
    {
        if (task.IsCompleted)
        {
            return true;
        }

        // WaitAsync instead of WhenAny + Task.Delay: the delay's timer is disposed by the runtime as soon as the wait
        // ends, so a grace window that the task outlives leaves no timer running. Any way the task settles (returning,
        // failing, being cancelled) counts as stopped, exactly as WhenAny's first-winner rule did.
        try
        {
            await task.WaitAsync(grace).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static void Observe(Task task)
    {
        _ = task.ContinueWith(
            static abandoned => _ = abandoned.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static object? ResultOf(Task task)
    {
        var type = task.GetType();
        lock (ResultProperties)
        {
            if (ResultProperties.TryGetValue(type, out var cached))
            {
                return cached.GetValue(task);
            }
        }

        var property = type.GetProperty("Result");
        if (property is null)
        {
            return null;
        }

        lock (ResultProperties)
        {
            ResultProperties[type] = property;
        }

        return property.GetValue(task);
    }

    /// <summary>
    /// The value and the log under <em>one</em> bound, in UTF-8 bytes, instead of one each: the log is the half a cut-back
    /// answer still needs - it is what the script chose to say - so the value is what gives way, and the note that says it was
    /// cut fits in the same bound. Without this, "value + log" was twice the transport bound and the proxy's guard cut the log
    /// off the tail, which left the reader with neither the answer nor what the script said about it.
    /// <para>The value sits under a <c>[--- result ---]</c> fact line and every logged block arrives with its own header, so
    /// a reader can always tell the script's answer from what it printed along the way. A script that answers nothing
    /// (<paramref name="text"/> is null: no <c>return</c>, a null last expression) gets no head and no <c>null</c> line - a bare
    /// <c>null</c> under that head reads as an answer the script gave, and the logged blocks below it already are what it
    /// said.</para>
    /// </summary>
    private static string Compose(string? text, ScriptLog log, int limit)
    {
        var captured = log.Snapshot();

        // No answer at all: the logged blocks are the whole result. A run that also logged nothing has nothing to say, which
        // is exactly what an empty result means - the ledger line still arrives, so the reader is never left guessing whether
        // the tool ran.
        if (text is null)
        {
            return captured.Length == 0
                ? string.Empty
                : BoundText(captured, limit, "log");
        }

        if (limit <= ResultHeadBytes)
        {
            var headLength = OutputText.PrefixWithinBytes(ResultHead.AsSpan(), Math.Max(0, limit), out _);
            return ResultHead[..headLength];
        }

        var room = limit - ResultHeadBytes;
        if (captured.Length == 0)
        {
            return ResultHead + BoundText(text, room, "result");
        }

        var block = "\n\n" + captured;
        var blockBytes = OutputText.ByteCount(block);
        if (blockBytes >= room)
        {
            // The log alone fills the bound: it is the tail the reader keeps, cut with the note that says so.
            return ResultHead + BoundText(block.TrimStart('\n'), room, "log");
        }

        var valueRoom = room - blockBytes;
        if (OutputText.ByteCount(text) <= valueRoom)
        {
            return ResultHead + text + block;
        }

        return ResultHead + BoundText(text, valueRoom, "result") + block;
    }

    /// <summary>
    /// A text bounded to <paramref name="maxBytes"/> including its cut note when the note fits. A text that fits is untouched;
    /// a longer one keeps as much prefix as leaves room for the note, and when the bound is too small even for the note it
    /// keeps a bare prefix so the transport cap still holds.
    /// </summary>
    private static string BoundText(string text, int maxBytes, string what)
    {
        if (maxBytes <= 0)
        {
            return string.Empty;
        }

        var totalBytes = OutputText.ByteCount(text);
        if (totalBytes <= maxBytes)
        {
            return text;
        }

        var reserve = 1 + OutputText.ByteCount(HarnessMarkers.FactJoin(
            what + " truncated",
            "kept " + maxBytes.ToString(CultureInfo.InvariantCulture)
                + " of " + totalBytes.ToString(CultureInfo.InvariantCulture) + " bytes"));
        if (reserve > maxBytes)
        {
            var bareLength = OutputText.PrefixWithinBytes(text.AsSpan(), maxBytes, out _);
            return text[..bareLength];
        }

        var keptLength = OutputText.PrefixWithinBytes(text.AsSpan(), maxBytes - reserve, out var keptBytes);
        return new StringBuilder(keptLength + reserve)
            .Append(text, 0, keptLength)
            .Append('\n')
            .Append(HarnessMarkers.FactJoin(
                what + " truncated",
                "kept " + keptBytes.ToString(CultureInfo.InvariantCulture)
                    + " of " + totalBytes.ToString(CultureInfo.InvariantCulture) + " bytes"))
            .ToString();
    }

    /// <summary>The fact line the script's answer sits under; the log blocks that follow carry their own headers.</summary>
    private static readonly string ResultHead = HarnessMarkers.Fact("result") + "\n";

    private static readonly int ResultHeadBytes = OutputText.ByteCount(ResultHead);

    private static string AbandonedMessage(bool cancelled, TimeSpan timeout) => cancelled
        ? "The run was cancelled, but the script ignored cancellation and was abandoned (only the partial log below was captured). Check `Cancellation.ThrowIfCancellationRequested()` in tight loops."
        : string.Create(
            CultureInfo.InvariantCulture,
            $"The script ignored cancellation past the {Seconds(timeout)} s timeout and was abandoned (only the partial log below was captured). Check `Cancellation.ThrowIfCancellationRequested()` in tight loops, narrow the work, raise `timeoutSeconds`, or split into several calls.");

    private static string StoppedMessage(bool cancelled, TimeSpan timeout) => cancelled
        ? "The run was cancelled and the script stopped."
        : string.Create(
            CultureInfo.InvariantCulture,
            $"The script stopped at the {Seconds(timeout)} s timeout. Narrow the work, raise `timeoutSeconds`, or split it into several calls.");

    private static string Seconds(TimeSpan value) =>
        value.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);

    private readonly record struct ScriptRunOutcome(object? Value, Exception? Error, bool Abandoned);

    private enum WaitOutcome
    {
        Completed = 0,
        Stopped = 1,
        Abandoned = 2,
    }
}
