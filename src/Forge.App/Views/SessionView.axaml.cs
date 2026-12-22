using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.Workbench.Controls;

namespace Forge.App.Views;

public partial class SessionView : UserControl
{
    private SessionWorkspaceViewModel? viewModel;
    private TextBox? composerInput;
    private TextPresenter? inputPresenter;
    private ComposerInputBackdrop? inputBackdrop;
    private TranscriptFollower? follower;

    public SessionView()
    {
        InitializeComponent();
        var input = this.FindControl<TextBox>("Input");
        if (input is not null)
        {
            composerInput = input;
            inputBackdrop = this.FindControl<ComposerInputBackdrop>("InputBackdrop");
            input.TemplateApplied += (_, _) => AttachTextPresenter(input);
            input.Loaded += (_, _) => AttachTextPresenter(input);
            // Tunnel, so Enter, Tab and the arrows reach the pickers before the text box consumes them.
            input.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
            // A text box selects a word on a double click; the third click selects the whole draft, the way an editor does.
            input.AddHandler(PointerPressedEvent, OnInputPointerPressed, RoutingStrategies.Tunnel);
            input.AddHandler(TextInputEvent, OnInputTextInput, RoutingStrategies.Tunnel);
            input.AddHandler(ScrollViewer.ScrollChangedEvent, OnInputScrollChanged, RoutingStrategies.Bubble, handledEventsToo: true);
            input.PropertyChanged += OnInputPropertyChanged;
            input.LostFocus += OnInputLostFocus;
            AttachImageInput(input);
        }

        if (this.FindControl<TranscriptListView>("Transcript") is { } transcript)
        {
            follower = TranscriptFollower.Attach(transcript, LoadOlderAsync);
        }
    }

