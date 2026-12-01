using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Forge.App.Workbench.Controls;

/// <summary>
/// A transparent icon button of the workbench chrome: the theme draws <see cref="Icon"/> at the title bar's one icon size and
/// supplies the hover background, and the button keeps a 20 px minimum so a 14 px icon still has a comfortable target. Used by
/// panel title bars, tab headers and the floating window title bar.
/// </summary>
internal partial class PanelIconButton : Button
{
    /// <summary>Icon geometry, reused from the token dictionary or from <c>Workbench.axaml</c>.</summary>
    [GeneratedStyledProperty]
    public partial Geometry? Icon { get; set; }

    /// <summary>Paints the icon in the accent colour: the tool is a panel's primary action, not another chrome button.</summary>
    [GeneratedStyledProperty]
    public partial bool IsAccent { get; set; }
}

/// <summary>A button of an auto-hide strip: its text is rotated by the strip, so the theme keeps it one strip wide.</summary>
internal sealed class AutoHideButton : Button;

/// <summary>Binds a styled property to a theme resource so a code-built control follows the light/dark switch.</summary>
internal static class WorkbenchResources
{
    public static void Link(StyledElement target, AvaloniaProperty property, string key) =>
        target.Bind(property, target.GetResourceObservable(key));
}
