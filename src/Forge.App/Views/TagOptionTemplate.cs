using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;

namespace Forge.App.Views;

/// <summary>
/// The picker's row template: recycles a <see cref="TagOptionRow"/> that scrolled out of view instead of building a second one.
/// <para>Avalonia's <c>FuncDataTemplate</c> can only say "this control may be recycled" - it never hands the existing control
/// back - so the reuse itself lives here: the generator's recycled container comes in as <c>existing</c> and is re-pointed at the
/// new item. That is what keeps a 400-row catalogue's container count at a screenful however far it is scrolled.</para>
/// </summary>
internal sealed class TagOptionTemplate(EventHandler<RoutedEventArgs> clicked) : IRecyclingDataTemplate
{
    public bool Match(object? data) => data is ITagItem;

    public Control? Build(object? data) => Build(data, null);

    /// <summary>Reuses <paramref name="existing"/> when it is one of ours, otherwise builds the row (and hooks its click once).</summary>
    public Control? Build(object? data, Control? existing)
    {
        if (data is not ITagItem item)
        {
            return null;
        }

        if (existing is TagOptionRow recycled)
        {
            recycled.Show(item);
            return recycled;
        }

        var row = new TagOptionRow();
        row.Click += clicked;
        row.Show(item);
        return row;
    }
}
