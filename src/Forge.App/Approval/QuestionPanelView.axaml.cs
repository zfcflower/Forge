using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Forge.App.Approval;

/// <summary>
/// The live question sheet docked above the session's composer. The card owns all state; this view adds the roving keyboard
/// model (↑↓ move, Enter pick, Space note, D discuss, ←→ pages, Ctrl+Enter submit, Shift+Esc skip), field handling and the
/// one-shot initial focus claim. Mouse clicks and binding still do the same work for every control.
/// </summary>
public partial class QuestionPanelView : UserControl
{
    private string? claimedCard;

    public QuestionPanelView()
    {
        InitializeComponent();
        Focusable = true;
        DataContextChanged += (_, _) => TryClaimFocus();
        AttachedToVisualTree += (_, _) => TryClaimFocus();
        AddHandler(KeyDownEvent, OnCardKeyDown, RoutingStrategies.Tunnel);
    }

    /// <summary>Expands and focuses the card (the transcript stub's click / SessionView focus request).</summary>
    internal void FocusCard()
    {
        if (DataContext is not UserQuestionCardViewModel card)
        {
            return;
        }

        card.IsCollapsed = false;
        Dispatcher.UIThread.Post(() => FocusChoice(card, first: true), DispatcherPriority.Input);
    }

    private void TryClaimFocus()
    {
        if (DataContext is not UserQuestionCardViewModel card || card.IsCollapsed)
        {
            return;
        }

        if (card.CanClaimFocus?.Invoke() == false || claimedCard == card.Id)
        {
            return;
        }

        claimedCard = card.Id;
        Dispatcher.UIThread.Post(() => FocusChoice(card, first: true), DispatcherPriority.Input);
    }

    private void FocusChoice(UserQuestionCardViewModel card, bool first = false)
    {
        if (!card.IsCollapsed)
        {
            var choices = Choices();
            if (choices.Count == 0)
            {
                return;
            }

            Control? target = null;
            if (first)
            {
                var current = card.Current;
                var firstOption = current.Options.Count > 0 ? current.Options[0] : null;
                target = current.IsDiscussing
                    ? FindField("question-discuss-note", current)
                    : null;
                target ??= current.IsOtherSelected
                    ? choices.FirstOrDefault(control => AutomationIdOf(control) == "question-other-text")
                    : null;
                target ??= choices.FirstOrDefault(control => control.DataContext is QuestionOptionViewModel option && option.IsSelected)
                    ?? choices.FirstOrDefault(control => control.DataContext is QuestionOptionViewModel option && ReferenceEquals(option, firstOption))
                    ?? choices[0];
            }

            if (target is not null)
            {
                FocusChoiceControl(card.Current, target);
            }
        }
    }

    private Control? FindField(string automationId, QuestionItemViewModel question) =>
        this.GetVisualDescendants()
            .OfType<TextBox>()
            .FirstOrDefault(box => box.IsEffectivelyVisible && AutomationIdOf(box) == automationId && ReferenceEquals(box.DataContext, question));

    private static void FocusChoiceControl(QuestionItemViewModel question, Control target)
    {
        target.Focus(NavigationMethod.Tab);
        SetCursorFor(question, target);
    }

    private static void SetCursorFor(QuestionItemViewModel question, Control target)
    {
        if (target.DataContext is QuestionOptionViewModel option)
        {
            question.SetCursor(option);
        }
        else if (AutomationIdOf(target) == "question-other-text")
        {
            question.SetOtherCursor();
        }
    }

    private List<Control> Choices()
    {
        var list = new List<Control>();
        foreach (var descendant in this.GetVisualDescendants())
        {
            if (descendant is not Control control || !control.Focusable || !control.IsEffectivelyVisible || !control.IsEnabled)
            {
                continue;
            }

            var id = AutomationIdOf(control);
            if (id is "question-option" or "question-other-text" or "question-dismiss" or "question-next" or "question-submit")
            {
                list.Add(control);
            }
        }

        list.Sort((left, right) =>
        {
            var ly = left.TranslatePoint(default, this)?.Y ?? 0;
            var ry = right.TranslatePoint(default, this)?.Y ?? 0;
            var compared = ly.CompareTo(ry);
            if (compared != 0)
            {
                return compared;
            }

            var lx = left.TranslatePoint(default, this)?.X ?? 0;
            var rx = right.TranslatePoint(default, this)?.X ?? 0;
            return lx.CompareTo(rx);
        });
        return list;
    }

    private static string? AutomationIdOf(Control control) =>
        Avalonia.Automation.AutomationProperties.GetAutomationId(control) is { Length: > 0 } id ? id : null;

