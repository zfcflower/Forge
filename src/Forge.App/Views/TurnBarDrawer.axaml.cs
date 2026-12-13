using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Forge.App.Services;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// The one drawer a segment opens: a step's arguments and output, a reasoning stretch, or a merged run's steps. Two things
/// live here rather than in the view model: the clock that keeps a running call's output fresh while the drawer is open (one
/// timer, only while it is both running and visible, so a closed drawer costs nothing), and the click that opens a script's
/// reported path in the editor - the target is carried as a plain string, and the row template cannot reach the launcher.
/// </summary>
public partial class TurnBarDrawer : UserControl
{
    private DispatcherTimer? clock;
    private TurnBarViewModel? bar;

    public TurnBarDrawer()
    {
        InitializeComponent();
        AddHandler(Button.ClickEvent, OnPathClick, RoutingStrategies.Bubble);
        DataContextChanged += (_, _) => Hook();
        AttachedToVisualTree += (_, _) => Hook();
        DetachedFromVisualTree += (_, _) =>
        {
            clock?.Stop();
            if (bar is not null)
            {
                bar.PropertyChanged -= OnBarChanged;
            }
        };
    }

    private void Hook()
    {
        if (bar is not null)
        {
            bar.PropertyChanged -= OnBarChanged;
        }

        bar = DataContext as TurnBarViewModel;
        if (bar is not null)
        {
            bar.PropertyChanged += OnBarChanged;
        }

        EnsureClock();
    }

    private void OnBarChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => EnsureClock();

    /// <summary>One 100 ms clock while a running tool's drawer is open; stopped the moment it is not.</summary>
    private void EnsureClock()
    {
        var live = bar is { IsSingleTool: true, IsRunningStep: true } running ? running : null;
        if (live is null)
        {
            clock?.Stop();
            return;
        }

        if (clock is null)
        {
            clock = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) =>
            {
                if (bar is { IsSingleTool: true, IsRunningStep: true })
                {
                    bar.RefreshLiveOutput();
                }
                else
                {
                    clock?.Stop();
                }
            });
        }

        if (!clock.IsEnabled)
        {
            clock.Start();
        }
    }

    /// <summary>A reported path is a button whose <c>Tag</c> is the path: it opens through the one link launcher.</summary>
    private void OnPathClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is Button { Tag: string { Length: > 0 } path } button)
        {
            _ = LinkLauncher.OpenAsync(button, path);
        }
    }
}
