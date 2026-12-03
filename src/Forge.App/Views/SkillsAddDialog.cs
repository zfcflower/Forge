using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Forge.App.ViewModels.Settings;

namespace Forge.App.Views;

/// <summary>
/// The add-skills window: the candidates of one picked folder, each with a checkbox, one "already added"/"same name" note per row,
/// and a footer with cancel and one confirm. The footer is always there; the confirm's label carries how many are ticked and
/// stays disabled at zero. Nothing is written until the confirm closes the dialog with the picked candidates, so closing or
/// cancelling leaves the stored list untouched.
/// </summary>
internal sealed class SkillsAddDialog
{
    private readonly List<(SkillAddCandidate Candidate, CheckBox Box)> rows = [];
    private readonly Func<int, string> confirmText;

    public SkillsAddDialog(
        string title,
        string directory,
        IReadOnlyList<SkillAddCandidate> candidates,
        string hint,
        string noneText,
        Func<int, string> confirmText,
        string cancelText)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        this.confirmText = confirmText;
        Cancel = DialogFrame.Cancel(cancelText);
        Confirm = DialogFrame.Action(confirmText(0));

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock
        {
            Text = directory,
            Classes = { "caption" },
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(new TextBlock
        {
            Text = hint,
            Classes = { "caption" },
            TextWrapping = TextWrapping.Wrap,
        });

        if (candidates.Count == 0)
        {
            body.Children.Add(new TextBlock { Text = noneText, Classes = { "caption" }, TextWrapping = TextWrapping.Wrap });
        }
        else
        {
            foreach (var candidate in candidates)
            {
                body.Children.Add(Row(candidate));
            }
        }

        Dialog = DialogFrame.Create(title, 560, body, DialogFrame.Row(Cancel, Confirm));
        Confirm.Click += (_, _) => Dialog.Close(Selection());
        Cancel.Click += (_, _) => Dialog.Close(null);
        Update();
    }

    /// <summary>The window to show modally; its result is the picked candidates, or null when it was cancelled or closed.</summary>
    public Window Dialog { get; }

    public Button Confirm { get; }

    public Button Cancel { get; }

    /// <summary>The candidates as ticked now: only the ones that may actually be added, in list order.</summary>
    public IReadOnlyList<SkillAddCandidate> Selection()
    {
        var picked = new List<SkillAddCandidate>(rows.Count);
        foreach (var (candidate, box) in rows)
        {
            if (candidate.CanAdd && box.IsChecked == true)
            {
                picked.Add(candidate);
            }
        }

        return picked;
    }

    private Control Row(SkillAddCandidate candidate)
    {
        var box = new CheckBox
        {
            IsChecked = candidate.IsSelected,
            IsEnabled = candidate.CanAdd,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
        };
        box.IsCheckedChanged += (_, _) => Update();

        var text = new StackPanel { Spacing = 1 };
        text.Children.Add(new TextBlock { Text = candidate.Name, Classes = { "group-row-title" } });
        if (candidate.Description.Length > 0)
        {
            text.Children.Add(new TextBlock
            {
                Text = candidate.Description,
                Classes = { "group-row-description" },
            });
        }

        text.Children.Add(new TextBlock
        {
            Text = candidate.Directory,
            Classes = { "group-row-path" },
            MaxWidth = 360,
        });

        var state = new TextBlock
        {
            Text = candidate.StateText,
            Classes = { "caption" },
            VerticalAlignment = VerticalAlignment.Top,
            TextWrapping = TextWrapping.Wrap,
        };
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 10,
            Margin = new Thickness(0, 4),
        };
        grid.Children.Add(box);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        Grid.SetColumn(state, 2);
        grid.Children.Add(state);

        rows.Add((candidate, box));
        return grid;
    }

    private void Update()
    {
        var count = Selection().Count;
        Confirm.Content = confirmText(count);
        Confirm.IsEnabled = count > 0;
    }
}
