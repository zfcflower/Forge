using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// How long a toast stays: an error has no stay at all — it is dismissed with the × on
/// its card — while the three quiet levels still time out. The clock is the test's, so "eight seconds went by" is an exact
/// statement and nothing sleeps.
/// </summary>
[Collection("forge-app-ui")]
public sealed class NotificationCenterTests
{
    [Fact]
    public async Task An_error_toast_stays_until_its_own_cross_closes_it()
    {
        var clock = new FakeClock();
        using var center = NewCenter(clock);

        await center.NotifyAsync(NotificationLevel.Error, LocText.Literal("Git"), LocText.Literal("fatal: no credentials"), key: null, ct: TestContext.Current.CancellationToken).ConfigureAwait(true);

        var item = Assert.Single(center.Items);
        Assert.True(item.IsSticky);

        // An hour is every stay the old table had, many times over; an error must still be there for the user to read.
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Same(item, Assert.Single(center.Items));
        Assert.False(item.IsLeaving);

        // The × is the only thing that ends it: the card leaves on the spot and is dropped once its fade is over.
        item.DismissCommand.Execute(null);
        Assert.True(item.IsLeaving);
        clock.Advance(NotificationCenter.ExitDelay);
        Assert.Empty(center.Items);
    }

    [Fact]
    public async Task An_info_toast_leaves_on_its_own()
    {
        var clock = new FakeClock();
        using var center = NewCenter(clock);

        await center.NotifyAsync(NotificationLevel.Info, LocText.Literal("Done"), LocText.Literal("4 files"), key: null, ct: TestContext.Current.CancellationToken).ConfigureAwait(true);
        var item = Assert.Single(center.Items);
        Assert.False(item.IsSticky);

        clock.Advance(NotificationCenter.InfoDuration);
        Assert.True(item.IsLeaving);

        clock.Advance(NotificationCenter.ExitDelay);
        Assert.Empty(center.Items);
    }

    [Fact]
    public async Task A_repeated_error_is_one_sticky_toast_that_counts_the_repeats()
    {
        var clock = new FakeClock();
        using var center = NewCenter(clock);

        await center.NotifyAsync(NotificationLevel.Error, LocText.Literal("Git"), LocText.Literal("fatal"), "git-op:/w", action: null, ct: TestContext.Current.CancellationToken).ConfigureAwait(true);
        clock.Advance(TimeSpan.FromMinutes(5));
        await center.NotifyAsync(NotificationLevel.Error, LocText.Literal("Git"), LocText.Literal("fatal"), "git-op:/w", action: null, ct: TestContext.Current.CancellationToken).ConfigureAwait(true);

        var item = Assert.Single(center.Items);
        Assert.Equal(2, item.Count);
        Assert.False(item.IsLeaving);
    }

    [Fact]
    public async Task A_toast_with_an_action_stays_eight_seconds_and_the_action_runs_once()
    {
        var clock = new FakeClock();
        using var center = NewCenter(clock);
        var ran = 0;

        await center.NotifyAsync(
                NotificationLevel.Success,
                LocText.Literal("Reverted"),
                LocText.Literal("src/a.cs"),
                key: null,
                action: new NotificationAction(LocText.Literal("Undo"), () => ran++),
                ct: TestContext.Current.CancellationToken)
            .ConfigureAwait(true);

        var item = Assert.Single(center.Items);
        Assert.True(item.HasAction);
        Assert.True(item.IsInteractive);
        Assert.Equal("Undo", item.ActionLabel);

        // The decision window is longer than the level's own stay, and the toast still goes away on its own.
        clock.Advance(NotificationCenter.ActionDuration - TimeSpan.FromMilliseconds(1));
        Assert.False(item.IsLeaving);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(item.IsLeaving);

        // Pressing it runs the action once and closes the toast with it.
        item.ActionCommand.Execute(null);
        Assert.Equal(1, ran);
        Assert.True(item.IsLeaving);
    }

