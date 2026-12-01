using Avalonia.Controls;
using Avalonia.Interactivity;
using Forge.App.ViewModels;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Settings;

/// <summary>
/// The settings window. Code-behind only owns what needs a window: the close affordance and the reload of the shell's own
/// rows. The title row, the section column and the page surface are the <c>WindowShell</c>'s.
/// </summary>
internal sealed partial class SettingsWindow : Window
{
    private readonly SettingsViewModel? page;

    /// <summary>Designer/loader constructor; the window is normally created with its page model.</summary>
    public SettingsWindow()
    {
        InitializeComponent();
    }

    public SettingsWindow(SettingsViewModel viewModel)
        : this()
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        page = viewModel;
        DataContext = viewModel;
        Opened += OnOpened;
        Closed += OnClosed;
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        if (page is null)
        {
            return;
        }

        page.IsOpen = true;
        page.CloseRequested -= OnCloseRequested;
        page.CloseRequested += OnCloseRequested;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (page is null)
        {
            return;
        }

        page.CloseRequested -= OnCloseRequested;
        page.IsOpen = false;
    }

    private void OnCloseRequested(object? sender, EventArgs e) => Close();

    private void OnSectionClick(object? sender, RoutedEventArgs e)
    {
        if (page is not null && sender is Button { DataContext: SettingsNavItemViewModel item })
        {
            page.SelectedSection = item.Section;
        }
    }

    /// <summary>The refresh is a file read: it goes to the pool and comes back to this thread before the rows rebuild.</summary>
    private async void OnReloadClick(object? sender, RoutedEventArgs e)
    {
        if (page is null)
        {
            return;
        }

        try
        {
            await page.ReloadAsync();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLogs.Settings.ZLogWarning($"reload failed: {exception.GetType().Name}");
        }
    }
}
