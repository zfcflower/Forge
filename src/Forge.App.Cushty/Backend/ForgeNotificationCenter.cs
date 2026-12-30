using System.Diagnostics;
using Forge.App.Localization;
using Forge.Logging;

namespace Forge.App.Cushty.Backend;

/// <summary>
/// Process-wide notification center. It owns de-duplication (same-key repeats count as ×N), foreground/background
/// routing, the 5-item in-window toast stack, desktop notifications, the notification sound and the permission state.
/// All state is guarded by one lock; every entry point is safe from any thread and the UI only copies a snapshot for
/// rendering, so a language switch or a timer never touches a view directly.
/// <para>Foreground is true while any Forge window is active (tracked by <see cref="ForgeNotificationWindowTracker"/>);
/// a test or headless composition can override that with <see cref="SetForegroundOverride"/>. Background notifications
/// go to the platform's desktop tool, always with Forge's own alert sound.</para>
/// </summary>
internal sealed class ForgeNotificationCenter : IForgeNotifications, IDisposable
{
    internal const int MaxItems = 5;

    internal static readonly TimeSpan InfoDuration = TimeSpan.FromSeconds(4);
    internal static readonly TimeSpan SuccessDuration = TimeSpan.FromSeconds(4);
    internal static readonly TimeSpan WarningDuration = TimeSpan.FromSeconds(6);
    internal static readonly TimeSpan ActionDuration = TimeSpan.FromSeconds(8);
    internal static readonly TimeSpan ExitDelay = TimeSpan.FromMilliseconds(180);
    internal static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(5);

    private const string NotifyArea = "notify";

    private static readonly Uri WindowsSettingsUri = new("ms-settings:notifications");
    private static readonly Uri MacOSSettingsUri = new("x-apple.systempreferences:com.apple.preference.notifications");

    private static readonly ForgeNotificationCenter Shared = new(
        new ForgeSystemNotifier(),
        new ForgeNotificationSound(),
        TimeProvider.System,
        ForgeAppPaths.Create().SettingsPath);

    private readonly IForgeDesktopNotifier _notifier;
    private readonly IForgeNotificationSound _sound;
    private readonly TimeProvider _time;
    private readonly Func<bool>? _enabledProvider;
    private readonly Lock _gate = new();
    private readonly List<Entry> _entries = [];
    private readonly Dictionary<string, Entry> _entriesByKey = new(StringComparer.Ordinal);
    private readonly List<Renderer> _renderers = [];

    private volatile string _settingsPath;
    private int _enabledOverride = -1;
    private int _permissionRepromptOverride = -1;
    private int _foregroundOverride = -1;
    private int _permissionState;
    private int _disposed;

