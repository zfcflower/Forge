using System.Globalization;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.Core.Prompts.Templates;
using Forge.Core.Providers;

namespace Forge.App.Automations;

/// <summary>What a quota-resume run remembers across restarts (automation state, one line per field).</summary>
internal sealed record QuotaNote(string? ProviderId, string Model, DateTimeOffset? ResetAt, DateTimeOffset At, string Title, string Message)
{
    /// <summary>
    /// False when the failure is a spent balance rather than a window: a run that resumes after a restart must not fall back
    /// to probing for something only the user's next step can change. Older notes (six lines) read as true.
    /// </summary>
    public bool RecoversByWaiting { get; init; } = true;

    /// <summary>The latest quota failure of one session, written by every failure (also while a run is already active).</summary>
    public const string LatestPrefix = "quota.latest:";

    /// <summary>The model a run waits for, keyed by the run's occurrence.</summary>
    public const string RunPrefix = "quota.run:";

    public string Serialize() => string.Join(
        '\n',
        ProviderId ?? string.Empty,
        Model,
        ResetAt?.UtcTicks.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
        At.UtcTicks.ToString(CultureInfo.InvariantCulture),
        Flatten(Title),
        Flatten(Message),
        RecoversByWaiting ? "1" : "0");

    public static QuotaNote? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var parts = text.Split('\n');
        if (parts.Length < 6 ||
            !long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var at))
        {
            return null;
        }

        DateTimeOffset? reset = long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks)
            ? new DateTimeOffset(ticks, TimeSpan.Zero)
            : null;
        return new QuotaNote(
            parts[0].Length == 0 ? null : parts[0],
            parts[1],
            reset,
            new DateTimeOffset(at, TimeSpan.Zero),
            parts[4],
            parts[5])
        {
            RecoversByWaiting = parts.Length < 7 || parts[6] != "0",
        };
    }

    public ModelSettings Settings => new(Model, ProviderId: ProviderId);

    private static string Flatten(string text) => text.Replace('\n', ' ').Replace('\r', ' ');
}

