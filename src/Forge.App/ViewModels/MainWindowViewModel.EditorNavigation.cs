using Forge.App.Editing;
using Forge.App.Localization;
using Forge.App.Workbench;

namespace Forge.App.ViewModels;

internal sealed partial class MainWindowViewModel
{
    private void AttachEditorNavigation(FileDocumentViewModel file)
    {
        file.DefinitionRequested += OnEditorDefinitionRequested;
        // One workspace-wide list, shared with the editor's status line: the panel the right-hand tab used to show is the same
        // view model the editor now raises over its own text, so its rows, filter and pick are the ones the shell maintains.
        file.Problems = Problems;
    }

    private void DetachEditorNavigation(FileDocumentViewModel file)
    {
        file.DefinitionRequested -= OnEditorDefinitionRequested;
        file.Problems = null;
    }

    private void OnEditorDefinitionRequested(object? sender, EditorLspDefinitionTarget target)
    {
        if (sender is FileDocumentViewModel source)
        {
            _ = NavigateToDefinitionAsync(source, target);
        }
    }

    private bool IsEditorNavigationSourceOpen(FileDocumentViewModel source) =>
        source.Path is { Length: > 0 } path && ReferenceEquals(FindFileTab(path)?.Content, source);

    private async Task NavigateToDefinitionAsync(FileDocumentViewModel source, EditorLspDefinitionTarget target)
    {
        try
        {
            if (!IsEditorNavigationSourceOpen(source))
            {
                return;
            }
            if (FindFileTab(target.Path) is not { Content: FileDocumentViewModel } existingTab)
            {
                await OpenFileAsync(
                    target.Path, newTab: true, CancellationToken.None,
                    workspaceOverride: source.EditorWorkspace,
                    reviewOwnerOverride: source.ReviewOwner,
                    hasReviewOwnerOverride: true,
                    hasWorkspaceOverride: true).ConfigureAwait(true);
                if (!IsEditorNavigationSourceOpen(source))
                {
                    return;
                }
            }
            else
            {
                WorkbenchLayout.ActivateTab(existingTab);
            }
            if (FindFileTab(target.Path) is { Content: FileDocumentViewModel opened }
                && opened.HasDocument && !opened.HasError && !opened.IsEditorFaulted)
            {
                opened.RevealEditorPosition(target);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Status.SetWorkspaceProblem(InspectorStrings.FilesLspUnavailableText(LocText.Literal(exception.Message)));
        }
    }
}
