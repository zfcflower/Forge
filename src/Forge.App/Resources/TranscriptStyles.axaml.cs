using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace Forge.App.Resources;

/// <summary>The transcript's own style sheet; see <c>Resources/TranscriptStyles.axaml</c>.</summary>
public partial class TranscriptStyles : Styles
{
    public TranscriptStyles()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
