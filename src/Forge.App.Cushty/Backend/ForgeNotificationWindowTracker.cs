using CushtyUI;

namespace Forge.App.Cushty.Backend;

/// <summary>
/// Tracks every Forge window opened in this process, so the notification center knows whether any Forge window is in
/// front. Window state is only read on the UI thread (Started/OnWindowChanged/OnClosed) and stored as plain flags;
/// <see cref="IsAppForeground"/> can therefore be called safely from any thread.
/// </summary>
internal static class ForgeNotificationWindowTracker
{
    private static readonly Lock Gate = new();
    private static readonly List<Entry> Entries = [];
    private static bool _everTracked;

    public static void Track(AppWindow window, bool rendersNotifications = false)
    {
        ArgumentNullException.ThrowIfNull(window);
        lock (Gate)
        {
            _everTracked = true;
            var entry = FindLocked(window);
            if (entry is null)
            {
                entry = new Entry(window);
                Entries.Add(entry);
            }

            entry.RendersNotifications |= rendersNotifications;
            UpdateEntryLocked(entry, window);
        }
    }

    /// <summary>Refreshes the cached active/minimized/open state; call on the UI thread from OnWindowChanged.</summary>
    public static void Update(AppWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        lock (Gate)
        {
            var entry = FindLocked(window);
            if (entry is null)
            {
                _everTracked = true;
                entry = new Entry(window);
                Entries.Add(entry);
            }

            UpdateEntryLocked(entry, window);
        }
    }

    public static void Untrack(AppWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        lock (Gate)
        {
            for (var i = Entries.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(Entries[i].Window, window))
                {
                    Entries.RemoveAt(i);
                }
            }
        }
    }

    public static bool IsAppForeground()
    {
        lock (Gate)
        {
            if (Entries.Count == 0)
            {
                // Before the first window has started (headless compositions, startup work) there is no window state
                // to call the app background; after every window closed the app is no longer foreground.
                return !_everTracked;
            }

            for (var i = 0; i < Entries.Count; i++)
            {
                var entry = Entries[i];
                if (entry.RendersNotifications && entry.Open && entry.Active && !entry.Minimized)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public static bool IsWindowForeground(AppWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        lock (Gate)
        {
            var entry = FindLocked(window);
            return entry is { Open: true, Active: true, Minimized: false };
        }
    }

    private static Entry? FindLocked(AppWindow window)
    {
        for (var i = 0; i < Entries.Count; i++)
        {
            if (ReferenceEquals(Entries[i].Window, window))
            {
                return Entries[i];
            }
        }

        return null;
    }

    private static void UpdateEntryLocked(Entry entry, AppWindow window)
    {
        entry.Open = window.IsOpen;
        entry.Active = window.IsActive;
        entry.Minimized = window.State == WindowState.Minimized;
    }

    private sealed class Entry(AppWindow window)
    {
        public AppWindow Window { get; } = window;

        public bool Open { get; set; }

        public bool Active { get; set; }

        public bool Minimized { get; set; }

        public bool RendersNotifications { get; set; }
    }
}
