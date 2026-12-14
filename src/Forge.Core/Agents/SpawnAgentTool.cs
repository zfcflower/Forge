using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Tools;

namespace Forge.Core.Agents;

/// <summary>
/// Delegates one scoped task to a sub-agent. It is read-only on purpose: several spawn calls in one turn
/// then run concurrently, and the parent keeps its own parallelism permit while the child runs.
/// <para>
/// One kind is not a spawn at all: <c>Reviewer</c> is the review pipeline's own child, so a call that names it runs
/// <see cref="ReviewRunner"/> and never starts a bare read-only child whose text nobody would parse into a verdict,
/// findings or a ledger entry. With a <c>review.stepId</c> it reviews that checklist step and binds the verdict to the
/// worktree fingerprint the completion gate reads; without one it reviews the branch. A host without a review pipeline
/// (<see cref="ReviewRunner"/> null) refuses the kind outright, and a host whose review arguments are switched off still
/// reviews the branch but refuses the <c>review</c> object.
/// </para>
/// <para>
/// The optional <c>model</c>/<c>provider</c>/<c>thinking</c> arguments apply to this one spawn only. They are
/// resolved by the host's <see cref="AgentHostOptions.SpawnModels"/> callback (the app owns the model catalogue),
/// and they are absent from the tool's definition when that callback is missing, so a host without an app behind
/// it keeps the old bytes. Nothing here writes settings: a saved default is changed in the settings page, not by a
/// delegation. A Reviewer takes the same per-spawn override as every kind; without one it runs the settings its definition
/// carries now (the host re-reads them, see <see cref="AgentHost.SetAgentDefinitions"/>).
/// </para>
/// </summary>
public sealed class SpawnAgentTool : ITool
{
    public const string Name = "spawn_agent";

    private const string ReviewerKind = ReviewRunner.ReviewerKind;

    /// <summary>
    /// The refusal a host without a review pipeline answers for the reviewer kind: the pipeline is what parses the reviewer's
    /// text into a verdict, records its findings and shapes its report, so a bare reviewer would spend its tokens on a run
    /// whose result nobody could read as a review.
    /// </summary>
    private const string NoPipelineText =
        "spawn_agent cannot start a Reviewer on this host: it has no review pipeline, so the reviewer's text would never be parsed into a verdict and its findings would never be recorded. Spawn a Scout for read-only analysis instead.";

    /// <summary>
    /// The refusal of a <c>review</c> object on a host that has a pipeline but not the review arguments: the same reviewer
    /// still reviews the branch, so the caller can drop the object instead of losing the review entirely.
    /// </summary>
    private const string ReviewArgumentsOffText =
        "spawn_agent cannot take 'review' on this host: step reviews are switched off (preferences.reviewToolEnabled). A Reviewer can still review the branch, so drop 'review'; ask the user to enable reviews for step reviews.";

    /// <summary>The refusal of a <c>review</c> object on any kind but the Reviewer: a Worker must never run a review request.</summary>
    private const string ReviewKindOnlyText =
        "spawn_agent's 'review' object only applies to kind \"Reviewer\": drop it, or name the Reviewer to review the change set.";

    private const string SchemaHead =
        """{"type":"object","properties":{"kind":{"type":"string","description":"Agent kind to run, from the kinds listed in this tool's description."},"task":{"type":"string","description":"The complete, self-contained task for the sub-agent (when reusing/resuming an idle child, give only the incremental task and new constraints)."},"resumeId":{"type":"string","description":"Id of a finished sub-agent of the same kind whose context should continue instead of starting fresh."},"fresh":{"type":"boolean","description":"Set true to force a fresh sub-agent instead of auto-reusing an idle one. Cannot be combined with resumeId or kind \"Reviewer\"."}""";

    private const string OverrideFields =
        ""","model":{"type":"string","description":"Model id for this spawn only, exactly as the models tool lists it. Omit to run on the agent's saved default; cannot be combined with resumeId."},"provider":{"type":"string","description":"Connected provider id or display name, to disambiguate a model more than one provider lists."},"thinking":{"type":"string","description":"Reasoning step for this spawn only (off, minimal, low, medium, high, xhigh, max); clamped down to one the model accepts."}""";

