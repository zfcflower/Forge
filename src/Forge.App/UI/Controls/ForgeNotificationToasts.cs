using System.Globalization;
using CushtyUI;
using Forge.App.Backend;
using Forge.App.Localization;

namespace Forge.App.UI.Controls;

/// <summary>
/// Mirrors the process-wide notification center into one window's official CushtyUI toast state.
/// The center keeps timing, de-duplication, desktop routing and actions; the toast stack draws the result.
/// </summary>
internal sealed class ForgeNotificationToasts
{
    internal static readonly ElementId RootId = "forge_notification_toasts";

    private readonly ToastState _state = new(ForgeNotificationCenter.MaxItems);
    private readonly ForgeNotificationView[] _buffer = new ForgeNotificationView[ForgeNotificationCenter.MaxItems];
    private readonly Dictionary<string, int> _idsByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<int, string> _keysById = new();
    private readonly List<string> _staleKeys = new();
    private ForgeNotificationCenter? _center;

    public void Render(Ui<Command> ui, ForgeNotificationCenter center, Command changed)
    {
        _center = center;
        Sync(center);
        ui.Toasts(_state, changed, id: RootId);
    }

    public void HandleEvent()
    {
        var center = _center;
        if (center is null || !_keysById.TryGetValue(_state.Target, out var key))
        {
            return;
        }

        switch (_state.Event)
        {
            case ToastEvent.Action:
                center.InvokeAction(key);
                break;
            case ToastEvent.Closed:
            case ToastEvent.TimedOut:
                center.Dismiss(key);
                break;
        }
    }

    private void Sync(ForgeNotificationCenter center)
    {
        var count = center.CopyUiItems(_buffer);
        SyncLeaving(count);

        // The official stack shows each new toast below the older ones, so add oldest first.
        for (var i = count - 1; i >= 0; i--)
        {
            if (_buffer[i].IsLeaving)
            {
                continue;
            }

            var item = _buffer[i];
            var text = FormatText(in item);
            var kind = KindOf(item.Level);
            var action = item.HasAction && item.ActionLabel.Length > 0 ? item.ActionLabel : null;
            if (_idsByKey.TryGetValue(item.Key, out var existingId))
            {
                if (_state.Contains(existingId))
                {
                    if (!IsLeaving(existingId) && ToastMatches(existingId, text, kind, action))
                    {
                        continue;
                    }

                    _state.Dismiss(existingId);
                }

                RemoveMapping(item.Key, existingId);
            }

            var id = _state.Show(text, kind, action, timeout: 0);
            _idsByKey[item.Key] = id;
            _keysById[id] = item.Key;
        }

        RemoveGone();
    }

    private void SyncLeaving(int count)
    {
        foreach (var pair in _idsByKey)
        {
            if (!_state.Contains(pair.Value) || IsLeaving(pair.Value))
            {
                continue;
            }

            var present = false;
            var leaving = false;
            for (var i = 0; i < count; i++)
            {
                if (!string.Equals(_buffer[i].Key, pair.Key, StringComparison.Ordinal))
                {
                    continue;
                }

                present = true;
                leaving = _buffer[i].IsLeaving;
                break;
            }

            if (!present || leaving)
            {
                _state.Dismiss(pair.Value);
            }
        }
    }

    private void RemoveGone()
    {
        _staleKeys.Clear();
        foreach (var pair in _idsByKey)
        {
            if (!_state.Contains(pair.Value))
            {
                _staleKeys.Add(pair.Key);
            }
        }

        for (var i = 0; i < _staleKeys.Count; i++)
        {
            var key = _staleKeys[i];
            if (_idsByKey.Remove(key, out var id))
            {
                _keysById.Remove(id);
            }
        }
    }

    private void RemoveMapping(string key, int id)
    {
        if (_idsByKey.TryGetValue(key, out var current) && current == id)
        {
            _idsByKey.Remove(key);
        }

        if (_keysById.TryGetValue(id, out var currentKey) && string.Equals(currentKey, key, StringComparison.Ordinal))
        {
            _keysById.Remove(id);
        }
    }

    private bool ToastMatches(int id, string text, NoticeKind kind, string? action)
    {
        for (var i = 0; i < _state.Count; i++)
        {
            var toast = _state.GetToast(i);
            if (toast.Id == id)
            {
                return string.Equals(toast.Text, text, StringComparison.Ordinal) &&
                       toast.Kind == kind &&
                       string.Equals(toast.Action, action, StringComparison.Ordinal);
            }
        }

        return false;
    }

    private bool IsLeaving(int id)
    {
        for (var i = 0; i < _state.Count; i++)
        {
            if (_state.GetToast(i).Id == id)
            {
                return _state.IsLeaving(i);
            }
        }

        return false;
    }

    private static string FormatText(in ForgeNotificationView view)
    {
        var text = view.Title;
        if (view.Count > 1)
        {
            var countText = "×" + view.Count.ToString(CultureInfo.InvariantCulture);
            text = text.Length > 0 ? text + " " + countText : countText;
        }

        if (view.Body.Length > 0)
        {
            text = text.Length > 0 ? text + " — " + view.Body : view.Body;
        }

        return text.Length > 0 ? text : Loc.Instance[LevelKey(view.Level)];
    }

    private static NoticeKind KindOf(ForgeNotificationLevel level) => level switch
    {
        ForgeNotificationLevel.Success => NoticeKind.Success,
        ForgeNotificationLevel.Warning => NoticeKind.Warning,
        ForgeNotificationLevel.Error => NoticeKind.Error,
        _ => NoticeKind.Info,
    };

    private static string LevelKey(ForgeNotificationLevel level) => level switch
    {
        ForgeNotificationLevel.Success => "notifications.level.success",
        ForgeNotificationLevel.Warning => "notifications.level.warning",
        ForgeNotificationLevel.Error => "notifications.level.error",
        _ => "notifications.level.info",
    };
}
