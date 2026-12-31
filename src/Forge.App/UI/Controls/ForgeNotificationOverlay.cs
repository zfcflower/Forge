using CushtyUI;
using CushtyUI.Imaging;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.Localization;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Controls;

/// <summary>
/// The one renderer of the shared notification stack. Every window that can show notifications calls this at the end of
/// its render pass with the same center and its own command factories, so a notification looks and behaves the same
/// everywhere and is never owned by a particular panel.
/// </summary>
internal static class ForgeNotificationOverlay
{
    private static readonly ElementId[] CardIds =
    [
        "forge_notification_card_0",
        "forge_notification_card_1",
        "forge_notification_card_2",
        "forge_notification_card_3",
        "forge_notification_card_4",
    ];

    internal static ElementId CardId(int index) => CardIds[index];

    public static void Render(
        Ui<Command> ui,
        ForgePalette p,
        ForgeNotificationCenter center,
        ForgeNotificationView[] buffer,
        Func<string, Command> dismissCommand,
        Func<string, Command> invokeActionCommand)
    {
        var count = center.CopyUiItems(buffer);
        if (count <= 0)
        {
            return;
        }

        using (ui.Column()
            .OverWindow(16f)
            .Pin(Align.End, Align.End)
            .Width(372f)
            .Gap(8f))
        {
            for (var i = 0; i < count; i++)
            {
                var item = buffer[i];
                if (item.IsLeaving)
                {
                    continue;
                }

                var (accent, icon) = Tone(item.Level, p);
                using (ui.Row(id: CardIds[i])
                    .FillWidth()
                    .Pad(new Edges(12f, 10f, 8f, 10f))
                    .Gap(10f)
                    .Radius(ForgeMetrics.RadiusMd)
                    .Fill(p.CardBg)
                    .Border(1f, p.Border)
                    .Shadow(p.ShadowPopover)
                    .ItemsCenter()
                    .HitTest(item.IsInteractive))
                {
                    ui.Icon(icon).Size(16f).TextColor(accent).Decorative();
                    using (ui.Column().Grow().MinWidth(0f).Gap(4f))
                    {
                        ui.Text(Loc.Instance[LevelKey(item.Level)])
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .UiBold()
                            .TextColor(accent);
                        using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
                        {
                            ui.Text(item.Title)
                                .FontSize(ForgeMetrics.FontSizeSm)
                                .UiBold()
                                .TextColor(p.TextPrimary)
                                .Ellipsis()
                                .Grow()
                                .MinWidth(0f);
                            if (item.Count > 1)
                            {
                                ui.Text(ui.Format($"×{item.Count}"))
                                    .FontSize(ForgeMetrics.FontSizeXs)
                                    .TextColor(accent);
                            }
                        }

                        if (item.Body.Length > 0)
                        {
                            ui.Text(item.Body)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.TextSecondary)
                                .Wrap()
                                .MaxHeight(64f)
                                .Tooltip(item.Body);
                        }

                        if (item.HasAction && item.ActionLabel.Length > 0)
                        {
                            ui.ForgeButton(
                                item.ActionLabel,
                                invokeActionCommand(item.Key),
                                ForgeButtonTier.Outlined,
                                size: ForgeButtonSize.Compact);
                        }
                    }

                    if (item.IsSticky)
                    {
                        ui.ForgeIconButton(
                            ForgeIcons.Close,
                            Loc.Instance["notifications.dismiss"],
                            dismissCommand(item.Key),
                            size: ForgeIconButtonSize.Small,
                            tooltip: Loc.Instance["notifications.dismiss"]);
                    }
                }
            }
        }
    }

    private static string LevelKey(ForgeNotificationLevel level) => level switch
    {
        ForgeNotificationLevel.Success => "notifications.level.success",
        ForgeNotificationLevel.Warning => "notifications.level.warning",
        ForgeNotificationLevel.Error => "notifications.level.error",
        _ => "notifications.level.info",
    };

    private static (ColorF Color, VectorPath Icon) Tone(ForgeNotificationLevel level, ForgePalette p) => level switch
    {
        ForgeNotificationLevel.Success => (p.StatusSuccess, ForgeIcons.Check),
        ForgeNotificationLevel.Warning => (p.StatusWarning, ForgeIcons.Warning),
        ForgeNotificationLevel.Error => (p.StatusError, ForgeIcons.Warning),
        _ => (p.StatusInfo, ForgeIcons.Info),
    };
}