    /// <summary>Triple click in the composer selects everything; the text box already handles one and two clicks.</summary>
    private static void OnInputPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount == 3 && sender is TextBox box)
        {
            box.SelectAll();
            e.Handled = true;
        }
    }

    /// <summary>The red strip's click: the same read the prefetch asks for, retried by the reader after a failure.</summary>
    private async void OnLoadOlderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SessionWorkspaceViewModel model)
        {
            await model.LoadOlderHistoryAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// The prefetch: reads the page above and keeps the reader's place. The page lands in front of the transcript and both
    /// the panel (it arranges from the first visible round) and the content anchor hold what the reader was looking at, so
    /// there is nothing to scroll back afterwards. Answers whether the behaviour may ask again on a later scroll.
    /// </summary>
    private async Task<bool> LoadOlderAsync()
    {
        if (DataContext is not SessionWorkspaceViewModel model)
        {
            return false;
        }

        var outcome = await model.LoadOlderHistoryAsync(CancellationToken.None);
        return outcome is SessionWorkspaceViewModel.OlderPageLoad.Loaded or SessionWorkspaceViewModel.OlderPageLoad.NotReady;
    }

    /// <summary>
    /// The Chat History flyout is rebuilt from the transcript every time it opens: the transcript is the one list that knows
    /// which rounds exist (a session read backwards from the store grows it a page at a time), so the flyout holds no copy
    /// that could drift from it.
    /// </summary>
    private void OnHistoryOpening(object? sender, EventArgs e)
    {
        if (DataContext is SessionWorkspaceViewModel model)
        {
            model.ComposerHistory.Refresh();
        }
    }

    /// <summary>Drops the built history copy after the flyout closes; the next open rebuilds it from the transcript.</summary>
    private void OnHistoryClosed(object? sender, EventArgs e)
    {
        if (DataContext is SessionWorkspaceViewModel model)
        {
            model.ComposerHistory.Clear();
        }
    }

    /// <summary>Clicking a user message writes it back into the composer, after whatever is already typed there.</summary>
    private void OnHistoryFillClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ComposerHistoryEntry entry } && DataContext is SessionWorkspaceViewModel model)
        {
            model.FillFromHistory(entry);
            HideHistoryFlyout(sender);
            this.FindControl<TextBox>("Input")?.Focus();
        }
    }

    /// <summary>The row's "save as instruction": the shell opens the prompts settings with this message prefilled.</summary>
    private void OnHistorySaveClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ComposerHistoryEntry entry } && DataContext is SessionWorkspaceViewModel model)
        {
            HideHistoryFlyout(sender);
            model.SaveHistoryAsInstruction(entry);
        }
    }

    /// <summary>The row's "locate": the transcript scrolls that message's round to the top and stops following the reply.</summary>
    private void OnHistoryLocateClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ComposerHistoryEntry entry })
        {
            HideHistoryFlyout(sender);
            if (viewModel is not null)
            {
                follower?.Locate(viewModel.Transcript.Rows.IndexOfRound(entry.RoundIndex));
            }
        }
    }

    /// <summary>
    /// Closes the flyout a row button lives in. The flyout's own object is not in the logical tree of its content (the
    /// presenter's parent is the popup, the popup's is the button that owns it), so the owner is what gets asked.
    /// </summary>
    private static void HideHistoryFlyout(object? sender)
    {
        if (sender is Control control
            && control.GetLogicalAncestors().OfType<Popup>().FirstOrDefault() is { Parent: Button owner })
        {
            owner.Flyout?.Hide();
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        DetachViewModel();
        viewModel = DataContext as SessionWorkspaceViewModel;
        AttachViewModel();
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (viewModel is null && DataContext is SessionWorkspaceViewModel model)
        {
            viewModel = model;
            AttachViewModel();
        }

        ScrollToEnd();
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DetachViewModel();
    }

    private void AttachViewModel()
    {
        if (viewModel is null)
        {
            return;
        }

        viewModel.FocusComposerRequested += OnFocusComposerRequested;
        viewModel.FocusQuestionRequested += OnFocusQuestionRequested;
    }

    private void DetachViewModel()
    {
        if (viewModel is null)
        {
            return;
        }

        viewModel.FocusComposerRequested -= OnFocusComposerRequested;
        viewModel.FocusQuestionRequested -= OnFocusQuestionRequested;
        viewModel = null;
    }

    private void OnFocusComposerRequested() => Dispatcher.UIThread.Post(() => composerInput?.Focus(), DispatcherPriority.Input);

    private void OnFocusQuestionRequested() => Dispatcher.UIThread.Post(
        () => this.GetVisualDescendants().OfType<Forge.App.Approval.QuestionPanelView>().FirstOrDefault()?.FocusCard(),
        DispatcherPriority.Input);

    private void AttachTextPresenter(TextBox input)
    {
        var presenter = input.GetVisualDescendants()
            .OfType<TextPresenter>()
            .FirstOrDefault(static candidate => candidate.Name == "PART_TextPresenter");
        if (presenter is null || ReferenceEquals(inputPresenter, presenter))
        {
            return;
        }

        if (inputPresenter is not null)
        {
            inputPresenter.PropertyChanged -= OnInputPresenterPropertyChanged;
        }

        inputPresenter = presenter;
        inputPresenter.PropertyChanged += OnInputPresenterPropertyChanged;
        SyncComposerPreedit();
        SyncSlotBackdropScroll();
    }

    private void OnInputPresenterPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextPresenter.PreeditTextProperty)
        {
            SyncComposerPreedit();
        }
    }

    private void SyncComposerPreedit()
    {
        if (inputBackdrop is not null)
        {
            inputBackdrop.PreeditText = inputPresenter?.PreeditText;
        }
    }

    private void OnInputScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (e.Source is ScrollViewer { Name: "PART_ScrollViewer" } source
            && this.FindControl<ScrollViewer>("SlotBackdropScroll") is { } target
            && target.Offset != source.Offset)
        {
            target.Offset = source.Offset;
        }
    }

    private void SyncSlotBackdropScroll()
    {
        if (this.FindControl<TextBox>("Input") is not { } input
            || this.FindControl<ScrollViewer>("SlotBackdropScroll") is not { } target)
        {
            return;
        }

        var source = input.GetVisualDescendants()
            .OfType<ScrollViewer>()
            .FirstOrDefault(static scroller => scroller.Name == "PART_ScrollViewer");
        if (source is not null && target.Offset != source.Offset)
        {
            target.Offset = source.Offset;
        }
    }

    private void ScrollToEnd()
    {
        var list = this.FindControl<TranscriptListView>("Transcript");
        if (list is { ItemCount: > 0 })
        {
            list.ScrollToEnd();
        }
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (viewModel is null)
        {
            return;
        }

        var composer = viewModel.Composer;
        if (composer.IsSuggestionOpen)
        {
            switch (e.Key)
            {
                case Key.Up:
                    composer.MoveSelection(-1);
                    BringSelectedSuggestionIntoView();
                    e.Handled = true;
                    return;
                case Key.Down:
                    composer.MoveSelection(1);
                    BringSelectedSuggestionIntoView();
                    e.Handled = true;
                    return;
                case Key.Enter when e.KeyModifiers == KeyModifiers.None:
                case Key.Tab when e.KeyModifiers == KeyModifiers.None:
                    AcceptSuggestion(null);
                    e.Handled = true;
                    return;
                case Key.Escape:
                    composer.CloseSuggestions(dismissed: true);
                    e.Handled = true;
                    return;
            }
        }

        if (composer.HasSlotSession && !composer.IsSuggestionOpen)
        {
            var slotModifiers = e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift | KeyModifiers.Alt | KeyModifiers.Meta);
            if (e.Key == Key.Tab && (slotModifiers == KeyModifiers.None || slotModifiers == KeyModifiers.Shift))
            {
                if (StepComposerSlot(slotModifiers == KeyModifiers.Shift ? -1 : 1))
                {
                    e.Handled = true;
                    return;
                }
            }
            else if (e.Key == Key.Escape && slotModifiers == KeyModifiers.None)
            {
                composer.ClearSlotSession();
                e.Handled = true;
                return;
            }
        }

        if (e.Key != Key.Enter)
        {
            return;
        }

        // Idle: Enter and Ctrl+Enter send. Running: Enter interjects, Ctrl+Enter queues, Ctrl+Shift+Enter redirects.
        // Shift+Enter (and Alt+Enter) fall through to the text box, which inserts a line break.
        var modifiers = e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift | KeyModifiers.Alt | KeyModifiers.Meta);
        System.Windows.Input.ICommand command;
        if (modifiers == KeyModifiers.None)
        {
            command = viewModel.IsRunning ? viewModel.InterjectCommand : viewModel.SendCommand;
        }
        else if (modifiers == KeyModifiers.Control)
        {
            command = viewModel.IsRunning ? viewModel.QueueCommand : viewModel.SendCommand;
        }
        else if (modifiers == (KeyModifiers.Control | KeyModifiers.Shift) && viewModel.IsRunning)
        {
            command = viewModel.RedirectCommand;
        }
        else
        {
            if (modifiers is KeyModifiers.Shift or KeyModifiers.Alt
                && composerInput is { } input
                && TryContinueComposerList(input))
            {
                e.Handled = true;
            }

            return;
        }

        e.Handled = true;
        if (command.CanExecute(null))
        {
            command.Execute(null);
        }
    }

    private bool TryContinueComposerList(TextBox input)
    {
        if (inputPresenter?.PreeditText is { Length: > 0 })
        {
            return false;
        }

        var start = Math.Min(input.SelectionStart, input.SelectionEnd);
        var end = Math.Max(input.SelectionStart, input.SelectionEnd);
        if (ComposerMarkdown.ContinueList(input.Text, start, end) is not { } edit)
        {
            return false;
        }

        input.CaretIndex = edit.Start + edit.Length;
        input.SelectionStart = edit.Start;
        input.SelectionEnd = edit.Start + edit.Length;
        input.SelectedText = edit.Replacement;

        return true;
    }

    private void OnInputTextInput(object? sender, TextInputEventArgs e)
    {
        if (!e.Handled
            && sender is TextBox input
            && viewModel?.Composer is { HasSlotSession: true } composer)
        {
            composer.MarkSlotTyped(input.SelectionStart, input.SelectionEnd, e.Text);
        }
    }

    private void OnInputPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (viewModel is null || sender is not TextBox input)
        {
            return;
        }

        if (e.Property == TextBox.CaretIndexProperty || e.Property == TextBox.TextProperty)
        {
            // The caret settles after the text change, so read both on the next pass.
            Dispatcher.UIThread.Post(() =>
            {
                if (viewModel is { } current && input.IsKeyboardFocusWithin)
                {
                    current.Composer.UpdateSuggestions(input.Text, input.CaretIndex);
                }
            });
        }
    }

    private void OnInputLostFocus(object? sender, RoutedEventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (sender is TextBox { IsKeyboardFocusWithin: false })
            {
                viewModel?.Composer.CloseSuggestions();
            }
        });

    private void OnSuggestionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ComposerSuggestionItem item })
        {
            AcceptSuggestion(item);
        }
    }

    private void OnSlotHintClick(object? sender, RoutedEventArgs e) => StepComposerSlot(1);

    private bool StepComposerSlot(int direction)
    {
        var input = this.FindControl<TextBox>("Input");
        if (input is null || viewModel is null
            || viewModel.Composer.StepSlot(input.Text, input.CaretIndex, direction) is not { } result)
        {
            return false;
        }

        ApplyComposerResult(input, result);
        return true;
    }

    private void AcceptSuggestion(ComposerSuggestionItem? item)
    {
        var input = this.FindControl<TextBox>("Input");
        if (viewModel?.Composer.Accept(item) is not { } result || input is null)
        {
            return;
        }

        ApplyComposerResult(input, result);
    }

    private static void ApplyComposerResult(TextBox input, ComposerAcceptResult result)
    {
        if (!string.Equals(input.Text, result.Text, StringComparison.Ordinal))
        {
            input.Text = result.Text;
        }

        input.Focus();
        input.CaretIndex = result.SelectionEnd;
        input.SelectionStart = result.SelectionStart;
        input.SelectionEnd = result.SelectionEnd;
    }

    private void BringSelectedSuggestionIntoView()
    {
        if (viewModel is null || this.FindControl<ItemsControl>("SuggestionList") is not { } list)
        {
            return;
        }

        var index = viewModel.Composer.SelectedSuggestionIndex;
        if (index >= 0 && list.ContainerFromIndex(index) is { } container)
        {
            container.BringIntoView();
        }
    }
}