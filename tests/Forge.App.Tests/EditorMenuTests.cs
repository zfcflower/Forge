using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Controls.Presenters;
using Avalonia.VisualTree;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The editor menu is built once per host and refreshed as it opens. That is what keeps the second level fast — a rebuilt tree
/// re-applied every row template and opened the "显示" submenu in 30–40 ms, a refreshed one opens it in ≈8 ms — so the rows must
/// stay the same instances across openings and must still read the state at each one. Its glyphs are the app's icon size (12),
/// the project tree's new-session glyph, not Fluent's 16 box and 8×16 chevron.
/// </summary>
[Collection("forge-app-ui")]
public sealed class EditorMenuTests
{
    [Fact]
    public Task The_rows_survive_reopening_and_still_read_the_state_and_the_glyphs_are_the_icon_size() =>
        SharedUi.RunAsync(async () =>
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(Path.GetTempPath(), "forge-editor-menu-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var file = Path.Combine(root, "a.js");
            await File.WriteAllTextAsync(file, "let a = 1;\n", ct);

            var model = FileDocumentViewModel.Create();
            model.Workspace = root;
            await model.LoadAsync(file, ct);
            model.WrapLines = true;

            var view = new FileDocumentView { DataContext = model };
            var window = new Window { Width = 1200, Height = 700, Content = view };
            window.Show();
            SharedUi.Settle(window);
            try
            {
                var button = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "EditorMenuButton");
                var flyout = Assert.IsType<MenuFlyout>(button.Flyout);
                flyout.ShowAt(button);
                SharedUi.Settle(window);

                var display = flyout.Items.OfType<MenuItem>()
                    .Single(item => AutomationProperties.GetAutomationId(item) == "editor-menu-display");
                var wrap = display.Items.OfType<MenuItem>()
                    .Single(item => AutomationProperties.GetAutomationId(item) == "editor-toggle-wrap");
                Assert.True(wrap.IsChecked);

                display.IsSubMenuOpen = true;
                SharedUi.Settle(window);

                // The chevron is the framework's 8×16 Path in the template; the tick sits in its 16 box. Both read 8.
                var chevron = display.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>()
                    .Single(shape => shape.Name == "PART_ChevronPath");
                Assert.Equal(8, chevron.Bounds.Width, 1);
                Assert.Equal(8, chevron.Bounds.Height, 1);
                var tick = wrap.GetVisualDescendants().OfType<ContentControl>()
                    .Single(control => control.Name == "PART_ToggleIconPresenter");
                Assert.Equal(8, tick.Bounds.Width, 1);
                Assert.Equal(8, tick.Bounds.Height, 1);

                // The box alone could still draw a 16-wide tick: the Viewbox it holds is DownOnly, so the rendered width has to
                // be the box's, not the template glyph's own 16.
                var viewbox = Assert.Single(tick.GetVisualDescendants().OfType<Viewbox>());
                Assert.Equal(8, viewbox.Bounds.Width, 1);

                // The setting changes, the menu closes and opens again: same rows, new state.
                model.WrapLines = false;
                display.IsSubMenuOpen = false;
                flyout.Hide();
                SharedUi.Settle(window);
                flyout.ShowAt(button);
                SharedUi.Settle(window);

                var reopened = flyout.Items.OfType<MenuItem>()
                    .Single(item => AutomationProperties.GetAutomationId(item) == "editor-menu-display");
                Assert.Same(display, reopened);
                Assert.Same(wrap, reopened.Items.OfType<MenuItem>()
                    .Single(item => AutomationProperties.GetAutomationId(item) == "editor-toggle-wrap"));
                Assert.False(wrap.IsChecked);

                flyout.Hide();
                SharedUi.Settle(window);

                // The editor's own right-click menu: every right click opens it, including one made while it is up.
                for (var round = 1; round <= 3; round++)
                {
                    var editor = view.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>().Single();
                    var point = editor.TranslatePoint(new Point(120, 60), window)!.Value;
                    window.MouseDown(point, MouseButton.Right, RawInputModifiers.None);
                    window.MouseUp(point, MouseButton.Right, RawInputModifiers.None);
                    SharedUi.Settle(window);
                    var presenter = Assert.Single(window.GetVisualDescendants().OfType<MenuFlyoutPresenter>());
                    Assert.Contains(
                        presenter.GetVisualDescendants().OfType<MenuItem>(),
                        item => AutomationProperties.GetAutomationId(item) == "editor-menu-find");
                }

                window.Close();
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        });

    [Fact]
    public Task The_code_submenu_lists_the_language_server_commands_with_their_gestures() =>
        SharedUi.RunAsync(async () =>
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(Path.GetTempPath(), "forge-editor-menu-code-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var file = Path.Combine(root, "a.cs");
            await File.WriteAllTextAsync(file, "class C { }\n", ct);
            try
            {
                var model = FileDocumentViewModel.Create();
                model.Workspace = root;
                await model.LoadAsync(file, ct);
                var view = new FileDocumentView { DataContext = model };
                var window = new Window { Width = 1200, Height = 700, Content = view };
                window.Show();
                SharedUi.Settle(window);

                var button = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "EditorMenuButton");
                var flyout = Assert.IsType<MenuFlyout>(button.Flyout);
                flyout.ShowAt(button);
                SharedUi.Settle(window);

                var code = Assert.IsType<MenuItem>(flyout.Items.OfType<MenuItem>()
                    .Single(item => AutomationProperties.GetAutomationId(item) == "editor-menu-code"));
                Assert.Equal(Forge.App.Localization.Loc.Instance[Forge.App.Localization.EditorStrings.Keys.EditorMenuCode], code.Header);
                var ids = code.Items.OfType<MenuItem>().Select(item => AutomationProperties.GetAutomationId(item)).ToArray();
                Assert.Contains("editor-definition", ids);
                Assert.Contains("editor-references", ids);
                Assert.Contains("editor-rename", ids);
                Assert.Contains("editor-code-action", ids);
                Assert.Contains("editor-signature-help", ids);
                Assert.Contains("editor-completion", ids);
                Assert.Contains("editor-workspace-symbol", ids);

                var definition = code.Items.OfType<MenuItem>().Single(item => AutomationProperties.GetAutomationId(item) == "editor-definition");
                Assert.Equal(Key.F12, definition.InputGesture!.Key);
                Assert.Equal(KeyModifiers.None, definition.InputGesture.KeyModifiers);
                var signature = code.Items.OfType<MenuItem>().Single(item => AutomationProperties.GetAutomationId(item) == "editor-signature-help");
                Assert.Equal(Key.Space, signature.InputGesture!.Key);
                Assert.Equal(KeyModifiers.Control | KeyModifiers.Shift, signature.InputGesture.KeyModifiers);

                // The language server rows live only in the submenu: the root stays the clipboard/display list it was.
                Assert.DoesNotContain(flyout.Items.OfType<MenuItem>(), item => AutomationProperties.GetAutomationId(item) == "editor-definition");
                flyout.Hide();
                SharedUi.Settle(window);
                window.Close();
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        });
}