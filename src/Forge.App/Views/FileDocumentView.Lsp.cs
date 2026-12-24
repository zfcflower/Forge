using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Rendering;
using Forge.App.Editing;
using Forge.App.Input;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.Editor.Lsp;
using EditorDocument = AvaloniaEdit.Document.TextDocument;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Views;

public partial class FileDocumentView
{
    private FileDocumentViewModel? lspModel;
    private EditorDocument? lspDocument;
    private EditorLspDiagnosticRenderer? diagnosticRenderer;
    private SemanticTokenColorizer? semanticColorizer;
    private CompletionWindow? completionWindow;
    private CancellationTokenSource? completionCts;
    private CancellationTokenSource? hoverCts;
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private bool diagnosticPointer;
    private bool inlayLinkPointer;
    private int diagnosticPressOffset = -1;
    private Point diagnosticPressPoint;
    private int diagnosticPressCount;
    private EditorLspDefinitionTarget? inlayPressTarget;
    private Point inlayPressPoint;
    private int inlayPressCount;
    private EditorLspDefinitionTarget? inlayClickTarget;
    private DispatcherTimer? diagnosticClickTimer;
    private int diagnosticClickOffset = -1;
    private TopLevel? diagnosticClickDismissalRoot;
    private CancellationTokenSource? definitionCts;
    private CancellationTokenSource? referencesCts;
    private ReferenceListView? referenceList;
    private EditorCodeActionMargin? codeActionMargin;
    private EditorInlayHints? inlayHints;
    private CancellationTokenSource? codeActionCts;
    private MenuFlyout? codeActionFlyout;
    private IReadOnlyList<LspCodeAction> codeActions = [];
    private (int Start, int End) codeActionRange = (-1, -1);
    private int codeActionVersion = -1;
    private CancellationTokenSource? renameCts;
    private Popup? renamePopup;
    private TextBox? renameBox;
    private int renameOffset = -1;
    private int lspGeneration;
    private bool completionIncomplete;
    private bool completionAutomatic;

    /// <summary>Quiet period of a typing burst before the server is asked to complete the word being typed.</summary>
    private const int AutomaticCompletionDelayMilliseconds = 120;
    private int hoverPendingOffset = -1;
    private int hoverStart = -1;
    private int hoverEnd = -1;
    private int hoverPointerOffset = -1;
    private InlayHintHoverKey? hoverInlayKey;
    private EditorLspDefinitionTarget? hoverInlayTarget;
    private InlayHintHoverKey? hoverPointerInlay;
    private InlayHintHit? hoverPointerInlayHit;
    private InlayHintHit? hoverIdleInlay;
    private EditorHoverCard? hoverCard;
    private CancellationTokenSource? hoverCloseCts;
    private bool hoverCardPointerInside;
    private DispatcherTimer? hoverIdleTimer;
    private DispatcherTimer? hoverFadeTimer;
    private int hoverIdleOffset = -1;

    /// <summary>How long the pointer must rest on a symbol before the server is asked for its hover.</summary>
    private const int HoverIdleMilliseconds = 300;

    /// <summary>Local diagnostics need no round trip: the card follows the pointer faster than a server question.</summary>
    private const int DiagnosticHoverIdleMilliseconds = 100;

    /// <summary>Grace period for the pointer to cross from the symbol into the card; shorter and a diagonal move flickers.</summary>
    private const int HoverCloseGraceMilliseconds = 250;

    /// <summary>Delay when the pointer left the editor for good, not on its way into the card.</summary>
    private const int HoverCloseDelayMilliseconds = 120;

    /// <summary>Delay before a hover resumes when the completion list closed under a resting pointer.</summary>
    private const int HoverCompletionResumeMilliseconds = 120;

    /// <summary>Length of the pointer-driven fade-out; the card's own transition carries appearance and fade.</summary>
    private const int HoverFadeOutMilliseconds = 100;

    /// <summary>The references list's own width; it shrinks to the editor's when the view is narrower.</summary>
    private const double ReferenceListWidth = 460;

    /// <summary>Quiet period after the caret moved before the server is asked for the actions at its new position.</summary>
    private const int CodeActionDebounceMilliseconds = 300;

