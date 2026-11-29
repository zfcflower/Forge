using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;

namespace Forge.App.Views;

/// <summary>
/// The logo mark in each theme's brand tier - the same art tinted twice. A bitmap cannot follow a theme the way a brush
/// can, and the brush alternative (alpha mask over <c>BrandActionBrush</c>) is shifted a device pixel off the element at
/// fractional desktop scaling, which clips the mark's right edge; an <see cref="Avalonia.Controls.Image"/> draws the bitmap
/// in the element's own transform, so the pair is what stays pixel-correct. Loaded once per process; the title row and the
/// home page both draw it.
/// </summary>
internal static class BrandLogo
{
    private static readonly Bitmap Light = Load("Assets/forge.png");
    private static readonly Bitmap Dark = Load("Assets/forge-dark.png");

    public static Bitmap For(ThemeVariant variant) => variant == ThemeVariant.Dark ? Dark : Light;

    private static Bitmap Load(string path) => new(AssetLoader.Open(new Uri($"avares://Forge.App/{path}")));
}
