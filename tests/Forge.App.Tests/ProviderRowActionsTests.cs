using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.Settings;
using Forge.App.Workbench.Controls;
using Forge.Core.Providers;
using Xunit;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Forge.App.Tests;

/// <summary>
/// The connected provider row's edit and delete actions are icon buttons at the right end of the row, and delete asks
/// through one modal confirmation: cancelling keeps the provider, confirming removes it from the page and from settings.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ProviderRowActionsTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-provider-row-actions-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        TempDirectories.Delete(root);
    }

    [Fact]
    public Task Edit_and_delete_are_right_aligned_icon_buttons_and_delete_asks_before_removing() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var settingsPath = Path.Combine(root, "settings.json");
        var services = new ProviderServices(settingsPath, root, http);
        var definition = ProviderDefinition
            .FromPreset(ProviderPresets.Custom, "gateway", credentialKind: ProviderCredentialKind.ApiKey) with
        {
            DisplayName = "Gateway",
            BaseUrl = "https://gateway.example/v1",
        };
        await services.SaveAsync(
            [definition],
            definition.Id,
            services.Catalog.DefaultContextWindow,
            cancellationToken: ct).ConfigureAwait(true);
        // The live page receives catalog notifications through the dispatcher; a synchronous post here would rebuild the
        // UI-bound rows from whatever thread finished the file write.
        using var page = new ProvidersSettingsViewModel(services, post: action => Dispatcher.UIThread.Post(action));
        page.Reload();
        var view = new ProvidersSettingsView { DataContext = page };
        var window = new Window { Width = 1100, Height = 700, Content = view };
        window.Show();
        SharedUi.Settle(window);
        try
        {
            var row = Assert.Single(page.Rows);
            var edit = window.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetAutomationId(button) == row.Id);
            var delete = window.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetAutomationId(button) == $"provider-delete-{row.Id}");
            var models = window.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(AutomationProperties.GetName(button), row.ModelsLabel));

            // Icon-only actions: one glyph, no label text, and the tooltip and accessible name keep the row's wording.
            Assert.Single(edit.GetVisualDescendants().OfType<FluentIcon>());
            Assert.Empty(edit.GetVisualDescendants().OfType<TextBlock>());
            Assert.Equal(ProviderStrings.ProvidersRowEdit, ToolTip.GetTip(edit));
            Assert.Equal(ProviderStrings.ProvidersRowEdit, AutomationProperties.GetName(edit));
            Assert.Single(delete.GetVisualDescendants().OfType<FluentIcon>());
            Assert.Empty(delete.GetVisualDescendants().OfType<TextBlock>());
            Assert.Equal(ProviderStrings.ProvidersRowDelete, ToolTip.GetTip(delete));
            Assert.Equal(ProviderStrings.ProvidersRowDelete, AutomationProperties.GetName(delete));

            // Both sit at the right end of the row, in edit-then-delete order after the model list action, and delete's
            // right edge meets the row's padded edge: nothing trails the actions.
            var editX = edit.TranslatePoint(default, window)!.Value.X;
            var deleteX = delete.TranslatePoint(default, window)!.Value.X;
            var modelsX = models.TranslatePoint(default, window)!.Value.X;
            Assert.True(editX > modelsX, $"edit ({editX}) should be right of models ({modelsX})");
            Assert.True(deleteX > editX, $"delete ({deleteX}) should be right of edit ({editX})");
            var rowBorder = delete.GetVisualAncestors().OfType<Border>()
                .First(border => border.Classes.Contains("provider-row"));
            var rowRight = rowBorder.TranslatePoint(new Point(rowBorder.Bounds.Width, 0), window)!.Value.X;
            var deleteRight = delete.TranslatePoint(new Point(delete.Bounds.Width, 0), window)!.Value.X;
            Assert.InRange(Math.Abs(deleteRight - (rowRight - rowBorder.Padding.Right)), 0, 1);

            // The first click asks; cancelling leaves the provider in place.
            delete.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            SharedUi.Settle(window);
            var dialog = Assert.Single(window.OwnedWindows);
            Assert.Single(
                dialog.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text == ProviderStrings.ProvidersDeleteConfirmMessage(row.Name));
            var cancel = dialog.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Content, ShellStrings.DialogCancel));
            cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            SharedUi.Settle(window);
            Assert.Empty(window.OwnedWindows);
            Assert.Single(page.Rows);
            Assert.Contains("gateway", await File.ReadAllTextAsync(settingsPath, ct).ConfigureAwait(true), StringComparison.Ordinal);

            // Closing the dialog without an answer (Esc / the close box) is not a confirmation either.
            delete.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            SharedUi.Settle(window);
            Assert.Single(window.OwnedWindows).Close();
            SharedUi.Settle(window);
            Assert.Empty(window.OwnedWindows);
            Assert.Single(page.Rows);
            Assert.Contains("gateway", await File.ReadAllTextAsync(settingsPath, ct).ConfigureAwait(true), StringComparison.Ordinal);

            // The next click confirms; the provider leaves the page and the stored file.
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? sender, EventArgs e) => changed.TrySetResult();
            services.Changed += OnChanged;
            delete.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            SharedUi.Settle(window);
            var second = Assert.Single(window.OwnedWindows);
            var confirm = second.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Content, ProviderStrings.ProvidersDeleteConfirmAction));
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(true);
            SharedUi.Settle(window);
            services.Changed -= OnChanged;
            Assert.Empty(window.OwnedWindows);
            Assert.Empty(page.Rows);
            Assert.DoesNotContain("gateway", await File.ReadAllTextAsync(settingsPath, ct).ConfigureAwait(true), StringComparison.Ordinal);
        }
        finally
        {
            window.Close();
        }
    });
}