    private void InitEditorLsp()
    {
        Editor.AddHandler(InputElement.KeyDownEvent, OnEditorLspKeyDown, RoutingStrategies.Tunnel);
        Editor.AddHandler(InputElement.PointerPressedEvent, OnEditorLspPointerPressed, RoutingStrategies.Tunnel);
        // Bubble and handled-events-too: AvaloniaEdit's own release handler must reset its drag mode before this runs.
        Editor.AddHandler(InputElement.PointerReleasedEvent, OnEditorLspPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void AttachEditorLsp(FileDocumentViewModel viewModel)
    {
        DetachEditorLsp();
        if (Editor.Document is not { } document)
        {
            return;
        }

        lspModel = viewModel;
        lspDocument = document;
        lspGeneration++;
        var textView = Editor.TextArea.TextView;
        diagnosticRenderer = new EditorLspDiagnosticRenderer(document);
        textView.BackgroundRenderers.Add(diagnosticRenderer);
        var currentVersion = viewModel.EditorDocument?.Version;
        if (viewModel.EditorDiagnostics.Items.Count > 0 && viewModel.EditorDiagnostics.Version == currentVersion)
        {
            diagnosticRenderer.SetDiagnostics(viewModel.EditorDiagnostics);
            bridge?.Diagnostics.SetDiagnostics(viewModel.EditorDiagnostics.Items);
        }

        // The semantic layer is a line transformer, not a renderer: it recolours existing text runs, and the library only
        // calls it for lines it is about to draw.
        semanticColorizer = new SemanticTokenColorizer(Editor, () => EditorOptionsApplier.IsDarkTheme(Editor, EditorSettings.Current));
        textView.LineTransformers.Add(semanticColorizer);
        semanticColorizer.SetIndex(viewModel.EditorSemanticTokens);
        if (bridge is { } attached)
        {
            attached.HighlightingInstalled += OnHighlightingInstalled;
        }
        AttachLspExtras(document);
        viewModel.VisibleLineRange = GetVisibleLineRange;
        viewModel.EditorDiagnosticsChanged += OnEditorDiagnosticsChanged;
        viewModel.SemanticTokensChanged += OnSemanticTokensChanged;
        viewModel.InlayHintsChanged += OnInlayHintsChanged;
        viewModel.CodeActionsRefreshRequested += OnCodeActionsRefreshRequested;
        viewModel.RevealRequested += OnEditorRevealRequested;
        viewModel.EditorLspAttached += OnEditorLspAttached;

        inlayHints = new EditorInlayHints(Editor, document);
        inlayHints.SetEnabled(EditorSettings.Current.ShowInlayHints);
        if (viewModel.EditorInlayHints.Version == currentVersion)
        {
            inlayHints.SetIndex(viewModel.EditorInlayHints);
        }
        textView.ElementGenerators.Add(inlayHints);
        textView.ScrollOffsetChanged += OnEditorScrollForInlayHints;
        EditorSettings.Current.PropertyChanged += OnEditorSettingsChangedForInlayHints;

        // The light bulb lives in the left margin, next to the line number and folding margins. The strip holds its width
        // whether or not there is an action — only the bulb's drawing and its hand cursor come and go — because a margin that
        // re-measured itself moved the whole text sideways whenever the caret crossed a line with actions.
        codeActionMargin = new EditorCodeActionMargin(Editor);
        codeActionMargin.SetCaretLine(Editor.TextArea.Caret.Line);
        codeActionMargin.Requested += OnCodeActionsRequested;
        Editor.TextArea.LeftMargins.Add(codeActionMargin);
        Editor.TextArea.Caret.PositionChanged += OnEditorCaretMoved;
        Editor.TextArea.SelectionChanged += OnEditorSelectionChanged;
        Editor.TextArea.TextEntered += OnEditorLspTextEntered;
        textView.PointerMoved += OnEditorPointerMovedForHover;
        textView.PointerHover += OnEditorHover;
        textView.PointerHoverStopped += OnEditorHoverStopped;
        Editor.PointerExited += OnEditorPointerExited;
        viewModel.BeginEditorLsp();
        ApplyPendingReveal();
        ScheduleCodeActionRefresh();
    }

    private void DetachEditorLsp()
    {
        lspGeneration++;
        CancelEditorLspWork();
        DetachLspExtras();
        UpdateEditorPointerCursor(false, false);
        diagnosticPressOffset = -1;
        inlayPressTarget = null;
        hoverPointerOffset = -1;
        hoverPointerInlay = null;
        hoverPointerInlayHit = null;
        CancelHoverIdle();
        CancelDiagnosticClick();
        var textView = Editor.TextArea.TextView;
        textView.ScrollOffsetChanged -= OnEditorScrollForInlayHints;
        Editor.TextArea.TextEntered -= OnEditorLspTextEntered;
        textView.PointerMoved -= OnEditorPointerMovedForHover;
        textView.PointerHover -= OnEditorHover;
        textView.PointerHoverStopped -= OnEditorHoverStopped;
        Editor.PointerExited -= OnEditorPointerExited;
        if (lspModel is { } viewModel)
        {
            viewModel.VisibleLineRange = null;
            viewModel.EditorDiagnosticsChanged -= OnEditorDiagnosticsChanged;
            viewModel.SemanticTokensChanged -= OnSemanticTokensChanged;
            viewModel.InlayHintsChanged -= OnInlayHintsChanged;
            viewModel.CodeActionsRefreshRequested -= OnCodeActionsRefreshRequested;
            viewModel.RevealRequested -= OnEditorRevealRequested;
            viewModel.EditorLspAttached -= OnEditorLspAttached;
            viewModel.EndEditorLsp(clearCache: false);
            lspModel = null;
        }

        EditorSettings.Current.PropertyChanged -= OnEditorSettingsChangedForInlayHints;
        Editor.TextArea.Caret.PositionChanged -= OnEditorCaretMoved;
        Editor.TextArea.SelectionChanged -= OnEditorSelectionChanged;
        if (codeActionMargin is { } margin)
        {
            margin.Requested -= OnCodeActionsRequested;
            Editor.TextArea.LeftMargins.Remove(margin);
            codeActionMargin = null;
        }

        if (inlayHints is { } hints)
        {
            textView.ElementGenerators.Remove(hints);
            hints.Dispose();
            inlayHints = null;
        }

        CloseRenamePrompt();

        if (semanticColorizer is { } colorizer)
        {
            textView.LineTransformers.Remove(colorizer);
            colorizer.Clear();
            semanticColorizer = null;
        }

        if (bridge is { } attached)
        {
            attached.HighlightingInstalled -= OnHighlightingInstalled;
        }

        CloseReferenceList();

        if (diagnosticRenderer is { } renderer)
        {
            textView.BackgroundRenderers.Remove(renderer);
            renderer.Dispose();
            diagnosticRenderer = null;
            textView.InvalidateLayer(KnownLayer.Selection);
        }

        lspDocument = null;
    }

    private bool IsLspCurrent(FileDocumentViewModel viewModel, int generation) =>
        ReferenceEquals(lspModel, viewModel) && generation == lspGeneration && ReferenceEquals(Editor.Document, lspDocument);

    private void ReportLspViewError(FileDocumentViewModel viewModel, int generation, Exception exception)
    {
        AppLogs.Editor.ZLogError(exception, $"language feature failed");
        if (IsLspCurrent(viewModel, generation))
        {
            viewModel.ReportEditorLspNotice(InspectorStrings.FilesLspUnavailableText(LocText.Literal(exception.Message)));
        }
    }

    private void OnEditorDiagnosticsChanged(object? sender, EditorLspDiagnosticsEventArgs e)
    {
        if (lspModel is not { IsEditorFaulted: false } || diagnosticRenderer is not { } renderer)
        {
            return;
        }

        renderer.SetDiagnostics(e.Set);
        bridge?.Diagnostics.SetDiagnostics(e.Set.Items);
        Editor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
    }

    private void OnEditorRevealRequested(object? sender, EventArgs e) => ApplyPendingReveal();

    private void OnSemanticTokensChanged(object? sender, EditorLspSemanticTokensEventArgs e) => semanticColorizer?.SetIndex(e.Index);

    /// <summary>
    /// TextMate just appended its own line transformer, which would paint over the semantic ranges; moving this one to the end
    /// of the list keeps the semantic classification on top, whatever order the two were installed in.
    /// </summary>
    private void OnHighlightingInstalled(object? sender, EventArgs e)
    {
        if (semanticColorizer is not { } colorizer)
        {
            return;
        }

        var transformers = Editor.TextArea.TextView.LineTransformers;
        if (transformers.Remove(colorizer))
        {
            transformers.Add(colorizer);
        }
    }

    private void ApplyPendingReveal()
    {
        if (lspModel is not { } viewModel || Editor.Document is not { } document)
        {
            return;
        }

        if (viewModel.TakePendingRevealOffset() is { } offset && offset <= document.TextLength)
        {
            MoveCaretTo(document, offset);
            return;
        }

        if (viewModel.TakePendingLineReveal() is not { } reveal)
        {
            return;
        }

        RevealLines(document, reveal.StartLine, reveal.EndLine);
        if (viewModel.TakePendingReviewComment() is { } commentId)
        {
            review?.Reveal(commentId);
        }
    }

    /// <summary>Scrolls to a review line range, selects it and focuses the editor (a review panel jump's destination).</summary>
    private void RevealLines(EditorDocument document, int startLine, int endLine)
    {
        if (document.LineCount == 0)
        {
            return;
        }

        var first = Math.Clamp(startLine, 1, document.LineCount);
        var last = Math.Clamp(Math.Max(endLine, first), first, document.LineCount);
        var start = document.GetLineByNumber(first).Offset;
        var end = document.GetLineByNumber(last).EndOffset;
        Editor.Select(start, Math.Max(0, end - start));
        Editor.ScrollTo(first, 1);
        Editor.TextArea.Caret.BringCaretToView();
        Editor.TextArea.Focus();
    }

    private void MoveCaretTo(EditorDocument document, int offset)
    {
        Editor.TextArea.Caret.Offset = offset;
        Editor.TextArea.ClearSelection();
        var location = document.GetLocation(offset);
        Editor.ScrollTo(location.Line, location.Column);
        Editor.TextArea.Caret.BringCaretToView();
        Editor.TextArea.Focus();
    }

    private void OnEditorLspKeyDown(object? sender, KeyEventArgs e)
    {
        CancelDiagnosticClick();
        if (lspModel is null)
        {
            return;
        }

        CloseHover();
        if (KeymapApplier.Gesture(KeymapActionIds.LspCompletion).Matches(e))
        {
            e.Handled = true;
            _ = ShowCompletionAsync(null, automatic: false);
        }
        else if (KeymapApplier.Gesture(KeymapActionIds.EditorDefinition).Matches(e))
        {
            e.Handled = true;
            GoToDefinitionFromMenu();
        }
        else if (KeymapApplier.Gesture(KeymapActionIds.LspReferences).Matches(e))
        {
            e.Handled = true;
            _ = ShowReferencesAsync(Editor.CaretOffset);
        }
        else if (KeymapApplier.Gesture(KeymapActionIds.EditorCodeAction).Matches(e))
        {
            e.Handled = true;
            _ = ShowCodeActionsAsync();
        }
        else if (KeymapApplier.Gesture(KeymapActionIds.EditorRename).Matches(e))
        {
            e.Handled = true;
            _ = StartRenameAsync();
        }
        else if (KeymapApplier.Gesture(KeymapActionIds.EditorFormat).Matches(e))
        {
            e.Handled = true;
            _ = FormatAsync();
        }
        else if (KeymapApplier.Gesture(KeymapActionIds.EditorSignatureHelp).Matches(e))
        {
            e.Handled = true;
            ShowSignatureFromMenu();
        }
        else if (KeymapApplier.Gesture(KeymapActionIds.EditorToggleInlayHints).Matches(e))
        {
            e.Handled = true;
            ToggleInlayHints();
        }
        else if (KeymapApplier.Gesture(KeymapActionIds.LspWorkspaceSymbol).Matches(e))
        {
            e.Handled = true;
            OpenSymbolSearch();
        }
        else if (ReferenceListIsOpen && e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            CloseReferenceList();
        }
        else if (completionWindow is { } popup && TryMoveCompletionSelection(popup.CompletionList, e, completionAutomatic))
        {
            e.Handled = true;
        }
        else if (IsSignatureOpen && e.Key is Key.Up or Key.Down && e.KeyModifiers == KeyModifiers.None)
        {
            // Browsing the overloads: the reader moves the highlight, the text stays untouched. It sits after the completion
            // list so an open completion window keeps the arrow keys it was opened for.
            e.Handled = true;
            MoveSignatureSelection(e.Key == Key.Up ? -1 : 1);
        }
        else if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            // A list the user did not ask for must not eat the key: Escape then belongs to whatever else is listening.
            var hadWork = (completionCts is not null && !completionAutomatic) || definitionCts is not null;
            CloseSignature();
            CancelEditorLspWork();
            if (hadWork)
            {
                e.Handled = true;
            }
        }
    }

    /// <summary>
    /// Moves the completion list's selection from the editor's key handler. The library forwards arrows through a stacked
    /// input handler, which in the real window did not move the selection (a headless run did not catch it because the
    /// synthetic path works there); doing it here is deterministic, and marking the event handled keeps the library from
    /// stepping twice. Modifier-free keys only: Ctrl+Home and friends stay with the editor.
    /// </summary>
    private static bool TryMoveCompletionSelection(AvaloniaEdit.CodeCompletion.CompletionList list, KeyEventArgs e, bool automatic)
    {
        // A list that opened by itself while typing only owns the arrows: Home, End and the page keys keep moving the caret.
        if (e.KeyModifiers != KeyModifiers.None || list.ListBox is not { } box || box.ItemCount == 0 ||
            (automatic && e.Key is not (Key.Up or Key.Down)))
        {
            return false;
        }

        var index = box.SelectedIndex;
        var target = e.Key switch
        {
            Key.Down => index + 1,
            Key.Up => index - 1,
            Key.PageDown => index + Math.Max(1, box.VisibleItemCount),
            Key.PageUp => index - Math.Max(1, box.VisibleItemCount),
            Key.Home => 0,
            Key.End => box.ItemCount - 1,
            _ => int.MinValue,
        };

        if (target == int.MinValue)
        {
            return false;
        }

        // Wrap around like the library does, so Up on the first item lands on the last one.
        var count = box.ItemCount;
        target = ((target % count) + count) % count;
        box.SelectIndex(target);
        return true;
    }

    private void OnEditorLspTextEntered(object? sender, TextInputEventArgs e)
    {
        if (lspModel is not { } viewModel || Editor.IsReadOnly || string.IsNullOrEmpty(e.Text))
        {
            return;
        }

        OnTextEnteredForSignature(viewModel, e.Text);

        // A list the typed text filtered down to nothing would keep Enter and Tab for itself; the library filters after this
        // event, so look once it has.
        if (completionWindow is { } open)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(completionWindow, open) && open.CompletionList.ListBox?.ItemCount == 0)
                {
                    CloseCompletionWindow();
                }
            });
        }

        // Typing invalidates the code action answer: the offsets the server computed no longer describe this text.
        codeActionRange = (-1, -1);
        codeActionVersion = -1;
        codeActionMargin?.SetActions(false);

        // A list the server marked incomplete is re-asked on the next character: its own filtering would show a shrinking
        // snapshot of what it already sent, not what the document now asks for.
        if (completionWindow is not null && completionIncomplete)
        {
            _ = ShowCompletionAsync(null, automatic: true);
            return;
        }

        foreach (var trigger in viewModel.CompletionTriggers)
        {
            if (string.Equals(e.Text, trigger, StringComparison.Ordinal))
            {
                _ = ShowCompletionAsync(trigger, automatic: false);
                return;
            }
        }

        // Typing a word opens the list too, as in any code editor: without it a language only completes after `.` or Ctrl+Space,
        // which for JavaScript and HTML (where most completions are plain identifiers and tags) looks like no completion at all.
        // Once the list is open it filters by itself, so only an absent list asks the server; a word asks at its first letter,
        // and the following letters only while that request is still pending (they move it to where the user stopped).
        // A word the user dismissed the list for stays quiet until the next one.
        if (completionWindow is null && viewModel.SupportsCompletion && e.Text.Length == 1 && IsAutomaticTrigger(e.Text[0]) &&
            (completionCts is not null || !IsIdentifierBefore(Editor.CaretOffset - 2)))
        {
            _ = ShowCompletionAsync(null, automatic: true);
        }
    }

    private static bool IsAutomaticTrigger(char c) => char.IsAsciiLetter(c) || c == '_';

    private bool IsIdentifierBefore(int offset) =>
        offset >= 0 && Editor.Document is { } document && document.TextLength > offset &&
        document.GetCharAt(offset) is var c && (char.IsLetterOrDigit(c) || c is '_' or '$');

    private void OnEditorLspPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // A press in the text is a press outside the overlays: either one is painted over the text rather than inside it, so
        // a press that reaches the editor is somewhere the reader wanted to be instead of reading them.
        CloseHover();
        CloseReferenceList();
        CancelDiagnosticClick();
        if (lspModel is null)
        {
            return;
        }

        // A still click on a diagnostic opens the quick-fix list from its start, the same work the bulb and Ctrl+. do
        // from the caret line. The press stays unhandled so drag-selection and double-click still reach the editor; the
        // release decides whether it was a click.
        diagnosticPressOffset = -1;
        inlayPressTarget = null;
        var modifiers = e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta | KeyModifiers.Shift | KeyModifiers.Alt);
        var isLeft = e.GetCurrentPoint(Editor).Properties.IsLeftButtonPressed;
        if (isLeft && TryGetInlayHintAt(e, out var inlayHit))
        {
            if (inlayHit.Target is { } target)
            {
                if (modifiers is KeyModifiers.Control or KeyModifiers.Meta)
                {
                    e.Handled = true;
                    NavigateToDefinitionTarget(target);
                    return;
                }

                if (e.ClickCount == 1 && modifiers == KeyModifiers.None)
                {
                    inlayPressTarget = target;
                    inlayPressPoint = e.GetPosition(Editor);
                    inlayPressCount = e.ClickCount;
                }

                return;
            }

            if (modifiers is KeyModifiers.None or KeyModifiers.Control or KeyModifiers.Meta)
            {
                e.Handled = true;
            }

            return;
        }

        if (e.ClickCount == 1 &&
            modifiers == KeyModifiers.None &&
            isLeft && TryGetDiagnosticRange(e, out var diagnosticStart))
        {
            diagnosticPressOffset = diagnosticStart;
            diagnosticPressPoint = e.GetPosition(Editor);
            diagnosticPressCount = e.ClickCount;
        }

        // The margin container above the margins does not pass a hit through to them (its item container has no background),
        // so the press arrives here: a press inside the bulb's own bounds is the bulb.
        if (codeActionMargin is { HasActions: true } margin && IsInsideMargin(margin, e))
        {
            e.Handled = true;
            _ = ShowCodeActionsAsync();
            return;
        }

        if (modifiers is not (KeyModifiers.Control or KeyModifiers.Meta) ||
            !isLeft ||
            !TryGetOffsetAt(e, out var offset))
        {
            return;
        }

        e.Handled = true;
        _ = GoToDefinitionAsync(offset);
    }

    /// <summary>
    /// The click half of a diagnostic press: a single still left release arms the quick fix after the double-click window,
    /// so a double-click on a diagnosed word still selects it and a drag selection stays the editor's. The handler runs on the
    /// bubble route with handled events too, so AvaloniaEdit's own release handler has already reset its drag mode.
    /// </summary>
    private void OnEditorLspPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var target = inlayPressTarget;
        inlayPressTarget = null;
        if (target is not null)
        {
            if (inlayPressCount == 1 && e.InitialPressMouseButton == MouseButton.Left && lspModel is not null &&
                Editor.SelectionLength == 0)
            {
                var inlayDelta = e.GetPosition(Editor) - inlayPressPoint;
                if (Math.Abs(inlayDelta.X) <= 3 && Math.Abs(inlayDelta.Y) <= 3)
                {
                    inlayClickTarget = target;
                    diagnosticClickOffset = -1;
                    ArmDeferredClickTimer();
                }
            }

            return;
        }

        var start = diagnosticPressOffset;
        diagnosticPressOffset = -1;
        if (start < 0 || diagnosticPressCount != 1 || e.InitialPressMouseButton != MouseButton.Left || lspModel is null)
        {
            return;
        }

        var delta = e.GetPosition(Editor) - diagnosticPressPoint;
        if (Math.Abs(delta.X) > 3 || Math.Abs(delta.Y) > 3)
        {
            return;
        }

        inlayClickTarget = null;
        diagnosticClickOffset = start;
        ArmDeferredClickTimer();
    }

    private void ArmDeferredClickTimer()
    {
        if (diagnosticClickTimer is null)
        {
            diagnosticClickTimer = new DispatcherTimer();
            diagnosticClickTimer.Tick += OnDiagnosticClickTick;
        }

        diagnosticClickTimer.Interval = DoubleClickDelay();
        diagnosticClickTimer.Stop();
        diagnosticClickTimer.Start();
    }

    private void OnDiagnosticClickTick(object? sender, EventArgs e)
    {
        diagnosticClickTimer?.Stop();
        var inlayTarget = inlayClickTarget;
        inlayClickTarget = null;
        var start = diagnosticClickOffset;
        diagnosticClickOffset = -1;
        if (inlayTarget is not null)
        {
            NavigateToDefinitionTarget(inlayTarget);
            return;
        }

        if (start < 0 || lspModel is null || Editor.Document is not { } document || start > document.TextLength ||
            diagnosticRenderer is not { } renderer || renderer.FindAt(Math.Min(start, document.TextLength)) is not { Count: > 0 })
        {
            return;
        }

        Editor.TextArea.Caret.Offset = start;
        _ = ShowCodeActionsAsync();
    }

    private void CancelDiagnosticClick()
    {
        diagnosticClickTimer?.Stop();
        diagnosticClickOffset = -1;
        inlayClickTarget = null;
    }

    /// <summary>Any press anywhere in the window drops a pending diagnostic click, so typing or a click elsewhere wins.</summary>
    private void AttachDiagnosticClickDismissal()
    {
        DetachDiagnosticClickDismissal();
        diagnosticClickDismissalRoot = TopLevel.GetTopLevel(this);
        diagnosticClickDismissalRoot?.AddHandler(InputElement.PointerPressedEvent, OnAnyPointerPressedForDiagnosticClick, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void DetachDiagnosticClickDismissal()
    {
        var root = diagnosticClickDismissalRoot;
        diagnosticClickDismissalRoot = null;
        root?.RemoveHandler(InputElement.PointerPressedEvent, OnAnyPointerPressedForDiagnosticClick);
    }

    private void OnAnyPointerPressedForDiagnosticClick(object? sender, PointerPressedEventArgs e) => CancelDiagnosticClick();

    /// <summary>The platform's double-click interval, so a slow second click still counts as one; 400 ms when it reports none.</summary>
    private static TimeSpan DoubleClickDelay()
    {
        var delay = Application.Current?.PlatformSettings?.GetDoubleTapTime(PointerType.Mouse);
        return delay is { } time && time > TimeSpan.Zero ? time : TimeSpan.FromMilliseconds(400);
    }

    private static bool IsInsideMargin(Control margin, PointerEventArgs e) =>
        e.GetCurrentPoint(margin).Properties.IsLeftButtonPressed &&
        new Rect(margin.Bounds.Size).Contains(e.GetPosition(margin));

    /// <summary>Whether the pointer is over the editor's text right now; a discard, because the offset itself is irrelevant.</summary>
    private bool IsPointerOverText(PointerEventArgs e) => TryGetOffsetAt(e, out _);

    private bool TryGetOffsetAt(PointerEventArgs e, out int offset)
    {
        offset = 0;
        var textView = Editor.TextArea.TextView;
        if (Editor.Document is not { } document || !textView.VisualLinesValid)
        {
            return false;
        }

        var local = e.GetPosition(textView);
        if (!new Rect(textView.Bounds.Size).Contains(local) ||
            textView.GetPositionFloor(local + textView.ScrollOffset) is not { } position)
        {
            return false;
        }

        if (position.Line < 1 || position.Line > document.LineCount || position.Column > document.GetLineByNumber(position.Line).Length)
        {
            return false;
        }

        offset = document.GetOffset(position.Location);
        return true;
    }

    /// <param name="triggerCharacter">The declared trigger the user typed, passed to the server as the completion context.</param>
    /// <param name="automatic">A request the user did not ask for: when the server has nothing, stay silent instead of offering document words.</param>
    private async Task ShowCompletionAsync(string? triggerCharacter, bool automatic)
    {
        if (lspModel is not { } viewModel || Editor.IsReadOnly || Editor.Document is not { } document)
        {
            return;
        }

        CloseCompletionWindow();
        var generation = lspGeneration;
        var cts = ReplaceCts(ref completionCts);
        completionAutomatic = automatic;
        try
        {
            if (automatic)
            {
                // Typing is a burst: each letter replaces the pending request, so the server is asked once the user pauses and
                // for the caret where they stopped, instead of once per keystroke with answers that are stale on arrival.
                await Task.Delay(AutomaticCompletionDelayMilliseconds, cts.Token).ConfigureAwait(true);
            }

            var offset = Editor.CaretOffset;
            var versionBefore = document.Version;
            var result = await viewModel.RequestCompletionAsync(offset, triggerCharacter, automatic, cts.Token).ConfigureAwait(true);
            if (result is null && !automatic)
            {
                // No session, no server completion, or a server that returned nothing: the words of the document are still
                // something to offer, as long as this request is not a cancelled or superseded one.
                if (cts.IsCancellationRequested || !IsLspCurrent(viewModel, generation) ||
                    !ReferenceEquals(Editor.Document, document) || Editor.CaretOffset != offset ||
                    document.Version.CompareAge(versionBefore) != 0)
                {
                    return;
                }

                result = EditorWordCompletion.Build(document, offset);
            }

            if (result is null || cts.IsCancellationRequested || !IsLspCurrent(viewModel, generation) ||
                !ReferenceEquals(Editor.Document, document) || Editor.CaretOffset != result.RequestOffset ||
                document.Version.CompareAge(versionBefore) != 0)
            {
                return;
            }

            ShowCompletionWindow(viewModel, document, result);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportLspViewError(viewModel, generation, exception);
        }
        finally
        {
            if (ReferenceEquals(completionCts, cts))
            {
                completionCts = null;
            }

            cts.Dispose();
        }
    }

    private void ShowCompletionWindow(FileDocumentViewModel viewModel, EditorDocument document, EditorLspCompletion result)
    {
        var caret = Editor.CaretOffset;
        if (result.PrefixStart > caret)
        {
            return;
        }

        var prefix = document.GetText(result.PrefixStart, caret - result.PrefixStart);
        if (!result.Items.Any(item => item.FilterText.Contains(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var log = new EditorLspChangeLog(document);
        try
        {
            completionIncomplete = result.IsIncomplete;
            var window = new CompletionWindow(Editor.TextArea) { StartOffset = result.PrefixStart };
            window.CompletionList.IsFiltering = true;
            // The workbench's row lists blank out ListBoxItem backgrounds globally; this class gives the popup back a
            // visible selected row (see Resources/Controls.axaml).
            window.CompletionList.Classes.Add("completion");
            void ApplyFailed() => viewModel.ReportEditorLspNotice(InspectorStrings.FilesEditorLspApplyFailedText());
            Func<EditorLspCompletionItem, CancellationToken, Task<EditorLspEdit[]?>>? resolve = result.Resolve is { } context
                ? (item, token) => viewModel.ResolveCompletionEditsAsync(item, context, token)
                : null;
            for (var rank = 0; rank < result.Items.Count; rank++)
            {
                window.CompletionList.CompletionData.Add(
                    new EditorLspCompletionData(result.Items[rank], rank, log, ApplyFailed, resolve));
            }

            // The item under the selection has its late edits (an auto-import) asked for now, so Enter usually finds them.
            EditorLspCompletionData? selected = null;
            window.CompletionList.SelectionChanged += (_, _) =>
            {
                selected?.Deselect();
                selected = window.CompletionList.SelectedItem as EditorLspCompletionData;
                selected?.Prefetch();
            };

            window.Closed += (_, _) =>
            {
                // The library closes the window before it asks the accepted item to complete, so whether an item was accepted is
                // only known once that call has happened: look at the end of this turn.
                var offered = window.CompletionList.CompletionData.OfType<EditorLspCompletionData>().ToArray();
                Dispatcher.UIThread.Post(() =>
                {
                    foreach (var data in offered)
                    {
                        data.Release();
                    }
                });

                log.Dispose();
                if (ReferenceEquals(completionWindow, window))
                {
                    completionWindow = null;
                    completionIncomplete = false;
                    ArmHoverAfterCompletion();
                }
            };
            completionWindow = window;
            // The list plus one fixed key hint under it: the window's child was the bare list, so the row is detached
            // before the wrapper claims it.
            var list = window.CompletionList;
            window.Child = null;
            window.Child = new StackPanel
            {
                Children =
                {
                    list,
                    new TextBlock
                    {
                        Text = Loc.Instance[InspectorStrings.Keys.FilesEditorLspCompletionHint],
                        FontSize = 10.5,
                        Opacity = 0.65,
                        Margin = new Thickness(6, 0, 6, 4),
                    },
                },
            };
            window.Show();
            list.SelectItem(prefix);
            CompletionOpened?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            log.Dispose();
            completionWindow = null;
            throw;
        }
    }

    private void CloseCompletionWindow()
    {
        var window = completionWindow;
        completionWindow = null;
        completionIncomplete = false;
        window?.Hide();
        ArmHoverAfterCompletion();
    }

    private void OnEditorHover(object? sender, PointerEventArgs e)
    {
        if (TryGetInlayHintAt(e, out var inlayHit))
        {
            hoverPointerOffset = -1;
            hoverPointerInlay = inlayHit.Key;
            hoverPointerInlayHit = inlayHit;
            TryShowInlayHover(inlayHit);
            return;
        }

        hoverPointerInlay = null;
        hoverPointerInlayHit = null;
        if (!TryGetOffsetAt(e, out var offset))
        {
            hoverPointerOffset = -1;
            CloseHover();
            return;
        }

        hoverPointerOffset = offset;
        TryShowHover(offset);
    }

    /// <summary>
    /// Starts the hover on our own idle period instead of the platform's 400 ms hover timer: the pointer resting on a symbol
    /// for <see cref="HoverIdleMilliseconds"/> is the same question, asked sooner. <see cref="OnEditorHover"/> stays wired, and
    /// the shared dedupe makes the later platform event a no-op.
    /// </summary>
    private void OnEditorPointerMovedForHover(object? sender, PointerEventArgs e)
    {
        if (TryGetInlayHintAt(e, out var inlayHit))
        {
            UpdateEditorPointerCursor(overDiagnostic: false, overInlayLink: inlayHit.Target is not null);
            hoverPointerOffset = -1;
            hoverPointerInlay = inlayHit.Key;
            hoverPointerInlayHit = inlayHit;
            if (completionWindow is not null)
            {
                CancelHoverIdle();
                return;
            }

            if (IsHoverCardOpen && hoverInlayKey == inlayHit.Key)
            {
                CancelHoverClose();
                return;
            }

            if (hoverIdleTimer?.IsEnabled == true && hoverIdleInlay is { } pending && pending.Key == inlayHit.Key)
            {
                return;
            }

            hoverCts?.Cancel();
            hoverPendingOffset = -1;
            hoverIdleOffset = -1;
            hoverIdleInlay = inlayHit;
            ArmHoverIdle(DiagnosticHoverIdleMilliseconds);
            return;
        }

        hoverPointerInlay = null;
        hoverPointerInlayHit = null;
        if (hoverIdleInlay is not null)
        {
            CancelHoverIdle();
        }

        if (IsHoverCardOpen && hoverInlayKey is not null)
        {
            ScheduleHoverClose(HoverCloseGraceMilliseconds);
        }

        var overDiagnostic = TryGetDiagnosticRange(e, out _);
        UpdateEditorPointerCursor(overDiagnostic, overInlayLink: false);
        if (!TryGetOffsetAt(e, out var offset))
        {
            // Off the text (margin, line numbers): the question is gone, so the wait and the request go with it.
            hoverPointerOffset = -1;
            CancelHoverIdle();
            ScheduleHoverClose(HoverCloseGraceMilliseconds);
            return;
        }

        hoverPointerOffset = offset;
        if (completionWindow is not null)
        {
            // The completion list owns the pointer until it closes; the close handler arms the hover again.
            CancelHoverIdle();
            return;
        }

        if ((IsHoverCardOpen && hoverInlayKey is null && offset >= hoverStart && offset <= hoverEnd) || (hoverCts is not null && hoverPendingOffset == offset))
        {
            return;
        }

        if (!overDiagnostic && !HasHoverTarget(offset))
        {
            // Blank space with nothing local to explain: close the card promptly instead of asking the server for nothing.
            CancelHoverIdle();
            ScheduleHoverClose(HoverCloseDelayMilliseconds);
            return;
        }

        hoverIdleOffset = offset;
        ArmHoverIdle(overDiagnostic ? DiagnosticHoverIdleMilliseconds : HoverIdleMilliseconds);
    }

    private void ArmHoverIdle(int delayMilliseconds)
    {
        if (hoverIdleTimer is null)
        {
            hoverIdleTimer = new DispatcherTimer();
            hoverIdleTimer.Tick += OnHoverIdleTick;
        }

        hoverIdleTimer.Interval = TimeSpan.FromMilliseconds(delayMilliseconds);
        hoverIdleTimer.Stop();
        hoverIdleTimer.Start();
    }

    /// <summary>Stops a pending hover wait and cancels a request in flight; a card already up is closed by its own path.</summary>
    private void CancelHoverIdle()
    {
        hoverIdleTimer?.Stop();
        hoverIdleOffset = -1;
        hoverIdleInlay = null;
        hoverCts?.Cancel();
        hoverPendingOffset = -1;
    }

    /// <summary>Whitespace with no diagnostic has nothing a hover could explain; everything else is left to the server.</summary>
    private bool HasHoverTarget(int offset)
    {
        if (Editor.Document is not { } document)
        {
            return false;
        }

        var at = Math.Clamp(offset, 0, document.TextLength);
        var here = at < document.TextLength ? document.GetCharAt(at) : '\0';
        var before = at > 0 ? document.GetCharAt(at - 1) : '\0';
        return !(char.IsWhiteSpace(here) && char.IsWhiteSpace(before));
    }

    private void OnHoverIdleTick(object? sender, EventArgs e)
    {
        hoverIdleTimer?.Stop();
        var inlay = hoverIdleInlay;
        hoverIdleInlay = null;
        var offset = hoverIdleOffset;
        hoverIdleOffset = -1;
        if (completionWindow is not null)
        {
            return;
        }

        if (inlay is { } hit)
        {
            TryShowInlayHover(hit);
        }
        else if (offset >= 0)
        {
            TryShowHover(offset);
        }
    }

    /// <summary>The one place a hover request starts from, shared by the idle timer and the platform's hover event.</summary>
    private void TryShowHover(int offset)
    {
        if (lspModel is not { } viewModel || completionWindow is not null || Editor.Document is not { } document)
        {
            return;
        }

        if ((IsHoverCardOpen && hoverInlayKey is null && offset >= hoverStart && offset <= hoverEnd) ||
            (hoverCts is not null && hoverPendingOffset == offset))
        {
            return;
        }

        _ = ShowHoverAsync(viewModel, document, offset);
    }

    private void TryShowInlayHover(InlayHintHit hit)
    {
        if (lspModel is null || completionWindow is not null || hoverPointerInlay != hit.Key)
        {
            return;
        }

        var tooltip = ResolveInlayHintTooltip(hit);
        if (tooltip is null)
        {
            if (IsHoverCardOpen)
            {
                CloseHover();
            }

            return;
        }

        hoverCts?.Cancel();
        hoverPendingOffset = -1;
        hoverStart = -1;
        hoverEnd = -1;
        hoverInlayKey = hit.Key;
        hoverInlayTarget = hit.Target;
        ShowHoverCard(
            InlayRectInEditor(hit.VisualRect),
            new EditorLspHoverContent([], tooltip, IsMarkdown: false, ShowDefinition: hit.Target is not null, ShowReferences: false));
    }

    private static string? ResolveInlayHintTooltip(InlayHintHit hit)
    {
        if (hit.Tooltip is { Length: > 0 } serverTooltip)
        {
            return serverTooltip;
        }

        if (hit.Kind == InlayHintKind.Parameter)
        {
            var name = CleanHintFallbackName(hit.Text, hit.HintLabel, isType: false);
            return name.Length == 0 ? null : EditorStrings.EditorInlayHintParameterText(LocText.Literal(name)).ToString();
        }

        if (hit.Kind == InlayHintKind.Type)
        {
            var name = CleanHintFallbackName(hit.Text, hit.HintLabel, isType: true);
            return name.Length == 0 ? null : EditorStrings.EditorInlayHintTypeText(LocText.Literal(name)).ToString();
        }

        return null;
    }

    private static string CleanHintFallbackName(string partText, string hintLabel, bool isType)
    {
        var candidate = CleanPartName(partText, isType);
        if (HasIdentifierChar(candidate))
        {
            return candidate;
        }

        var full = CleanPartName(hintLabel, isType);
        return full.Length > 0 ? full : candidate;
    }

    private static bool HasIdentifierChar(string text)
    {
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch) || ch == '_')
            {
                return true;
            }
        }

        return false;
    }

    private static string CleanPartName(string text, bool isType)
    {
        var span = text.AsSpan().Trim();
        span = isType ? span.TrimStart(':').Trim() : span.TrimEnd(':').Trim();
        return span.Length == 0 ? string.Empty : span.ToString();
    }

    private bool TryGetInlayHintAt(PointerEventArgs e, out InlayHintHit hit)
    {
        hit = default;
        if (inlayHints is not { Enabled: true } hints)
        {
            return false;
        }

        var textView = Editor.TextArea.TextView;
        if (!textView.VisualLinesValid)
        {
            return false;
        }

        var local = e.GetPosition(textView);
        return new Rect(textView.Bounds.Size).Contains(local) && hints.HitTest(local + textView.ScrollOffset, out hit);
    }

    private void OnEditorHoverStopped(object? sender, PointerEventArgs e)
    {
        if (hoverInlayKey is { } openInlay && TryGetInlayHintAt(e, out var inlayHit) && inlayHit.Key == openInlay)
        {
            return;
        }

        if (hoverInlayKey is null && TryGetOffsetAt(e, out var offset) && IsHoverCardOpen && offset >= hoverStart && offset <= hoverEnd)
        {
            return;
        }

        ScheduleHoverClose(HoverCloseGraceMilliseconds);
    }

    private void OnEditorPointerExited(object? sender, PointerEventArgs e)
    {
        UpdateEditorPointerCursor(false, false);
        hoverPointerOffset = -1;
        hoverPointerInlay = null;
        hoverPointerInlayHit = null;
        CancelHoverIdle();
        ScheduleHoverClose(HoverCloseDelayMilliseconds);
    }

    /// <summary>The diagnostic under the pointer: a squiggle, or the end-of-line mark of a marked line.</summary>
    private bool TryGetDiagnosticRange(PointerEventArgs e, out int start)
    {
        start = 0;
        if (diagnosticRenderer is not { } renderer || Editor.Document is not { } document)
        {
            return false;
        }

        if (TryGetOffsetAt(e, out var offset) && renderer.FindAt(offset) is { Count: > 0 } covering)
        {
            start = covering[0].Start;
            return true;
        }

        return TryGetEndOfLineBadge(e, document, renderer, out start);
    }

    /// <summary>
    /// The '●' mark sits after the last character, where no document offset exists: its hit box is the line end's visual
    /// position widened by one glyph.
    /// </summary>
    private bool TryGetEndOfLineBadge(PointerEventArgs e, EditorDocument document, EditorLspDiagnosticRenderer renderer, out int start)
    {
        start = 0;
        var textView = Editor.TextArea.TextView;
        if (!textView.VisualLinesValid || textView.VisualLines.Count == 0)
        {
            return false;
        }

        var local = e.GetPosition(textView);
        if (!new Rect(textView.Bounds.Size).Contains(local))
        {
            return false;
        }

        var point = local + textView.ScrollOffset;
        if (textView.GetPositionFloor(point) is not { } position || position.Line < 1 || position.Line > document.LineCount)
        {
            return false;
        }

        var line = document.GetLineByNumber(position.Line);
        if (bridge?.Diagnostics.LineHasDiagnostics(line.EndOffset) != true)
        {
            return false;
        }

        var lineEnd = new AvaloniaEdit.TextViewPosition(document.GetLocation(line.EndOffset));
        var top = textView.GetVisualPosition(lineEnd, VisualYPosition.LineTop);
        var bottom = textView.GetVisualPosition(lineEnd, VisualYPosition.LineBottom);
        var glyph = Math.Max(8, Editor.FontSize * 0.8);
        if (point.Y < top.Y - 1 || point.Y > bottom.Y + 1 || point.X < top.X - 2 || point.X > top.X + glyph + 4)
        {
            return false;
        }

        var onLine = renderer.FindOnLine(line.LineNumber);
        if (onLine.Count == 0)
        {
            return false;
        }

        start = onLine[0].Start;
        return true;
    }

    private void UpdateEditorPointerCursor(bool overDiagnostic, bool overInlayLink)
    {
        diagnosticPointer = overDiagnostic;
        inlayLinkPointer = overInlayLink;
        var textView = Editor.TextArea.TextView;
        if (overDiagnostic || overInlayLink)
        {
            // The editor resets its view cursor on some pointer moves; re-assign so the hand survives element changes.
            if (!ReferenceEquals(textView.Cursor, HandCursor))
            {
                textView.Cursor = HandCursor;
            }
        }
        else if (ReferenceEquals(textView.Cursor, HandCursor))
        {
            textView.ClearValue(InputElement.CursorProperty);
        }
    }

    private async Task ShowHoverAsync(FileDocumentViewModel viewModel, EditorDocument document, int offset)
    {
        var generation = lspGeneration;
        var cts = ReplaceCts(ref hoverCts);
        hoverPendingOffset = offset;
        var versionBefore = document.Version;
        try
        {
            // No quiet period of our own: the editor only raises PointerHover once the pointer has stopped on the text
            // (the platform's own 400 ms hover timer), so a delay here was pure latency on top of it.
            var hover = await viewModel.RequestHoverAsync(offset, cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested || !IsLspCurrent(viewModel, generation) || !ReferenceEquals(Editor.Document, document) ||
                document.Version.CompareAge(versionBefore) != 0)
            {
                return;
            }

            var diagnostics = new List<string>();
            var start = hover?.Start ?? offset;
            var end = hover?.End ?? offset;
            if (diagnosticRenderer is { } renderer)
            {
                // The end-of-line dot belongs to the line, not to a squiggle, so it explains its own messages.
                var covering = renderer.FindAt(offset);
                if (covering.Count == 0 && document.GetLineByOffset(Math.Min(offset, document.TextLength)) is { } line &&
                    bridge?.Diagnostics.LineHasDiagnostics(line.EndOffset) == true)
                {
                    covering = renderer.FindOnLine(line.LineNumber);
                }

                foreach (var diagnostic in covering)
                {
                    diagnostics.Add(Loc.Instance[SeverityKey(diagnostic.Severity)] + ": " + diagnostic.Message +
                        (string.IsNullOrEmpty(diagnostic.Code) ? string.Empty : " [" + diagnostic.Code + "]"));
                    if (hover is null)
                    {
                        start = diagnostic.Start;
                        end = diagnostic.End;
                    }
                }
            }

            if (hover is null && diagnostics.Count == 0)
            {
                CloseHover();
                return;
            }

            // The pointer moved on while the answer was on the wire: nothing is shown at a place it already left.
            if (!hoverCardPointerInside &&
                (hoverPointerInlay is not null || hoverPointerOffset < 0 ||
                 (hoverPointerOffset != offset && (hoverPointerOffset < start || hoverPointerOffset > end))))
            {
                return;
            }

            hoverInlayKey = null;
            hoverInlayTarget = null;
            hoverStart = start;
            hoverEnd = end;
            ShowHoverCard(
                SymbolLineInEditor(start),
                new EditorLspHoverContent(diagnostics, hover?.Markup ?? string.Empty, hover?.IsMarkdown ?? true));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportLspViewError(viewModel, generation, exception);
        }
        finally
        {
            if (ReferenceEquals(hoverCts, cts))
            {
                hoverCts = null;
                hoverPendingOffset = -1;
            }

            cts.Dispose();
        }
    }

    private static string SeverityKey(DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Error => InspectorStrings.Keys.FilesEditorLspSeverityError,
        DiagnosticSeverity.Warning => InspectorStrings.Keys.FilesEditorLspSeverityWarning,
        DiagnosticSeverity.Information => InspectorStrings.Keys.FilesEditorLspSeverityInformation,
        _ => InspectorStrings.Keys.FilesEditorLspSeverityHint,
    };

    /// <summary>
    /// Opens the card under the symbol at <paramref name="offset"/>, or re-points the one already open: the pointer moving to
    /// another symbol replaces the content and the anchor instead of tearing a popup down and building another.
    /// </summary>
    private void ShowHoverCard((double Left, double Top, double Bottom) anchor, EditorLspHoverContent content)
    {
        hoverFadeTimer?.Stop();
        CancelHoverClose();
        var card = hoverCard ??= CreateHoverCard();
        var appearing = !card.IsVisible;
        card.Show(content);
        card.IsVisible = true;
        PlaceAboveAnchor(anchor, card, HoverLayer);
        if (appearing)
        {
            card.Opacity = 0;
            Dispatcher.UIThread.Post(() =>
            {
                if (card.IsVisible && ReferenceEquals(hoverCard, card))
                {
                    card.Opacity = 1;
                }
            });
        }
        else
        {
            card.Opacity = 1;
        }

        HoverCardOpened?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Places an editor overlay above the line the symbol at <paramref name="offset"/> sits on: its bottom edge rests on
    /// that line's top edge, 2 px clear of it, and it covers the text before the line rather than the line or the code after
    /// it (SPEC「悬停卡片 · 位置」). It is clamped into <paramref name="layer"/> and flips below the line, top edge 2 px under
    /// it, only when the view has no room above. The hover card and the references list are placed the same way on purpose.
    /// </summary>
    private void PlaceAboveSymbolLine(int offset, Control overlay, Canvas layer) =>
        PlaceAboveAnchor(SymbolLineInEditor(offset), overlay, layer);

    private static void PlaceAboveAnchor((double Left, double Top, double Bottom) line, Control overlay, Canvas layer)
    {
        var available = layer.Bounds;
        overlay.InvalidateMeasure();
        overlay.Measure(new Size(Math.Max(240, available.Width - 16), Math.Max(120, available.Height - 16)));
        var size = overlay.DesiredSize;
        var left = Math.Clamp(line.Left, 8, Math.Max(8, available.Width - size.Width - 8));
        var top = line.Top - size.Height - 2;
        if (top < 8)
        {
            top = Math.Min(available.Height - size.Height - 8, line.Bottom + 2);
        }

        Canvas.SetLeft(overlay, left);
        Canvas.SetTop(overlay, top);
    }

    private EditorHoverCard CreateHoverCard()
    {
        var card = new EditorHoverCard(Editor);
        card.IsVisible = false;
        HoverLayer.Children.Add(card);
        card.DefinitionRequested += (_, _) =>
        {
            var inlayTarget = hoverInlayTarget;
            var offset = hoverStart;
            CloseHover();
            if (inlayTarget is not null)
            {
                NavigateToDefinitionTarget(inlayTarget);
            }
            else
            {
                _ = GoToDefinitionAsync(offset);
            }
        };
        card.ReferencesRequested += (_, _) =>
        {
            var offset = hoverStart;
            CloseHover();
            _ = ShowReferencesAsync(offset);
        };
        // The pointer has to be able to travel from the symbol into the card: leaving the editor starts the grace period and
        // entering the card cancels it.
        card.PointerEntered += (_, _) =>
        {
            hoverCardPointerInside = true;
            CancelHoverClose();
            CancelHoverIdle();
        };
        card.PointerExited += (_, e) =>
        {
            hoverCardPointerInside = false;
            // Back over the text the card belongs to: the text's own hover handling decides from there — resting on the
            // symbol keeps the card, moving to another symbol re-points it, leaving the symbol closes it through
            // OnEditorHoverStopped. Only a trip out of the editor starts the grace period here; scheduling it on every exit
            // closed a card the pointer had just returned onto (220 ms later) and re-opened it, an off/on blink mid-read.
            if (!IsPointerOverText(e) && !TryGetInlayHintAt(e, out InlayHintHit _))
            {
                ScheduleHoverClose(HoverCloseGraceMilliseconds);
            }
        };
        return card;
    }

    private (double Left, double Top, double Bottom) InlayRectInEditor(Rect docRect)
    {
        var textView = Editor.TextArea.TextView;
        var origin = textView.TranslatePoint(default, Editor) ?? default;
        var scroll = textView.ScrollOffset;
        return (origin.X + docRect.Left - scroll.X, origin.Y + docRect.Top - scroll.Y, origin.Y + docRect.Bottom - scroll.Y);
    }

    /// <summary>The hovered line's edges in the editor's own coordinates, at the symbol's x.</summary>
    private (double Left, double Top, double Bottom) SymbolLineInEditor(int offset)
    {
        if (Editor.Document is not { } document)
        {
            return default;
        }

        var textView = Editor.TextArea.TextView;
        var location = document.GetLocation(Math.Clamp(offset, 0, document.TextLength));
        var line = new AvaloniaEdit.TextViewPosition(location);
        var top = textView.GetVisualPosition(line, VisualYPosition.LineTop);
        var bottom = textView.GetVisualPosition(line, VisualYPosition.LineBottom);
        var origin = textView.TranslatePoint(default, Editor) ?? default;
        var scroll = textView.ScrollOffset;
        return (origin.X + top.X - scroll.X, origin.Y + top.Y - scroll.Y, origin.Y + bottom.Y - scroll.Y);
    }

    private void ScheduleHoverClose(int delayMilliseconds)
    {
        if (hoverCardPointerInside || !IsHoverCardOpen)
        {
            return;
        }

        var cts = ReplaceCts(ref hoverCloseCts);
        _ = CloseHoverWhenIdleAsync(cts, delayMilliseconds);
    }

    private async Task CloseHoverWhenIdleAsync(CancellationTokenSource cts, int delayMilliseconds)
    {
        try
        {
            await Task.Delay(delayMilliseconds, cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested || hoverCardPointerInside)
            {
                return;
            }

            FadeOutHoverCard();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(hoverCloseCts, cts))
            {
                hoverCloseCts = null;
            }

            cts.Dispose();
        }
    }

    private void CancelHoverClose()
    {
        var cts = hoverCloseCts;
        hoverCloseCts = null;
        cts?.Cancel();
    }

    /// <summary>Pointer-driven close: the card fades out where it sits and hides only when nothing re-opened it meanwhile.</summary>
    private void FadeOutHoverCard()
    {
        if (hoverCard is not { IsVisible: true } card)
        {
            return;
        }

        card.Opacity = 0;
        if (hoverFadeTimer is null)
        {
            hoverFadeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HoverFadeOutMilliseconds) };
            hoverFadeTimer.Tick += OnHoverFadeTick;
        }

        hoverFadeTimer.Stop();
        hoverFadeTimer.Start();
    }

    private void OnHoverFadeTick(object? sender, EventArgs e)
    {
        hoverFadeTimer?.Stop();
        CloseHover();
    }

    private void CloseHover()
    {
        hoverCts?.Cancel();
        CancelHoverClose();
        hoverFadeTimer?.Stop();
        if (hoverCard is { } card)
        {
            card.IsVisible = false;
            card.Opacity = 1;
        }

        hoverCardPointerInside = false;
        hoverStart = -1;
        hoverEnd = -1;
        hoverInlayKey = null;
        hoverInlayTarget = null;
    }

    /// <summary>When the completion list closes under a resting pointer, ask again a beat later.</summary>
    private void ArmHoverAfterCompletion()
    {
        if (lspModel is null || completionWindow is not null)
        {
            return;
        }

        if (hoverPointerInlayHit is { } hit)
        {
            hoverIdleInlay = hit;
            hoverIdleOffset = -1;
            ArmHoverIdle(HoverCompletionResumeMilliseconds);
            return;
        }

        if (hoverPointerOffset < 0)
        {
            return;
        }

        hoverIdleOffset = hoverPointerOffset;
        ArmHoverIdle(HoverCompletionResumeMilliseconds);
    }

    private void NavigateToDefinitionTarget(EditorLspDefinitionTarget target)
    {
        if (lspModel is not { } viewModel)
        {
            return;
        }

        if (viewModel.IsEditorPath(target.Path))
        {
            viewModel.RevealEditorPosition(target);
        }
        else
        {
            viewModel.OpenDefinition(target);
        }
    }

    private async Task GoToDefinitionAsync(int offset)
    {
        if (lspModel is not { } viewModel || Editor.Document is not { } document)
        {
            return;
        }

        var generation = lspGeneration;
        var cts = ReplaceCts(ref definitionCts);
        var versionBefore = document.Version;
        try
        {
            var result = await viewModel.RequestDefinitionAsync(offset, cts.Token).ConfigureAwait(true);
            if (result is null || cts.IsCancellationRequested || !IsLspCurrent(viewModel, generation) ||
                !ReferenceEquals(Editor.Document, document) || document.Version.CompareAge(versionBefore) != 0)
            {
                return;
            }

            if (result.Kind == EditorLspDefinitionKind.SameFile)
            {
                if (result.Offset <= document.TextLength)
                {
                    MoveCaretTo(document, result.Offset);
                }
            }
            else
            {
                viewModel.OpenDefinition(result.Target);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportLspViewError(viewModel, generation, exception);
        }
        finally
        {
            if (ReferenceEquals(definitionCts, cts))
            {
                definitionCts = null;
            }

            cts.Dispose();
        }
    }

    /// <summary>
    /// "Find references" (Shift+F12): the server lists every place the symbol at the caret is used, and the list opens above
    /// that symbol's line, like the hover card. A request that outlived its document is dropped like every other editor
    /// request.
    /// </summary>
    private async Task ShowReferencesAsync(int offset)
    {
        if (lspModel is not { } viewModel || Editor.Document is not { } document)
        {
            return;
        }

        CloseReferenceList();
        var generation = lspGeneration;
        var cts = ReplaceCts(ref referencesCts);
        var versionBefore = document.Version;
        try
        {
            var list = await viewModel.RequestReferencesAsync(offset, cts.Token).ConfigureAwait(true);
            if (list is null || cts.IsCancellationRequested || !IsLspCurrent(viewModel, generation) ||
                !ReferenceEquals(Editor.Document, document) || document.Version.CompareAge(versionBefore) != 0)
            {
                return;
            }

            if (list.Items.Count == 0)
            {
                viewModel.ReportEditorLspStatus(InspectorStrings.FilesEditorLspReferencesNoneText());
                return;
            }

            OpenReferenceList(viewModel, list, offset);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportLspViewError(viewModel, generation, exception);
        }
        finally
        {
            if (ReferenceEquals(referencesCts, cts))
            {
                referencesCts = null;
            }

            cts.Dispose();
        }
    }

    private void OpenReferenceList(FileDocumentViewModel viewModel, EditorLspReferenceList list, int offset)
    {
        CloseReferenceList();
        var content = new ReferenceListView
        {
            DataContext = new ReferenceListViewModel(list, list.Symbol, reference => OpenReference(viewModel, reference)),
            // A fixed 460 px reads best, but the overlay never runs past the editor: the column it covers is the code's.
            Width = Math.Clamp(ReferenceLayer.Bounds.Width - 16, 240, ReferenceListWidth),
        };
        content.CloseRequested += (_, _) => CloseReferenceList();
        referenceList = content;
        ReferenceLayer.Children.Add(content);
        PlaceAboveSymbolLine(offset, content, ReferenceLayer);
        ReferenceListOpened?.Invoke(this, EventArgs.Empty);
    }

    private void CloseReferenceList()
    {
        var list = referenceList;
        referenceList = null;
        referencesCts?.Cancel();
        if (list is null)
        {
            return;
        }

        // The list took the keyboard when it opened; giving it back here means Escape leaves the caret where the list was
        // read, instead of leaving focus on a control that no longer exists.
        var hadFocus = list.IsKeyboardFocusWithin;
        ReferenceLayer.Children.Remove(list);
        if (hadFocus)
        {
            Editor.TextArea.Focus();
        }
    }

    private static void OpenReference(FileDocumentViewModel viewModel, EditorLspReference reference)
    {
        if (viewModel.IsEditorPath(reference.Path))
        {
            viewModel.RevealEditorPosition(reference.Target);
        }
        else
        {
            viewModel.OpenDefinition(reference.Target);
        }
    }

    /// <summary>The hover card, exposed to read what the server said without driving the mouse.</summary>
    internal EditorHoverCard? HoverCardView => hoverCard;

    /// <summary>Whether the hover card is open.</summary>
    internal bool IsHoverCardOpen => hoverCard is { IsVisible: true };

    /// <summary>The "find references" overlay, exposed so a test can read where it landed without driving Shift+F12.</summary>
    internal ReferenceListView? ReferencesView => referenceList;

    internal bool ReferenceListIsOpen => referenceList is not null;

    /// <summary>Whether a grace-period close is pending; opening the card must not leave one behind.</summary>
    internal bool IsHoverCloseScheduled => hoverCloseCts is not null;

    /// <summary>Raised when the card opened, so a test can wait for it instead of sampling.</summary>
    internal event EventHandler? HoverCardOpened;

    /// <summary>Raised once the completion list is shown, so a test can wait for it.</summary>
    internal event EventHandler? CompletionOpened;

    /// <summary>Raised once the quick-fix menu is on screen, so a test can wait for the answer.</summary>
    internal event EventHandler? CodeActionMenuOpened;

    /// <summary>Whether the pointer currently rests on a diagnostic (the hand cursor); a test hook like <see cref="HoverCardRange"/>.</summary>
    internal bool IsDiagnosticPointerOver => diagnosticPointer;

    /// <summary>Whether the pointer currently rests on a clickable inlay hint part.</summary>
    internal bool IsInlayHintLinkPointerOver => inlayLinkPointer;

    /// <summary>Whether a single diagnostic click is waiting out the double-click interval.</summary>
    internal bool HasPendingDiagnosticClick => diagnosticClickTimer?.IsEnabled == true;

    /// <summary>Whether a single clickable inlay hint click is waiting out the double-click interval.</summary>
    internal bool HasPendingInlayHintClick => inlayClickTarget is not null && diagnosticClickTimer?.IsEnabled == true;

    /// <summary>Raised once the references overlay is on screen, so a test can wait for the answer instead of sampling.</summary>
    internal event EventHandler? ReferenceListOpened;

    /// <summary>The offsets the open card answers about; -1 when it is closed.</summary>
    internal (int Start, int End) HoverCardRange => (hoverStart, hoverEnd);

    /// <summary>The light bulb, exposed to read what the server offered without driving the mouse.</summary>
    internal EditorCodeActionMargin? CodeActionBulb => codeActionMargin;

    internal IReadOnlyList<LspCodeAction> AvailableCodeActions => codeActions;

    /// <summary>The document version the action list was computed against; the apply path refuses a newer document.</summary>
    internal int CodeActionVersion => codeActionVersion;

    internal MenuFlyout? CodeActionMenu => codeActionFlyout;

    internal bool RenamePromptOpen => renamePopup is { IsOpen: true };

    internal string? RenamePromptText => renameBox?.Text;

    internal EditorInlayHints? InlayHintsView => inlayHints;

    private void ClearInlayHintInteractionState(bool cancelClicks)
    {
        hoverPointerInlay = null;
        hoverPointerInlayHit = null;
        if (hoverIdleInlay is not null)
        {
            CancelHoverIdle();
        }

        if (hoverInlayKey is not null)
        {
            CloseHover();
        }

        inlayPressTarget = null;
        if (cancelClicks && inlayClickTarget is not null)
        {
            CancelDiagnosticClick();
        }

        UpdateEditorPointerCursor(diagnosticPointer, overInlayLink: false);
    }

    private void OnEditorSettingsChangedForInlayHints(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(EditorSettings.ShowInlayHints))
        {
            var enabled = EditorSettings.Current.ShowInlayHints;
            inlayHints?.SetEnabled(enabled);
            if (!enabled)
            {
                ClearInlayHintInteractionState(cancelClicks: true);
            }
        }
    }

    private void OnInlayHintsChanged(object? sender, EditorLspInlayHintsEventArgs e)
    {
        ClearInlayHintInteractionState(cancelClicks: true);
        inlayHints?.SetIndex(e.Index);
    }

    private (int StartLine, int EndLine)? GetVisibleLineRange()
    {
        var textView = Editor.TextArea.TextView;
        if (!textView.VisualLinesValid || textView.VisualLines.Count == 0)
        {
            return null;
        }

        var lines = textView.VisualLines;
        return (lines[0].FirstDocumentLine.LineNumber - 1, lines[^1].LastDocumentLine.LineNumber - 1);
    }

    private void OnEditorScrollForInlayHints(object? sender, EventArgs e)
    {
        CancelDiagnosticClick();
        ClearInlayHintInteractionState(cancelClicks: false);
        // The overlays are pinned to lines in the text's own coordinates: scrolling takes those lines away from them.
        if (IsHoverCardOpen)
        {
            CloseHover();
        }

        if (IsSignatureOpen)
        {
            CloseSignature();
        }

        if (ReferenceListIsOpen)
        {
            CloseReferenceList();
        }

        lspModel?.NotifyInlayViewportChanged();
    }

    private void OnCodeActionsRefreshRequested(object? sender, EventArgs e)
    {
        // A server refresh means the cached answer is stale even when the caret has not moved (Roslyn diagnostics arriving
        // after the first request is the common case): drop the cached range/version so the schedule actually re-asks
        // instead of being eaten by the same-range guard below.
        codeActionRange = (-1, -1);
        codeActionVersion = -1;
        ScheduleCodeActionRefresh();
    }

    private void OnEditorCaretMoved(object? sender, EventArgs e)
    {
        codeActionMargin?.SetCaretLine(Editor.TextArea.Caret.Line);
        ScheduleCodeActionRefresh();
        OnCaretMovedForExtras();
    }

    private void OnEditorSelectionChanged(object? sender, EventArgs e) => ScheduleCodeActionRefresh();

    private (int Start, int End) CurrentCodeActionRange() =>
        Editor.SelectionLength > 0
            ? (Editor.SelectionStart, Editor.SelectionStart + Editor.SelectionLength)
            : (Editor.CaretOffset, Editor.CaretOffset);

    /// <summary>
    /// Asks for the actions at the caret/selection after a quiet period, so moving through a file with the arrow keys does not fire one
    /// request per key. A server without <c>codeActionProvider</c> never gets asked and the bulb stays hidden.
    /// </summary>
    private void OnEditorLspAttached(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (!ReferenceEquals(lspModel, sender))
        {
            return;
        }

        // The server's folding ranges arrive with the connection (until then the structural heuristic answered), and the
        // light bulb asks again now that the server has declared its capabilities — the cached range/version is dropped so
        // a failed refresh or a recovery at the same caret position is re-asked.
        codeActionRange = (-1, -1);
        codeActionVersion = -1;
        bridge?.Folding.Refresh();
        ScheduleCodeActionRefresh();
    });

    private void ScheduleCodeActionRefresh()
    {
        if (lspModel is not { SupportsCodeActions: true } || Editor.IsReadOnly)
        {
            codeActionMargin?.SetActions(false);
            return;
        }

        if (CurrentCodeActionRange() == codeActionRange)
        {
            return;
        }

        var cts = ReplaceCts(ref codeActionCts);
        _ = RefreshCodeActionsAfterDelayAsync(cts);
    }

    private async Task RefreshCodeActionsAfterDelayAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(CodeActionDebounceMilliseconds, cts.Token).ConfigureAwait(true);
            await RefreshCodeActionsAsync(cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(codeActionCts, cts))
            {
                codeActionCts = null;
            }

            cts.Dispose();
        }
    }

    /// <summary>
    /// One "<c>textDocument/codeAction</c> at the caret or selection" round: remembers the list, the range and the document version it was
    /// computed against, and shows or hides the bulb. False means there is nothing to open.
    /// </summary>
    private async Task<bool> RefreshCodeActionsAsync(CancellationToken ct)
    {
        if (lspModel is not { } viewModel)
        {
            return false;
        }

        var generation = lspGeneration;
        var range = CurrentCodeActionRange();
        FileDocumentViewModel.EditorLspCodeActionList? answer;
        try
        {
            answer = await viewModel.RequestCodeActionsAsync(range.Start, range.End, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportLspViewError(viewModel, generation, exception);
            return false;
        }

        if (ct.IsCancellationRequested || !IsLspCurrent(viewModel, generation) || CurrentCodeActionRange() != range)
        {
            return false;
        }

        if (answer is null)
        {
            codeActions = [];
            codeActionRange = range;
            codeActionVersion = -1;
            CloseCodeActionMenu();
            codeActionMargin?.SetActions(false);
            return false;
        }

        codeActions = answer.Value.Result.Items;
        codeActionRange = range;
        codeActionVersion = answer.Value.Version;
        CloseCodeActionMenu();
        codeActionMargin?.SetActions(codeActions.Count > 0);
        return codeActions.Count > 0;
    }

    private void OnCodeActionsRequested(object? sender, EventArgs e) => _ = ShowCodeActionsAsync();

    /// <summary>
    /// Ctrl+. and the bulb: open the list the caret/selection already has, or ask once when there is none. An empty answer says so on the
    /// status line instead of opening an empty menu.
    /// </summary>
    private async Task ShowCodeActionsAsync()
    {
        if (lspModel is not { } viewModel || Editor.IsReadOnly)
        {
            return;
        }

        CloseHover();
        var range = CurrentCodeActionRange();
        var cts = ReplaceCts(ref codeActionCts);
        try
        {
            if (codeActionRange != range || codeActions.Count == 0)
            {
                if (!await RefreshCodeActionsAsync(cts.Token).ConfigureAwait(true))
                {
                    if (!cts.IsCancellationRequested && IsLspCurrent(viewModel, lspGeneration) && CurrentCodeActionRange() == range)
                    {
                        viewModel.ReportEditorLspStatus(InspectorStrings.FilesEditorLspCodeActionNoneText());
                    }

                    return;
                }
            }

            if (cts.IsCancellationRequested || !IsLspCurrent(viewModel, lspGeneration) || CurrentCodeActionRange() != range)
            {
                return;
            }

            OpenCodeActionMenu(codeActions);
        }
        finally
        {
            if (ReferenceEquals(codeActionCts, cts))
            {
                codeActionCts = null;
            }

            cts.Dispose();
        }
    }

    private void OpenCodeActionMenu(IReadOnlyList<LspCodeAction> actions)
    {
        CloseCodeActionMenu();
        var flyout = new MenuFlyout { Placement = PlacementMode.Pointer };
        for (var i = 0; i < actions.Count; i++)
        {
            var action = actions[i];
            var item = new MenuItem { Header = CodeActionHeader(action), IsEnabled = !action.Disabled };
            AutomationProperties.SetAutomationId(item, "code-action-" + i);
            if (action.DisabledReason is { Length: > 0 } reason)
            {
                ToolTip.SetTip(item, reason);
            }

            item.Click += (_, _) => _ = ApplyCodeActionAsync(action);
            flyout.Items.Add(item);
        }

        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(codeActionFlyout, flyout))
            {
                codeActionFlyout = null;
            }
        };
        codeActionFlyout = flyout;
        flyout.ShowAt(Editor, true);
        CodeActionMenuOpened?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The menu row: the action's title, with its kind underneath so a quick fix reads differently from a refactor.</summary>
    private static Control CodeActionHeader(LspCodeAction action)
    {
        var title = new TextBlock { Text = action.Title, TextWrapping = TextWrapping.NoWrap };
        if (action.Kind is not { Length: > 0 } kind)
        {
            return title;
        }

        var caption = new TextBlock { Text = kind, Opacity = 0.65, FontSize = 11 };
        var panel = new StackPanel { Spacing = 1 };
        panel.Children.Add(title);
        panel.Children.Add(caption);
        return panel;
    }

    private void CloseCodeActionMenu()
    {
        var flyout = codeActionFlyout;
        codeActionFlyout = null;
        flyout?.Hide();
    }

    private async Task ApplyCodeActionAsync(LspCodeAction action)
    {
        CloseCodeActionMenu();
        codeActionMargin?.SetActions(false);
        if (lspModel is not { } viewModel || Editor.Document is not { } document)
        {
            return;
        }

        var generation = lspGeneration;
        var version = codeActionVersion;
        // The edit is about to change the text, so the answer this list came from no longer describes it; the captured
        // version above is what the view model checks the edit against.
        codeActionRange = (-1, -1);
        codeActionVersion = -1;
        var cts = ReplaceCts(ref codeActionCts);
        try
        {
            var result = await viewModel
                .ApplyCodeActionAsync(action, version, edits => ApplyLocalEdits(document, edits), cts.Token)
                .ConfigureAwait(true);
            if (result.Error is null && IsLspCurrent(viewModel, generation))
            {
                codeActionRange = (-1, -1);
                codeActionVersion = -1;
                ScheduleCodeActionRefresh();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportLspViewError(viewModel, generation, exception);
        }
        finally
        {
            if (ReferenceEquals(codeActionCts, cts))
            {
                codeActionCts = null;
            }

            cts.Dispose();
        }
    }

    /// <summary>
    /// The open buffer's half of a workspace edit: one undo step, and the mirror reports the document as edited so the save
    /// command picks it up. Refuses (and lets the view model report it) when the offsets no longer fit the document.
    /// </summary>
    private static void ApplyLocalEdits(EditorDocument document, IReadOnlyList<EditorLspEdit> edits)
    {
        if (!EditorWorkspaceEditApplier.TryApply(document, edits))
        {
            throw new InvalidOperationException("The server edit no longer fits the document.");
        }
    }

    /// <summary>
    /// F2: ask the server whether this position can be renamed, then open the input box seeded with the server's placeholder (or
    /// the word at the caret). A server without <c>renameProvider</c> has no entry at all — F2 says why and opens nothing.
    /// </summary>
    private async Task StartRenameAsync()
    {
        if (lspModel is not { } viewModel || Editor.IsReadOnly)
        {
            return;
        }

        CloseCodeActionMenu();
        CloseHover();
        var generation = lspGeneration;
        var offset = Editor.CaretOffset;
        var cts = ReplaceCts(ref renameCts);
        EditorLspPrepareRename? preparation;
        try
        {
            // F2 before the session runs (a preview tab, or the activation quiet period) brings the server up first: the
            // rename capability is only knowable once it declared itself.
            await viewModel.StartEditorLspForUserActionAsync(cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested || !IsLspCurrent(viewModel, generation) || Editor.CaretOffset != offset)
            {
                return;
            }

            if (!viewModel.SupportsRename)
            {
                viewModel.ReportEditorLspStatus(
                    InspectorStrings.FilesEditorLspUnsupportedText(InspectorStrings.FilesEditorLspFeatureRenameText()));
                return;
            }

            preparation = await viewModel.PrepareRenameAsync(offset, cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested || !IsLspCurrent(viewModel, generation) || Editor.CaretOffset != offset)
            {
                return;
            }

            if (preparation is not { Allowed: true })
            {
                if (preparation is not null)
                {
                    viewModel.ReportEditorLspStatus(InspectorStrings.FilesEditorLspRenameNoneText());
                }

                return;
            }

            ShowRenamePrompt(offset, preparation.Placeholder ?? viewModel.SymbolAt(offset));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportLspViewError(viewModel, generation, exception);
        }
        finally
        {
            if (ReferenceEquals(renameCts, cts))
            {
                renameCts = null;
            }

            cts.Dispose();
        }
    }

    private void ShowRenamePrompt(int offset, string seed)
    {
        CloseRenamePrompt();
        var box = new TextBox
        {
            Text = seed,
            MinWidth = 180,
            PlaceholderText = InspectorStrings.FilesEditorLspRenamePrompt,
        };
        AutomationProperties.SetAutomationId(box, "editor-rename-input");
        box.KeyDown += OnRenameBoxKeyDown;
        var hint = new TextBlock { Text = InspectorStrings.FilesEditorLspRenameHint, Opacity = 0.65, FontSize = 11 };
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(box);
        panel.Children.Add(hint);
        var card = new Border
        {
            Padding = new Thickness(8),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Child = panel,
        };
        if (EditorOptionsApplier.Brush(Editor, Editor.ActualThemeVariant, "CardBackgroundBrush") is { } background)
        {
            card.Background = background;
        }

        if (EditorOptionsApplier.Brush(Editor, Editor.ActualThemeVariant, "BorderBrush") is { } border)
        {
            card.BorderBrush = border;
        }

        var caret = CaretRectInEditor();
        var popup = new Popup
        {
            PlacementTarget = Editor,
            Placement = PlacementMode.AnchorAndGravity,
            HorizontalOffset = caret.X,
            VerticalOffset = caret.Bottom + 2,
            Child = card,
            IsLightDismissEnabled = true,
        };
        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(renamePopup, popup))
            {
                renamePopup = null;
                renameBox = null;
                renameOffset = -1;
            }
        };
        renameBox = box;
        renamePopup = popup;
        renameOffset = offset;
        popup.IsOpen = true;
        // The popup's root is created by opening it, so focus has to be posted once it exists.
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(renameBox, box))
            {
                box.Focus();
                box.SelectAll();
            }
        });
    }

    private void OnRenameBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            CloseRenamePrompt();
        }
        else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            var name = renameBox?.Text ?? string.Empty;
            var offset = renameOffset;
            CloseRenamePrompt();
            _ = ConfirmRenameAsync(offset, name.Trim());
        }
    }

    private void CloseRenamePrompt()
    {
        renameCts?.Cancel();
        var popup = renamePopup;
        renamePopup = null;
        renameBox = null;
        renameOffset = -1;
        if (popup is not null)
        {
            popup.IsOpen = false;
        }
    }

    private async Task ConfirmRenameAsync(int offset, string newName)
    {
        if (newName.Length == 0 || lspModel is not { } viewModel || Editor.Document is not { } document || offset < 0)
        {
            return;
        }

        var generation = lspGeneration;
        var cts = ReplaceCts(ref renameCts);
        try
        {
            var rename = await viewModel.RequestRenameAsync(offset, newName, cts.Token).ConfigureAwait(true);
            if (rename is null || cts.IsCancellationRequested || !IsLspCurrent(viewModel, generation) ||
                !ReferenceEquals(Editor.Document, document))
            {
                return;
            }

            var result = await viewModel
                .ApplyWorkspaceEditAsync(rename.Value.Edit, rename.Value.Version, edits => ApplyLocalEdits(document, edits), cts.Token)
                .ConfigureAwait(true);
            if (result.Error is null && IsLspCurrent(viewModel, generation))
            {
                // The rename changed the text: the action list at this caret no longer describes it.
                codeActionRange = (-1, -1);
                codeActionVersion = -1;
                ScheduleCodeActionRefresh();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ReportLspViewError(viewModel, generation, exception);
        }
        finally
        {
            if (ReferenceEquals(renameCts, cts))
            {
                renameCts = null;
            }

            cts.Dispose();
        }
    }

    // ------------------------------------------------------------------------------------------ menu entries

    // The editor menu's Code submenu and the keymap run these same methods, so the two entry points never diverge.

    internal void GoToDefinitionFromMenu() => _ = GoToDefinitionAsync(Editor.CaretOffset);

    internal void ShowReferencesFromMenu() => _ = ShowReferencesAsync(Editor.CaretOffset);

    internal void RenameFromMenu() => _ = StartRenameAsync();

    internal void ShowCodeActionsFromMenu() => _ = ShowCodeActionsAsync();

    internal void ShowCompletionFromMenu() => _ = ShowCompletionAsync(null, automatic: false);

    internal void OpenSymbolSearchFromMenu() => OpenSymbolSearch();

    /// <summary>The keymap action flips the same setting the editor menu's Display row edits.</summary>
    internal void ToggleInlayHints() => EditorSettings.Current.ShowInlayHints = !EditorSettings.Current.ShowInlayHints;

    private void CancelEditorLspWork()
    {
        hoverIdleTimer?.Stop();
        hoverIdleOffset = -1;
        hoverIdleInlay = null;
        completionCts?.Cancel();
        definitionCts?.Cancel();
        codeActionCts?.Cancel();
        renameCts?.Cancel();
        CloseHover();
        CloseCompletionWindow();
        CloseReferenceList();
        CloseCodeActionMenu();
        CloseRenamePrompt();
    }

    private static CancellationTokenSource ReplaceCts(ref CancellationTokenSource? field)
    {
        var previous = field;
        var next = new CancellationTokenSource();
        field = next;
        previous?.Cancel();
        return next;
    }
}
