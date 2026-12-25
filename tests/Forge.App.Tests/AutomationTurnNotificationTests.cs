using Forge.Abstractions;
using Forge.App.Automations;
using Forge.App.Localization;
using Forge.App.Notifications;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// An automation's prompt runs as a turn of the session it targets, so the session's own turn-done announcement is what
/// tells the user the run got somewhere - once, and only after the session's whole work is over. The runner keeps its own
/// notification for what a turn cannot say: a reminder (no turn at all), a delivery that never started, a failure.
/// </summary>
public sealed class AutomationTurnNotificationTests
{
    [Fact]
    public async Task A_prompt_that_ran_announces_nothing_from_the_runner()
    {
        var notifications = new RecordingNotifications();
        var runner = Runner(notifications, new FakeMailbox(new MailboxResult(MailboxStatus.Completed)));

        var outcome = await runner.RunAsync(
            Context(new AutomationDefinition("daily", "Daily check") { Prompt = "check the build" }),
            TestContext.Current.CancellationToken);

        Assert.Equal(AutomationRunStatus.Completed, outcome.Status);
        Assert.Empty(notifications.Keys);
    }

    [Fact]
    public async Task A_reminder_and_a_delivery_that_never_started_still_notify()
    {
        var notifications = new RecordingNotifications();
        var runner = Runner(
            notifications,
            new FakeMailbox(new MailboxResult(MailboxStatus.Withdrawn, "the session is busy")));

        await runner.RunAsync(
            Context(new AutomationDefinition("ping", "Reminder") { Action = AutomationAction.Remind, Prompt = "stand up" }),
            TestContext.Current.CancellationToken);
        var outcome = await runner.RunAsync(
            Context(new AutomationDefinition("daily", "Daily check") { Prompt = "check the build" }),
            TestContext.Current.CancellationToken);

        // Nothing ran in either case, so nothing else could have told the user: both keep their own line.
        Assert.Equal(AutomationRunStatus.Cancelled, outcome.Status);
        Assert.Equal(["automation-remind:ping", "automation-failed:run"], notifications.Keys);
    }

    private static PromptRunner Runner(INotifications notifications, ISessionMailbox mailbox) =>
        new(
            new FakeSessions(),
            mailbox,
            new FakeLauncher(),
            new FakeHost(),
            new InlineUi(),
            notifications,
            static () => new ModelSettings("test-model"),
            TimeProvider.System);

    private static RunContext Context(AutomationDefinition definition) => new(definition);

    /// <summary>Records the identity each notification was raised under; the texts are not what these cases are about.</summary>
    private sealed class RecordingNotifications : INotifications
    {
        public List<string> Keys { get; } = [];

        public Task NotifyAsync(
            NotificationLevel level,
            LocText title,
            LocText body,
            string? key = null,
            NotificationAction? action = null,
            bool sound = false,
            CancellationToken ct = default)
        {
            Keys.Add(key ?? string.Empty);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeMailbox(MailboxResult result) : ISessionMailbox
    {
        public bool IsIdle(string sessionId) => true;

        public Task<MailboxResult> DeliverAsync(MailboxMessage message, IProgress<bool>? waiting, CancellationToken ct) =>
            Task.FromResult(result);
    }

    private sealed class FakeSessions : IAutomationSessions
    {
        public Task<SessionInfo?> CreateScratchAsync(string title, AutomationDefinition definition, string runId, CancellationToken ct) =>
            Task.FromResult<SessionInfo?>(new SessionInfo("session-1", "workspace", title, DateTimeOffset.UnixEpoch));

        public Task<SessionInfo?> GetOrCreateForkAsync(string projectId, AutomationDefinition definition, string runId, CancellationToken ct) =>
            throw new InvalidOperationException("a scratch run never opens a branch session");

        public Task<SessionInfo?> GetAsync(string sessionId, CancellationToken ct) =>
            throw new InvalidOperationException("a scratch run never looks a session up");
    }

    private sealed class FakeLauncher : IChildAgentLauncher
    {
        public Task<ChildAgentResult> LaunchAsync(ChildAgentRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("a prompt run never launches a child");
    }

    private sealed class FakeHost : IAutomationHost
    {
        public IReadOnlyList<IAutomationSession> OpenSessions => [];

        public IAutomationSession? FindOpen(string sessionId) => null;

        public Task<IAutomationSession?> OpenAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult<IAutomationSession?>(new FakeSession(sessionId));

        public Task RefreshTreesAsync() => Task.CompletedTask;

        public Task OnSessionsArchivedAsync(IReadOnlyList<string> sessionIds) => Task.CompletedTask;
    }

    /// <summary>The live session a run's turn lands in; the delivery itself is the mailbox's, so only its identity is asked.</summary>
    private sealed class FakeSession(string sessionId) : IAutomationSession
    {
        public string SessionId { get; } = sessionId;

        public string Title => SessionId;

        public bool IsRunning => false;

        public DateTimeOffset LastActivityAt => DateTimeOffset.UnixEpoch;

        public bool IsToolRunning => false;

        public bool IsAutomationIdle => true;

        public bool IsAutomationClosed => false;

        public Task<MailboxResult> RunAutomationTurnAsync(string text, LocText origin, AgentDefinition? agent) =>
            throw new InvalidOperationException("the run delivers through the mailbox, never the session directly");

        public Task<ChildAgentResult> LaunchChildAsync(string kind, string task, CancellationToken ct) =>
            throw new InvalidOperationException("a prompt run never launches a child");
    }

    private sealed class InlineUi : IUiThread
    {
        public Task<T> InvokeAsync<T>(Func<Task<T>> work) => work();

        public void Post(Action action) => action();
    }

    /// <summary>The run the runner reports through its outcome; nothing here updates it mid-run.</summary>
    private sealed class RunContext(AutomationDefinition definition) : IAutomationRunContext
    {
        public AutomationRun Run { get; } = new(
            "run",
            definition.Id,
            definition.Name,
            AutomationTriggerSource.Schedule,
            "once",
            AutomationRunStatus.Running,
            DateTimeOffset.UnixEpoch);

        public AutomationDefinition Definition { get; } = definition;

        public bool IsResumed => false;

        public Task UpdateAsync(Func<AutomationRun, AutomationRun> change, CancellationToken ct) => Task.CompletedTask;
    }
}
