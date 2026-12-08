using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Agents;

namespace Forge.Core.Tools;

/// <summary>
/// <c>request_review</c>: reads one change set through <see cref="IReviewChangeSetSource"/>, renders it as a review package
/// and hands it to an independent, read-only <c>Reviewer</c> sub-agent, which runs in the background like every other child a
/// model starts. The call returns as soon as that reviewer is started; its findings and normalised verdict arrive later as a
/// session-reply message, shaped by <see cref="SubAgentScheduler.StartBackgroundAsync"/>'s report hook. It is read-only in
/// nature: a read of git plus a read-only child agent, like <c>spawn_agent</c>. The verdict blocks nothing by itself; the step
/// completion gate and the caller still have to act on it.
/// <para>This class owns what a model asks and what it reads back - its arguments, its refusal texts and its "it is running"
/// line. The run itself (package, spawn, report hook, ledger, findings, conclusion) is <see cref="ReviewRunner"/>'s, which the
/// host shares with <see cref="ReviewStarter"/>: a review a person starts from the window and one a model asks for cannot
/// drift apart.</para>
/// </summary>
public sealed class RequestReviewTool : ITool
{
    public const string Name = "request_review";

    private const string ReviewerKind = ReviewRunner.ReviewerKind;

    private const string SchemaJson =
        """{"type":"object","properties":{"step_id":{"type":"string","description":"Checklist step id from `todo`. Reviews that step's commit if already committed, otherwise the branch plus uncommitted working tree (or delta since the last review of that step)."},"intent":{"type":"string","description":"What the change is supposed to do; required when `step_id` is absent."},"base":{"type":"string","description":"Commit or ref to review against (default: repository's default branch). Cannot be combined with `step_id`."},"paths":{"type":"array","items":{"type":"string"},"description":"Limit the review to these paths. Warning: passing `paths` with `step_id` does not bind to the worktree fingerprint and will not satisfy the step completion gate."},"focus":{"type":"string","description":"Specific areas for the reviewer to concentrate on."}},"additionalProperties":false}""";

    private const string Description =
        "Start a background read-only Reviewer sub-agent over a change set. Returns immediately; findings, verdict line, and next step arrive later as a session-reply message. "
        + "With `step_id`, reviews that step's own commit (if already committed) or the branch + uncommitted tree (the normal case before `todo done`), and on re-review covers the delta since the prior review. Without `step_id`, `intent` is required and reviews `base` (default: repo default branch) + uncommitted tree. "
        + "Step gate: a code-changing step needs an `approve` verdict from `request_review` with `step_id` (and NO `paths` filter) matching the current worktree, plus zero open `blocking`/`major` findings. On `request changes`, fix findings in the working tree (do not commit manually — `todo done` commits), resolve fixed findings via `review_comment_resolve`, and call `request_review` again. Does not replace reading the diff before opening a pull request.";

    private readonly ReviewRunner runner;

