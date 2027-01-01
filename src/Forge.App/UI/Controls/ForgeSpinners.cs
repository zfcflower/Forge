using CushtyUI;
using CushtyUI.Compositing;
using CushtyUI.Imaging;

namespace Forge.App.UI.Controls;

/// <summary>
/// Forge's turning busy indicator for the 12px indicator slots (sidebar rows and the transcript rail).
/// CushtyUI's <c>Spinner</c> draws the same arc with a 2.5-unit stroke, which at 12px reads heavier than the
/// 1px hairline chrome around it; this one keeps the arc and turn but strokes it 2 units wide.
/// </summary>
internal static class ForgeSpinners
{
    private static readonly VectorPath Arc =
        VectorPath.Parse("M12 3a9 9 0 1 1-9 9", 24f).WithStroke(2f, LineCap.Round, LineJoin.Round);

    public static Element<TMsg> ForgeSpinner<TMsg>(this Ui<TMsg> ui, float size, ColorF color)
        where TMsg : struct =>
        ui.Icon(Arc).Size(size).TextColor(color).Loop(LoopKind.Spin, 0.9f).ProgressValue(-1f);
}
