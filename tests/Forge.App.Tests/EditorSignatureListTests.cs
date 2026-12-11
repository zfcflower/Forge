using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.LogicalTree;
using AvaloniaEdit;
using Forge.App.Editing;
using Forge.App.Views;
using Xunit;
using EditorDocument = AvaloniaEdit.Document.TextDocument;

namespace Forge.App.Tests;

/// <summary>
/// The overload list shows every signature the server named, selects the one the arguments match, and browsing it is
/// read-only: ↑/↓ and clicks move the highlight and open that row's documentation, nothing else. The list used to show one
/// signature with an "n/m" badge, so the other overloads were invisible.
/// </summary>
[Collection("forge-app-ui")]
public sealed class EditorSignatureListTests
{
    private static EditorSignatureList NewList() =>
        new(new TextEditor { Document = new EditorDocument("Add(1, 2);\n") });

    private static EditorSignatureHelp Help(int active) => new(
        Version: 0,
        Signatures:
        [
            new EditorSignature("int Add(int left, int right)", 8, 11, "两个 32 位整数相加"),
            new EditorSignature("double Add(double left, double right)", 11, 14, "浮点相加"),
            new EditorSignature("decimal Add(decimal left, decimal right)", 14, 17, null),
        ],
        ActiveIndex: active);

    [Fact]
    public Task Every_overload_is_listed_and_browsing_only_moves_the_highlight() => SharedUi.RunAsync(() =>
    {
        var list = NewList();

        Assert.True(list.Show(Help(1)));
        Assert.Equal(3, list.Count);
        Assert.Equal(1, list.ActiveIndex);

        var labels = list.GetLogicalDescendants()
            .OfType<TextBlock>()
            .Select(block => string.Concat(block.Inlines?.OfType<Run>().Select(run => run.Text) ?? []))
            .ToList();
        Assert.Contains("int Add(int left, int right)", labels);
        Assert.Contains("double Add(double left, double right)", labels);
        Assert.Contains("decimal Add(decimal left, decimal right)", labels);

        // Only the active row's documentation is open.
        Assert.Contains(list.GetLogicalDescendants().OfType<TextBlock>(), b => b.Text == "浮点相加" && b.IsVisible);
        Assert.Contains(list.GetLogicalDescendants().OfType<TextBlock>(), b => b.Text == "两个 32 位整数相加" && !b.IsVisible);

        list.Move(1);
        Assert.Equal(2, list.ActiveIndex);
        list.Move(9);
        Assert.Equal(2, list.ActiveIndex);
        list.Move(-9);
        Assert.Equal(0, list.ActiveIndex);

        return Task.CompletedTask;
    });

    [Fact]
    public Task An_empty_answer_leaves_no_list_to_show() => SharedUi.RunAsync(() =>
    {
        var list = NewList();

        Assert.False(list.Show(new EditorSignatureHelp(Version: 0, Signatures: [], ActiveIndex: 0)));
        Assert.Equal(0, list.Count);
        Assert.Equal(-1, list.ActiveIndex);

        return Task.CompletedTask;
    });
}
