using System.Globalization;
using CushtyUI;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.Localization;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private readonly ForgeNotificationCenter _notificationCenter = ForgeNotificationCenter.Current;
    private readonly ForgeNotificationView[] _notificationViewBuffer = new ForgeNotificationView[ForgeNotificationCenter.MaxItems];
    private Func<string, Command>? _dismissNotificationCommandFactory;
    private Func<string, Command>? _invokeNotificationActionCommandFactory;

    private Func<string, Command> DismissNotificationCommandFactory =>
        _dismissNotificationCommandFactory ??= DismissNotificationCommand;

    private Func<string, Command> InvokeNotificationActionCommandFactory =>
        _invokeNotificationActionCommandFactory ??= InvokeNotificationActionCommand;

    private void InitializeNotificationCenter()
    {
        _notificationCenter.ConfigureSettingsPath(_backend?.Paths.SettingsPath ?? string.Empty);
        _notificationCenter.AttachUi(this, Invalidate);
    }

    [Command]
    private void DismissNotification(string key) => _notificationCenter.Dismiss(key);

    [Command]
    private void InvokeNotificationAction(string key) => _notificationCenter.InvokeAction(key);

    private void RenderNotifications(Ui<Command> ui, ForgePalette p) =>
        ForgeNotificationOverlay.Render(
            ui,
            p,
            _notificationCenter,
            _notificationViewBuffer,
            DismissNotificationCommandFactory,
            InvokeNotificationActionCommandFactory);

    private static void NotifyGitResult(
        bool ok,
        string successTitleKey,
        string message,
        string? successKey,
        string failureKey)
    {
        var center = ForgeNotificationCenter.Current;
        if (ok)
        {
            center.Notify(
                ForgeNotificationLevel.Success,
                new LocText(successTitleKey),
                LocText.Literal(message),
                successKey);
            return;
        }

        center.Notify(
            ForgeNotificationLevel.Error,
            new LocText("notifications.title.gitOperationFailed"),
            LocText.Literal(message),
            failureKey);
    }

    private void NotifyTurnFailed(string sessionId, string? failure)
    {
        var sessionTitle = ApprovalSessionTitleFor(sessionId) ?? sessionId;
        var body = string.IsNullOrWhiteSpace(failure) ? sessionTitle : sessionTitle + " · " + failure;
        ForgeNotificationCenter.Current.Notify(
            ForgeNotificationLevel.Error,
            new LocText("notifications.title.turnFailed"),
            LocText.Literal(body),
            "turn-failed:" + sessionId);
    }

    private void FinishDeliveredTurnOnUi(string sessionId, SessionReplyStatus status, string? reason)
    {
        switch (status)
        {
            case SessionReplyStatus.Completed:
                _turnDone.RecordTurnEnded(sessionId, ApprovalSessionTitleFor(sessionId) ?? sessionId);
                _turnDone.TryAnnounce(sessionId);
                break;
            case SessionReplyStatus.Failed:
                _turnDone.Drop(sessionId);
                NotifyTurnFailed(sessionId, reason);
                break;
            default:
                _turnDone.Drop(sessionId);
                break;
        }
    }

    private void NotifyTerminalExited(string sessionId, int displayIndex, string title, int? exitCode)
    {
        if (_isDisposing || exitCode is not { } code || code == 0)
        {
            return;
        }

        ForgeNotificationCenter.Current.Notify(
            ForgeNotificationLevel.Warning,
            new LocText("notifications.title.terminalExited"),
            new LocText("notifications.body.terminalExited", [title, code.ToString(CultureInfo.InvariantCulture)]),
            "terminal:" + sessionId + ":" + displayIndex.ToString(CultureInfo.InvariantCulture));
    }
}