    /// <summary>
    /// The tool builds its own <see cref="ReviewRunner"/> from these parts, which is what a tool created on its own (a bench, a
    /// test) gets; the host shares one runner with its <see cref="ReviewStarter"/> instead, so a review a model asked for and one
    /// a person asked for run the very same pipeline.
    /// </summary>
    /// <param name="scheduler">Runs the read-only Reviewer sub-agent.</param>
    /// <param name="changeSets">The git side of the review (Core has no git).</param>
    /// <param name="todos">The checklist, when the host has one; a step review needs it.</param>
    /// <param name="limits">Reads how much of a change set the package carries.</param>
    /// <param name="conclusions">
    /// Where each finished review is recorded (wave W17b). Null records nothing: the tool behaves exactly as it did before
    /// conclusions were stored, which is what a host without a store gets.
    /// </param>
    /// <param name="ledger">Where a step review's verdict is recorded for the step completion gate; null = nothing records verdicts.</param>
    /// <param name="fixPolicy">The auto-fix loop settings, read on every result; null = the default wording without a round limit.</param>
    /// <param name="changeProbe">Takes the worktree fingerprint a step review's verdict is bound to; null = the verdict carries none, which the step gate never accepts.</param>
    /// <param name="findingWriter">
    /// Where the reviewer's structured findings are stored as review comments of the session; null stores none, which leaves
    /// the report (with one sentence saying they were not recorded) and the verdict exactly as they were before findings
    /// were stored.
    /// </param>
    public RequestReviewTool(ReviewRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);
        this.runner = runner;
        Definition = new ToolDefinition(Name, Description, SchemaJson);
    }

    public ToolDefinition Definition { get; }

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        if (AgentScope.Current is not { } scope)
        {
            return new ToolResult("request_review is only available inside a running agent.", IsError: true);
        }

        // The built-in Reviewer does not list this tool, so the guard only catches an agent kind a user overrode that way:
        // a review that can ask for a review would nest until the depth limit, spending tokens to review itself.
        if (string.Equals(context.AgentName, ReviewerKind, StringComparison.OrdinalIgnoreCase))
        {
            return new ToolResult(
                "A review cannot ask for another review: the Reviewer is read-only and reports findings to the agent that asked. Report what you found instead.",
                IsError: true);
        }

        ReviewRequestArguments arguments;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            if (TryReadArguments(document.RootElement, out var error) is not { } parsed)
            {
                return new ToolResult(error!, IsError: true);
            }

            arguments = parsed;
        }
        catch (JsonException exception)
        {
            return new ToolResult($"{Name} arguments are invalid: {exception.Message}", IsError: true);
        }

        if (string.IsNullOrWhiteSpace(context.WorkingDirectory))
        {
            return new ToolResult("The session has no working directory, so there is nothing to review.", IsError: true);
        }

        if (arguments.StepId is null && arguments.Intent is null)
        {
            return new ToolResult(
                $"{Name} requires 'step_id' (review a checklist step's own commit) or 'intent' (say what the change is supposed to do).",
                IsError: true);
        }

        if (arguments.StepId is not null && arguments.Base is not null)
        {
            return new ToolResult(
                "step_id and base cannot be combined: a step review compares the step's own commit with its parent.",
                IsError: true);
        }

        var step = arguments.StepId is null ? null : await runner.FindStepAsync(context.SessionId, arguments.StepId, ct).ConfigureAwait(false);
        if (arguments.StepId is not null && step is null)
        {
            return !runner.HasChecklist
                ? new ToolResult(
                    "This session has no checklist, so step_id cannot be resolved; pass 'intent' instead and review the branch against base.",
                    IsError: true)
                : new ToolResult(
                    $"No checklist step '{arguments.StepId}' in this session; step_id must be the id of one of this session's steps as the todo tool lists them.",
                    IsError: true);
        }

        var brief = step is null
            ? new ReviewBrief(arguments.Intent!, Focus: arguments.Focus)
            : ReviewRunner.StepBrief(step, arguments.Focus, arguments.Intent);

        var request = new ReviewChangeSetRequest
        {
            WorkingDirectory = context.WorkingDirectory,
            SessionId = context.SessionId,
            Base = step is null ? arguments.Base : null,
            Commit = step?.CommitId,
            Paths = arguments.Paths,
        };

        var result = await runner
            .RunAsync(
                new ReviewRunRequest
                {
                    Brief = brief,
                    ChangeSet = request,
                    Step = step,
                    // A review narrowed with paths saw only part of the worktree, so it carries no fingerprint and the step gate
                    // never accepts it; a review without a step has no gate to answer either.
                    BindToTree = arguments.StepId is not null && arguments.Paths.Count == 0,
                    Context = context,
                    ParentAgentId = scope.AgentId,
                    Sink = scope.Sink,
                },
                ct)
            .ConfigureAwait(false);

        return result.Status switch
        {
            ReviewRunStatus.Started => new ToolResult(StartedText(result, step, result.ChangeSet!)),
            ReviewRunStatus.NothingToReview => new ToolResult(result.Text),
            _ => new ToolResult(result.Text, IsError: true),
        };
    }

    /// <summary>
    /// What the caller reads while the reviewer runs: it is started, nothing has been judged yet, and a step review holds the
    /// step's completion back until the report lands.
    /// </summary>
    private string StartedText(ReviewRunResult started, TodoItem? step, ReviewChangeSet changeSet)
    {
        var builder = new StringBuilder(320);
        builder.Append("Review started: Reviewer '").Append(started.AgentId).Append("' (session ").Append(started.ChildSessionId)
            .Append(") is reading ");
        if (string.IsNullOrWhiteSpace(changeSet.HeadCommit))
        {
            builder.Append("the change set (HEAD is unknown)");
        }
        else
        {
            builder.Append(changeSet.Files.Count == 1 ? "1 file" : changeSet.Files.Count + " files")
                .Append(" at ").Append(ReviewPackageText.ShortSha(changeSet.HeadCommit));
            if (!string.IsNullOrWhiteSpace(changeSet.Base))
            {
                builder.Append(" against ").Append(ReviewPackageText.ShortSha(changeSet.Base));
            }
        }

        builder.Append(". It runs in the background, so there is no verdict yet: its findings and the verdict line arrive later as a ")
            .Append("session-reply message in this conversation, and you can keep working meanwhile (subagent_stop '")
            .Append(started.AgentId).Append("' ends it).");
        if (step is not null)
        {
            builder.Append("\nStep #").Append(step.Id)
                .Append(" cannot be marked done before that report is here: the completion gate reads the verdict from it.");
            if (runner.RecordsFindings)
            {
                builder.Append("\nIts findings land as review comments of this session (the review panel, review_comments), so each one can be resolved or pushed back like any other.");
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Reads the arguments, rejecting anything this tool does not know. Returns null and sets <paramref name="error"/> on
    /// the first problem, so the caller reads one message instead of a list.
    /// </summary>
    private static ReviewRequestArguments? TryReadArguments(JsonElement root, out string? error)
    {
        error = null;
        if (root.ValueKind != JsonValueKind.Object)
        {
            error = $"{Name} arguments must be a JSON object.";
            return null;
        }

        foreach (var property in root.EnumerateObject())
        {
            if (!IsKnown(property.Name))
            {
                error = $"{Name} got an unknown property '{property.Name}'; it takes base, focus, intent, paths and step_id.";
                return null;
            }

            // A value of the wrong JSON type is an error, never a silent default: {"step_id": 5} must not turn into a
            // branch review that looks like the step review the caller asked for. Explicit JSON null counts as omitted.
            if (!string.Equals(property.Name, "paths", StringComparison.Ordinal)
                && property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            {
                error = $"{Name} '{property.Name}' must be a string.";
                return null;
            }
        }

        IReadOnlyList<string> paths = [];
        if (root.TryGetProperty("paths", out var pathsElement) && pathsElement.ValueKind != JsonValueKind.Null)
        {
            if (pathsElement.ValueKind != JsonValueKind.Array)
            {
                error = $"{Name} 'paths' must be an array of strings.";
                return null;
            }

            var list = new List<string>(pathsElement.GetArrayLength());
            foreach (var element in pathsElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String)
                {
                    error = $"{Name} 'paths' must be an array of strings.";
                    return null;
                }

                var path = element.GetString();
                if (!string.IsNullOrWhiteSpace(path))
                {
                    list.Add(path);
                }
            }

            paths = list;
        }

        return new ReviewRequestArguments(
            Present(JsonArguments.OptionalString(root, "step_id")),
            Present(JsonArguments.OptionalString(root, "intent")),
            Present(JsonArguments.OptionalString(root, "base")),
            Present(JsonArguments.OptionalString(root, "focus")),
            paths);
    }

    private static bool IsKnown(string name) =>
        string.Equals(name, "step_id", StringComparison.Ordinal)
        || string.Equals(name, "intent", StringComparison.Ordinal)
        || string.Equals(name, "base", StringComparison.Ordinal)
        || string.Equals(name, "paths", StringComparison.Ordinal)
        || string.Equals(name, "focus", StringComparison.Ordinal);

    /// <summary>An argument the caller left out or left empty, so an all-whitespace string counts as absent.</summary>
    private static string? Present(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed record ReviewRequestArguments(string? StepId, string? Intent, string? Base, string? Focus, IReadOnlyList<string> Paths);
}