    private void OnOptionGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (sender is Control { DataContext: QuestionOptionViewModel option } && DataContext is UserQuestionCardViewModel card)
        {
            card.Current.SetCursor(option);
        }
    }

    private void OnOtherGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (sender is Control control && DataContext is UserQuestionCardViewModel card && ReferenceEquals(control.DataContext, card.Current))
        {
            card.Current.SetOtherCursor();
        }
    }

    private void OnNoteOpenClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: QuestionOptionViewModel option })
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            var field = this.GetVisualDescendants()
                .OfType<TextBox>()
                .FirstOrDefault(box => box.IsEffectivelyVisible && AutomationIdOf(box) == "question-option-note" && ReferenceEquals(box.DataContext, option));
            field?.Focus(NavigationMethod.Tab);
        }, DispatcherPriority.Input);
    }

    private void OnCardKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || DataContext is not UserQuestionCardViewModel card)
        {
            return;
        }

        var sourceBox = e.Source is Visual visual ? visual.FindAncestorOfType<TextBox>(includeSelf: true) : null;
        if (sourceBox?.DataContext is QuestionOptionViewModel noteOption)
        {
            if (e.Key == Key.Escape || (e.Key == Key.Enter && (e.KeyModifiers & (KeyModifiers.Shift | KeyModifiers.Alt | KeyModifiers.Control | KeyModifiers.Meta)) == KeyModifiers.None))
            {
                e.Handled = true;
                noteOption.FinishNote();
                Dispatcher.UIThread.Post(() => ParkNoteFocus(noteOption), DispatcherPriority.Loaded);
                return;
            }
        }

        var commandModifier = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
        if (e.Key == Key.Enter && commandModifier && (e.KeyModifiers & (KeyModifiers.Shift | KeyModifiers.Alt)) == 0)
        {
            e.Handled = true;
            if (card.AttemptSubmit())
            {
                card.FocusComposer?.Invoke();
            }

            return;
        }

        if (e.Key == Key.Escape && (e.KeyModifiers & KeyModifiers.Shift) != 0 && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta | KeyModifiers.Alt)) == 0)
        {
            e.Handled = true;
            card.DismissCommand.Execute(null);
            card.FocusComposer?.Invoke();
            return;
        }

        if (sourceBox is not null)
        {
            var fieldModifiers = e.KeyModifiers & (KeyModifiers.Shift | KeyModifiers.Alt | KeyModifiers.Control | KeyModifiers.Meta);
            if (e.Key == Key.Escape || (e.Key == Key.Enter && fieldModifiers == KeyModifiers.None))
            {
                e.Handled = true;
                ParkField(sourceBox);
            }
            else if (e.Key is Key.Up or Key.Down
                && fieldModifiers == KeyModifiers.None
                && AutomationIdOf(sourceBox) == "question-other-text")
            {
                // Let the field move its caret first; only an arrow the field could not use lifts to the choice order.
                var start = sourceBox.SelectionStart;
                var end = sourceBox.SelectionEnd;
                var direction = e.Key == Key.Up ? -1 : 1;
                Dispatcher.UIThread.Post(() =>
                {
                    if (sourceBox.IsFocused && sourceBox.SelectionStart == start && sourceBox.SelectionEnd == end)
                    {
                        MoveChoice(direction, sourceBox);
                    }
                }, DispatcherPriority.Input);
            }

            return;
        }

        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            card.FocusComposer?.Invoke();
            return;
        }

        if (card.IsCollapsed)
        {
            return;
        }

        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
        if (focused is not null && e.KeyModifiers == KeyModifiers.None && (e.Key is Key.Enter or Key.Space))
        {
            if (AutomationIdOf(focused) == "question-other")
            {
                e.Handled = true;
                FocusField("question-other-text", card.Current);
                return;
            }

            if (AutomationIdOf(focused) == "question-discuss-panel")
            {
                e.Handled = true;
                FocusField("question-discuss-note", card.Current);
                return;
            }
        }

        if (e.Key is Key.Up or Key.Down && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            MoveChoice(e.Key == Key.Up ? -1 : 1, focused);
            return;
        }

        if (e.Key is Key.Left or Key.Right && e.KeyModifiers == KeyModifiers.None)
        {
            HandleHorizontal(card, e.Key == Key.Left ? -1 : 1);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.D && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            var next = !card.Current.IsDiscussing;
            card.Current.IsDiscussing = next;
            if (next)
            {
                Dispatcher.UIThread.Post(() => FocusField("question-discuss-note", card.Current), DispatcherPriority.Input);
            }

            return;
        }

        if (focused is ToggleButton { DataContext: QuestionOptionViewModel option } && e.KeyModifiers == KeyModifiers.None)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                card.Current.SetCursor(option);
                option.IsSelected = option.IsMulti ? !option.IsSelected : true;
                return;
            }

            if (e.Key == Key.Space)
            {
                e.Handled = true;
                card.Current.SetCursor(option);
                option.Owner.OpenNote(option);
                Dispatcher.UIThread.Post(() =>
                {
                    var field = this.GetVisualDescendants()
                        .OfType<TextBox>()
                        .FirstOrDefault(box => box.IsEffectivelyVisible && AutomationIdOf(box) == "question-option-note" && ReferenceEquals(box.DataContext, option));
                    field?.Focus(NavigationMethod.Tab);
                }, DispatcherPriority.Input);
                return;
            }
        }
    }

    private void ParkNoteFocus(QuestionOptionViewModel noteOption)
    {
        var noteButton = this.GetVisualDescendants()
            .OfType<Control>()
            .FirstOrDefault(control => control.IsEffectivelyVisible
                && (AutomationIdOf(control) is "question-note-saved" or "question-note-add")
                && ReferenceEquals(control.DataContext, noteOption));
        var row = noteButton ?? this.GetVisualDescendants()
            .OfType<Control>()
            .FirstOrDefault(control => control.IsEffectivelyVisible
                && AutomationIdOf(control) == "question-option"
                && ReferenceEquals(control.DataContext, noteOption));
        row?.Focus(NavigationMethod.Tab);
    }

    private void ParkField(TextBox box)
    {
        var id = AutomationIdOf(box);
        if (id == "question-other-text" && DataContext is UserQuestionCardViewModel otherCard)
        {
            FindRow("question-other", otherCard.Current)?.Focus(NavigationMethod.Tab);
            return;
        }

        if (id == "question-discuss-note" && DataContext is UserQuestionCardViewModel discussCard)
        {
            FindRow("question-discuss-panel", discussCard.Current)?.Focus(NavigationMethod.Tab);
            return;
        }

        Focus(NavigationMethod.Tab);
    }

    private Control? FindRow(string automationId, QuestionItemViewModel question) =>
        this.GetVisualDescendants()
            .OfType<Control>()
            .FirstOrDefault(control => control.IsEffectivelyVisible && AutomationIdOf(control) == automationId && ReferenceEquals(control.DataContext, question));

    private void FocusField(string automationId, QuestionItemViewModel question)
    {
        var field = FindField(automationId, question);
        if (field is null)
        {
            return;
        }

        FocusChoiceControl(question, field);
    }

    private void HandleHorizontal(UserQuestionCardViewModel card, int direction)
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
        var id = focused is null ? null : AutomationIdOf(focused);
        if (id is "question-dismiss" or "question-next" or "question-submit")
        {
            var choices = Choices();
            var target = id == "question-dismiss"
                ? choices.FirstOrDefault(control => AutomationIdOf(control) is "question-next" or "question-submit")
                : choices.FirstOrDefault(control => AutomationIdOf(control) == "question-dismiss");
            if (direction > 0 && id != "question-dismiss")
            {
                return;
            }

            if (direction < 0 && id == "question-dismiss")
            {
                return;
            }

            target?.Focus(NavigationMethod.Tab);
            return;
        }

        if (card.HasMultipleQuestions)
        {
            if (direction < 0 && !card.IsFirstPage)
            {
                card.MovePage(-1);
                Dispatcher.UIThread.Post(() => FocusChoice(card, first: true), DispatcherPriority.Input);
                return;
            }

            if (direction > 0 && !card.IsLastPage)
            {
                card.MovePage(1);
                Dispatcher.UIThread.Post(() => FocusChoice(card, first: true), DispatcherPriority.Input);
                return;
            }
        }

        if (direction > 0 && card.IsLastPage)
        {
            if (card.CanSubmit)
            {
                Choices().FirstOrDefault(control => AutomationIdOf(control) == "question-submit")?.Focus(NavigationMethod.Tab);
            }
            else
            {
                card.AttemptSubmit();
            }
        }
    }

    private void MoveChoice(int direction, Control? focused)
    {
        var choices = Choices();
        if (choices.Count == 0)
        {
            return;
        }

        var index = ChoiceIndex(focused, choices);
        var next = index < 0 ? (direction > 0 ? 0 : choices.Count - 1) : (index + direction + choices.Count) % choices.Count;
        var target = choices[next];
        target.Focus(NavigationMethod.Tab);
        if (DataContext is UserQuestionCardViewModel card)
        {
            SetCursorFor(card.Current, target);
        }
    }

    private static int ChoiceIndex(Control? focused, List<Control> choices)
    {
        if (focused is null)
        {
            return -1;
        }

        var direct = choices.IndexOf(focused);
        if (direct >= 0)
        {
            return direct;
        }

        var id = AutomationIdOf(focused);
        if (id is "question-note-saved" or "question-note-add" && focused.DataContext is QuestionOptionViewModel noteOption)
        {
            return choices.FindIndex(control => AutomationIdOf(control) == "question-option" && ReferenceEquals(control.DataContext, noteOption));
        }

        if (id is "question-other" or "question-other-toggle")
        {
            return choices.FindIndex(control => AutomationIdOf(control) == "question-other-text" && ReferenceEquals(control.DataContext, focused.DataContext));
        }

        return -1;
    }
}
