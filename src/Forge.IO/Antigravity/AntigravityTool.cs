using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.IO.Tools;

namespace Forge.IO.Antigravity;

/// <summary>
/// What the settings page chose as the delegation's default: a model value (or combined id) and a thinking level, both null
/// to let the agent use what it reports as current. Read on every call, so a change reaches the next delegation without
/// rebuilding the host.
/// </summary>
public sealed record AntigravityDefaults(string? Model, string? Thinking);

/// <summary>
/// Hands one self-contained task to the Antigravity agent (the official <c>agy</c> runtime, over ACP) and answers with its
/// report.
/// <para>
/// This is a delegation, not a model provider: Antigravity runs its own loop, its own tools and its own prompt, so Forge's
/// spec tools, review pipeline and compaction do not reach inside it. What Forge keeps is the boundary — every action the
/// agent wants to take is judged by the same approval policy a <c>shell</c> or <c>write</c> call is, and a denial is reported
/// in the result's footnote. The tool's own arguments are a task, not paths, so the call itself never asks; the scope it
/// declares is therefore the workspace, and the real boundary is decided per action inside the channel.
/// </para>
/// <para>
/// It is offered only when <c>agy</c> is installed (<see cref="AntigravityInstallation"/>), to the root agent only: a built-in
/// sub-agent kind's tool whitelist does not name it, so a delegate cannot delegate again.
/// </para>
/// </summary>
public sealed class AntigravityTool : ToolBase, IToolCallScope
{
    public const string Name = ExternalAgentToolNames.Antigravity;

    private const string Description =
        """
        Delegate one self-contained task to the Antigravity agent (Google Antigravity subscription, run by the official `agy` CLI over ACP) and return its report. It works in this workspace with its own tools and loop, and cannot see this conversation: put the goal, the exact scope and how to check the result into `task`.

        Use it when the user asks to run work on Antigravity or its models (Gemini 4, Orchestrator, Claude Opus/Sonnet 5.5), or to spend that subscription instead of this session's provider. It is not a sub-agent of Forge: its edits land in the workspace and are recorded as this turn's changed files, but its own review and compaction do not exist.

        Actions that leave the workspace stop at this session's approval policy (a card, or a denial when nobody is there to answer); actions inside it run unattended. Denials are counted in the result footnote. Omit `model` to use the user's default; a model may be a base id (gemini-4-carbon, claude-opus-5-5) or one that carries a thinking level (gemini-4-carbon-high). The task may take minutes: it is cancelled with the turn, and its process tree is stopped with it.
        """;

    private const string Schema =
        """
        {"type":"object","properties":{"task":{"type":"string","description":"Self-contained instructions: the goal, the exact scope, and how to verify the result."},"model":{"type":"string","description":"Antigravity model id: a base id (gemini-4-carbon, claude-opus-5-5) or one that carries a thinking level (gemini-4-carbon-high). Omit for the user's default."},"thinking":{"type":"string","enum":["low","medium","high","xhigh"],"description":"Thinking level, for models that offer one; overrides the level a combined model id carries."},"fresh":{"type":"boolean","description":"Start a new Antigravity conversation instead of continuing this session's."}},"required":["task"],"additionalProperties":false}
        """;

    private readonly AntigravityChannel channel;
    private readonly IApprovalPolicy policy;
    private readonly IApprovalHandler? approvals;
    private readonly Func<AntigravityDefaults>? defaults;

