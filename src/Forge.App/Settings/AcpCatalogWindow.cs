using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Forge.Acp.Registry;
using Forge.App.Providers;
using Forge.Core.Providers;

namespace Forge.App.Settings;

/// <summary>
/// The ACP catalog dialog (forge-app-settings R6/R7/R9): the registry's agents with install/update, a hand-filled command
/// form, and 「测试/刷新模型」 for every ACP provider already connected. It owns its controls directly - the catalog is a
/// list of actions, not a bound form - and every action goes through <see cref="ProviderServices"/> so the same installer,
/// probe and save path the settings page uses runs here.
/// </summary>
internal sealed class AcpCatalogWindow : Window
{
    private readonly ProvidersSettingsViewModel page;
    private readonly StackPanel registryRows = new() { Spacing = 6 };
    private readonly StackPanel providerRows = new() { Spacing = 6 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox name = new() { PlaceholderText = "Name" };
    private readonly TextBox command = new() { PlaceholderText = "Command (npx, uvx or an installed agent path)" };
    private readonly TextBox arguments = new() { PlaceholderText = "Arguments" };
    private readonly TextBox environment = new() { PlaceholderText = "Environment: KEY=VALUE per line", AcceptsReturn = true, Height = 60 };
    private readonly TextBox dataDirectory = new() { PlaceholderText = "Data directory (optional)" };
    private IReadOnlyList<AcpRegistryEntry> entries = [];

    public AcpCatalogWindow(ProvidersSettingsViewModel page)
    {
        ArgumentNullException.ThrowIfNull(page);
        this.page = page;
        Title = "ACP agents";
        Width = 720;
        Height = 640;
        CanResize = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var stack = new StackPanel { Spacing = 12, Margin = new Thickness(16) };
        stack.Children.Add(Header("ACP catalog"));
        stack.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "Agents from the ACP registry install under the data directory and are verified by SHA-256. npx/uvx entries only record the command.",
            Classes = { "caption" },
        });
        stack.Children.Add(registryRows);
        stack.Children.Add(Header("Add by command"));
        stack.Children.Add(name);
        stack.Children.Add(command);
        stack.Children.Add(arguments);
        stack.Children.Add(environment);
        stack.Children.Add(dataDirectory);
        var manualButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        manualButtons.Children.Add(ActionButton("Add provider", AddManualAsync, primary: true));
        stack.Children.Add(manualButtons);
        stack.Children.Add(Header("Connected ACP providers"));
        stack.Children.Add(providerRows);
        stack.Children.Add(status);
        var close = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var closeButton = new Button { Content = "Close" };
        closeButton.Click += (_, _) => Close();
        close.Children.Add(closeButton);
        stack.Children.Add(close);