/// <summary>
/// <see cref="BuiltInAutomations.QuotaResume"/>: waits for the exhausted quota to come back (the provider's reset time plus
/// jitter, or periodic probes when it gave none), then sends "continue" to the session through the mailbox. A turn that hits
/// the quota again puts the run back to waiting, up to <see cref="MaxRounds"/> rounds.
/// <para>
/// The spacing of two resumes of one provider is not kept here any more: it is
/// <see cref="ProviderRateLimiter.ReserveAutomationSlot"/>, so an automatic turn and a user turn of the same provider draw on
/// one budget instead of two unrelated ones (wave W15).
/// </para>
/// </summary>
internal sealed class QuotaResumeRunner(
    ISessionMailbox mailbox,
    IAutomationRunStore state,
    IProviderQuotaProbe probe,
    QuotaProbeSchedule schedule,
    ProviderRateLimiter rateLimits,
    INotifications? notifications,
    TimeProvider time,
    Func<double>? random = null,
    Func<bool>? shuttingDown = null,
    ISessionStore? sessions = null,
    Prompts.PromptTemplateService? templates = null) : IAutomationRunner
{
    public const int MaxRounds = 5;

    /// <summary>Upper bound of the random delay added to a provider's reset time.</summary>
    public static readonly TimeSpan MaxJitter = TimeSpan.FromSeconds(60);

    private readonly Func<double> random = random ?? Random.Shared.NextDouble;

    // Null = every cancellation counts as a shutdown (the note is kept); the service tells a user cancel apart.
    private readonly Func<bool> shuttingDown = shuttingDown ?? (static () => true);

    /// <summary>The reset time a run waits for: the provider's, plus up to <see cref="MaxJitter"/>; null = probe.</summary>
    public DateTimeOffset? ResumeAtFor(DateTimeOffset? resetAt) =>
        resetAt is { } at ? at + TimeSpan.FromSeconds(MaxJitter.TotalSeconds * Math.Clamp(random(), 0, 1)) : null;

    public async Task<AutomationRunOutcome> RunAsync(IAutomationRunContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var sessionId = context.Run.TargetSessionId;
        var note = QuotaNote.Parse(await state.GetStateAsync(QuotaNote.RunPrefix + context.Run.Occurrence, ct).ConfigureAwait(false));
        if (sessionId is null || note is null)
        {
            return AutomationRunOutcome.Failed(AutomationStrings.AutomationsRunNoTarget);
        }

        if (!note.RecoversByWaiting)
        {
            // Written by a build that already knew waiting cannot help (or by this one before a restart): reporting beats probing.
            return AutomationRunOutcome.Failed(AutomationStrings.AutomationsQuotaNeedsAction(note.Message));
        }

        try
        {
            for (var round = 1; ; round++)
            {
                await WaitForQuotaAsync(context.Run.ResumeAt, note, ct).ConfigureAwait(false);
                var gap = rateLimits.ReserveAutomationSlot(QuotaProbeSchedule.KeyFor(note.ProviderId));
                if (gap > TimeSpan.Zero)
                {
                    await Task.Delay(gap, time, ct).ConfigureAwait(false);
                }

                await context.UpdateAsync(run => run with { Status = AutomationRunStatus.Running, ResumeAt = null }, ct)
                    .ConfigureAwait(false);
                var progress = new WaitingProgress(context);
                var prompts = await AutomationPrompts.ResolveAsync(templates, sessions, sessionId, ct).ConfigureAwait(false);
                var result = await mailbox.DeliverAsync(
                        new MailboxMessage(
                            sessionId,
                            prompts.Slot(Prompts.AppPromptSlotIds.QuotaContinue),
                            context.Run.Id,
                            AutomationStrings.DisplayName(BuiltInAutomations.QuotaResume, context.Run.AutomationName)),
                        progress,
                        ct)
                    .ConfigureAwait(false);
                await progress.DrainAsync().ConfigureAwait(false);
                switch (result.Status)
                {
                    case MailboxStatus.Completed:
                        notifications.Notify(
                            NotificationLevel.Success,
                            AutomationStrings.AutomationsQuotaResumedTitleText(),
                            AutomationStrings.AutomationsQuotaResumedBodyText(note.Title),
                            "quota-resumed:" + sessionId);
                        return AutomationRunOutcome.Completed();
                    case MailboxStatus.Withdrawn:
                    case MailboxStatus.Cancelled:
                        return AutomationRunOutcome.Cancelled(result.Reason ?? string.Empty);
                }

                // The turn failed: the session reports a spent quota with the result (its own failure, not one read from
                // shared state), so the run waits once more; any other failure ends it.
                if (result.Quota is not { } spent)
                {
                    return AutomationRunOutcome.Failed(result.Reason ?? string.Empty);
                }

                var latest = new QuotaNote(spent.ProviderId, spent.Model, spent.ResetAt, time.GetUtcNow(), note.Title, spent.Message)
                {
                    RecoversByWaiting = spent.RecoversByWaiting,
                };
                if (!latest.RecoversByWaiting)
                {
                    // The window came back but the balance did not: nothing this run can wait for, so it ends with the reason.
                    return AutomationRunOutcome.Failed(AutomationStrings.AutomationsQuotaNeedsAction(latest.Message));
                }

                if (round >= MaxRounds)
                {
                    return AutomationRunOutcome.Failed(AutomationStrings.AutomationsQuotaAgain(latest.Message));
                }

                note = latest with { Title = note.Title };
                await state.SetStateAsync(QuotaNote.RunPrefix + context.Run.Occurrence, note.Serialize(), ct).ConfigureAwait(false);
                var resumeAt = ResumeAtFor(latest.ResetAt);
                await context.UpdateAsync(
                        run => run with { Status = AutomationRunStatus.WaitingQuota, ResumeAt = resumeAt, Message = AutomationStrings.AutomationsQuotaAgain(latest.Message) },
                        ct)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            // The note stays only when the app is shutting down (the run resumes on the next start); a run that ended or was
            // cancelled by the user (banner, a user turn) never comes back, so its note goes with it.
            if (!ct.IsCancellationRequested || !this.shuttingDown())
            {
                await state.SetStateAsync(QuotaNote.RunPrefix + context.Run.Occurrence, null, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private async Task WaitForQuotaAsync(DateTimeOffset? resumeAt, QuotaNote note, CancellationToken ct)
    {
        if (resumeAt is { } at)
        {
            var wait = at - time.GetUtcNow();
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, time, ct).ConfigureAwait(false);
            }

            return;
        }

        await schedule.WaitUntilAvailableAsync(QuotaProbeSchedule.KeyFor(note.ProviderId), note.Settings, probe, ct)
            .ConfigureAwait(false);
    }
}

/// <summary>Resolves the prompt template snapshot an automation sends from: the target session's workspace, else the compiled-in texts.</summary>
internal static class AutomationPrompts
{
    private static readonly Lazy<PromptTemplateSet> BuiltIn = new(() => PromptTemplateSet.BuiltIn(Prompts.AppPromptTexts.Registry));

    public static async Task<PromptTemplateSet> ResolveAsync(
        Prompts.PromptTemplateService? templates,
        ISessionStore? sessions,
        string sessionId,
        CancellationToken ct)
    {
        if (templates is null)
        {
            return BuiltIn.Value;
        }

        string? workspace = null;
        if (sessions is not null)
        {
            workspace = (await sessions.GetSessionAsync(sessionId, ct).ConfigureAwait(false))?.WorkspacePath;
        }

        return await Task.Run(() => templates.Resolve(workspace), ct).ConfigureAwait(false);
    }
}
