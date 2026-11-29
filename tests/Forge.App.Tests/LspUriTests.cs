using Forge.Editor.Lsp;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Servers spell the same Windows file differently. tsserver writes <c>file:///c%3A/…</c>; reading that as another file made
/// every JavaScript diagnostic look like it belonged to some other document, so no squiggle was ever drawn.
/// </summary>
public sealed class LspUriTests
{
    private const string Path = @"C:\Users\dev\app\main.js";

    [Theory]
    [InlineData("file:///C:/Users/dev/app/main.js")]
    [InlineData("file:///c:/Users/dev/app/main.js")]
    [InlineData("file:///c%3A/Users/dev/app/main.js")]
    public void Every_spelling_of_a_Windows_drive_URI_is_the_same_file(string uri)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Drive-letter URIs only exist on Windows.");

        Assert.True(LspUri.SameFile(uri, Path));
        Assert.Equal(Path, LspUri.ToPath(uri), ignoreCase: true);
    }

    [Fact]
    public void Diagnostics_stored_under_the_servers_spelling_are_found_by_path()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Drive-letter URIs only exist on Windows.");
        var store = new DiagnosticsStore();
        store.Update("file:///c%3A/Users/dev/app/main.js", null, []);

        Assert.Equal("file:///c%3A/Users/dev/app/main.js", store.GetForPath(Path)?.Uri);
        Assert.Null(store.GetForPath(@"C:\Users\dev\app\other.js"));
    }
}