    private const string ReviewFields =
        ""","review":{"type":"object","description":"What the Reviewer reads, beyond the task. Only with kind \"Reviewer\".","properties":{"stepId":{"type":"string","description":"Checklist step id from `todo`. Reviews that step's commit if already committed, otherwise the branch plus uncommitted working tree (or delta since the last review of that step); a review of it without `paths` binds the verdict to the current worktree, which `todo done` reads."},"base":{"type":"string","description":"Commit or ref to review against (default: repository's default branch). Cannot be combined with `stepId`; without `stepId` it scopes the branch review."},"paths":{"type":"array","items":{"type":"string"},"description":"Limit the review to these paths. With `stepId` the review does not bind to the worktree fingerprint and will not satisfy the step completion gate."},"focus":{"type":"string","description":"Specific areas for the reviewer to concentrate on."}},"additionalProperties":false}""";

    private const string SchemaTail = """},"required":["kind","task"],"additionalProperties":false}""";

    private const string OverrideHelp =
        "\n\nModel override (this spawn only; never changes saved defaults): pass 'model' (exact id from `models`), optional 'provider' to disambiguate, and optional 'thinking' (clamped to model-supported steps). Cannot be combined with `resumeId`.";

    private const string ReviewHelp =
        "\n\nReviewer (`kind: \"Reviewer\"`) runs the review pipeline, never a bare read-only child. Without `review` it reviews the branch plus the uncommitted tree against the default branch, with `task` as the intent. "
        + "The optional `review` object is the rest of the request: `stepId` reviews one checklist step (its own commit if committed, else the branch plus the uncommitted tree, and on re-review the delta since the prior review); `base` sets the commit or ref to review against and is rejected together with `stepId`; `paths` narrows the change set; `focus` directs the reviewer. "
        + "A step review without `paths` binds its verdict to the current worktree, which is what a code-changing step needs before `todo done` (plus an `approve` and zero open blocking/major findings); with `paths` it does not satisfy that gate. "
        + "A Reviewer takes the same `model`/`provider`/`thinking` overrides (it takes no `resumeId`); without one it runs the kind's current settings, read when the review starts.";

    private readonly SubAgentScheduler scheduler;
    private readonly Func<SpawnModelRequest, SpawnModelChoice>? spawnModels;
    private readonly ReviewRunner? reviewRunner;
    private readonly bool reviewArguments;

    /// <param name="scheduler">Runs the sub-agents, and the pipeline's Reviewer.</param>
    /// <param name="kinds">The agent kinds this host can start; the tool's description lists them.</param>
    /// <param name="spawnModels">Resolves the optional per-spawn model override; null keeps it out of the definition.</param>
    /// <param name="reviewRunner">The review pipeline behind the Reviewer kind; null refuses the kind instead of starting it bare.</param>
    /// <param name="reviewArguments">
    /// Whether the <c>review</c> object is offered (the host's review tool setting). False keeps the Reviewer kind for branch
    /// reviews but leaves the definition byte-identical to a host without step reviews.
    /// </param>
    public SpawnAgentTool(
        SubAgentScheduler scheduler,
        IEnumerable<AgentDefinition> kinds,
        Func<SpawnModelRequest, SpawnModelChoice>? spawnModels,
        ReviewRunner? reviewRunner,
        bool reviewArguments)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(kinds);
        if (reviewArguments && reviewRunner is null)
        {
            throw new ArgumentException("Review arguments need a review pipeline.", nameof(reviewArguments));
        }

