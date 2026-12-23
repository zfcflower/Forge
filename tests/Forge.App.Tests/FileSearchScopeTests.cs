using Forge.App.Services;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The directory scope of the shared file matcher: a query naming a directory and a slash only lists what sits below
/// that directory, in both the palette's file source and the composer's <c>@</c> picker.
/// </summary>
public sealed class FileSearchScopeTests
{
    private static string?[] PaletteFiles(string[] files, string query) =>
        [.. PaletteSources.Files(files, query, 50).Select(item => item.Path)];

    [Fact]
    public void A_trailing_slash_lists_only_entries_below_that_directory()
    {
        string[] files = ["src/a.cs", "src/nested/b.cs", "tests/src/c.cs", "docs/a.cs", "mysrc/a.cs", "season/recipe/cook.cs"];

        Assert.Equal(
            ["src/a.cs", "tests/src/c.cs", "src/nested/b.cs"],
            PaletteFiles(files, "src/"));
        Assert.Equal(["docs/a.cs"], PaletteFiles(files, "docs/"));
    }

    [Fact]
    public void A_directory_that_matches_nothing_lists_nothing_instead_of_falling_back()
    {
        string[] files = ["src/a.cs", "src/nested/b.cs", "tests/src/c.cs", "docs/a.cs"];

        Assert.Empty(PaletteFiles(files, "srcc/"));
        Assert.Empty(PaletteFiles(files, "sr/"));
    }

    [Fact]
    public void Text_after_the_slash_ranks_only_the_remainder_below_the_directory()
    {
        string[] files = ["src/Palette.cs", "src/Sub/PaletteExtra.cs", "src/Sub/MyPalette.cs", "docs/Palette.cs", "docs/srcx/pal.cs"];

        Assert.Equal(
            ["src/Palette.cs", "src/Sub/PaletteExtra.cs", "src/Sub/MyPalette.cs"],
            PaletteFiles(files, "src/pal"));
    }

    [Fact]
    public void A_deeper_directory_query_narrows_to_that_nested_directory()
    {
        string[] files = ["src/Forge.App/Views/PaletteView.axaml", "src/Forge.App/Views.bak/PaletteView.axaml", "src/Forge.App/Palette.cs"];

        Assert.Equal(
            ["src/Forge.App/Views/PaletteView.axaml"],
            PaletteFiles(files, "src/forge.app/views/"));
    }

    [Fact]
    public void The_mention_picker_offers_the_contents_of_a_named_directory_but_not_the_directory_row_itself()
    {
        string[] files = ["src/a.cs", "src/Views/b.cs", "other/c.cs", "mysrc/a.cs"];
        var directories = ComposerSuggestions.DirectoriesOf(files);

        var scoped = ComposerSuggestions.FilterMentionPaths(files, directories, "src/");

        Assert.Equal(
            [("src/a.cs", false), ("src/Views", true), ("src/Views/b.cs", false)],
            scoped);
    }

    [Fact]
    public void A_query_without_a_slash_still_matches_the_whole_path()
    {
        string[] files = ["src/a.cs", "tests/src/c.cs", "docs/a.cs"];

        Assert.Equal(["src/a.cs", "tests/src/c.cs"], PaletteFiles(files, "src"));
    }

    [Fact]
    public void A_remainder_that_matches_nothing_but_its_characters_in_order_still_lists()
    {
        string[] files = ["src/Component.cs", "src/Other.cs"];

        Assert.Equal(["src/Component.cs"], PaletteFiles(files, "src/cmp"));
        Assert.Equal(["src/Component.cs"], PaletteFiles(files, "cmp"));
    }

    [Fact]
    public void Repeated_and_bare_slashes_name_the_same_scope()
    {
        string[] files = ["src/Palette.cs", "src/Other.cs", "foo.cs", "a/bar.cs"];

        Assert.Equal(["src/Palette.cs"], PaletteFiles(files, "src//pal"));
        Assert.Equal(["src/Other.cs", "src/Palette.cs"], PaletteFiles(files, "src//"));
        Assert.Equal(["foo.cs", "a/bar.cs", "src/Other.cs", "src/Palette.cs"], PaletteFiles(files, "/"));
    }

    [Fact]
    public void A_leading_slash_scopes_nothing_and_a_backslash_is_a_separator_too()
    {
        string[] files = ["foo.cs", "a/foo.cs", "a/bar.cs"];

        Assert.Equal(["foo.cs", "a/foo.cs"], PaletteFiles(files, "/foo"));
        Assert.Equal(["a/foo.cs"], PaletteFiles(files, "a\\foo"));
    }
}