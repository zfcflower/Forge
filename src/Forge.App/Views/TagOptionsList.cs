using Avalonia.Controls;
using Avalonia.Controls.Presenters;

namespace Forge.App.Views;

/// <summary>
/// The option list of a <see cref="TagField"/>'s picker: an <see cref="ItemsControl"/> whose containers may be recycled.
/// <para>A plain list keeps every container it ever realized — scrolling a catalogue of 400 rows ends up holding all 400
/// (≈ 50 MB, measured) even though only a screenful is on screen — because recycling is opt-in on Avalonia's generator and the
/// default key says "this item cannot be recycled". Two members turn that on: the key here, and a recycling template
/// (<see cref="TagField"/> builds the rows with one).</para>
/// </summary>
internal sealed class TagOptionsList : ItemsControl
{
    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey)
    {
        ArgumentNullException.ThrowIfNull(item);
        return NeedsContainer<ContentPresenter>(item, out recycleKey);
    }
}