        Content = new ScrollViewer { Content = stack };
        Opened += async (_, _) => await RefreshAsync();
    }

    private static TextBlock Header(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold };

    private static Button ActionButton(string text, Func<Task> action, bool primary = false)
    {
        var button = new Button { Content = text };
        if (primary)
        {
            button.Classes.Add("primary");
        }

        button.Click += async (_, _) => await action();
        return button;
    }

    private void Show(string message) => Dispatcher.UIThread.Post(() => status.Text = message);

    private async Task RefreshAsync()
    {
        try
        {
            var index = await page.Services.LoadAcpRegistryAsync();
            entries = index.Entries;
            Show(index.Stale
                ? $"Registry unavailable or stale ({index.ReadAt:u}); showing the cached list."
                : $"Registry: {entries.Count} agents (read {index.ReadAt:u}).");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            entries = [];
            Show($"The ACP registry could not be read: {exception.Message}");
        }

        var installed = page.Services.AcpInstaller.Installed();
        registryRows.Children.Clear();
        if (entries.Count == 0)
        {
            registryRows.Children.Add(new TextBlock { Text = "No registry entries available.", Classes = { "caption" } });
        }

        foreach (var entry in entries)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            var installedOf = page.Services.AcpInstaller.InstalledOf(entry.Id, AcpRegistryDocument.PlatformOf());
            var state = installedOf is null
                ? "not installed"
                : string.Equals(installedOf.Version, entry.Version, StringComparison.Ordinal) ? $"installed {installedOf.Version}" : $"installed {installedOf.Version} - update available ({entry.Version})";
            var label = new StackPanel { Spacing = 2 };
            label.Children.Add(new TextBlock { Text = $"{entry.Name} · {entry.Version}" });
            label.Children.Add(new TextBlock { Text = $"{entry.Description} [{state}]", TextWrapping = TextWrapping.Wrap, Classes = { "caption" } });
            row.Children.Add(label);
            var install = ActionButton(installedOf is null ? "Install" : "Update", () => InstallAsync(entry), primary: installedOf is null);
            Grid.SetColumn(install, 1);
            row.Children.Add(install);
            registryRows.Children.Add(row);
        }

        providerRows.Children.Clear();
        var connected = page.Services.Catalog.Providers.Where(static provider => provider.Protocol == ProviderProtocol.Acp).ToList();
        if (connected.Count == 0)
        {
            providerRows.Children.Add(new TextBlock { Text = "No ACP provider is connected yet.", Classes = { "caption" } });
        }

        foreach (var provider in connected)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
            var models = provider.Models.Count == 0 ? "installed, not probed" : $"{provider.Models.Count} models";
            row.Children.Add(new TextBlock { Text = $"{provider.DisplayName} ({provider.Id}) · {models} · {provider.Status.Detail.Resolve()}", TextWrapping = TextWrapping.Wrap });
            var test = ActionButton("Test / refresh models", () => ProbeAsync(provider));
            Grid.SetColumn(test, 1);
            row.Children.Add(test);
            var remove = ActionButton("Remove", () => page.SaveAsync(edited: null, removedId: provider.Id));
            Grid.SetColumn(remove, 2);
            row.Children.Add(remove);
            providerRows.Children.Add(row);
        }

        _ = installed;
    }

    private async Task InstallAsync(AcpRegistryEntry entry)
    {
        try
        {
            Show($"Installing {entry.Name} {entry.Version}…");
            var provider = await page.Services.InstallAcpAgentAsync(
                entry,
                progress: update => Show($"{entry.Name}: {update.Stage} {(update.Total is > 0 ? $"{update.Bytes}/{update.Total} bytes" : update.Bytes > 0 ? $"{update.Bytes} bytes" : string.Empty)}"));
            await RefreshAsync();
            if (provider is { } connected)
            {
                Show($"Installed {entry.Name} {entry.Version}; probing models…");
                await ProbeAsync(connected);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Show($"{entry.Name}: {exception.Message}");
            await RefreshAsync();
        }
    }

    private async Task AddManualAsync()
    {
        var commandText = (command.Text ?? string.Empty).Trim();
        if (commandText.Length == 0)
        {
            Show("A command is required.");
            return;
        }

        try
        {
            var definition = AcpDefinitions.New(page.Services.Catalog.Providers, name.Text ?? commandText, commandText)
                with
                {
                    Acp = new Forge.Abstractions.AcpProviderConfig(
                        commandText,
                        AcpDefinitions.ParseArguments(arguments.Text ?? string.Empty),
                        AcpDefinitions.ParseEnvironment(environment.Text ?? string.Empty),
                        string.IsNullOrWhiteSpace(dataDirectory.Text) ? null : dataDirectory.Text!.Trim(),
                        null,
                        null),
                };
            await page.SaveAsync(definition);
            await RefreshAsync();
            if (page.Services.Catalog.Find(definition.Id) is { } connected)
            {
                Show("Saved; probing models…");
                await ProbeAsync(connected);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Show($"The provider could not be saved: {exception.Message}");
        }
    }

    private async Task ProbeAsync(ConnectedProvider provider)
    {
        try
        {
            var result = await page.Services.ProbeAcpProviderAsync(provider);
            await RefreshAsync();
            if (result.Ok)
            {
                Show($"{provider.DisplayName}: probed {result.Models.Count} models.");
                return;
            }

            var hint = result.LoginRequired
                ? " Sign in with the agent itself (for claude-acp: run `claude` in a terminal), then test again. Forge does not read or store its credentials."
                : string.Empty;
            Show($"{provider.DisplayName}: {result.Error}{hint}");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Show($"{provider.DisplayName}: {exception.Message}");
        }
    }
}
