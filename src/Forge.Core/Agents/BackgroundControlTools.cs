using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// <c>wait</c>: blocks until a background job of the calling session finishes, the wait budget runs out, or the turn is
/// cancelled. A job that finishes while the wait holds it is returned inline and its receipt is not sent again. The budget
/// stays under the five-minute prompt-cache lifetime so a waiting turn wakes while its cached prefix is still valid.
/// </summary>
public sealed class WaitTool : ITool
{
    public const string Name = "wait";

    /// <summary>Maximum wait window (~4.5 min, just under the 5 min prompt-cache TTL).</summary>
    public static readonly TimeSpan WaitBudget = TimeSpan.FromSeconds(270);

    private const string Description =
        "Pause until a background job you started finishes. Call it only when you have no other work. It returns as soon as a "
        + "job finishes, with that job's result, or right away if nothing is running. After about 4.5 minutes it returns with "
        + "the jobs still running and how long each has run; call it again to keep waiting. A result returned here isn't sent "
        + "again as a <background-result>.";

    private const string SchemaJson = """{"type":"object","properties":{},"additionalProperties":false}""";

    public WaitTool()
    {
        Definition = new ToolDefinition(Name, Description, SchemaJson);
    }

    public ToolDefinition Definition { get; }

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        if (context.BackgroundJobs is not { } jobs)
        {
            return new ToolResult("Background jobs are not available in this context.", IsError: true);
        }

        BackgroundJobWaitResult result;
        await using (context.YieldSlot?.Invoke(ct))
        {
            if (context.WaitForInput is { } input)
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var waitTask = jobs.WaitAsync(WaitBudget, waitCts.Token);
                var wake = input(waitCts.Token);
                if (await Task.WhenAny(waitTask, wake).ConfigureAwait(false) == wake && !waitTask.IsCompleted)
                {
                    waitCts.Cancel();
                    try
                    {
                        await waitTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        return new ToolResult(FormatEarlyWake(jobs.Running()));
                    }
                }

                result = await waitTask.ConfigureAwait(false);
            }
            else
            {
                result = await jobs.WaitAsync(WaitBudget, ct).ConfigureAwait(false);
            }
        }

        return new ToolResult(Format(result, WaitBudget));
    }

    private static string FormatEarlyWake(IReadOnlyList<BackgroundJobSnapshot> running)
    {
        var sections = new List<string> { "Wait ended early because a user message arrived." };
        if (running.Count > 0)
        {
            var text = new StringBuilder("Still running:");
            foreach (var job in running)
            {
                text.Append("\n- ").Append(job.Id).Append(" (").Append(JobLabel(job))
                    .Append(", running for ").Append(FormatElapsed(job.Elapsed)).Append(')');
            }

            sections.Add(text.ToString());
        }

        return string.Join("\n\n", sections);
    }

    internal static string Format(BackgroundJobWaitResult result, TimeSpan budget)
    {
        var sections = new List<string>();
        foreach (var job in result.Finished)
        {
            var body = string.IsNullOrEmpty(job.Body) ? "(no output)" : job.Body;
            sections.Add(string.Concat(
                "Job ", job.Id, " (", StateName(job.State), ", took ", FormatElapsed(job.Elapsed), "):\n", body));
        }

        if (result.TimedOut && result.Finished.Count == 0)
        {
            sections.Add(string.Concat("Wait timed out after ", FormatElapsed(budget), " with no jobs finished."));
        }

        if (result.Running.Count > 0)
        {
            var running = new StringBuilder("Still running:");
            foreach (var job in result.Running)
            {
                running.Append("\n- ").Append(job.Id).Append(" (").Append(JobLabel(job))
                    .Append(", running for ").Append(FormatElapsed(job.Elapsed)).Append(')');
            }

            sections.Add(running.ToString());
        }

        return sections.Count == 0 ? "No background jobs are currently running." : string.Join("\n\n", sections);
    }

    private static string StateName(BackgroundJobState state) => state switch
    {
        BackgroundJobState.Completed => "completed",
        BackgroundJobState.Error => "error",
        BackgroundJobState.Cancelled => "cancelled",
        _ => "running",
    };

    private static string JobLabel(BackgroundJobSnapshot job) =>
        job.Kind == BackgroundJobKinds.Shell
            ? "shell: " + Fold(job.Description)
            : job.Kind == BackgroundJobKinds.CodeMode
                ? "Code Mode script"
                : Fold(job.Description);

    private static string Fold(string value)
    {
        var collapsed = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= 60 ? collapsed : collapsed[..60];
    }

    internal static string FormatElapsed(TimeSpan elapsed)
    {
        var seconds = Math.Max(0, (long)Math.Round(elapsed.TotalSeconds, MidpointRounding.AwayFromZero));
        if (seconds < 60)
        {
            return string.Concat(seconds.ToString(CultureInfo.InvariantCulture), "s");
        }

        var minutes = seconds / 60;
        var remainder = seconds % 60;
        return remainder == 0
            ? string.Concat(minutes.ToString(CultureInfo.InvariantCulture), "m")
            : string.Concat(minutes.ToString(CultureInfo.InvariantCulture), "m ", remainder.ToString(CultureInfo.InvariantCulture), "s");
    }
}

/// <summary>
/// <c>cancel</c>: stops background work of this session by the id from its <c>&lt;background-result&gt;</c> tag or the call
/// that started it. A cancelled job sends no <c>&lt;background-result&gt;</c>; this call's answer is the last word on it.
/// </summary>
public sealed class CancelTool : ITool
{
    public const string Name = "cancel";

    private const string Description =
        "Cancel background work by the id from its <background-result> tag or the call that started it. "
        + "A cancelled job sends no <background-result>; this call's result is the last word on it.";

    private const string SchemaJson =
        """{"type":"object","properties":{"ids":{"type":"array","items":{"type":"string"},"minItems":1,"description":"Ids of the background work to cancel."}},"required":["ids"],"additionalProperties":false}""";

    public CancelTool()
    {
        Definition = new ToolDefinition(Name, Description, SchemaJson);
    }

    public ToolDefinition Definition { get; }

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        ct.ThrowIfCancellationRequested();
        if (context.BackgroundJobs is not { } jobs)
        {
            return new ValueTask<ToolResult>(new ToolResult("Background jobs are not available in this context.", IsError: true));
        }

        List<string> ids;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("ids", out var list)
                || list.ValueKind != JsonValueKind.Array
                || list.GetArrayLength() == 0)
            {
                return new ValueTask<ToolResult>(new ToolResult($"{Name} requires a non-empty 'ids' array.", IsError: true));
            }

            ids = new List<string>(list.GetArrayLength());
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                {
                    return new ValueTask<ToolResult>(new ToolResult($"{Name} 'ids' entries must be non-empty strings.", IsError: true));
                }

                var id = item.GetString()!.Trim();
                if (seen.Add(id))
                {
                    ids.Add(id);
                }
            }
        }
        catch (JsonException exception)
        {
            return new ValueTask<ToolResult>(new ToolResult($"{Name} arguments are invalid: {exception.Message}", IsError: true));
        }

        var lines = new StringBuilder();
        foreach (var id in ids)
        {
            var outcome = jobs.Cancel(id);
            if (lines.Length > 0)
            {
                lines.Append('\n');
            }

            lines.Append(outcome switch
            {
                BackgroundJobCancelOutcome.Cancelled => $"Cancelled {id}.",
                BackgroundJobCancelOutcome.Finished => $"{id} had already finished.",
                _ => $"No running background work with id {id}.",
            });
        }

        return new ValueTask<ToolResult>(new ToolResult(lines.ToString()));
    }
}
