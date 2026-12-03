using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Services;
using Forge.App.ViewModels.Settings;
using ZLogger;

namespace Forge.App.Views;

/// <summary>
/// The <c>skills</c> section's view. Two things need a window and so live here: the folder picker (the view model raises
/// <see cref="SkillsSettingsSectionViewModel.BrowseRequested"/> and the view answers through
/// <see cref="SkillsSettingsSectionViewModel.BeginAdd"/>), and a skill's path being opened in the editor
/// (<see cref="SkillsSettingsSectionViewModel.OpenFileRequested"/>). Everything else - the cards, the switches, the add list -
/// is bound.
/// </summary>
internal sealed partial class SkillsSettingsSectionView : UserControl
{
    private SkillsSettingsSectionViewModel? model;

    public SkillsSettingsSectionView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (model is not null)
        {
            model.BrowseRequested -= OnBrowseRequested;
            model.OpenFileRequested -= OnOpenFileRequested;
        }

        model = DataContext as SkillsSettingsSectionViewModel;
        if (model is not null)
        {
            model.BrowseRequested += OnBrowseRequested;
            model.OpenFileRequested += OnOpenFileRequested;
        }
    }

    /// <summary>
    /// Opens the skill's file in the main window's editor - <see cref="EditorFileOpener.Handler" is the app's one file opener and
    /// reuses the preview tab - then closes the settings window, so the file that was asked for is what the user is looking at.
    /// A host without an editor opens nothing, and then the window stays where it is rather than closing onto nothing.
    /// </summary>
    private void OnOpenFileRequested(string path)
    {
        if (EditorFileOpener.Handler is not { } open)
        {
            return;
        }

        open(path);
        if (TopLevel.GetTopLevel(this) is Window window)
        {
            window.Close();
        }
    }

    private async void OnBrowseRequested(object? sender, EventArgs e)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null || model is null)
        {
            return;
        }

        try
        {
            var folders = await top.StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions { Title = SkillsStrings.SkillsAdd, AllowMultiple = false });
            if (folders.Count == 0 || top is not Window owner)
            {
                return;
            }

            var directory = folders[0].Path.LocalPath;
            var candidates = await model.ScanAsync(directory, CancellationToken.None);
            var dialog = new SkillsAddDialog(
                SkillsSettingsSectionViewModel.AddHeading,
                directory,
                candidates,
                SkillsSettingsSectionViewModel.AddHintText,
                SkillsSettingsSectionViewModel.AddNoneText,
                SkillsSettingsSectionViewModel.ConfirmAddText,
                SkillsSettingsSectionViewModel.CancelAddText);
            var picked = await dialog.Dialog.ShowDialog<IReadOnlyList<SkillAddCandidate>?>(owner);
            if (picked is { Count: > 0 })
            {
                await model.AddPickedAsync(picked);
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            // The picker is the platform's; a failure leaves the stored list untouched and is only reported.
            AppLogs.Settings.ZLogWarning($"the skill folder picker failed: {exception.Message}");
        }
    }
}
