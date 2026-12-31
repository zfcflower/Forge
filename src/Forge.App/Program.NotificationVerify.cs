using System.Text;
using Forge.App.Backend;
using Forge.App.Localization;

namespace Forge.App;

internal static partial class Program
{
    private static async Task<bool> RunNotificationCenterSelfCheckAsync(StringBuilder sb)
    {
        var clock = new NotificationFakeClock();
        var notifier = new NotificationFakeNotifier();
        var sound = new NotificationFakeSound();
        using var center = new ForgeNotificationCenter(
            notifier,
            sound,
            clock,
            settingsPath: null,
            enabledProvider: static () => true);
        center.AttachUi(new object(), static () => { });
        center.SetForegroundOverride(true);
        var buffer = new ForgeNotificationView[ForgeNotificationCenter.MaxItems];

        center.Notify(ForgeNotificationLevel.Info, LocText.Literal("Info"), LocText.Literal("body"), "info");
        var info = CopyOne(center, buffer);
        clock.Advance(ForgeNotificationCenter.InfoDuration - TimeSpan.FromMilliseconds(1));
        var infoEarly = CopyOne(center, buffer);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var infoLeaving = CopyOne(center, buffer);
        clock.Advance(ForgeNotificationCenter.ExitDelay);
        var infoGone = center.CopyUiItems(buffer) == 0;
        var infoTiming = info.Key == "info" &&
                         !info.IsLeaving &&
                         !infoEarly.IsLeaving &&
                         infoLeaving.IsLeaving &&
                         infoGone;

        center.Notify(ForgeNotificationLevel.Error, LocText.Literal("Error"), LocText.Literal("fatal"), "error");
        clock.Advance(TimeSpan.FromHours(1));
        var errorSticky = CopyOne(center, buffer);
        var errorOk = errorSticky.Key == "error" && errorSticky.IsSticky && !errorSticky.IsLeaving;
        var dismissed = center.Dismiss("error");
        var errorLeaving = CopyOne(center, buffer);
        clock.Advance(ForgeNotificationCenter.ExitDelay);
        var errorGone = center.CopyUiItems(buffer) == 0;
        var errorLifecycle = errorOk && dismissed && errorLeaving.IsLeaving && errorGone;

        center.Notify(ForgeNotificationLevel.Info, LocText.Literal("Repeat"), LocText.Literal("body"), "repeat");
        clock.Advance(TimeSpan.FromSeconds(2));
        center.Notify(ForgeNotificationLevel.Info, LocText.Literal("Repeat"), LocText.Literal("body"), "repeat");
        clock.Advance(TimeSpan.FromSeconds(3));
        var repeatCounted = CopyOne(center, buffer);
        clock.Advance(TimeSpan.FromSeconds(1));
        var repeatLeaving = CopyOne(center, buffer);
        center.Notify(ForgeNotificationLevel.Info, LocText.Literal("Repeat"), LocText.Literal("body"), "repeat");
        var repeatReclaimed = CopyOne(center, buffer);
        var repeatOk = repeatCounted.Count == 2 &&
                       !repeatCounted.IsLeaving &&
                       repeatLeaving.IsLeaving &&
                       repeatReclaimed.Count == 3 &&
                       !repeatReclaimed.IsLeaving;
        clock.Advance(ForgeNotificationCenter.InfoDuration + ForgeNotificationCenter.ExitDelay);

        var actionRuns = 0;
        center.Notify(
            ForgeNotificationLevel.Success,
            LocText.Literal("Reverted"),
            LocText.Literal("src/a.cs"),
            "action",
            new ForgeNotificationAction(LocText.Literal("Undo"), () => actionRuns++));
        var actionItem = CopyOne(center, buffer);
        var actionInvoked = center.InvokeAction("action");
        var actionLeaving = CopyOne(center, buffer);
        var actionAgain = center.InvokeAction("action");
        clock.Advance(ForgeNotificationCenter.ExitDelay);
        var actionRemaining = center.CopyUiItems(buffer);
        var actionOk = actionItem.HasAction &&
                       actionItem.ActionLabel == "Undo" &&
                       actionInvoked &&
                       !actionAgain &&
                       actionRuns == 1 &&
                       actionLeaving.IsLeaving &&
                       actionRemaining == 0;
        if (!actionOk)
        {
            sb.AppendLine($"  - Action detail: HasAction={actionItem.HasAction}, Label='{actionItem.ActionLabel}', Invoked={actionInvoked}, Again={actionAgain}, Runs={actionRuns}, Leaving={actionLeaving.IsLeaving}, Remaining={actionRemaining}");
        }

        var soundBefore = sound.Plays;
        center.Notify(ForgeNotificationLevel.Success, LocText.Literal("Quiet"), LocText.Literal("body"), "quiet");
        var quietNoSound = sound.Plays == soundBefore;
        center.Notify(ForgeNotificationLevel.Success, LocText.Literal("Loud"), LocText.Literal("body"), "loud", sound: true);
        var loudOnce = sound.Plays == soundBefore + 1;
        center.Notify(ForgeNotificationLevel.Success, LocText.Literal("Loud"), LocText.Literal("body"), "loud", sound: true);
        var repeatQuiet = sound.Plays == soundBefore + 1;
        clock.Advance(ForgeNotificationCenter.InfoDuration + ForgeNotificationCenter.ExitDelay);

        center.SetForegroundOverride(false);
        var notifierBefore = notifier.Calls;
        var backgroundResult = center.Notify(ForgeNotificationLevel.Warning, LocText.Literal("Background"), LocText.Literal("body"), "bg");
        var backgroundOk = backgroundResult &&
                           notifier.Calls == notifierBefore + 1 &&
                           sound.Plays == soundBefore + 2 &&
                           center.CopyUiItems(buffer) == 0;

        center.SetNotificationsEnabled(false);
        center.SetForegroundOverride(true);
        var soundMuted = sound.Plays;
        var mutedForeground = center.Notify(ForgeNotificationLevel.Info, LocText.Literal("Off"), LocText.Literal("body"), "off");
        center.SetForegroundOverride(false);
        var mutedBackground = center.Notify(ForgeNotificationLevel.Info, LocText.Literal("Off"), LocText.Literal("body"), "off-bg");
        var mutedOk = !mutedForeground &&
                      !mutedBackground &&
                      sound.Plays == soundMuted &&
                      notifier.Calls == notifierBefore + 1;

        var permissionInitial = center.PermissionState == ForgeNotificationPermissionState.Unknown;
        var backgroundKeepsUnknown = center.PermissionState == ForgeNotificationPermissionState.Unknown;
        notifier.NextResult = true;
        var testGranted = await center.TryShowDesktopTestAsync(LocText.Literal("Test"), LocText.Literal("body")).ConfigureAwait(false);
        var permissionGranted = testGranted && center.PermissionState == ForgeNotificationPermissionState.Granted;
        notifier.NextResult = false;
        var testDenied = await center.TryShowDesktopTestAsync(LocText.Literal("Test"), LocText.Literal("body")).ConfigureAwait(false);
        var permissionDenied = !testDenied && center.PermissionState == ForgeNotificationPermissionState.Denied;
        var permissionOk = permissionInitial && backgroundKeepsUnknown && permissionGranted && permissionDenied;

        var windowsInfo = new ForgeSystemNotifier(platform: ForgeNotifyPlatform.Windows).CreateStartInfo("Title", "Body");
        var linuxInfo = new ForgeSystemNotifier(platform: ForgeNotifyPlatform.Linux).CreateStartInfo("Title", "Body");
        var platformOk = windowsInfo is not null &&
                         windowsInfo.FileName == "powershell.exe" &&
                         windowsInfo.Environment[ForgeSystemNotifier.TitleVariable] == "Title" &&
                         windowsInfo.Environment[ForgeSystemNotifier.BodyVariable] == "Body" &&
                         windowsInfo.ArgumentList.Count > 3 &&
                         windowsInfo.ArgumentList[3].Contains(ForgeNotificationIdentity.AppUserModelId, StringComparison.Ordinal) &&
                         !windowsInfo.ArgumentList[3].Contains("appLogoOverride", StringComparison.Ordinal) &&
                         !windowsInfo.ArgumentList[3].Contains("<image", StringComparison.Ordinal) &&
                         linuxInfo is not null &&
                         linuxInfo.FileName == "notify-send" &&
                         linuxInfo.ArgumentList.Contains("--app-name=Forge") &&
                         linuxInfo.ArgumentList.Contains("--icon=" + ForgeNotificationIdentity.IconPath) &&
                         File.Exists(ForgeNotificationIdentity.IconPath) &&
                         File.Exists(ForgeNotificationSound.FilePath);

        var savedLanguage = Loc.Instance.Language.Tag;
        bool languageOk;
        try
        {
            center.SetNotificationsEnabled(true);
            center.SetForegroundOverride(true);
            Loc.Instance.Apply("en");
            center.Notify(ForgeNotificationLevel.Info, new LocText("notifications.title.turnDone"), LocText.Literal("body"), "language");
            var englishTitle = CopyOne(center, buffer).Title;
            Loc.Instance.Apply("zh-Hans");
            var chineseTitle = CopyOne(center, buffer).Title;
            languageOk = englishTitle == "Turn finished" && chineseTitle.Length > 0 && !string.Equals(englishTitle, chineseTitle, StringComparison.Ordinal);
            center.Dismiss("language");
            clock.Advance(ForgeNotificationCenter.ExitDelay);
        }
        finally
        {
            Loc.Instance.Apply(savedLanguage);
        }

        var trackerLiveWork = true;
        var trackerOnActiveTab = false;
        var trackerFacing = true;
        var trackerUnread = new List<string>();
        var trackerAnnouncements = new List<(string SessionId, string Title)>();
        var tracker = new ForgeTurnDoneTracker(
            _ => trackerLiveWork,
            _ => trackerOnActiveTab,
            _ => trackerFacing,
            trackerUnread.Add,
            (sessionId, title) => trackerAnnouncements.Add((sessionId, title)));
        tracker.RecordTurnEnded("s1", "Recorded at turn end");
        tracker.TryAnnounce("s1");
        var heldWhileWorking = tracker.HasPending("s1") && trackerAnnouncements.Count == 0;
        trackerLiveWork = false;
        trackerFacing = false;
        tracker.TryAnnounce("s1");
        var announcedAfterLeaving = trackerAnnouncements.Count == 1 &&
                                    trackerAnnouncements[0] == ("s1", "Recorded at turn end") &&
                                    trackerUnread.Count == 1 &&
                                    !tracker.HasPending("s1");

        // The active tab showing a session spares it the unread dot, and still announces while the window is behind
        // another application: the user is not looking at the turn.
        trackerOnActiveTab = true;
        tracker.RecordTurnEnded("s4", "On the active tab");
        tracker.TryAnnounce("s4");
        var announcedOnActiveTab = trackerAnnouncements.Count == 2 &&
                                   trackerAnnouncements[1] == ("s4", "On the active tab") &&
                                   trackerUnread.Count == 1;

        trackerFacing = true;
        tracker.RecordTurnEnded("s2", "Watched");
        tracker.TryAnnounce("s2");
        var consumedWhenFacing = !tracker.HasPending("s2") && trackerAnnouncements.Count == 2 && trackerUnread.Count == 1;
        tracker.RecordTurnEnded("s3", "Dropped");
        tracker.Drop("s3");
        tracker.TryAnnounce("s3");
        var droppedAfterFailure = trackerAnnouncements.Count == 2;
        var trackerOk = heldWhileWorking && announcedAfterLeaving && announcedOnActiveTab && consumedWhenFacing && droppedAfterFailure;

        center.SetForegroundOverride(true);
        center.SetNotificationsEnabled(true);
        center.Notify(ForgeNotificationLevel.Info, LocText.Literal("NoAction"), LocText.Literal("body"), "no-action");
        var actionlessRejected = !center.InvokeAction("no-action") && CopyOne(center, buffer).Key == "no-action";
        center.Dismiss("no-action");
        clock.Advance(ForgeNotificationCenter.ExitDelay);

        var resurrectRuns = 0;
        var resurrectAction = new ForgeNotificationAction(LocText.Literal("Undo"), () => resurrectRuns++);
        center.Notify(ForgeNotificationLevel.Success, LocText.Literal("Resurrect"), LocText.Literal("body"), "resurrect", resurrectAction);
        center.InvokeAction("resurrect");
        center.Notify(ForgeNotificationLevel.Success, LocText.Literal("Resurrect"), LocText.Literal("body"), "resurrect", resurrectAction);
        var resurrected = CopyOne(center, buffer);
        center.InvokeAction("resurrect");
        var resurrectOk = resurrectRuns == 2 && resurrected.Count == 2 && !resurrected.IsLeaving && resurrected.ActionLabel == "Undo";
        clock.Advance(ForgeNotificationCenter.ExitDelay);

        center.SetForegroundOverride(false);
        center.SetPermissionReprompt(true);
        notifier.NextResult = false;
        center.Notify(ForgeNotificationLevel.Warning, LocText.Literal("BG fail"), LocText.Literal("body"), "bg-fail");
        var reprompt = CopyOne(center, buffer);
        var repromptOk = reprompt.Key == "notification-permission-reprompt" &&
                         reprompt.IsSticky &&
                         reprompt.HasAction &&
                         center.PermissionState == ForgeNotificationPermissionState.Denied;
        center.Dismiss("notification-permission-reprompt");
        clock.Advance(ForgeNotificationCenter.ExitDelay);
        notifier.NextResult = true;

        center.Dispose();
        var disposedRejected = !center.Notify(ForgeNotificationLevel.Info, LocText.Literal("Gone"), LocText.Literal("body"), "gone") &&
                               center.CopyUiItems(buffer) == 0;

        var ok = infoTiming && errorLifecycle && repeatOk && actionOk && quietNoSound && loudOnce && repeatQuiet &&
                 backgroundOk && mutedOk && permissionOk && platformOk && languageOk && trackerOk &&
                 actionlessRejected && resurrectOk && repromptOk && disposedRejected;
        sb.AppendLine(
            $"[HostNotificationCenter] InfoTiming={infoTiming}, ErrorLifecycle={errorLifecycle}, Repeat={repeatOk}, Action={actionOk}, "
            + $"Sound={quietNoSound && loudOnce && repeatQuiet}, Background={backgroundOk}, Disabled={mutedOk}, Permission={permissionOk}, "
            + $"Platform={platformOk}, Language={languageOk}, TurnDone={trackerOk}, Actionless={actionlessRejected}, "
            + $"ActionReclaim={resurrectOk}, Reprompt={repromptOk}, Disposed={disposedRejected}");
        if (!ok)
        {
            sb.AppendLine("  - Expected deterministic toast timing, sticky error, repeat reclaim, action, sound, background desktop delivery, disabled mute, test-settled permission state, platform command lines and live language refresh");
        }

        return ok;
    }

