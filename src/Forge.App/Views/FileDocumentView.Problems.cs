using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// The editor's status line and the problems panel it opens. The line counts this file's diagnostics; the panel behind it is the
/// workspace list the shell owns, shown by the same view model the right-hand tab used to show — one list, one pick, one
/// hand-off. The panel floats over the editor's bottom edge instead of taking a row of its own: opening it must not move the
/// text the reader is looking at.
/// </summary>
public partial class FileDocumentView
{
    private const double ProblemsPanelMinHeight = 160;

    /// <summary>Room kept for the editor above the panel, so the panel can never swallow the whole view.</summary>
    private const double ProblemsPanelEditorMargin = 120;

    private bool draggingProblems;
    private double problemsDragStartY;
    private double problemsDragStartHeight;

    /// <summary>Toggles the panel from the status line; the same gesture closes it.</summary>
    private void OnEditorStatusLinePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (ProblemsPanelCard.IsVisible)
        {
            ProblemsPanelCard.IsVisible = false;
            return;
        }

        // Opening it is when the list is worth refreshing: nothing could see it until now.
        (DataContext as FileDocumentViewModel)?.Problems?.StartRefresh();
        ProblemsPanelCard.IsVisible = true;
    }

    /// <summary>A status-line count opens the panel on its own filter instead of toggling the whole line's.</summary>
    private void OnStatusCountPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || sender is not Control { Tag: string tag })
        {
            return;
        }

        e.Handled = true;
        if (DataContext is not FileDocumentViewModel viewModel)
        {
            return;
        }

        if (viewModel.Problems is { } problems)
        {
            switch (tag)
            {
                case "Errors":
                    problems.ShowErrorsCommand.Execute(null);
                    break;
                case "Warnings":
                    problems.ShowWarningsCommand.Execute(null);
                    break;
                case "Information":
                    problems.ShowInformationCommand.Execute(null);
                    break;
                case "Hints":
                    problems.ShowHintsCommand.Execute(null);
                    break;
            }

            problems.StartRefresh();
        }

        ProblemsPanelCard.IsVisible = true;
    }

    private void OnProblemsGrabberPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(ProblemsPanelCard).Properties.IsLeftButtonPressed)
        {
            return;
        }

        e.Handled = true;
        draggingProblems = true;
        ProblemsGrabber.Classes.Set("dragging", true);
        problemsDragStartY = e.GetPosition(this).Y;
        problemsDragStartHeight = ProblemsPanelCard.Bounds.Height;
        e.Pointer.Capture(ProblemsGrabber);
    }

    private void OnProblemsGrabberMoved(object? sender, PointerEventArgs e)
    {
        if (!draggingProblems)
        {
            return;
        }

        var delta = problemsDragStartY - e.GetPosition(this).Y;
        var maximum = Math.Max(ProblemsPanelMinHeight, Bounds.Height - ProblemsPanelEditorMargin);
        ProblemsPanelCard.Height = Math.Clamp(problemsDragStartHeight + delta, ProblemsPanelMinHeight, maximum);
    }

    private void OnProblemsGrabberReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!draggingProblems)
        {
            return;
        }

        draggingProblems = false;
        ProblemsGrabber.Classes.Set("dragging", false);
        e.Pointer.Capture(null);
    }

    /// <summary>Escape closes the panel, wherever inside the editor view the focus is — including one of the panel's rows.</summary>
    private void OnProblemsPanelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None || !ProblemsPanelCard.IsVisible)
        {
            return;
        }

        e.Handled = true;
        ProblemsPanelCard.IsVisible = false;
    }
}
