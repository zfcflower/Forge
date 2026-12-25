using System.Globalization;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Automations;

/// <summary>What the session watch saw; carried in the run's detail as <c>kind\nsessionId\nminutes\ntitle</c>.</summary>
internal enum WatchKind
{
    Stalled,
    Approval,

    /// <summary>No agent event for a long time, but a tool call (a build, a long command) is still executing.</summary>
    ToolRunning,
}

internal sealed record WatchFinding(WatchKind Kind, string SessionId, int Minutes, string Title)
{
    public string Serialize() => string.Join(
        '\n',
        Kind.ToString(),
        SessionId,
        Minutes.ToString(CultureInfo.InvariantCulture),
        Title.Replace('\n', ' '));

    public static WatchFinding? Parse(string? detail)
    {
        if (detail?.Split('\n') is not { Length: >= 4 } parts ||
            !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes))
        {
            return null;
        }

        // The kind is read by name only: a run stored by another build, or any other text, names no finding of this one.
        WatchKind? kind = parts[0] switch
        {
            nameof(WatchKind.Stalled) => WatchKind.Stalled,
            nameof(WatchKind.ToolRunning) => WatchKind.ToolRunning,
            nameof(WatchKind.Approval) => WatchKind.Approval,
            _ => null,
        };
        return kind is { } found ? new WatchFinding(found, parts[1], minutes, parts[3]) : null;
    }
}

/// <summary>
/// <see cref="BuiltInAutomations.SessionWatch"/>: looks at the open root sessions once a minute and records a run (with a
/// notification) when a turn has made no progress for <see cref="StallAfter"/> (<see cref="ToolStallAfter"/> while a tool call
/// is executing: a long build is silent, not stuck) or an approval card has waited <see cref="ApprovalAfter"/>. It never acts
/// on a session. A finished turn is not its business: the shell's own turn-done announcement tells the user, once, when the
/// session's whole work is over (see <see cref="Notifications.TurnDoneNotifier"/>).
/// </summary>
internal sealed class SessionWatch(
    IAutomationEngine engine,
    IAutomationHost host,
    Func<IReadOnlyList<(string SessionId, DateTimeOffset CreatedAt)>> approvals,
    Func<bool> enabled,
    TimeProvider time)
{
    public static readonly TimeSpan StallAfter = TimeSpan.FromMinutes(15);

    public static readonly TimeSpan ApprovalAfter = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan ToolStallAfter = TimeSpan.FromMinutes(60);

    /// <summary>One look; runs on the UI thread (the host's sessions are UI objects). Returns the findings it started.</summary>
    public IReadOnlyList<WatchFinding> Check()
    {
        if (!enabled())
        {
            return [];
        }

        var now = time.GetUtcNow();
        var found = new List<(WatchFinding Finding, string Occurrence)>();
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var session in host.OpenSessions)
        {
            titles[session.SessionId] = session.Title;
            if (!session.IsRunning || session.IsAutomationClosed)
            {
                continue;
            }

            var quiet = now - session.LastActivityAt;
            var tool = session.IsToolRunning;
            if (quiet >= (tool ? ToolStallAfter : StallAfter))
            {
                found.Add((
                    new WatchFinding(tool ? WatchKind.ToolRunning : WatchKind.Stalled, session.SessionId, (int)quiet.TotalMinutes, session.Title),
                    (tool ? "watch:tool:" : "watch:stall:") + session.SessionId + ":" + session.LastActivityAt.UtcTicks.ToString(CultureInfo.InvariantCulture)));
            }
        }

        foreach (var (sessionId, createdAt) in approvals())
        {
            var waited = now - createdAt;
            if (waited >= ApprovalAfter)
            {
                found.Add((
                    new WatchFinding(WatchKind.Approval, sessionId, (int)waited.TotalMinutes, titles.GetValueOrDefault(sessionId, string.Empty)),
                    "watch:approval:" + sessionId + ":" + createdAt.UtcTicks.ToString(CultureInfo.InvariantCulture)));
            }
        }

        foreach (var (finding, occurrence) in found)
        {
            Start(finding, occurrence);
        }

        return found.ConvertAll(static entry => entry.Finding);
    }

    private void Start(WatchFinding finding, string occurrence) =>
        _ = StartAsync(finding, occurrence);

    private async Task StartAsync(WatchFinding finding, string occurrence)
    {
        try
        {
            await engine.StartAsync(
                    new AutomationRunRequest(BuiltInAutomations.SessionWatch, AutomationTriggerSource.Event)
                    {
                        Occurrence = occurrence,
                        TargetSessionId = finding.SessionId,
                        Detail = finding.Serialize(),
                    },
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Automation.ZLogWarning($"session watch start failed: {exception.Message}");
        }
    }
}

/// <summary>Turns one watch finding into its notification; the run itself is the history entry.</summary>
internal sealed class SessionWatchRunner(INotifications? notifications) : IAutomationRunner
{
    public Task<AutomationRunOutcome> RunAsync(IAutomationRunContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (WatchFinding.Parse(context.Run.Detail) is not { } finding)
        {
            return Task.FromResult(AutomationRunOutcome.Skipped(string.Empty));
        }

        var minutes = finding.Minutes.ToString(CultureInfo.InvariantCulture);
        // Every kind the parser can name is a warning; the last arm is the approval card's wait, the only kind left.
        var (title, body) = finding.Kind switch
        {
            WatchKind.Stalled => (AutomationStrings.AutomationsWatchStalledTitleText(), AutomationStrings.AutomationsWatchStalledBodyText(finding.Title, minutes)),
            WatchKind.ToolRunning => (AutomationStrings.AutomationsWatchToolTitleText(), AutomationStrings.AutomationsWatchToolBodyText(finding.Title, minutes)),
            _ => (AutomationStrings.AutomationsWatchApprovalTitleText(), AutomationStrings.AutomationsWatchApprovalBodyText(finding.Title, minutes)),
        };
        notifications.Notify(NotificationLevel.Warning, title, body, "watch:" + finding.Kind + ":" + finding.SessionId);
        return Task.FromResult(AutomationRunOutcome.Completed());
    }
}
