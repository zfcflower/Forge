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
/// <see cref="ReviewRunner"/> — the same pipeline <c>request_review</c> runs, with the task as the review's intent —
/// and never starts a bare read-only child whose text nobody would parse into a verdict, findings or a ledger entry.
/// A host without a review pipeline (<see cref="ReviewRunner"/> null) refuses the kind outright.
/// </para>
/// <para>
/// The optional <c>model</c>/<c>provider</c>/<c>thinking</c> arguments apply to this one spawn only. They are
/// resolved by the host's <see cref="AgentHostOptions.SpawnModels"/> callback (the app owns the model catalogue),
/// and they are absent from the tool's definition when that callback is missing, so a host without an app behind
/// it keeps the old bytes. Nothing here writes settings: a saved default is changed in the settings page, not by a
/// delegation.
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
        "spawn_agent cannot start a Reviewer on this host: it has no review pipeline, so the reviewer's text would never be parsed into a verdict and its findings would never be recorded. Use request_review where available, or spawn a Scout for read-only analysis instead.";

    private const string BaseSchemaJson =
        """{"type":"object","properties":{"kind":{"type":"string","description":"Agent kind to run, from the kinds listed in this tool's description."},"task":{"type":"string","description":"The complete, self-contained task for the sub-agent."},"resumeId":{"type":"string","description":"Id of a finished sub-agent of the same kind whose context should continue instead of starting fresh."}},"required":["kind","task"],"additionalProperties":false}""";

    private const string OverrideSchemaJson =
        """{"type":"object","properties":{"kind":{"type":"string","description":"Agent kind to run, from the kinds listed in this tool's description."},"task":{"type":"string","description":"The complete, self-contained task for the sub-agent."},"resumeId":{"type":"string","description":"Id of a finished sub-agent of the same kind whose context should continue instead of starting fresh."},"model":{"type":"string","description":"Model id for this spawn only, exactly as the models tool lists it. Omit to run on the agent's saved default; cannot be combined with resumeId."},"provider":{"type":"string","description":"Connected provider id or display name, to disambiguate a model more than one provider lists."},"thinking":{"type":"string","description":"Reasoning step for this spawn only (off, minimal, low, medium, high, xhigh, max); clamped down to one the model accepts."}},"required":["kind","task"],"additionalProperties":false}""";

    private const string OverrideHelp =
        "\n\nModel override (this spawn only; never changes saved defaults): pass 'model' (exact id from `models`), optional 'provider' to disambiguate, and optional 'thinking' (clamped to model-supported steps). Cannot be combined with `resumeId`.";

    private readonly SubAgentScheduler scheduler;
    private readonly AgentDefinition[] kinds;
    private readonly Func<SpawnModelRequest, SpawnModelChoice>? spawnModels;
    private readonly ReviewRunner? reviewRunner;

    public SpawnAgentTool(
        SubAgentScheduler scheduler,
        IEnumerable<AgentDefinition> kinds,
        Func<SpawnModelRequest, SpawnModelChoice>? spawnModels,
        ReviewRunner? reviewRunner)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(kinds);
        this.scheduler = scheduler;
        this.spawnModels = spawnModels;
        this.reviewRunner = reviewRunner;
        this.kinds = [.. kinds.OrderBy(static kind => kind.Name, StringComparer.Ordinal)];
        Definition = new ToolDefinition(
            Name,
            Describe(this.kinds) + (spawnModels is null ? string.Empty : OverrideHelp),
            spawnModels is null ? BaseSchemaJson : OverrideSchemaJson);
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
        string? model;
        string? provider;
        string? thinking;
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
            model = StringArgument(root, "model");
            provider = StringArgument(root, "provider");
            thinking = StringArgument(root, "thinking");
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return new ToolResult($"spawn_agent arguments are invalid: {exception.Message}", IsError: true);
        }

        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(task))
        {
            return new ToolResult("spawn_agent requires a non-empty 'kind' and 'task'.", IsError: true);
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
        // The pipeline starts its own reviewer (with the model its kind defines), so a resume or a model override has no
        // meaning here and is refused rather than silently dropped.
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
                    "spawn_agent cannot resume a Reviewer: the kind runs the review pipeline, which starts its own reviewer. Use request_review for a step review, or spawn a fresh Reviewer without 'resumeId'.",
                    IsError: true);
            }

            if (model is not null || provider is not null || thinking is not null)
            {
                return new ToolResult(
                    "spawn_agent cannot apply 'model', 'provider' or 'thinking' to a Reviewer: the kind runs the review pipeline, which starts its own reviewer with the model its agent definition defines. Drop the override, or use request_review.",
                    IsError: true);
            }

            var review = await reviewRunner
                .RunAsync(
                    ReviewRunner.BranchReview(context, scope.AgentId, scope.Sink, intent: task),
                    ct)
                .ConfigureAwait(false);
            return review.Status switch
            {
                ReviewRunStatus.Started => new ToolResult(reviewRunner.StartText(review, step: null)),
                ReviewRunStatus.NothingToReview => new ToolResult(review.Text),
                _ => new ToolResult(review.Text, IsError: true),
            };
        }

        ModelSettings? resolved = null;
        string? note = null;
        if (model is not null || provider is not null || thinking is not null)
        {
            if (spawnModels is null)
            {
                return new ToolResult("spawn_agent on this host cannot resolve a model override; drop 'model', 'provider' and 'thinking'.", IsError: true);
            }

            if (resumeId is not null)
            {
                return new ToolResult(
                    "spawn_agent cannot combine 'model', 'provider' or 'thinking' with 'resumeId': a resumed sub-agent keeps the model it started with. Start a new spawn instead.",
                    IsError: true);
            }

            // The kind's current settings are the baseline (a model-only override keeps its thinking, a thinking-only
            // override keeps its model). An unknown kind is left to the scheduler, whose message lists what exists.
            if (kinds.FirstOrDefault(agent => string.Equals(agent.Name, kind, StringComparison.OrdinalIgnoreCase)) is { } definition)
            {
                var choice = spawnModels(new SpawnModelRequest(
                    model,
                    provider,
                    thinking,
                    definition.Model,
                    context.Tools is { } tools && tools.TryGet("models", out _)));
                if (choice.Error is { } error)
                {
                    return new ToolResult(error, IsError: true);
                }

                if (choice.Settings is null)
                {
                    return new ToolResult("spawn_agent could not resolve the model override.", IsError: true);
                }

                resolved = choice.Settings;
                note = choice.Note;
            }
        }

        var outcome = await SpawnAsync(scope, kind, task, resumeId, context, resolved, ct).ConfigureAwait(false);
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
                ct: ct)
            .ConfigureAwait(false);
        if (started.Refusal is { } refusal)
        {
            return refusal;
        }

        return new SubAgentOutcome(
            started.AgentId,
            new StringBuilder(256)
                .Append("Started ").Append(kind).Append(" '").Append(started.AgentId).Append("' (session ")
                .Append(started.ChildSessionId).Append("). It is still running, so there is no report yet: it arrives later as a ")
                .Append("session-reply message in this conversation - at your next tool boundary, or in one more round if it lands ")
                .Append("just as your turn would end - and you can keep working on non-overlapping tasks meanwhile. ")
                .Append("If you spawned multiple sub-agents, each reports separately as it finishes — wait for all of them before integrating. ")
                .Append("While it runs you can redirect it with subagent_steer, queue more with subagent_followup, or end it with subagent_stop, ")
                .Append("using id '").Append(started.AgentId).Append("'.")
                .ToString(),
            IsError: false);
    }

    private static string Describe(IReadOnlyList<AgentDefinition> kinds)
    {
        var builder = new StringBuilder(256);
        builder.Append("Delegate one self-contained task to a background sub-agent (it sees none of your conversation, so include goal, files, constraints, and verification). ")
            .Append("Returns immediately on start (no report yet); each child reports back separately as a session-reply message when it finishes. ")
            .Append("While running, manage it with `subagent_steer`, `subagent_followup`, or `subagent_stop`. Parallel spawns run concurrently (depth is limited; ")
            .Append("never give concurrent Workers overlapping files, and leave shared full builds/tests to the parent after integrating). ")
            .Append("Idle same-kind sub-agents on the same files/topic continue automatically; pass `resumeId` to continue a specific finished one.\n\n")
            .Append("Only a root or user-driven session wakes when idle on a session-reply message (a model-spawned sub-agent that ends its turn finishes its own run). ")
            .Append("When multiple sub-agents run in parallel, wait until every spawned id has reported before integrating or finishing a step.\n\nKinds:\n");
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
}
