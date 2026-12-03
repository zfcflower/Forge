using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.ViewModels.Settings;
using ZLogger;

namespace Forge.App.Views;

/// <summary>
/// The <c>skills</c> section's view. The folder picker cannot live in the view model (it needs a window), so the view model
/// raises <see cref="SkillsSettingsSectionViewModel.BrowseRequested"/> and the view answers with the picked folder through
/// <see cref="SkillsSettingsSectionViewModel.BeginAdd"/>; everything else - the cards, the switches, the add list - is bound.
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
        }

        model = DataContext as SkillsSettingsSectionViewModel;
        if (model is not null)
        {
            model.BrowseRequested += OnBrowseRequested;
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
                model.AddHeading,
                directory,
                candidates,
                model.AddHintText,
                model.AddNoneText,
                SkillsSettingsSectionViewModel.ConfirmAddText,
                model.CancelAddText);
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