    public AntigravityTool(
        AntigravityChannel channel,
        IApprovalPolicy policy,
        IApprovalHandler? approvals,
        Func<AntigravityDefaults>? defaults)
        : base(Name, Description, Schema, ToolSideEffect.Execute)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(policy);
        this.channel = channel;
        this.policy = policy;
        this.approvals = approvals;
        this.defaults = defaults;
    }

    /// <summary>The tool's arguments are a task, not paths: the boundary is enforced per action the agent asks about.</summary>
    public ToolCallScope ScopeOf(ToolCall call, string workingDirectory) => ToolCallScope.InsideWorkspace;

    protected override async ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
    {
        var task = ToolJson.RequiredString(arguments, "task");
        var model = ToolJson.OptionalString(arguments, "model");
        var thinking = ToolJson.OptionalString(arguments, "thinking");
        var fresh = ToolJson.OptionalBool(arguments, "fresh", false);
        if (defaults?.Invoke() is { } chosen)
        {
            model ??= chosen.Model;
            thinking ??= chosen.Thinking;
        }

        var progress = new ProgressTail(context.Progress);
        try
        {
            var result = await channel.RunAsync(
                    new AntigravityRunRequest(task, model, thinking, fresh),
                    ApproveAsync,
                    progress.Report,
                    ct)
                .ConfigureAwait(false);
            return new ToolResult(Format(result));
        }
        catch (AntigravityRefusalException exception)
        {
            return new ToolResult($"{Name}: {exception.Message}", IsError: true);
        }
        catch (TimeoutException exception)
        {
            return new ToolResult($"{Name}: {exception.Message}", IsError: true);
        }
        catch (AcpJsonRpcException exception)
        {
            var message = $"{Name}: the Antigravity agent answered {exception.Code}: {exception.Message}";
            return new ToolResult(await ExplainAsync(message, ct).ConfigureAwait(false), IsError: true);
        }
        catch (AcpConnectionClosedException exception)
        {
            return new ToolResult($"{Name} failed: {exception.Message}", IsError: true);
        }
        catch (AcpProtocolException exception)
        {
            return new ToolResult($"{Name} failed: {exception.Message}", IsError: true);
        }

        ValueTask<bool> ApproveAsync(AntigravityPermissionRequest permission, CancellationToken token) =>
            DecideAsync(
                policy,
                approvals,
                new ApprovalRequest(Name, permission.ArgsJson, permission.SideEffect, context.WorkingDirectory, permission.Scope),
                token);
    }

    private static async ValueTask<bool> DecideAsync(
        IApprovalPolicy policy,
        IApprovalHandler? handler,
        ApprovalRequest request,
        CancellationToken cancellationToken)
    {
        var mode = policy.Evaluate(request);
        if (mode == ApprovalMode.Allow)
        {
            return true;
        }

        if (mode == ApprovalMode.Deny || handler is null)
        {
            return false;
        }

        return await handler.RequestAsync(request, cancellationToken).ConfigureAwait(false) == ApprovalDecision.Allow;
    }

    private static string Format(AntigravityRunResult result)
    {
        var builder = new StringBuilder(result.Text.Length + 160);
        builder.Append(result.Text.Length > 0 ? result.Text : "(the Antigravity agent returned no text)");
        builder.Append('\n').Append('\n');
        builder.Append("[antigravity: ").Append(result.Model);
        if (result.Thinking is { Length: > 0 } thinking)
        {
            builder.Append(' ').Append(thinking);
        }

        builder.Append(" · ").Append(result.StopReason);
        builder.Append(" · ")
            .Append(AntigravityInstallation.Tokens(result.Usage.InputTokens))
            .Append(" in / ")
            .Append(AntigravityInstallation.Tokens(result.Usage.OutputTokens))
            .Append(" out");
        if (result.Usage.CachedReadTokens > 0)
        {
            builder.Append(" (").Append(AntigravityInstallation.Tokens(result.Usage.CachedReadTokens)).Append(" cached)");
        }

        builder.Append(" · ").Append(result.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)).Append('s');
        if (result.Denied > 0)
        {
            builder.Append(" · ").Append(result.Denied.ToString(CultureInfo.InvariantCulture)).Append(" denied");
        }

        builder.Append(']');
        return builder.ToString();
    }

    /// <summary>
    /// A failure that reads like a spent subscription says which window is spent: <c>agy usage</c> is the only place that is
    /// visible, and a user who sees "quota" without the reset time has to go find it themselves.
    /// </summary>
    private async ValueTask<string> ExplainAsync(string message, CancellationToken cancellationToken)
    {
        if (!LooksLikeQuota(message))
        {
            return message;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var quota = await channel.ReadQuotaNowAsync(timeout.Token).ConfigureAwait(false);
        var summary = AntigravityUsage.Summarize(quota);
        return summary is null ? message : message + Environment.NewLine + summary;
    }

    private static bool LooksLikeQuota(string message) =>
        message.Contains("quota", StringComparison.OrdinalIgnoreCase)
        || message.Contains("credit", StringComparison.OrdinalIgnoreCase)
        || message.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
        || message.Contains("429", StringComparison.Ordinal)
        || message.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase);

    /// <summary>Deduplicates and bounds what a long run reports to the tool card, so one card is not repainted per chunk.</summary>
    private sealed class ProgressTail(Action<string>? report)
    {
        private string? last;

        public void Report(string tail)
        {
            if (report is null || string.Equals(tail, last, StringComparison.Ordinal))
            {
                return;
            }

            last = tail;
            report(tail);
        }
    }
}