    internal ForgeNotificationCenter(
        IForgeDesktopNotifier notifier,
        IForgeNotificationSound sound,
        TimeProvider? time = null,
        string? settingsPath = null,
        Func<bool>? enabledProvider = null)
    {
        ArgumentNullException.ThrowIfNull(notifier);
        ArgumentNullException.ThrowIfNull(sound);
        _notifier = notifier;
        _sound = sound;
        _time = time ?? TimeProvider.System;
        _settingsPath = string.IsNullOrWhiteSpace(settingsPath)
            ? ForgeAppPaths.Create().SettingsPath
            : settingsPath;
        _enabledProvider = enabledProvider;
        Volatile.Write(
            ref _permissionState,
            (int)(notifier.Supported ? ForgeNotificationPermissionState.Unknown : ForgeNotificationPermissionState.NotApplicable));
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    public static ForgeNotificationCenter Current => Shared;

    public bool IsEnabled
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            var overridden = Volatile.Read(ref _enabledOverride);
            if (overridden >= 0)
            {
                return overridden == 1;
            }

            if (_enabledProvider is { } provider)
            {
                try
                {
                    return provider();
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    ForgeLog.Warn(NotifyArea, "reading the notification preference failed: " + exception.Message, exception);
                    return false;
                }
            }

            return ForgeSettingsStore.LoadPreferencesSnapshot(_settingsPath).Notifications;
        }
    }

    public bool SupportsDesktopNotifications => _notifier.Supported;

    public bool CanOpenSystemSettings =>
        _notifier.Platform is ForgeNotifyPlatform.Windows or ForgeNotifyPlatform.MacOS;

    public ForgeNotificationPermissionState PermissionState =>
        (ForgeNotificationPermissionState)Volatile.Read(ref _permissionState);

    public void ConfigureSettingsPath(string settingsPath)
    {
        if (!string.IsNullOrWhiteSpace(settingsPath))
        {
            _settingsPath = settingsPath;
        }
    }

    /// <summary>Applies the live preference immediately; the settings page calls this on every toggle.</summary>
    public void SetNotificationsEnabled(bool enabled) =>
        Volatile.Write(ref _enabledOverride, enabled ? 1 : 0);

    public void SetPermissionReprompt(bool enabled) =>
        Volatile.Write(ref _permissionRepromptOverride, enabled ? 1 : 0);

    public void UpdatePreferences(ForgePreferencesSnapshot preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        SetNotificationsEnabled(preferences.Notifications);
        SetPermissionReprompt(preferences.NotificationPermissionReprompt);
    }

    /// <summary>Test/headless seam: null returns to the real window tracker.</summary>
    internal void SetForegroundOverride(bool? foreground) =>
        Volatile.Write(ref _foregroundOverride, foreground switch { true => 1, false => 0, _ => -1 });

    /// <summary>Registers a window renderer; every attached window renders the shared notification stack.</summary>
    public void AttachUi(object owner, Action invalidateUi)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(invalidateUi);
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            for (var i = 0; i < _renderers.Count; i++)
            {
                if (ReferenceEquals(_renderers[i].Owner, owner))
                {
                    _renderers[i] = new Renderer(owner, invalidateUi);
                    return;
                }
            }

            _renderers.Add(new Renderer(owner, invalidateUi));
        }
    }

    public void DetachUi(object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        lock (_gate)
        {
            for (var i = _renderers.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(_renderers[i].Owner, owner))
                {
                    _renderers.RemoveAt(i);
                }
            }

            if (_renderers.Count == 0)
            {
                ClearEntriesLocked();
                Volatile.Write(ref _foregroundOverride, -1);
            }
        }
    }

    public bool Notify(
        ForgeNotificationLevel level,
        LocText title,
        LocText body,
        string? key = null,
        ForgeNotificationAction? action = null,
        bool sound = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || !IsEnabled)
        {
            return false;
        }

        var foreground = IsForeground();
        if (!foreground && _notifier.Supported)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            // The platform toast is silent on every OS, so Forge's sound is the alert of every background notification,
            // whether the caller asked for it or not.
            PlaySound();
            _ = DeliverDesktopAndRepromptAsync(title, body);
            return true;
        }

        if (!foreground)
        {
            // No desktop tool on this machine: still keep the toast in the shared stack and play the alert, so a user
            // who returns to the window does not lose the message silently.
            ForgeLog.Warn(NotifyArea, "desktop notification skipped: no notification tool on this platform");
            PlaySound();
        }

        return AddForegroundToast(level, title, body, key, action, sound);
    }

    private bool AddForegroundToast(
        ForgeNotificationLevel level,
        LocText title,
        LocText body,
        string? key,
        ForgeNotificationAction? action,
        bool sound)
    {
        var identity = string.IsNullOrEmpty(key)
            ? DefaultKeyOf(level, title, body)
            : key;
        var created = false;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            if (_entriesByKey.TryGetValue(identity, out var existing))
            {
                if (existing.IsLeaving)
                {
                    existing.IsLeaving = false;
                    existing.LeaveTimer?.Dispose();
                    existing.LeaveTimer = null;
                }

                existing.ActionInvoked = false;
                existing.Count++;
                existing.Version++;
                StartStayLocked(existing);
            }
            else
            {
                var entry = new Entry(identity, level, title, body, action);
                _entries.Insert(0, entry);
                _entriesByKey.Add(identity, entry);
                StartStayLocked(entry);
                created = true;
                while (CountActiveLocked() > MaxItems)
                {
                    Entry? oldest = null;
                    for (var i = _entries.Count - 1; i >= 0; i--)
                    {
                        if (!_entries[i].IsLeaving)
                        {
                            oldest = _entries[i];
                            break;
                        }
                    }

                    if (oldest is null)
                    {
                        break;
                    }

                    BeginLeaveLocked(oldest);
                }
            }
        }

        if (created && sound)
        {
            PlaySound();
        }

        RequestUiInvalidate();
        return true;
    }

    public bool Dismiss(string key)
    {
        if (string.IsNullOrEmpty(key) || Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        var changed = false;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            if (_entriesByKey.TryGetValue(key, out var entry))
            {
                if (!entry.IsLeaving)
                {
                    BeginLeaveLocked(entry);
                }

                changed = true;
            }
        }

        if (changed)
        {
            RequestUiInvalidate();
        }

        return changed;
    }

    public bool InvokeAction(string key)
    {
        if (string.IsNullOrEmpty(key) || Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        ForgeNotificationAction? action = null;
        var found = false;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            if (_entriesByKey.TryGetValue(key, out var entry) &&
                entry.Action is not null &&
                !entry.ActionInvoked)
            {
                entry.ActionInvoked = true;
                action = entry.Action;
                if (!entry.IsLeaving)
                {
                    BeginLeaveLocked(entry);
                }

                found = true;
            }
        }

        if (!found)
        {
            return false;
        }

        RequestUiInvalidate();
        if (action is not null && Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                action.Invoke();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn(NotifyArea, "notification action failed: " + exception.Message, exception);
            }
        }

        return true;
    }

    public int CopyUiItems(Span<ForgeNotificationView> buffer)
    {
        if (buffer.Length == 0)
        {
            return 0;
        }

        lock (_gate)
        {
            var activeCount = CountActiveLocked();
            var skipLeaving = _entries.Count > buffer.Length && activeCount <= buffer.Length;
            var count = 0;
            for (var i = 0; i < _entries.Count && count < buffer.Length; i++)
            {
                var entry = _entries[i];
                if (skipLeaving && entry.IsLeaving)
                {
                    continue;
                }

                var action = entry.Action;
                var actionLabel = action is null || action.Label.IsEmpty ? string.Empty : action.Label.Resolve();
                buffer[count++] = new ForgeNotificationView(
                    entry.Key,
                    entry.Level,
                    entry.Title.IsEmpty ? string.Empty : entry.Title.Resolve(),
                    entry.Body.IsEmpty ? string.Empty : entry.Body.Resolve(),
                    entry.Count,
                    actionLabel,
                    action is not null,
                    entry.IsSticky,
                    entry.IsLeaving);
            }

            return count;
        }
    }

    public async Task<bool> TryShowDesktopTestAsync(LocText title, LocText body, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        if (!_notifier.Supported)
        {
            Volatile.Write(ref _permissionState, (int)ForgeNotificationPermissionState.NotApplicable);
            return false;
        }

        bool taken;
        try
        {
            taken = await _notifier.TryNotifyAsync(title.Resolve(), body.Resolve(), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The caller's cancellation leaves the state untouched.
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn(NotifyArea, "the test notification failed: " + exception.Message, exception);
            taken = false;
        }

        if (!ct.IsCancellationRequested)
        {
            Volatile.Write(
                ref _permissionState,
                (int)(taken ? ForgeNotificationPermissionState.Granted : ForgeNotificationPermissionState.Denied));
        }

        return taken;
    }

    public async Task<bool> OpenSystemSettingsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Uri? uri = _notifier.Platform switch
        {
            ForgeNotifyPlatform.Windows => WindowsSettingsUri,
            ForgeNotifyPlatform.MacOS => MacOSSettingsUri,
            _ => null,
        };
        if (uri is null)
        {
            ForgeLog.Debug(NotifyArea, "skipped: this platform has no notification settings page");
            return false;
        }

        using var limit = new CancellationTokenSource(OpenTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            return await Task.Run(
                () =>
                {
                    ct.ThrowIfCancellationRequested();
                    using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                    return true;
                },
                linked.Token).WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            ForgeLog.Warn(NotifyArea, $"opening {uri.AbsoluteUri} did not finish within {OpenTimeout.TotalSeconds:0} seconds");
            return false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            ForgeLog.Warn(NotifyArea, $"opening {uri.AbsoluteUri} failed: {exception.Message}", exception);
            return false;
        }
    }

    internal static string DefaultKeyOf(ForgeNotificationLevel level, LocText title, LocText body) =>
        ((int)level).ToString(System.Globalization.CultureInfo.InvariantCulture) +
        "\u0000" + title.Resolve() + "\u0000" + body.Resolve();

    internal static TimeSpan? StayOf(ForgeNotificationLevel level, bool hasAction) => level switch
    {
        ForgeNotificationLevel.Error => null,
        _ when hasAction => ActionDuration,
        ForgeNotificationLevel.Success => SuccessDuration,
        ForgeNotificationLevel.Warning => WarningDuration,
        _ => InfoDuration,
    };

    private bool IsForeground()
    {
        var overridden = Volatile.Read(ref _foregroundOverride);
        if (overridden >= 0)
        {
            return overridden == 1;
        }

        return ForgeNotificationWindowTracker.IsAppForeground();
    }

    private int CountActiveLocked()
    {
        var active = 0;
        for (var i = 0; i < _entries.Count; i++)
        {
            if (!_entries[i].IsLeaving)
            {
                active++;
            }
        }

        return active;
    }

    private void StartStayLocked(Entry entry)
    {
        entry.StayTimer?.Dispose();
        entry.StayTimer = null;
        if (entry.IsSticky || StayOf(entry.Level, entry.Action is not null) is not { } stay)
        {
            return;
        }

        var version = entry.Version;
        entry.StayTimer = _time.CreateTimer(
            static state =>
            {
                var (center, target, expectedVersion) = ((ForgeNotificationCenter, Entry, int))state!;
                center.OnStayExpired(target, expectedVersion);
            },
            (this, entry, version),
            stay,
            Timeout.InfiniteTimeSpan);
    }

    private void OnStayExpired(Entry entry, int version)
    {
        var changed = false;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                entry.Version != version ||
                !_entriesByKey.TryGetValue(entry.Key, out var current) ||
                !ReferenceEquals(current, entry) ||
                entry.IsLeaving)
            {
                return;
            }

            BeginLeaveLocked(entry);
            changed = true;
        }

        if (changed)
        {
            RequestUiInvalidate();
        }
    }

    private void BeginLeaveLocked(Entry entry)
    {
        if (entry.IsLeaving)
        {
            return;
        }

        entry.IsLeaving = true;
        entry.StayTimer?.Dispose();
        entry.StayTimer = null;
        entry.LeaveTimer?.Dispose();
        entry.LeaveTimer = null;
        entry.Version++;
        var version = entry.Version;
        entry.LeaveTimer = _time.CreateTimer(
            static state =>
            {
                var (center, target, expectedVersion) = ((ForgeNotificationCenter, Entry, int))state!;
                center.OnLeaveExpired(target, expectedVersion);
            },
            (this, entry, version),
            ExitDelay,
            Timeout.InfiniteTimeSpan);
    }

    private void OnLeaveExpired(Entry entry, int version)
    {
        var changed = false;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                entry.Version != version ||
                !_entriesByKey.TryGetValue(entry.Key, out var current) ||
                !ReferenceEquals(current, entry))
            {
                return;
            }

            _entriesByKey.Remove(entry.Key);
            _entries.Remove(entry);
            entry.StayTimer?.Dispose();
            entry.StayTimer = null;
            entry.LeaveTimer?.Dispose();
            entry.LeaveTimer = null;
            changed = true;
        }

        if (changed)
        {
            RequestUiInvalidate();
        }
    }

    private void ClearEntriesLocked()
    {
        for (var i = 0; i < _entries.Count; i++)
        {
            _entries[i].StayTimer?.Dispose();
            _entries[i].StayTimer = null;
            _entries[i].LeaveTimer?.Dispose();
            _entries[i].LeaveTimer = null;
        }

        _entries.Clear();
        _entriesByKey.Clear();
    }

    private async Task DeliverDesktopAndRepromptAsync(LocText title, LocText body)
    {
        var delivered = false;
        try
        {
            delivered = await _notifier.TryNotifyAsync(title.Resolve(), body.Resolve(), CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn(NotifyArea, "the desktop notification failed: " + exception.Message, exception);
        }

        if (delivered || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Volatile.Write(ref _permissionState, (int)ForgeNotificationPermissionState.Denied);
        if (!IsPermissionRepromptEnabled)
        {
            return;
        }

        var action = CanOpenSystemSettings
            ? new ForgeNotificationAction(
                new LocText("notifications.permission.openSettings"),
                () => _ = OpenSystemSettingsAsync())
            : null;
        AddForegroundToast(
            ForgeNotificationLevel.Error,
            new LocText("notifications.permission.repromptTitle"),
            new LocText("notifications.permission.repromptBody"),
            "notification-permission-reprompt",
            action,
            sound: false);
    }

    private bool IsPermissionRepromptEnabled
    {
        get
        {
            var overridden = Volatile.Read(ref _permissionRepromptOverride);
            if (overridden >= 0)
            {
                return overridden == 1;
            }

            return ForgeSettingsStore.LoadPreferencesSnapshot(_settingsPath).NotificationPermissionReprompt;
        }
    }

    private void PlaySound()
    {
        try
        {
            _sound.Play();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn(NotifyArea, "the notification sound failed: " + exception.Message, exception);
        }
    }

    private void RequestUiInvalidate()
    {
        Action[]? invalidations = null;
        lock (_gate)
        {
            if (_renderers.Count == 0)
            {
                return;
            }

            invalidations = new Action[_renderers.Count];
            for (var i = 0; i < _renderers.Count; i++)
            {
                invalidations[i] = _renderers[i].InvalidateUi;
            }
        }

        for (var i = 0; i < invalidations.Length; i++)
        {
            try
            {
                invalidations[i]();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn(NotifyArea, "invalidating the notification renderer failed: " + exception.Message, exception);
            }
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => RequestUiInvalidate();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        lock (_gate)
        {
            ClearEntriesLocked();
            _renderers.Clear();
        }

        Volatile.Write(ref _foregroundOverride, -1);
    }

    private sealed record Renderer(object Owner, Action InvalidateUi);

    private sealed class Entry
    {
        public Entry(string key, ForgeNotificationLevel level, LocText title, LocText body, ForgeNotificationAction? action)
        {
            Key = key;
            Level = level;
            Title = title;
            Body = body;
            Action = action;
        }

        public string Key { get; }

        public ForgeNotificationLevel Level { get; }

        public LocText Title { get; }

        public LocText Body { get; }

        public ForgeNotificationAction? Action { get; }

        public int Count { get; set; } = 1;

        public int Version { get; set; }

        public ITimer? StayTimer { get; set; }

        public ITimer? LeaveTimer { get; set; }

        public bool IsLeaving { get; set; }

        public bool ActionInvoked { get; set; }

        public bool IsSticky => Level == ForgeNotificationLevel.Error || Action is { Persistent: true };
    }
}