        this.scheduler = scheduler;
        this.spawnModels = spawnModels;
        this.reviewRunner = reviewRunner;
        this.reviewArguments = reviewArguments;
        AgentDefinition[] listed = [.. kinds.OrderBy(static kind => kind.Name, StringComparer.Ordinal)];
        Definition = new ToolDefinition(
            Name,
            Describe(listed)
                + (spawnModels is null ? string.Empty : OverrideHelp)
                + (reviewArguments ? ReviewHelp : string.Empty),
            Schema(spawnModels is not null, reviewArguments));
    }

    public ToolDefinition Definition { get; }

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        if (AgentScope.Current is not { } scope)
        {
            return new ToolResult("spawn_agent is only available inside a running agent.", IsError: true);
        }

        string kind;
        string task;
        string? resumeId;
        var fresh = false;
        string? model;
        string? provider;
        string? thinking;
        string? reviewJson;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var root = document.RootElement;
            if (!root.TryGetProperty("kind", out var kindElement) || kindElement.ValueKind != JsonValueKind.String)
            {
                return new ToolResult("spawn_agent requires a 'kind' string.", IsError: true);
            }

            if (!root.TryGetProperty("task", out var taskElement) || taskElement.ValueKind != JsonValueKind.String)
            {
                return new ToolResult("spawn_agent requires a 'task' string.", IsError: true);
            }

            kind = kindElement.GetString()!;
            task = taskElement.GetString()!;
            resumeId = JsonArguments.OptionalText(root, "resumeId");
            if (root.TryGetProperty("fresh", out var freshElement) && freshElement.ValueKind != JsonValueKind.Null)
            {
                if (freshElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    return new ToolResult("spawn_agent 'fresh' must be a boolean.", IsError: true);
                }

                fresh = freshElement.GetBoolean();
            }

            model = StringArgument(root, "model");
            provider = StringArgument(root, "provider");
            thinking = StringArgument(root, "thinking");
            // Kept as text: the review object is only read on the reviewer path, and the document is gone by then.
            reviewJson = root.TryGetProperty("review", out var reviewElement) && reviewElement.ValueKind != JsonValueKind.Null
                ? reviewElement.GetRawText()
                : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return new ToolResult($"spawn_agent arguments are invalid: {exception.Message}", IsError: true);
        }

        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(task))
        {
            return new ToolResult("spawn_agent requires a non-empty 'kind' and 'task'.", IsError: true);
        }

        if (fresh && resumeId is not null)
        {
            return new ToolResult("spawn_agent cannot combine 'fresh' with 'resumeId'.", IsError: true);
        }

        model = model?.Trim();
        provider = provider?.Trim();
        thinking = thinking?.Trim();
        if (model is { Length: 0 } || provider is { Length: 0 } || thinking is { Length: 0 })
        {
            return new ToolResult("spawn_agent's 'model', 'provider' and 'thinking' must not be empty when given.", IsError: true);
        }

        // The reviewer kind is the review pipeline's own child, not a spawn: its text has to be parsed into a verdict, its
        // findings recorded and its report shaped by the pipeline, which is exactly what a bare read-only child would skip.
        // A step review is the pipeline's step mode (the ledger, the fingerprint and the gate are the runner's business).
        if (string.Equals(kind, ReviewerKind, StringComparison.OrdinalIgnoreCase))
        {
            // The built-in Reviewer does not list this tool either, so this only catches an agent kind a user overrode that
            // way: a review that can ask for a review would nest until the depth limit, spending tokens to review itself.
            if (string.Equals(context.AgentName, ReviewerKind, StringComparison.OrdinalIgnoreCase))
            {
                return new ToolResult(ReviewRunner.NestedReviewRefusal, IsError: true);
            }

            if (reviewRunner is null)
            {
                return new ToolResult(NoPipelineText, IsError: true);
            }

            if (string.IsNullOrWhiteSpace(context.WorkingDirectory))
            {
                return new ToolResult("The session has no working directory, so there is nothing to review.", IsError: true);
            }

            if (resumeId is not null)
            {
                return new ToolResult(
                    "spawn_agent cannot resume a Reviewer: the kind runs the review pipeline, which starts its own reviewer. Start a fresh Reviewer without 'resumeId'.",
                    IsError: true);
            }

            if (fresh)
            {
                return new ToolResult(
                    "spawn_agent cannot combine 'fresh' with kind \"Reviewer\": the kind runs the review pipeline directly.",
                    IsError: true);
            }

            // A Reviewer takes the same per-spawn override every kind does: the caller's instruction wins over the kind's
            // configured settings, and the review runs on it. The pipeline decides how the review is read, not what it runs on.
            if (!TryResolveOverride(kind, model, provider, thinking, resumeId, context, out var reviewModel, out _, out var overrideError))
            {
                return overrideError!;
            }

            var review = ReviewArguments.None;
            if (reviewJson is not null)
            {
                if (!reviewArguments)
                {
                    return new ToolResult(ReviewArgumentsOffText, IsError: true);
                }

                if (!TryReadReview(reviewJson, out review, out var reviewError))
                {
                    return new ToolResult(reviewError!, IsError: true);
                }
            }

            if (review.StepId is { } stepId)
            {
                if (review.Base is not null)
                {
                    return new ToolResult(
                        "'review.stepId' and 'review.base' cannot be combined: a step review compares the step's own commit with its parent.",
                        IsError: true);
                }

                var step = await reviewRunner
                    .FindStepAsync(context.SessionId, stepId, ct)
                    .ConfigureAwait(false);
                if (step is null)
                {
                    return !reviewRunner.HasChecklist
                        ? new ToolResult(
                            "This session has no checklist, so 'review.stepId' cannot be resolved; drop it and review the branch instead.",
                            IsError: true)
                        : new ToolResult(
                            $"No checklist step '{stepId}' in this session; 'review.stepId' must be the id of one of this session's steps as the todo tool lists them.",
                            IsError: true);
                }

                var request = ReviewRunner.StepReview(
                    context,
                    scope.AgentId,
                    scope.Sink,
                    step,
                    intent: task,
                    focus: review.Focus,
                    paths: review.Paths);
                var started = await reviewRunner
                    .RunAsync(reviewModel is null ? request : request with { Model = reviewModel }, ct)
                    .ConfigureAwait(false);
                return started.Status switch
                {
                    ReviewRunStatus.Started => new ToolResult(reviewRunner.StartText(started, step)),
                    ReviewRunStatus.NothingToReview => new ToolResult(started.Text),
                    _ => new ToolResult(started.Text, IsError: true),
                };
            }

            var branchRequest = ReviewRunner.BranchReview(
                context,
                scope.AgentId,
                scope.Sink,
                intent: task,
                focus: review.Focus,
                againstBase: review.Base,
                paths: review.Paths);
            var branch = await reviewRunner
                .RunAsync(reviewModel is null ? branchRequest : branchRequest with { Model = reviewModel }, ct)
                .ConfigureAwait(false);
            return branch.Status switch
            {
                ReviewRunStatus.Started => new ToolResult(reviewRunner.StartText(branch, step: null)),
                ReviewRunStatus.NothingToReview => new ToolResult(branch.Text),
                _ => new ToolResult(branch.Text, IsError: true),
            };
        }

        // Any other kind that carries a review request is a call whose intent nobody would honour: a Worker must not spend a
        // turn reviewing, and silently dropping the object would report a delegation the caller never asked for.
        if (reviewJson is not null)
        {
            return new ToolResult(ReviewKindOnlyText, IsError: true);
        }

        ModelSettings? resolved = null;
        string? note = null;
        if (!TryResolveOverride(kind, model, provider, thinking, resumeId, context, out resolved, out note, out var resolvedError))
        {
            return resolvedError!;
        }

        var outcome = await SpawnAsync(scope, kind, task, resumeId, fresh, context, resolved, ct).ConfigureAwait(false);
        var content = outcome.AgentId.Length == 0
            ? outcome.Text
            : string.Concat(outcome.Text, "\n", HarnessMarkers.Fact("agentId: " + outcome.AgentId + (outcome.Resumed ? " · resumed" : string.Empty)));
        if (resolved is not null && outcome.AgentId.Length > 0)
        {
            content = string.Concat(
                content,
                "\n",
                HarnessMarkers.Fact(string.Concat(
                    "model: ",
                    resolved.Model,
                    " on ",
                    resolved.ProviderId ?? "the default provider",
                    " @ ",
                    ThinkingName(resolved.Thinking),
                    " · this spawn only",
                    note is null ? string.Empty : " · " + note)));
        }

        return new ToolResult(content, outcome.IsError);
    }

    /// <summary>
    /// Starts the child and answers at once, so the parent's turn goes on with it still running. The parent's parallelism permit is
    /// not handed back (the parent keeps working and therefore keeps its slot), and the run is not tied to this turn's token: its
    /// report reaches the parent as a reply message when it ends.
    /// </summary>
    private async ValueTask<SubAgentOutcome> SpawnAsync(
        AgentScope scope,
        string kind,
        string task,
        string? resumeId,
        bool fresh,
        ToolContext context,
        ModelSettings? model,
        CancellationToken ct)
    {
        var started = await scheduler
            .StartBackgroundAsync(
                kind,
                task,
                resumeId,
                context,
                scope.Sink,
                scope.AgentId,
                model: model,
                ct: ct,
                allowAutoReuse: !fresh)
            .ConfigureAwait(false);
        if (started.Refusal is { } refusal)
        {
            return refusal;
        }

        var resumed = started.Reused || resumeId is not null;
        return new SubAgentOutcome(
            started.AgentId,
            new StringBuilder(256)
                .Append(resumed ? "Resumed " : "Started ").Append(kind).Append(" '").Append(started.AgentId).Append("' (session ")
                .Append(started.ChildSessionId)
                .Append(resumed ? ", keeping prior context). It is still running, so there is no report yet: it arrives later as a " : "). It is still running, so there is no report yet: it arrives later as a ")
                .Append("session-reply message in this conversation - at your next tool boundary, or in one more round if it lands ")
                .Append("just as your turn would end - and you can keep working on non-overlapping tasks meanwhile. ")
                .Append("If you spawned multiple sub-agents, each reports separately as it finishes — wait for all of them before integrating. ")
                .Append("While it runs you can redirect it with subagent_steer, queue more with subagent_followup, or end it with subagent_stop, ")
                .Append("using id '").Append(started.AgentId).Append("'.")
                .ToString(),
            IsError: false)
        {
            Resumed = resumed,
        };
    }

    /// <summary>
    /// Resolves a per-spawn model override, which wins over the kind's configured settings for every kind - the Reviewer
    /// included. The baseline is the scheduler's <em>current</em> definition, so a thinking-only override keeps the model the
    /// settings page carries now rather than the one the host was built with. An unknown kind is left to the scheduler, whose
    /// refusal lists what exists.
    /// </summary>
    private bool TryResolveOverride(
        string kind,
        string? model,
        string? provider,
        string? thinking,
        string? resumeId,
        ToolContext context,
        out ModelSettings? settings,
        out string? note,
        out ToolResult? error)
    {
        settings = null;
        note = null;
        error = null;
        if (model is null && provider is null && thinking is null)
        {
            return true;
        }

        if (spawnModels is null)
        {
            error = new ToolResult("spawn_agent on this host cannot resolve a model override; drop 'model', 'provider' and 'thinking'.", IsError: true);
            return false;
        }

        if (resumeId is not null)
        {
            error = new ToolResult(
                "spawn_agent cannot combine 'model', 'provider' or 'thinking' with 'resumeId': a resumed sub-agent keeps the model it started with. Start a new spawn instead.",
                IsError: true);
            return false;
        }

        if (scheduler.Catalog.Find(kind) is not { } definition)
        {
            return true;
        }

        var choice = spawnModels(new SpawnModelRequest(
            model,
            provider,
            thinking,
            definition.Model,
            context.Tools is { } tools && tools.TryGet("models", out _)));
        if (choice.Error is { } refusal)
        {
            error = new ToolResult(refusal, IsError: true);
            return false;
        }

        if (choice.Settings is null)
        {
            error = new ToolResult("spawn_agent could not resolve the model override.", IsError: true);
            return false;
        }

        settings = choice.Settings;
        note = choice.Note;
        return true;
    }

    /// <summary>
    /// Reads the <c>review</c> object, rejecting anything the review request does not know. Returns false and sets
    /// <paramref name="error"/> on the first problem, so the caller reads one message instead of a list. Values of the wrong
    /// JSON type are errors, never silent defaults: a malformed <c>stepId</c> must not turn into a branch review that looks like
    /// the step review the caller asked for. Explicit JSON null counts as omitted.
    /// </summary>
    private static bool TryReadReview(string json, out ReviewArguments arguments, out string? error)
    {
        arguments = ReviewArguments.None;
        error = null;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException exception)
        {
            error = $"spawn_agent 'review' is invalid: {exception.Message}";
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "spawn_agent 'review' must be a JSON object.";
                return false;
            }

            foreach (var property in root.EnumerateObject())
            {
                if (!IsKnownReviewProperty(property.Name))
                {
                    error = $"spawn_agent 'review' got an unknown property '{property.Name}'; it takes base, focus, paths and stepId.";
                    return false;
                }

                if (!string.Equals(property.Name, "paths", StringComparison.Ordinal)
                    && property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                {
                    error = $"spawn_agent 'review.{property.Name}' must be a string.";
                    return false;
                }
            }

            IReadOnlyList<string> paths = [];
            if (root.TryGetProperty("paths", out var pathsElement) && pathsElement.ValueKind != JsonValueKind.Null)
            {
                if (pathsElement.ValueKind != JsonValueKind.Array)
                {
                    error = "spawn_agent 'review.paths' must be an array of strings.";
                    return false;
                }

                var list = new List<string>(pathsElement.GetArrayLength());
                foreach (var element in pathsElement.EnumerateArray())
                {
                    if (element.ValueKind != JsonValueKind.String)
                    {
                        error = "spawn_agent 'review.paths' must be an array of strings.";
                        return false;
                    }

                    var path = element.GetString();
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        list.Add(path);
                    }
                }

                paths = list;
            }

            arguments = new ReviewArguments(
                Present(JsonArguments.OptionalString(root, "stepId")),
                Present(JsonArguments.OptionalString(root, "base")),
                Present(JsonArguments.OptionalString(root, "focus")),
                paths);
            return true;
        }
    }

    private static bool IsKnownReviewProperty(string name) =>
        string.Equals(name, "stepId", StringComparison.Ordinal)
        || string.Equals(name, "base", StringComparison.Ordinal)
        || string.Equals(name, "paths", StringComparison.Ordinal)
        || string.Equals(name, "focus", StringComparison.Ordinal);

    /// <summary>An argument the caller left out or left empty, so an all-whitespace string counts as absent.</summary>
    private static string? Present(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// The tool's schema: the fixed part, then the per-spawn model override when this host resolves one, then the review
    /// object when this host offers step reviews. Composed from constants so a host with neither keeps the old bytes.
    /// </summary>
    private static string Schema(bool modelOverrides, bool review) =>
        SchemaHead
        + (modelOverrides ? OverrideFields : string.Empty)
        + (review ? ReviewFields : string.Empty)
        + SchemaTail;

    private static string Describe(IReadOnlyList<AgentDefinition> kinds)
    {
        var builder = new StringBuilder(256);
        builder.Append("Delegate one self-contained task to an async background sub-agent (it sees none of your previous conversation unless reused/resumed, and has no `ask_user` or `todo` — include goal, files, constraints, and verification).\n")
            .Append("- Async lifecycle & closure: returns immediately on start (no report yet); each child reports back separately as a session-reply message. Only a root or user-driven session wakes when idle on a reply (a model-spawned child that ends its turn finishes its own run). Wait until every spawned id has reported before integrating or finishing a step.\n")
            .Append("- Parallel isolation: parallel spawns run concurrently (depth is limited); never give concurrent Workers overlapping files, and leave shared full builds/tests to the parent after integrating.\n")
            .Append("- Control & reuse policy: manage running children with `subagent_steer`, `subagent_followup`, or `subagent_stop`. Prefer reusing an idle finished same-kind child for follow-up or rework on the same files/module/topic (keeps prior context & prompt cache; send only the delta): pass `resumeId` (no model overrides) to target a specific finished child (shown on its completion receipt), or omit `resumeId` with default model and mention the key file/topic names so the gate auto-reuses the best idle match within 1 hour. Unrelated tasks or `fresh: true` start a new child (`Reviewer` never reuses).\n\nKinds:\n");
        foreach (var kind in kinds)
        {
            builder.Append("- ").Append(kind.Name).Append(": ").Append(kind.Description).Append('\n');
        }

        return builder.ToString().TrimEnd();
    }

    private static string? StringArgument(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException($"'{name}' must be a string.");
        }

        return value.GetString();
    }

    private static string ThinkingName(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Minimal => "minimal",
        ThinkingEffort.Low => "low",
        ThinkingEffort.Medium => "medium",
        ThinkingEffort.High => "high",
        ThinkingEffort.XHigh => "xhigh",
        ThinkingEffort.Max => "max",
        _ => "off",
    };

    /// <summary>The review request one <c>review</c> object carries; <see cref="None"/> is a branch review with no narrowing.</summary>
    private sealed record ReviewArguments(string? StepId, string? Base, string? Focus, IReadOnlyList<string> Paths)
    {
        public static ReviewArguments None { get; } = new(null, null, null, []);
    }
}
