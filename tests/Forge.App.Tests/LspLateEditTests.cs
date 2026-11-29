using AvaloniaEdit.Document;
using Forge.App.Editing;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// An accepted completion item whose import arrives after the text went in: the edit's offsets are those of the request, so
/// it has to land where that position is now, through the user's typing and through the insertion itself.
/// </summary>
public sealed class LspLateEditTests
{
    [Fact]
    public void A_late_import_at_the_top_lands_there_after_typing_and_after_the_insertion_moved_the_text()
    {
        var document = new TextDocument("Fo");
        var popup = new EditorLspChangeLog(document);
        document.Insert(2, "o");
        popup.Dispose();
        var after = new EditorLspChangeLog(document);
        document.Replace(0, 3, "Foo()");

        var applied = EditorLspEditApplier.TryApplyLate(document, [new EditorLspEdit(0, 0, "import;\n")], popup, after);

        Assert.True(applied);
        Assert.Equal("import;\nFoo()", document.Text);
        after.Dispose();
    }

    [Fact]
    public void A_late_edit_over_text_that_has_since_been_rewritten_is_refused_and_changes_nothing()
    {
        var document = new TextDocument("let abc");
        var popup = new EditorLspChangeLog(document);
        document.Replace(4, 3, "xyz");
        popup.Dispose();
        var after = new EditorLspChangeLog(document);

        var applied = EditorLspEditApplier.TryApplyLate(document, [new EditorLspEdit(4, 7, "def")], popup, after);

        Assert.False(applied);
        Assert.Equal("let xyz", document.Text);
        after.Dispose();
    }
}
