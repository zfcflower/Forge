using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Forge.App.ViewModels;
using Forge.App.Workbench.Controls;
using Forge.App.Views;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;
using TextBox = Avalonia.Controls.TextBox;

namespace Forge.App.Tests;

/// <summary>
/// The TODO panel's input row is one band: the plan button, the field and the add button share one height and one vertical
/// centre, so the two glyphs read on the same line as the placeholder. The defect this pins: the field carried a 22 px floor
/// and left its content alignment at the default, so the one line of text sat at the top of a 24 px row while both icon buttons
/// centred their glyphs - the row looked like two rows 2 px apart.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TodoInputRowGeometryTests : IDisposable
{
    private readonly string dir = TempDirectories.Create("forge-todo-row-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    [Fact]
    public Task The_input_row_is_one_band_with_one_centre_line() => SharedUi.RunAsync(async () =>
    {
        var store = TempDirectories.Todos(dir);
        using var panel = new TodoListViewModel(store);
        panel.Attach("s1");
        await panel.RefreshAsync(CancellationToken.None);

        var window = new Window { Width = 360, Height = 480, Content = new TodoToolView { DataContext = panel } };
        window.Show();
        SharedUi.Settle(window);

        var box = window.GetVisualDescendants().OfType<TextBox>()
            .Single(text => AutomationProperties.GetAutomationId(text) == "new-task");
        var plan = window.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetAutomationId(button) == "plan-open");
        var add = window.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetAutomationId(button) == "todo-add");
        var line = box.GetVisualDescendants().OfType<TextPresenter>().Single();
        var planGlyph = plan.GetVisualDescendants().OfType<FluentIcon>().Single();
        var addGlyph = add.GetVisualDescendants().OfType<FluentIcon>().Single();

        double Centre(Visual visual) => visual.TranslatePoint(default, window)!.Value.Y + (visual.Bounds.Height / 2);

        var parts = new (string Name, Visual Visual)[]
        {
            ("field", box),
            ("field text", line),
            ("plan button", plan),
            ("plan glyph", planGlyph),
            ("add button", add),
            ("add glyph", addGlyph),
        };

        // One height for the three things in the row, so no part is centred inside a taller or shorter neighbour.
        Assert.Equal(24, box.Bounds.Height);
        Assert.Equal(24, plan.Bounds.Height);
        Assert.Equal(24, add.Bounds.Height);

        // …and one centre line for all of them, the text included: a top-aligned presenter would sit ~2.5 px high here.
        var centre = Centre(plan);
        foreach (var (name, visual) in parts)
        {
            Assert.True(
                Math.Abs(Centre(visual) - centre) <= 0.5,
                $"{name} centres at {Centre(visual):0.##}, the row's centre is {centre:0.##}");
        }

        // The field's line is centred by the template's own binding (`PART_TextPresenter` takes its VerticalAlignment from
        // this property), which is what a box of the row's height needs; left at the default the presenter is stretched and
        // draws its one line at the top of the band, and measuring the presenter's own bounds cannot see that.
        Assert.Equal(VerticalAlignment.Center, box.VerticalContentAlignment);

        window.Close();
    });
}
