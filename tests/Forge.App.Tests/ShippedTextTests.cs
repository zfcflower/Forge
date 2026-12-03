using Forge.App.Localization;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The texts the app actually shows, pinned as literals. The generator's own tests run on synthetic tables, so before this
/// file nothing would fail if a shipped <c>&lt;value&gt;</c> were gutted or a plural placeholder were swapped — the two
/// riskiest things this migration touched. The expectations are written out on purpose: read them, do not regenerate them.
/// <para>Plural forms matter twice over: <c>{0}</c> is always the count, and a group with no other placeholder still has to
/// substitute it (a run that skipped <c>string.Format</c> used to render a literal <c>{0}</c>).</para>
/// <para>Switching the language changes it for the whole process, so these cases run in the non-parallel UI collection and
/// put back the pinned language (<see cref="TestUiLanguage"/>) when each one ends. A switch also refreshes every binding to
/// <c>Loc</c> that controls of earlier UI tests still hold, so it runs on the headless UI thread inside a test's scope: from
/// any other thread that refresh binds Avalonia's render scheduler into the process-wide locator with a dispatcher that is
/// gone by the next test, and every later window stops drawing - and stops being hit by pointer input.</para>
/// </summary>
[Collection("forge-app-ui")]
public sealed class ShippedTextTests
{
    private static readonly string[] ShippedLanguages = ["zh-Hans", "en"];

    [Theory]
    [InlineData("zh-Hans")]
    [InlineData("en")]
    public Task A_plural_whose_only_placeholder_is_the_count_still_formats_it(string tag) => OnUiThread(() =>
    {
        Loc.Instance.Apply(tag);

        var expected = string.Equals(tag, "zh-Hans", StringComparison.Ordinal) ? "3 个文件" : "3 files";
        Assert.Equal(expected, InspectorStrings.ChangesSummaryFiles(3));
        Assert.DoesNotContain("{0}", InspectorStrings.ChangesSummaryFiles(3), StringComparison.Ordinal);
    });

    [Fact]
    public Task A_plural_with_a_second_placeholder_keeps_its_arguments_in_order() => OnUiThread(() =>
    {
        // files.preview.notebook.caption: "{1} · {0} cells" — the count is {0}, the file name is {1}.
        Loc.Instance.Apply("en");
        Assert.Equal("report.ipynb · 3 cells", PreviewStrings.FilesPreviewNotebookCaption(3, LocText.Literal("report.ipynb")));

        Loc.Instance.Apply("zh-Hans");
        Assert.Equal("report.ipynb · 3 个单元格", PreviewStrings.FilesPreviewNotebookCaption(3, LocText.Literal("report.ipynb")));
    });

    [Fact]
    public Task A_shipped_text_reads_as_the_translation_file_says() => OnUiThread(() =>
    {
        Loc.Instance.Apply("zh-Hans");
        Assert.Equal("3 行未改动", DiffStrings.ChangesDiffUnmodified(3));
        Assert.Equal("问题", QuestionsStrings.QuestionsCardTitle);

        Loc.Instance.Apply("en");
        Assert.Equal("3 unmodified lines", DiffStrings.ChangesDiffUnmodified(3));
        Assert.Equal("Questions", QuestionsStrings.QuestionsCardTitle);
    });

    [Fact]
    public void A_key_kept_as_data_is_the_same_text_its_accessor_builds()
    {
        // Equal texts compare equal however they were built: a stored key and the generated accessor name one text.
        Assert.Equal(QuestionsStrings.QuestionsCardTitleText(), new LocText(QuestionsStrings.Keys.QuestionsCardTitle));
    }

    [Fact]
    public Task Every_plural_group_renders_its_count_and_leaves_no_placeholder_behind() => OnUiThread(() =>
    {
        foreach (var tag in ShippedLanguages)
        {
            Loc.Instance.Apply(tag);
            var hits = new List<string>();
            for (var group = 0; group < LocTable.PluralGroupCount; group++)
            {
                // Extra arguments are ignored by string.Format, so this reaches every group whatever its arity.
                var text = new LocText(group, 7, ["a", "b", "c"]).Resolve();
                if (text.Contains('{') || text.Length == 0)
                {
                    hits.Add($"{tag}: plural group {group} rendered '{text}'");
                }
            }

            Assert.True(hits.Count == 0, string.Join(Environment.NewLine, hits));
        }
    });

    /// <summary>Runs <paramref name="body"/> on the headless UI thread and puts the pinned language back when it ends.</summary>
    private static Task OnUiThread(Action body) => SharedUi.RunAsync(() =>
    {
        try
        {
            body();
        }
        finally
        {
            TestUiLanguage.Pin();
        }

        return Task.CompletedTask;
    });
}