    private static ForgeNotificationView CopyOne(ForgeNotificationCenter center, ForgeNotificationView[] buffer)
    {
        if (center.CopyUiItems(buffer) != 1)
        {
            throw new InvalidOperationException("Expected exactly one notification in the buffer.");
        }

        return buffer[0];
    }

    private sealed class NotificationFakeSound : IForgeNotificationSound
    {
        public int Plays { get; private set; }

        public void Play() => Plays++;
    }

    private sealed class NotificationFakeNotifier : IForgeDesktopNotifier
    {
        public bool Supported { get; init; } = true;

        public ForgeNotifyPlatform Platform { get; init; } = ForgeNotifyPlatform.Windows;

        public bool NextResult { get; set; } = true;

        public int Calls { get; private set; }

        public Task<bool> TryNotifyAsync(string title, string body, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(NextResult);
        }
    }

    private sealed class NotificationFakeClock : TimeProvider
    {
        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            var target = _now + by;
            while (true)
            {
                FakeTimer? next = null;
                for (var i = 0; i < _timers.Count; i++)
                {
                    var timer = _timers[i];
                    if (timer.DueAt is { } due && due <= target && (next?.DueAt is not { } soonest || due < soonest))
                    {
                        next = timer;
                    }
                }

                if (next is null)
                {
                    break;
                }

                _now = next.DueAt!.Value;
                next.DueAt = null;
                next.Fire();
            }

            _now = target;
        }

        private sealed class FakeTimer(NotificationFakeClock clock, TimerCallback callback, object? state) : ITimer
        {
            private bool _disposed;

            public DateTimeOffset? DueAt { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (_disposed)
                {
                    return false;
                }

                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
                if (!clock._timers.Contains(this))
                {
                    clock._timers.Add(this);
                }

                return true;
            }

            public void Fire()
            {
                if (!_disposed)
                {
                    callback(state);
                }
            }

            public void Dispose()
            {
                _disposed = true;
                DueAt = null;
                clock._timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
