using System.Runtime.CompilerServices;
using CushtyUI.Text;

namespace Forge.App.UI.Theme;

/// <summary>
/// Zero-allocation UI font weight/style helpers that follow <see cref="ForgeFonts"/> runtime
/// font switching instead of CushtyUI's built-in <see cref="FontId.WithBold"/> / <see cref="FontId.WithItalic"/>
/// (which hardcode startup slots 0..7).
/// </summary>
internal static class ForgeFontElementExtensions
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Element<TMsg> UiBold<TMsg>(this Element<TMsg> element, bool on = true) where TMsg : struct =>
        on ? element.Font(ForgeFonts.UiBold) : element;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Element<TMsg> UiItalic<TMsg>(this Element<TMsg> element, bool on = true) where TMsg : struct =>
        on ? element.Font(ForgeFonts.UiItalic) : element;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Element<TMsg> UiBoldItalic<TMsg>(this Element<TMsg> element, bool on = true) where TMsg : struct =>
        on ? element.Font(ForgeFonts.UiBoldItalic) : element;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Container<TMsg> UiBold<TMsg>(this Container<TMsg> container, bool on = true) where TMsg : struct =>
        on ? container.Font(ForgeFonts.UiBold) : container;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Container<TMsg> UiItalic<TMsg>(this Container<TMsg> container, bool on = true) where TMsg : struct =>
        on ? container.Font(ForgeFonts.UiItalic) : container;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Container<TMsg> UiBoldItalic<TMsg>(this Container<TMsg> container, bool on = true) where TMsg : struct =>
        on ? container.Font(ForgeFonts.UiBoldItalic) : container;
}
