using CushtyUI;
using CushtyUI.Hosting;
using CushtyUI.Platform;
using Forge.App.Backend;
using Forge.App.Localization;
using Forge.App.UI.Prototype;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

public sealed class ComposerPreeditTests
{
    [Fact]
    public async Task Starting_an_ime_composition_replaces_the_selected_text_immediately()
    {
        var tempRoot = TempDirectories.Create("forge-composer-preedit-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var dataDir = Path.Combine(tempRoot, "data");
            var wsDir = Path.Combine(tempRoot, "ws");
            var generalDir = Path.Combine(tempRoot, "general");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(generalDir);
            var paths = new ForgeAppPaths(dataDir, Path.Combine(dataDir, "settings.json"), wsDir, generalDir);
            using var app = new ForgeWorkbenchPrototypeApp(paths.UserDataDirectory, paths.WorkspaceDirectory);
            using var host = new HeadlessHost(app, new HeadlessOptions
            {
                Width = 1200,
                Height = 800,
                MinWidth = 900,
                MinHeight = 560,
                Frame = WindowFrame.Custom,
                Language = "zh-CN",
                Render = false,
            });
            await app.WaitForInitialBackendLoadAsync().WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(true);
            host.Pump();
            Assert.True(app.IsBackendLoadedForTest, "Expected the window's initial backend load to finish before driving the composer");
            app.ApplyLanguageForTest("zh-Hans");
            host.Settle();

            host.Focus(Loc.Instance["session.messageName"], Role.TextField);
            host.Type("abcdefghi");
            host.Key(Keys.Home, KeyModifiers.Ctrl);
            for (var i = 0; i < 3; i++)
            {
                host.Key(Keys.Right);
            }

            for (var i = 0; i < 3; i++)
            {
                host.Key(Keys.Right, KeyModifiers.Shift);
            }

            Assert.Equal("abcdefghi", app.ComposerTextForTest);

            var editing = new PlatformEvent
            {
                Kind = PlatformEventKind.TextEditing,
                EditCursor = 2,
            };
            editing.SetText("ni");
            host.Post(editing);
            host.Pump();

            Assert.Equal("abcghi", app.ComposerTextForTest);

            var commit = new PlatformEvent
            {
                Kind = PlatformEventKind.TextInput,
            };
            commit.SetText("你");
            host.Post(commit);
            host.Pump();

            Assert.Equal("abc你ghi", app.ComposerTextForTest);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }
}