    [Fact]
    public Task A_toast_with_an_action_draws_its_button() => SharedUi.RunAsync(async () =>
    {
        using var center = NewCenter(new FakeClock());
        await center.NotifyAsync(
                NotificationLevel.Success,
                LocText.Literal("Reverted"),
                LocText.Literal("src/a.cs"),
                key: null,
                action: new NotificationAction(LocText.Literal("Undo"), static () => { }),
                ct: TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        Dispatcher.UIThread.RunJobs();

        // The overlay is the shell's: it resolves the center the composition root created, and draws one card per toast.
        var window = new Window { Width = 400, Height = 300, Content = new NotificationOverlay() };
        window.Show();
        SharedUi.Settle(window);

        var action = window.GetVisualDescendants()
            .OfType<Button>()
            .Single(button => AutomationProperties.GetAutomationId(button) == "notification-action");
        Assert.True(action.IsVisible);
        Assert.Equal("Undo", action.Content as string);
        Assert.True(action.IsEffectivelyEnabled);
        window.Close();
    });

    [Fact]
    public void An_error_level_has_no_stay()
    {
        Assert.Null(NotificationCenter.StayOf(NotificationLevel.Error, hasAction: false));
        Assert.Equal(NotificationCenter.InfoDuration, NotificationCenter.StayOf(NotificationLevel.Info, hasAction: false));
        Assert.Equal(NotificationCenter.SuccessDuration, NotificationCenter.StayOf(NotificationLevel.Success, hasAction: false));
        Assert.Equal(NotificationCenter.WarningDuration, NotificationCenter.StayOf(NotificationLevel.Warning, hasAction: false));

        // A toast that offers a button outlives its level: what it asks for is a decision, not a glance. An error keeps its
        // own rule - it waits for the user however it is dressed, an action on it only adds a button to that wait.
        Assert.Equal(NotificationCenter.ActionDuration, NotificationCenter.StayOf(NotificationLevel.Success, hasAction: true));
        Assert.Null(NotificationCenter.StayOf(NotificationLevel.Error, hasAction: true));
    }

    [Fact]
    public async Task A_toast_in_the_window_plays_the_sound_only_when_the_notification_asked_for_it()
    {
        var clock = new FakeClock();
        var sound = new RecordingSound();
        using var center = NewCenter(clock, sound);

        await center.NotifyAsync(
                NotificationLevel.Success,
                LocText.Literal("Git"),
                LocText.Literal("committed"),
                key: "git-commit:repo",
                ct: TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        Assert.Equal(0, sound.Plays);

        // Asked for, in the window: one play.
        await center.NotifyAsync(
                NotificationLevel.Success,
                LocText.Literal("Turn done"),
                LocText.Literal("session"),
                key: "turn-done:s1",
                sound: true,
                ct: TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        Assert.Equal(1, sound.Plays);

        // A folded repeat only bumps the visible toast's count; it does not replay the sound.
        await center.NotifyAsync(
                NotificationLevel.Success,
                LocText.Literal("Turn done"),
                LocText.Literal("session"),
                key: "turn-done:s1",
                sound: true,
                ct: TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        Assert.Equal(1, sound.Plays);
    }

    [Fact]
    public async Task A_desktop_notification_plays_forges_sound_even_when_it_did_not_ask_for_it()
    {
        var clock = new FakeClock();
        var sound = new RecordingSound();
        using var center = NewCenter(clock, sound);
        center.IsBackground = true;

        // The platform's own toast is silent (see SystemNotifier), so Forge's sound is the alert of every desktop
        // notification: a question or an automation alert would otherwise reach the user with no sound at all.
        await center.NotifyAsync(
                NotificationLevel.Warning,
                LocText.Literal("Question"),
                LocText.Literal("which branch?"),
                key: "question:s1",
                ct: TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        Assert.Equal(1, sound.Plays);

        await center.NotifyAsync(
                NotificationLevel.Success,
                LocText.Literal("Turn done"),
                LocText.Literal("session"),
                key: "turn-done:s2",
                sound: true,
                ct: TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        Assert.Equal(2, sound.Plays);
    }

    [Fact]
    public async Task Notifications_switched_off_play_no_sound_in_the_window_or_on_the_desktop()
    {
        var sound = new RecordingSound();
        using var muted = new NotificationCenter(
            enabled: static () => false,
            notifier: new NoDesktopNotifications(),
            post: static action => action(),
            time: new FakeClock(),
            soundPlayer: sound);

        await muted.NotifyAsync(
                NotificationLevel.Success,
                LocText.Literal("Turn done"),
                LocText.Literal("session"),
                key: "turn-done:s3",
                sound: true,
                ct: TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        muted.IsBackground = true;
        await muted.NotifyAsync(
                NotificationLevel.Warning,
                LocText.Literal("Question"),
                LocText.Literal("which branch?"),
                key: "question:s4",
                ct: TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        Assert.Equal(0, sound.Plays);
    }

    private static NotificationCenter NewCenter(FakeClock clock, INotificationSound? sound = null) =>
        new(
            enabled: static () => true,
            notifier: new NoDesktopNotifications(),
            post: static action => action(),
            time: clock,
            soundPlayer: sound);

    private sealed class RecordingSound : INotificationSound
    {
        public int Plays { get; private set; }

        public void Play() => Plays++;
    }

    /// <summary>The toast list is read on the UI thread in the app; here the post runs inline, so this stands in for it.</summary>
    private sealed class NoDesktopNotifications : ISystemNotifier
    {
        public Task NotifyAsync(string title, string body, CancellationToken ct) => Task.CompletedTask;

        public Task<bool> TryNotifyAsync(string title, string body, CancellationToken ct) => Task.FromResult(false);
    }

    /// <summary>
    /// A clock the test moves: every timer the center creates is kept and fired when its due time is reached, in the order
    /// they were created. Advancing past a stay therefore ends that stay exactly, with no wall-clock wait.
    /// </summary>
    private sealed class FakeClock : TimeProvider
    {
        private readonly List<FakeTimer> timers = [];
        private DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        /// <summary>Moves time forward and fires everything that came due, including timers those callbacks created.</summary>
        public void Advance(TimeSpan by)
        {
            var target = now + by;
            while (true)
            {
                FakeTimer? next = null;
                foreach (var timer in timers)
                {
                    if (timer.DueAt is { } due && due <= target && (next?.DueAt is not { } soonest || due < soonest))
                    {
                        next = timer;
                    }
                }

                if (next is null)
                {
                    break;
                }

                now = next.DueAt!.Value;
                next.DueAt = null;
                next.Fire();
            }

            now = target;
        }

        private sealed class FakeTimer(FakeClock clock, TimerCallback callback, object? state) : ITimer
        {
            private bool disposed;

            public DateTimeOffset? DueAt { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (disposed)
                {
                    return false;
                }

                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : clock.now + dueTime;
                if (!clock.timers.Contains(this))
                {
                    clock.timers.Add(this);
                }

                return true;
            }

            public void Fire()
            {
                if (!disposed)
                {
                    callback(state);
                }
            }

            public void Dispose()
            {
                disposed = true;
                DueAt = null;
                clock.timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
