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
/// step verdict the plan panel reads; without one it reviews the scope the <c>review</c> object names (branch
/// by default, or a commit, range, steps or the uncommitted tree). A host without a review pipeline
/// (<see cref="ReviewRunner"/> null) refuses the kind outright; while agent-triggered step reviews are switched off the scope
/// fields stay offered and <c>review.stepId</c> is refused.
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
    /// The refusal of <c>review.stepId</c> while agent-triggered step reviews are switched off: the scope arguments still
    /// work, so the message names that way out.
    /// </summary>
    private const string StepReviewsOffText =
        "spawn_agent cannot take 'review.stepId' while agent-triggered step reviews are switched off (agentReviewEnabled): ask the user to enable them, or review that work by scope with review.steps, review.commit, review.base + review.to or review.uncommitted.";

    /// <summary>The refusal of a <c>review</c> object on any kind but the Reviewer: a Worker must never run a review request.</summary>
    private const string ReviewKindOnlyText =
        "the 'review' object only applies to kind \"Reviewer\": drop it, or name the Reviewer to review the change set.";

    private const string SchemaHead =
        """{"type":"object","properties":{"kind":{"type":"string","description":"Agent kind from Kinds."},"task":{"type":"string","description":"Self-contained task for a new child; delta only when continuing/resuming."},"resumeId":{"type":"string","description":"Child agentId or report sessionID to resume that finished same-kind child (works past 1h auto-reuse)."},"fresh":{"type":"boolean","description":"Force a new child instead of reusing an idle one (incompatible with resumeId)."}""";

    private const string OverrideFields =
        ""","model":{"type":"string","description":"Per-spawn model id from `models` (via `run_code` when active; incompatible with resumeId)."},"provider":{"type":"string","description":"Connected provider id or display name to disambiguate `model`."},"thinking":{"type":"string","description":"Reasoning effort: off, minimal, low, medium, high, xhigh, max (clamped)."}""";

    private const string ReviewScopeFields =
        ""","review":{"type":"object","description":"Reviewer scope options (kind \"Reviewer\" only).","properties":{"base":{"type":"string","description":"Range start (single rev, not a range): with `to` = merge-base..to; alone = branch + working tree vs it (default: repo default branch)."},"to":{"type":"string","description":"Range end rev (needs `base`; merge-base..to, no working tree; need not be HEAD)."},"commit":{"type":"string","description":"Single commit/ref vs first parent (no working tree)."},"uncommitted":{"type":"boolean","description":"Uncommitted working-tree changes vs HEAD only."},"steps":{"type":"array","items":{"type":"string"},"description":"Checklist step ids for read-only scope review (no step verdict)."},"paths":{"type":"array","items":{"type":"string"},"description":"Restrict review to these paths."},"focus":{"type":"string","description":"Areas to focus on."}""";

    private const string ReviewStepField =
        ""","stepId":{"type":"string","description":"Checklist step id from `todo_list`; reviews the completed step's committed or path-list change set and records its verdict."}""";

    private const string ReviewFieldsTail = """},"additionalProperties":false}""";

    private const string SchemaTail = """},"required":["kind","task"],"additionalProperties":false}""";

    private const string OverrideHelp =
        "\n\nModel override (this spawn only): `model`/`provider`/`thinking` from `models` (via `run_code` when active); incompatible with `resumeId`.";

    private const string ReviewScopeHelp =
        "\n\nReviewer (`kind: \"Reviewer\"`): runs the review pipeline, never a bare child (verdict + findings in review panel; no `review` = branch + uncommitted tree vs default branch, `task` = intent). "
        + "`review`: `base`+`to`, `commit`, `uncommitted`, `steps`, or `base` (+ `paths`/`focus`). "
        + "Scope reviews never record a step verdict — re-request the same scope after fixes. Follow the next action in its report, verifying each finding before acting: fix confirmed findings, push_back sent findings disproved with concrete evidence in note, clarify unjudgeable sent findings, and report draft-finding evidence to the user; wait for the user on disputes; supports `model`/`provider`/`thinking`, `resumeId`, `fresh`.";

    private const string ReviewStepHelp =
        "\n\nStep reviews (`agentReviewEnabled`): a step is completed first with `todo_update` `done`; a completed step that changed files (it has a commit or path-list change set) can then be reviewed with `review.stepId` (records the verdict and the review watermark). A scope/step review never decides whether the step is done: when it requests changes, verify each finding first: fix confirmed findings, push_back sent findings disproved with concrete evidence in note (draft findings are reported to the user), clarify ones you cannot judge, and wait for the user on disputes; reopen that same step with `todo_update` `in_progress` for confirmed fixes and mark it `done` again — the host automatically reviews the step again after a delivered automatic fix round; if no fix changed any file, request the step review again yourself. No-change steps have no change set to review.";

    private readonly SubAgentScheduler scheduler;
    private readonly Func<SpawnModelRequest, SpawnModelChoice>? spawnModels;
    private readonly ReviewRunner? reviewRunner;
    private readonly IReadOnlyList<AgentDefinition> listedKinds;
    private volatile bool stepReviews;
    private volatile ToolDefinition definition;

    /// <param name="scheduler">Runs the sub-agents, and the pipeline's Reviewer.</param>
    /// <param name="kinds">The agent kinds this host can start; the tool's description lists them.</param>
    /// <param name="spawnModels">Resolves the optional per-spawn model override; null keeps it out of the definition.</param>
    /// <param name="reviewRunner">The review pipeline behind the Reviewer kind; null refuses the kind instead of starting it bare.</param>
    /// <param name="stepReviews">
    /// Whether agent-triggered step reviews are offered (the host's <c>agentReviewEnabled</c> setting): the <c>review.stepId</c>
    /// field, its guidance and the runtime acceptance of <c>stepId</c>. The scope fields are offered whenever there is a review
    /// pipeline, so a review the user asks for is never blocked by the switch.
    /// </param>
    public SpawnAgentTool(
        SubAgentScheduler scheduler,
        IEnumerable<AgentDefinition> kinds,
        Func<SpawnModelRequest, SpawnModelChoice>? spawnModels,
        ReviewRunner? reviewRunner,
        bool stepReviews)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(kinds);
        if (stepReviews && reviewRunner is null)
        {
            throw new ArgumentException("Step reviews need a review pipeline.", nameof(stepReviews));
        }

        this.scheduler = scheduler;
        this.spawnModels = spawnModels;
        this.reviewRunner = reviewRunner;
        this.stepReviews = stepReviews;
        listedKinds = [.. kinds.OrderBy(static kind => kind.Name, StringComparer.Ordinal)];
        definition = BuildDefinition();
    }

    public ToolDefinition Definition => definition;

    /// <summary>Whether agent-triggered step reviews are currently offered.</summary>
    public bool OffersStepReviews => stepReviews;

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    /// <summary>
    /// Switches the agent-triggered step-review field and its guidance in the tool definition while keeping the tool itself
    /// registered (the host refreshes the published tool surface so the next model request sees the new schema/description).
    /// </summary>
    public void SetStepReviews(bool enabled)
    {
        if (enabled && reviewRunner is null)
        {
            throw new InvalidOperationException("Step reviews need a review pipeline.");
        }

        if (stepReviews == enabled)
        {
            return;
        }

        stepReviews = enabled;
        definition = BuildDefinition();
    }

    private ToolDefinition BuildDefinition() => new(
        Name,
        Describe(listedKinds)
            + (spawnModels is null ? string.Empty : OverrideHelp)
            + (reviewRunner is null ? string.Empty : ReviewScopeHelp)
            + (stepReviews ? ReviewStepHelp : string.Empty),
        Schema(spawnModels is not null, reviewRunner is not null, stepReviews));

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
            kind = RequiredString(root, "kind");
            task = RequiredString(root, "task");
            // Trimmed like the other optional strings: an id copied with whitespace around it still names its child.
            resumeId = JsonArguments.OptionalText(root, "resumeId")?.Trim();
            if (root.TryGetProperty("fresh", out var freshElement) && freshElement.ValueKind != JsonValueKind.Null)
            {
                if (freshElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    return new ToolResult(
                        ToolArgumentError.WrongType(Name, "fresh", ToolArgumentError.KindOf(freshElement.ValueKind)),
                        IsError: true);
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
        catch (JsonException exception)
        {
            return new ToolResult(ToolArgumentError.NotJson(Name, exception.Message), IsError: true);
        }
        catch (ArgumentException exception)
        {
            return new ToolResult(exception.Message, IsError: true);
        }

        if (string.IsNullOrWhiteSpace(kind))
        {
            return new ToolResult(ToolArgumentError.RequiredArgument(Name, "kind"), IsError: true);
        }

        if (string.IsNullOrWhiteSpace(task))
        {
            return new ToolResult(ToolArgumentError.RequiredArgument(Name, "task"), IsError: true);
        }

        if (fresh && resumeId is not null)
        {
            return new ToolResult(
                ToolArgumentError.Refusal(Name, "cannot combine 'fresh' with 'resumeId'"),
                IsError: true);
        }

        model = model?.Trim();
        provider = provider?.Trim();
        thinking = thinking?.Trim();
        if (model is { Length: 0 } || provider is { Length: 0 } || thinking is { Length: 0 })
        {
            return new ToolResult(
                ToolArgumentError.Refusal(Name, "'model', 'provider' and 'thinking' must not be empty when given"),
                IsError: true);
        }

        // The reviewer kind is the review pipeline's own child, not a spawn: its text has to be parsed into a verdict, its
        // findings recorded and its report shaped by the pipeline, which is exactly what a bare read-only child would skip.
        // A step review is the pipeline's step mode (the ledger, the watermark and the verdict are the runner's business).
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

            // A Reviewer takes the same per-spawn override every kind does: the caller's instruction wins over the kind's
            // configured settings, and the review runs on it. The pipeline decides how the review is read, not what it runs on.
            if (!TryResolveOverride(kind, model, provider, thinking, resumeId, context, out var reviewModel, out _, out var overrideError))
            {
                return overrideError!;
            }

            var review = ReviewArguments.None;
            if (reviewJson is not null)
            {
                if (!TryReadReview(reviewJson, out review, out var reviewError))
                {
                    return new ToolResult(reviewError!, IsError: true);
                }
            }

            if (review.StepId is { } stepId)
            {
                if (!stepReviews)
                {
                    return new ToolResult(StepReviewsOffText, IsError: true);
                }

                if (review.HasScopeSelection)
                {
                    return new ToolResult(
                        ToolArgumentError.Refusal(
                            Name,
                            "'review.stepId' cannot be combined with base, to, commit, uncommitted or steps: a step review covers the step's own change set"),
                        IsError: true);
                }

                var step = await reviewRunner
                    .FindStepAsync(context.SessionId, stepId, context.WorkingDirectory, ct)
                    .ConfigureAwait(false);
                if (step is null)
                {
                    return !reviewRunner.HasChecklist
                        ? new ToolResult(
                            "This session has no checklist, so 'review.stepId' cannot be resolved; drop it and review the branch instead.",
                            IsError: true)
                        : new ToolResult(
                            $"No checklist step '{stepId}' in this session; 'review.stepId' must be the id of one of this session's steps as `todo_list` reports them.",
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
                    .RunAsync(request with { Model = reviewModel, ResumeId = resumeId, AllowAutoReuse = false }, ct)
                    .ConfigureAwait(false);
                return started.Status switch
                {
                    ReviewRunStatus.Started => new ToolResult(reviewRunner.StartText(started, step)),
                    ReviewRunStatus.NothingToReview => new ToolResult(started.Text),
                    _ => new ToolResult(started.Text, IsError: true),
                };
            }

            var scopeRequest = ReviewRunner.ScopeReview(
                context,
                scope.AgentId,
                scope.Sink,
                intent: task,
                scope: review.ToScope(),
                focus: review.Focus,
                paths: review.Paths);
            var scoped = await reviewRunner
                .RunAsync(scopeRequest with { Model = reviewModel, ResumeId = resumeId, AllowAutoReuse = false }, ct)
                .ConfigureAwait(false);
            return scoped.Status switch
            {
                ReviewRunStatus.Started => new ToolResult(reviewRunner.StartText(scoped, step: null)),
                ReviewRunStatus.NothingToReview => new ToolResult(scoped.Text),
                _ => new ToolResult(scoped.Text, IsError: true),
            };
        }

        // Any other kind that carries a review request is a call whose intent nobody would honour: a Worker must not spend a
        // turn reviewing, and silently dropping the object would report a delegation the caller never asked for.
        if (reviewJson is not null)
        {
            return new ToolResult(ToolArgumentError.Refusal(Name, ReviewKindOnlyText), IsError: true);
        }

        ModelSettings? resolved = null;
        string? note = null;
        if (!TryResolveOverride(kind, model, provider, thinking, resumeId, context, out resolved, out note, out var resolvedError))
        {
            return resolvedError!;
        }

        var outcome = await SpawnAsync(scope, kind, task, resumeId, fresh, context, resolved, ct).ConfigureAwait(false);
        var content = outcome.Text;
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
                .Append(resumed
                    ? started.Restored ? ", keeping prior context, restored from saved history). It is still running, so there is no report yet: it arrives later as a " : ", keeping prior context). It is still running, so there is no report yet: it arrives later as a "
                    : "). It is still running, so there is no report yet: it arrives later as a ")
                .Append("`<background-result kind=\"subagent\">` message in this conversation - at your next tool boundary, or in one more round if it lands ")
                .Append("just as your turn would end. Keep advancing work that does not overlap it; ")
                .Append("when nothing else is left, end your turn instead of waiting - the report starts your next turn. ")
                .Append("Each child reports separately as it finishes; integrate only once every spawned id has reported. ")
                .Append("While it runs you can control it with `subagent` (`action: \"steer\"`, `\"follow_up\"`, or `\"stop\"`), ")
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
            error = new ToolResult(
                ToolArgumentError.Refusal(Name, "this host cannot resolve a model override; drop 'model', 'provider' and 'thinking'"),
                IsError: true);
            return false;
        }

        if (resumeId is not null)
        {
            error = new ToolResult(
                ToolArgumentError.Refusal(
                    Name,
                    "cannot combine 'model', 'provider' or 'thinking' with 'resumeId': a resumed sub-agent keeps the model it started with. Start a new spawn instead"),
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
            error = new ToolResult(ToolArgumentError.Refusal(Name, refusal), IsError: true);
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
            error = ToolArgumentError.Refusal(Name, $"'review' is invalid: {exception.Message}");
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = ToolArgumentError.Refusal(Name, "'review' must be a JSON object");
                return false;
            }

            foreach (var property in root.EnumerateObject())
            {
                if (!IsKnownReviewProperty(property.Name))
                {
                    error = ToolArgumentError.Refusal(
                        Name,
                        $"'review' got an unknown property '{property.Name}'; it takes base, commit, focus, paths, stepId, steps, to and uncommitted");
                    return false;
                }

                if (property.Value.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                var valid = property.Name switch
                {
                    "paths" or "steps" => property.Value.ValueKind == JsonValueKind.Array,
                    "uncommitted" => property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                    _ => property.Value.ValueKind == JsonValueKind.String,
                };
                if (!valid)
                {
                    error = ToolArgumentError.Refusal(
                        Name,
                        property.Name switch
                        {
                            "paths" or "steps" => $"'review.{property.Name}' must be an array of strings",
                            "uncommitted" => "'review.uncommitted' must be a boolean",
                            _ => $"'review.{property.Name}' must be a string",
                        });
                    return false;
                }
            }

            if (!TryReadStringList(root, "paths", out var paths, out error)
                || !TryReadStringList(root, "steps", out var steps, out error))
            {
                return false;
            }

            // An explicit but empty list must be refused rather than read as "no scope named": that would fall back to a
            // branch review the caller never asked for.
            if (root.TryGetProperty("steps", out var stepsElement)
                && stepsElement.ValueKind != JsonValueKind.Null
                && steps.Count == 0)
            {
                error = ToolArgumentError.Refusal(Name, "'review.steps' must name at least one checklist step id");
                return false;
            }

            var baseRef = Present(JsonArguments.OptionalString(root, "base"));
            var to = Present(JsonArguments.OptionalString(root, "to"));
            var commit = Present(JsonArguments.OptionalString(root, "commit"));
            var stepId = Present(JsonArguments.OptionalString(root, "stepId"));
            var focus = Present(JsonArguments.OptionalString(root, "focus"));
            var uncommitted = root.TryGetProperty("uncommitted", out var uncommittedElement)
                && uncommittedElement.ValueKind == JsonValueKind.True;

            foreach (var (name, value) in new[] { ("base", baseRef), ("to", to), ("commit", commit) })
            {
                if (value is not null && value.Contains("..", StringComparison.Ordinal))
                {
                    error = ToolArgumentError.Refusal(
                        Name,
                        $"'review.{name}' takes one revision, not a range; pass 'base' and 'to' separately");
                    return false;
                }
            }

            if (to is not null && baseRef is null)
            {
                error = ToolArgumentError.Refusal(
                    Name,
                    "'review.to' needs 'review.base' (to review one commit, pass 'review.commit')");
                return false;
            }

            if (commit is not null && (baseRef is not null || to is not null))
            {
                error = ToolArgumentError.Refusal(Name, "'review.commit' cannot be combined with 'review.base' or 'review.to'");
                return false;
            }

            if (uncommitted && (baseRef is not null || to is not null || commit is not null || steps.Count > 0))
            {
                error = ToolArgumentError.Refusal(Name, "'review.uncommitted' cannot be combined with base, to, commit or steps");
                return false;
            }

            if (steps.Count > 0 && (baseRef is not null || to is not null || commit is not null))
            {
                error = ToolArgumentError.Refusal(Name, "'review.steps' cannot be combined with base, to or commit");
                return false;
            }

            arguments = new ReviewArguments(stepId, baseRef, to, commit, uncommitted, steps, focus, paths);
            return true;
        }
    }

    private static bool TryReadStringList(JsonElement root, string property, out IReadOnlyList<string> list, out string? error)
    {
        list = [];
        error = null;
        if (!root.TryGetProperty(property, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        var read = new List<string>(element.GetArrayLength());
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                error = ToolArgumentError.Refusal(Name, $"'review.{property}' must be an array of strings");
                return false;
            }

            var text = item.GetString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                read.Add(text.Trim());
            }
        }

        list = read;
        return true;
    }

    private static bool IsKnownReviewProperty(string name) =>
        string.Equals(name, "stepId", StringComparison.Ordinal)
        || string.Equals(name, "base", StringComparison.Ordinal)
        || string.Equals(name, "to", StringComparison.Ordinal)
        || string.Equals(name, "commit", StringComparison.Ordinal)
        || string.Equals(name, "uncommitted", StringComparison.Ordinal)
        || string.Equals(name, "steps", StringComparison.Ordinal)
        || string.Equals(name, "paths", StringComparison.Ordinal)
        || string.Equals(name, "focus", StringComparison.Ordinal);

    /// <summary>An argument the caller left out or left empty, so an all-whitespace string counts as absent.</summary>
    private static string? Present(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// The tool's schema: the fixed part, then the per-spawn model override when this host resolves one, then the review
    /// object whenever this host has a review pipeline (its scope fields always; <c>stepId</c> only while agent-triggered
    /// step reviews are on). Composed from constants so a host with neither keeps the old bytes.
    /// </summary>
    private static string Schema(bool modelOverrides, bool reviewPipeline, bool stepReviews) =>
        SchemaHead
        + (modelOverrides ? OverrideFields : string.Empty)
        + (reviewPipeline
            ? ReviewScopeFields + (stepReviews ? ReviewStepField : string.Empty) + ReviewFieldsTail
            : string.Empty)
        + SchemaTail;

    private static string Describe(IReadOnlyList<AgentDefinition> kinds)
    {
        var builder = new StringBuilder(256);
        builder.Append("Delegate one scoped task to an async background sub-agent (fresh context; built-in kinds hold no `ask_user_question` or todo tools).\n")
            .Append("- Returns immediately; each child reports via `<background-result kind=\"subagent\">` (wakes you if turn ended). Advance non-overlapping work, end turn instead of polling, integrate after all ids report; control with `subagent` (`list`|`steer`|`follow_up`|`stop`).\n")
            .Append("- Reuse: auto-reuses an idle same-kind/provider/model/thinking child finished within 1h, most recently finished first (incl. evicted/prior-process; send delta `task` only). Check `subagent` `action: \"list\"` for continuable children; pass `resumeId` (agentId or report sessionID) to resume a specific child (even after 1h), or `fresh: true` for a new one.\n\nKinds:\n");
        foreach (var kind in kinds)
        {
            builder.Append("- ").Append(kind.Name).Append(": ").Append(kind.Description).Append('\n');
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>An argument that has to carry a string: absent is the required parameter left out, a non-string is a type fault.</summary>
    private static string RequiredString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            throw new ArgumentException(ToolArgumentError.RequiredArgument(Name, name));
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException(
                ToolArgumentError.WrongType(Name, name, ToolArgumentError.KindOf(value.ValueKind)));
        }

        return value.GetString()!;
    }

    /// <summary>The same read for an optional argument: absent or JSON null is "not given".</summary>
    private static string? StringArgument(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? RequiredString(root, name)
            : null;

    internal static string ThinkingName(ThinkingEffort effort) => effort switch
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
    private sealed record ReviewArguments(
        string? StepId,
        string? Base,
        string? To,
        string? Commit,
        bool Uncommitted,
        IReadOnlyList<string> Steps,
        string? Focus,
        IReadOnlyList<string> Paths)
    {
        public static ReviewArguments None { get; } = new(null, null, null, null, false, [], null, []);

        /// <summary>True when any scope selector is set - everything a step review cannot be combined with.</summary>
        public bool HasScopeSelection =>
            Base is not null || To is not null || Commit is not null || Uncommitted || Steps.Count > 0;

        /// <summary>The scope the caller named; nothing named is the branch plus working tree against the default branch.</summary>
        public ReviewScope ToScope() =>
            Steps.Count > 0 ? new ReviewScope.StepSet(Steps)
            : Commit is not null ? new ReviewScope.Commit(Commit)
            : Uncommitted ? new ReviewScope.Uncommitted()
            : Base is not null && To is not null ? new ReviewScope.CommitRange(Base, To)
            : new ReviewScope.Branch(Base);
    }
}
