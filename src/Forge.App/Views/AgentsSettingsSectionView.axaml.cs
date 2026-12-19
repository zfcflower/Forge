using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Forge.App.Settings;

namespace Forge.App.Views;

/// <summary>
/// The <c>agents</c> section's view: the sub-agent cap and the switches that write the live preferences need no code, but
/// the context window commits on focus loss and Enter — a half-typed count must not become a saved value — so that handler
/// lives here.
/// </summary>
internal sealed partial class AgentsSettingsSectionView : UserControl
{
    public AgentsSettingsSectionView() => InitializeComponent();

    private AgentsSettingsSectionViewModel? Model => DataContext as AgentsSettingsSectionViewModel;

    /// <summary>The global context window is committed on focus loss (and on Enter) rather than per keystroke.</summary>
    private void OnDefaultWindowCommit(object? sender, RoutedEventArgs e) => _ = Model?.Defaults.CommitDefaultContextWindowAsync();

    private void OnDefaultWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = Model?.Defaults.CommitDefaultContextWindowAsync();
        }
    }

    /// <summary>The compaction keep-token count and buffer commit on focus loss (and on Enter) like the context window.</summary>
    private void OnCompactionKeepTokensCommit(object? sender, RoutedEventArgs e) => CommitCompaction();

    private void OnCompactionKeepTokensKeyDown(object? sender, KeyEventArgs e) => CommitCompactionOnEnter(e);

    private void OnCompactionBufferCommit(object? sender, RoutedEventArgs e) => CommitCompaction();

    private void OnCompactionBufferKeyDown(object? sender, KeyEventArgs e) => CommitCompactionOnEnter(e);

    private void CommitCompactionOnEnter(KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        CommitCompaction();
    }

    private void CommitCompaction() => _ = Model?.Defaults.CommitCompactionAsync();
}
