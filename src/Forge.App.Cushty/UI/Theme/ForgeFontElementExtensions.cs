using System.Runtime.CompilerServices;
using CushtyUI.Text;

namespace CushtyUI;

/// <summary>
/// Zero-allocation UI font weight/style helpers that follow <see cref="Forge.UI.Cushty.ForgeFonts"/> runtime
/// font switching instead of CushtyUI's built-in <see cref="FontId.WithBold"/> / <see cref="FontId.WithItalic"/>
/// (which hardcode startup slots 0..7).
/// </summary>
internal static class ForgeFontElementExtensions
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Element<TMsg> UiBold<TMsg>(this Element<TMsg> element, bool on = true) where TMsg : struct =>
        on ? element.Font(Forge.UI.Cushty.ForgeFonts.UiBold) : element;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Element<TMsg> UiItalic<TMsg>(this Element<TMsg> element, bool on = true) where TMsg : struct =>
        on ? element.Font(Forge.UI.Cushty.ForgeFonts.UiItalic) : element;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Element<TMsg> UiBoldItalic<TMsg>(this Element<TMsg> element, bool on = true) where TMsg : struct =>
        on ? element.Font(Forge.UI.Cushty.ForgeFonts.UiBoldItalic) : element;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Container<TMsg> UiBold<TMsg>(this Container<TMsg> container, bool on = true) where TMsg : struct =>
        on ? container.Font(Forge.UI.Cushty.ForgeFonts.UiBold) : container;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Container<TMsg> UiItalic<TMsg>(this Container<TMsg> container, bool on = true) where TMsg : struct =>
        on ? container.Font(Forge.UI.Cushty.ForgeFonts.UiItalic) : container;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Container<TMsg> UiBoldItalic<TMsg>(this Container<TMsg> container, bool on = true) where TMsg : struct =>
        on ? container.Font(Forge.UI.Cushty.ForgeFonts.UiBoldItalic) : container;
}
