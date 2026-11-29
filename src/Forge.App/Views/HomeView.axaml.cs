using Avalonia.Controls;
using Avalonia.Data.Converters;

namespace Forge.App.Views;

/// <summary>The home page (<see cref="ViewModels.HomeViewModel"/>). Code-behind only paints the logo in the theme's tier.</summary>
public partial class HomeView : UserControl
{
    /// <summary>A card's width at the full 1120 px row (four cards, three 12 px gaps).</summary>
    private const double CardWidth = 271;
    private const double CardGap = 12;

    /// <summary>The row's width for that many cards, so fewer cards keep the full row's card width and sit centred.</summary>
    public static readonly FuncValueConverter<int, double> RowWidth = new(count => (count * CardWidth) + ((count - 1) * CardGap));

    public HomeView()
    {
        InitializeComponent();
        Logo.Source = BrandLogo.For(ActualThemeVariant);
        ActualThemeVariantChanged += (_, _) => Logo.Source = BrandLogo.For(ActualThemeVariant);
    }
}
