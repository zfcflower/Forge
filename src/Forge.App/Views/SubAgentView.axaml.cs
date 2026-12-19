using Avalonia.Controls;
using Forge.App.ViewModels;

namespace Forge.App.Views;

public partial class SubAgentView : UserControl
{
    public SubAgentView()
    {
        InitializeComponent();
        if (this.FindControl<TranscriptListView>("Transcript") is { } transcript)
        {
            TranscriptFollower.Attach(transcript, LoadOlderAsync);
        }
    }

    /// <summary>The retry line's click: repeats the page read the reader asked for after a failure.</summary>
    private async void OnLoadOlderClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is SubAgentViewModel model)
        {
            await model.LoadOlderHistoryAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// The prefetch: reads the page above a replayed finished child's transcript and keeps the reader's place. The
    /// transcript behaviour stops asking when the view model says no page is left or the read failed.
    /// </summary>
    private async Task<bool> LoadOlderAsync()
    {
        if (DataContext is not SubAgentViewModel model)
        {
            return false;
        }

        var outcome = await model.LoadOlderHistoryAsync(CancellationToken.None);
        return outcome is SessionWorkspaceViewModel.OlderPageLoad.Loaded or SessionWorkspaceViewModel.OlderPageLoad.NotReady;
    }
}
