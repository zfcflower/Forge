using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.Workspace;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;
using Shape = Avalonia.Controls.Shapes.Shape;
using ShapePath = Avalonia.Controls.Shapes.Path;
using ZLogger;

namespace Forge.App.Review;

internal sealed class ReviewOverlayParts
{
    public required Canvas Layer { get; init; }
    public required Button Icon { get; init; }
    public required Border Composer { get; init; }
    public required TextBlock RangeText { get; init; }
    public required TextBox BodyBox { get; init; }
    public required TextBlock ComposerStatus { get; init; }
    public required Button SaveButton { get; init; }
    public required Button SendButton { get; init; }
    public required Button DeleteButton { get; init; }
    public required Button CancelButton { get; init; }
    public required Button SendAllButton { get; init; }
    public required TextBlock StatusText { get; init; }

    /// <summary>
    /// Which side of the diff the editor under this overlay is. <see cref="ReviewCommentSide.Worktree"/> (the default) is the
    /// new side: a file editor, the only document of a stacked diff, and the right editor of a split diff.
    /// <see cref="ReviewCommentSide.Base"/> is the left editor of a split diff - the old side - and only changes the words: the
    /// icon says which side is being commented and every position label carries the side's name, because its line numbers
    /// count the base commit's lines and reading them as the new file's would point at the wrong code.
    /// </summary>
    public ReviewCommentSide Side { get; init; } = ReviewCommentSide.Worktree;
}

/// <summary>Anchors the floating composer and review markers to editor viewport coordinates.</summary>
internal sealed class ReviewOverlay : IDisposable
{
    private const double IconSize = 26;
    private const double MarkerSize = 20;
    private const double DotSize = 6;
    private const double Gap = 4;
    private const double Edge = 8;

    /// <summary>
    /// How far each further marker of the same line is shifted, so a line that carries several comments shows a fan of
    /// markers instead of one drawn exactly on top of the others.
    /// </summary>
    private const double MarkerStep = 6;
    private const string GlyphData = "M4 5h16v11H9l-4 4v-4H4z";
    private readonly TextEditor editor;
    private readonly TextArea area;
    private readonly TextView textView;
    private readonly ReviewOverlayParts ui;
    private readonly List<ReviewMarker> markers = [];
    private IReviewSurface? controller;
    private PendingRange? pending;
    private bool pendingFromGutter;
    private IPointer? gutterPointer;
    private TextDocument? gutterDocument;
    private ReviewDraft? active;

    /// <summary>Whether the editor under this overlay shows the old (base) side of the diff; see <see cref="ReviewOverlayParts.Side"/>.</summary>
    private bool IsBase => ui.Side == ReviewCommentSide.Base;

    /// <summary>The stored comment the popup shows read-only, or <c>null</c> while it shows a draft or nothing.</summary>
    private StoredReview? viewing;
    private bool disposed;
    private double markerSize = MarkerSize;

    /// <summary>
    /// The thread this overlay was built on (the UI thread); a language notification from another one is not ours. Deliberately
    /// not <see cref="Dispatcher.UIThread"/>: reading that property off the UI thread creates a UI dispatcher on the calling
    /// thread, which then hijacks the platform the next headless session sets up.
    /// </summary>
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    public ReviewOverlay(TextEditor editor, ReviewOverlayParts parts)
    {
        this.editor = editor;
        ui = parts;
        area = editor.TextArea;
        textView = area.TextView;
        area.SelectionChanged += OnSelectionChanged;
        area.Caret.PositionChanged += OnCaretMoved;
        textView.ScrollOffsetChanged += OnViewChanged;
        textView.VisualLinesChanged += OnViewChanged;
        editor.PropertyChanged += OnEditorPropertyChanged;
        editor.AddHandler(InputElement.KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);
        area.AddHandler(InputElement.PointerPressedEvent, OnGutterPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        area.AddHandler(InputElement.PointerReleasedEvent, OnGutterReleased, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);

        ui.Icon.Click += OnIconClick;
        ui.SaveButton.Click += OnSaveClick;
        ui.SendButton.Click += OnSendClick;
        ui.DeleteButton.Click += OnDeleteClick;
        ui.CancelButton.Click += OnCancelClick;
        ui.SendAllButton.Click += OnSendAllClick;
        ui.BodyBox.TextChanged += OnBodyChanged;
        ui.Composer.AddHandler(InputElement.KeyDownEvent, OnComposerKeyDown);
        ui.Composer.PropertyChanged += OnComposerPropertyChanged;
    }

    public void Bind(IReviewSurface? value)
    {
        if (ReferenceEquals(controller, value))
        {
            Refresh();
            return;
        }

        if (controller is not null)
        {
            controller.Changed -= OnControllerChanged;
            controller.DocumentReset -= OnDocumentReset;
            Loc.Instance.LanguageChanged -= OnLanguageChanged;
        }

        CloseComposer(discard: true);
        ClearPending();
        controller = value;
        if (controller is not null)
        {
            controller.Changed += OnControllerChanged;
            controller.DocumentReset += OnDocumentReset;
            Loc.Instance.LanguageChanged += OnLanguageChanged;
        }

        Refresh();
    }

    public void Refresh()
    {
        if (disposed)
        {
            return;
        }

        RefreshTexts();
        var status = controller?.Status ?? default;
        ui.StatusText.Text = status.IsEmpty ? null : status.Resolve();
        ui.StatusText.IsVisible = !status.IsEmpty;
        ui.SendAllButton.IsVisible = controller is { Drafts.Count: > 0 };
        ui.SendAllButton.IsEnabled = controller is { CanCompose: true, IsBusy: false };
        UpdateComposerState();
        Layout();
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        Bind(null);
        disposed = true;
        area.SelectionChanged -= OnSelectionChanged;
        area.Caret.PositionChanged -= OnCaretMoved;
        textView.ScrollOffsetChanged -= OnViewChanged;
        textView.VisualLinesChanged -= OnViewChanged;
        editor.PropertyChanged -= OnEditorPropertyChanged;
        editor.RemoveHandler(InputElement.KeyDownEvent, OnEditorKeyDown);
        area.RemoveHandler(InputElement.PointerPressedEvent, OnGutterPressed);
        area.RemoveHandler(InputElement.PointerReleasedEvent, OnGutterReleased);

        ui.Icon.Click -= OnIconClick;
        ui.SaveButton.Click -= OnSaveClick;
        ui.SendButton.Click -= OnSendClick;
        ui.DeleteButton.Click -= OnDeleteClick;
        ui.CancelButton.Click -= OnCancelClick;
        ui.SendAllButton.Click -= OnSendAllClick;
        ui.BodyBox.TextChanged -= OnBodyChanged;
        ui.Composer.RemoveHandler(InputElement.KeyDownEvent, OnComposerKeyDown);
        ui.Composer.PropertyChanged -= OnComposerPropertyChanged;
        foreach (var marker in markers)
        {
            marker.Button.Click -= OnMarkerClick;
        }
    }

    private void OnControllerChanged(object? sender, EventArgs e) => Refresh();

    private void OnDocumentReset(object? sender, EventArgs e)
    {
        CloseComposer(discard: true);
        ClearPending();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A switch raised on another thread belongs to a window that is gone: this overlay's markers, composer
        // and status texts are bound on the thread that built it, so the notification is ignored rather than marshalled onto
        // a live window's dispatcher (App SPEC 61).
        if (disposed || Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        Refresh();
    }

    private void OnViewChanged(object? sender, EventArgs e) => Layout();

    private void OnEditorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.BoundsProperty)
        {
            Layout();
        }
    }

    private void OnComposerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.BoundsProperty && e.OldValue is Rect before && e.NewValue is Rect after && before.Size != after.Size)
        {
            Layout();
        }
    }

    private void OnSelectionChanged(object? sender, EventArgs e)
    {
        if (disposed || controller is null || active is not null || viewing is not null)
        {
            return;
        }

        if (!area.Selection.IsEmpty)
        {
            PendingFromSelection();
        }
        else if (!pendingFromGutter)
        {
            ClearPending();
        }
    }

    private void PendingFromSelection()
    {
        var doc = area.Document;
        if (doc is null || area.Selection.IsEmpty)
        {
            return;
        }

        var segment = area.Selection.SurroundingSegment;
        var startOffset = Math.Clamp(segment.Offset, 0, doc.TextLength);
        var endOffset = Math.Clamp(Math.Max(segment.Offset, segment.EndOffset), 0, doc.TextLength);
        var startLine = doc.GetLineByOffset(startOffset).LineNumber;
        var endLine = doc.GetLineByOffset(endOffset);
        var last = endLine.LineNumber;
        if (endOffset == endLine.Offset && last > startLine)
        {
            last--;
        }

        // The icon follows the pointer's end of the selection: the moving end of the selection is where the mouse let go.
        var anchor = area.Selection.EndPosition;
        var anchorOffset = Math.Clamp(doc.GetOffset(anchor.Location), 0, doc.TextLength);
        SetPending(startLine, last, fromGutter: false, anchorOffset);
    }

    private void OnCaretMoved(object? sender, EventArgs e)
    {
        if (pendingFromGutter && pending is { } range && area.Selection.IsEmpty && area.Caret.Line != range.Start)
        {
            ClearPending();
        }
    }

    private void OnGutterPressed(object? sender, PointerPressedEventArgs e)
    {
        gutterPointer = null;
        if (disposed || controller is null || !e.GetCurrentPoint(area).Properties.IsLeftButtonPressed)
        {
            return;
        }
        var point = e.GetPosition(area);
        foreach (var margin in area.LeftMargins)
        {
            if (margin is (LineNumberMargin or IReviewGutterMargin) && margin.IsVisible
                && margin.TranslatePoint(default, area) is { } origin
                && new Rect(origin, margin.Bounds.Size).Contains(point))
            {
                gutterPointer = e.Pointer;
                gutterDocument = area.Document;
                return;
            }
        }
    }

    private void OnGutterReleased(object? sender, PointerReleasedEventArgs e)
    {
        var pointer = gutterPointer;
        gutterPointer = null;
        if (disposed || controller is null || pointer is null || !ReferenceEquals(pointer, e.Pointer)
            || e.InitialPressMouseButton != MouseButton.Left || !ReferenceEquals(gutterDocument, area.Document))
        {
            return;
        }

        var y = e.GetPosition(textView).Y;
        Dispatcher.UIThread.Post(() => HandleGutterClick(y), DispatcherPriority.Input);
    }

    private void HandleGutterClick(double y)
    {
        if (disposed || active is not null || viewing is not null)
        {
            return;
        }

        if (!area.Selection.IsEmpty)
        {
            PendingFromSelection();
            return;
        }

        if (textView.GetDocumentLineByVisualTop(y + textView.ScrollOffset.Y) is { } line)
        {
            SetPending(line.LineNumber, line.LineNumber, fromGutter: true, line.Offset);
        }
    }

    /// <param name="anchorOffset">Document offset the floating icon hangs off; the icon sits at its bottom right.</param>
    private void SetPending(int start, int end, bool fromGutter, int anchorOffset)
    {
        if (controller is { } surface && !surface.CanCommentOn(start, end))
        {
            ClearPending();
            return;
        }

        pending = new PendingRange(start, end, anchorOffset);
        pendingFromGutter = fromGutter;
        Layout();
    }

    private void ClearPending()
    {
        pending = null;
        pendingFromGutter = false;
        Layout();
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        if (active is not null)
        {
            if (controller is { IsBusy: true })
            {
                e.Handled = true;
                return;
            }
            CloseComposer(discard: true);
            area.Focus();
            e.Handled = true;
        }
        else if (viewing is not null)
        {
            // Read-only: nothing is in flight for it, so Escape always closes it - even while a send runs.
            CloseComposer(discard: true);
            area.Focus();
            e.Handled = true;
        }
        else if (pending is not null)
        {
            ClearPending();
        }
    }

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        if (active is not null)
        {
            if (controller is { IsBusy: true })
            {
                e.Handled = true;
                return;
            }
            CloseComposer(discard: true);
            area.Focus();
            e.Handled = true;
        }
        else if (viewing is not null)
        {
            CloseComposer(discard: true);
            area.Focus();
            e.Handled = true;
        }
    }

    private void OnIconClick(object? sender, RoutedEventArgs e)
    {
        if (pending is { } range && controller?.BeginDraft(range.Start, range.End) is { } draft)
        {
            OpenComposer(draft);
        }
    }

    private void OnMarkerClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: { } tag })
        {
            return;
        }

        if (tag is ReviewDraft draft)
        {
            OpenComposer(draft);
        }
        else if (tag is StoredReview stored)
        {
            OpenReadOnly(stored);
        }
    }

    private void OpenComposer(ReviewDraft draft)
    {
        CloseComposer(discard: true);
        active = draft;
        ui.BodyBox.Text = draft.Body;
        ui.Composer.IsVisible = true;
        UpdateComposerState();
        Layout();
        Dispatcher.UIThread.Post(() => ui.BodyBox.Focus());
    }

    /// <summary>
    /// Opens the read-only card of one stored comment after the caller scrolled its lines on screen (the review panel's jump
    /// target). An unknown id - a comment of another side, or one whose file this surface does not show - is ignored.
    /// </summary>
    public void Reveal(long commentId)
    {
        if (disposed || controller is null)
        {
            return;
        }

        foreach (var stored in controller.Stored)
        {
            if (stored.Comment.Id == commentId)
            {
                OpenReadOnly(stored);
                return;
            }
        }
    }

    /// <summary>
    /// Opens a stored comment in the same card a draft uses, in read-only mode: the body keeps the draft's font, and the
    /// card carries who wrote the comment, how heavy it is and what it waits for. No draft state is touched - nothing here
    /// can be saved, sent or deleted, because the comment belongs to the review record.
    /// </summary>
    private void OpenReadOnly(StoredReview stored)
    {
        CloseComposer(discard: true);
        viewing = stored;
        ui.BodyBox.Text = stored.Comment.Body;
        ui.Composer.IsVisible = true;
        UpdateComposerState();
        Layout();
        Dispatcher.UIThread.Post(() => ui.CancelButton.Focus());
    }

    private void CloseComposer(bool discard)
    {
        if (active is { Id: 0 } fresh && discard)
        {
            controller?.Discard(fresh);
        }

        active = null;
        LeaveReadOnly();
        ui.Composer.IsVisible = false;
        Layout();
    }

    /// <summary>Puts the shared card back into its draft shape before it is hidden or handed to a draft.</summary>
    private void LeaveReadOnly()
    {
        if (viewing is null)
        {
            return;
        }

        viewing = null;
        ui.BodyBox.IsReadOnly = false;
        ui.SaveButton.IsVisible = true;
        ui.SendButton.IsVisible = true;
        ui.CancelButton.Content = Loc.Instance[ReviewStrings.Keys.ReviewEditorCancel];
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e) =>
        Act(draft => controller!.SaveAsync(draft, ui.BodyBox.Text ?? string.Empty));
    private void OnSendClick(object? sender, RoutedEventArgs e) =>
        Act(draft => controller!.SendAsync(draft, ui.BodyBox.Text ?? string.Empty));
    private void OnDeleteClick(object? sender, RoutedEventArgs e) => Act(draft => controller!.DeleteAsync(draft));

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        if (active is not null && controller is { IsBusy: true })
        {
            return;
        }
        CloseComposer(discard: true);
        area.Focus();
    }

    private async void OnSendAllClick(object? sender, RoutedEventArgs e)
    {
        if (controller is null)
        {
            return;
        }

        try
        {
            await controller.SendFileAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            Report(exception);
        }
    }

    private async void Act(Func<ReviewDraft, Task<bool>> work)
    {
        if (active is not { } draft || controller is null)
        {
            return;
        }

        try
        {
            if (await work(draft).ConfigureAwait(true) && ReferenceEquals(active, draft))
            {
                CloseComposer(discard: false);
                area.Focus();
            }
        }
        catch (Exception exception)
        {
            Report(exception);
        }
    }

    private void Report(Exception exception)
    {
        AppLogs.Review.ZLogError(exception, $"ui action failed");
        ui.StatusText.Text = exception.Message;
        ui.StatusText.IsVisible = true;
    }

    private void OnBodyChanged(object? sender, TextChangedEventArgs e) => UpdateComposerState();

    private void RefreshTexts()
    {
        var loc = Loc.Instance;
        ui.SaveButton.Content = loc[ReviewStrings.Keys.ReviewEditorSave];
        ui.SendButton.Content = loc[ReviewStrings.Keys.ReviewEditorSend];
        ui.CancelButton.Content = loc[ReviewStrings.Keys.ReviewEditorCancel];
        ui.DeleteButton.Content = loc[ReviewStrings.Keys.ReviewEditorDelete];
        ui.BodyBox.PlaceholderText = loc[ReviewStrings.Keys.ReviewEditorPlaceholder];
        var add = loc[IsBase ? ReviewStrings.Keys.ReviewEditorAddBase : ReviewStrings.Keys.ReviewEditorAdd];
        ToolTip.SetTip(ui.Icon, add);
        AutomationProperties.SetName(ui.Icon, add);
        var send = loc.Format(ReviewStrings.Keys.ReviewEditorSendFile, TextFormat.Number(controller?.Drafts.Count ?? 0));
        ToolTip.SetTip(ui.SendAllButton, send);
        AutomationProperties.SetName(ui.SendAllButton, send);
    }

    private void UpdateComposerState()
    {
        if (viewing is { } storedComment)
        {
            UpdateReadOnlyState(storedComment);
            return;
        }

        if (active is not { } draft || controller?.Document is null)
        {
            return;
        }

        var lost = controller.IsLost(draft);
        var usable = controller is { CanCompose: true, IsBusy: false } && !lost && !draft.IsSent
            && !string.IsNullOrWhiteSpace(ui.BodyBox.Text);
        ui.SaveButton.IsEnabled = usable;
        ui.SendButton.IsEnabled = usable;
        ui.DeleteButton.IsVisible = draft.Id != 0;
        ui.DeleteButton.IsEnabled = controller is { CanCompose: true, IsBusy: false };
        ui.CancelButton.IsEnabled = !controller.IsBusy;
        var status = lost ? ReviewStrings.ReviewEditorLost : controller.Status.Resolve();
        ui.ComposerStatus.Text = status;
        ui.ComposerStatus.IsVisible = !string.IsNullOrEmpty(status);
        var (start, end) = draft.TryGetLines(out var s, out var e) ? (s, e) : (draft.StoredStart, draft.StoredEnd);
        ui.RangeText.Text = Position(start, end);
    }

    /// <summary>
    /// The card in read-only mode: the stored comment's text, who wrote it, how heavy it is, what it waits for and where it
    /// sits, with Close as the only action. Deliberately leaves the draft state machine alone: <see cref="active"/> stays
    /// null and no draft is created, saved or discarded while a stored comment is on screen.
    /// </summary>
    private void UpdateReadOnlyState(StoredReview storedComment)
    {
        var comment = storedComment.Comment;
        ui.SaveButton.IsVisible = false;
        ui.SendButton.IsVisible = false;
        ui.DeleteButton.IsVisible = false;
        ui.CancelButton.IsVisible = true;
        ui.CancelButton.IsEnabled = true;
        ui.CancelButton.Content = Loc.Instance[ReviewStrings.Keys.ReviewEditorClose];
        ui.BodyBox.IsReadOnly = true;
        ui.RangeText.Text = LineLabel(comment);
        ui.ComposerStatus.Text = InspectorStrings.ReviewPanelMeta(
            Describe(comment),
            Loc.Instance[ReviewStrings.Keys.ReviewEditorReadOnly]);
        ui.ComposerStatus.IsVisible = true;
    }

    /// <summary>
    /// "已解决 · 评审 · 阻塞 · 待裁决" (or "未解决 · 已发送 · 评审 …" while the comment is still open): the same parts the
    /// review panel prints for one comment - its status, its author, its severity and what it waits for - built from the
    /// keys the panel already uses.
    /// </summary>
    private static string Describe(ReviewComment comment) =>
        InspectorStrings.ReviewPanelMeta(
            InspectorStrings.ReviewStatusLine(comment.IsResolved, comment.Status == ReviewCommentStatus.Sent),
            InspectorStrings.ReviewPanelMetaLine(comment.Author, comment.Severity, comment.State));

    /// <summary>"L12" or "L12–14"; nothing for a comment that sits on no line at all.</summary>
    private string LineLabel(ReviewComment comment) =>
        comment.NewLineStart >= 1 ? Position(comment.NewLineStart, comment.NewLineEnd) : string.Empty;

    /// <summary>
    /// "L12–14", or "旧侧 · L88" on the old side: those numbers count the base commit's lines, so the range alone would read as
    /// the new file's.
    /// </summary>
    private string Position(int start, int end)
    {
        var range = InspectorStrings.ReviewLine(start, end);
        return IsBase ? InspectorStrings.ReviewPanelMeta(InspectorStrings.ReviewPanelBaseSide, range) : range;
    }

    private Rect? Viewport()
    {
        if (textView.TranslatePoint(default, ui.Layer) is not { } origin)
        {
            return null;
        }

        var rect = new Rect(origin, textView.Bounds.Size);
        return rect.Width >= 120 && rect.Height >= 60 ? rect : null;
    }

    private (double Top, double Bottom) LineSpan(Rect viewport, TextDocument doc, int line)
    {
        line = Math.Clamp(line, 1, Math.Max(1, doc.LineCount));
        var top = textView.GetVisualTopByDocumentLine(line);
        var bottom = line < doc.LineCount ? textView.GetVisualTopByDocumentLine(line + 1) : textView.DocumentHeight;
        if (bottom <= top)
        {
            bottom = top + textView.DefaultLineHeight;
        }

        var shift = viewport.Y - textView.ScrollOffset.Y;
        return (top + shift, bottom + shift);
    }

    private void Layout()
    {
        if (disposed)
        {
            return;
        }

        var doc = controller?.Document;
        var ready = controller is { CanCompose: true } && doc is not null && ReferenceEquals(area.Document, doc);
        if (!ready || Viewport() is not { } viewport || doc is null)
        {
            ui.Icon.IsVisible = false;
            foreach (var marker in markers)
            {
                marker.Button.IsVisible = false;
            }

            if (active is null)
            {
                ui.Composer.IsVisible = false;
            }

            return;
        }

        markerSize = Math.Clamp(textView.DefaultLineHeight - 2, 12, MarkerSize);
        PlaceIcon(viewport, doc);
        PlaceMarkers(viewport, doc);
        PlaceComposer(viewport, doc);
    }

    private void PlaceIcon(Rect viewport, TextDocument doc)
    {
        if (active is not null || viewing is not null || pending is not { } range)
        {
            ui.Icon.IsVisible = false;
            return;
        }

        // Bottom right of the anchor: just below the line's last visual line, just right of the offset. The icon used to
        // hug the right edge of the viewport, far away from the text the user had just selected.
        var offset = Math.Clamp(range.AnchorOffset, 0, doc.TextLength);
        var bottom = textView.GetVisualPosition(new TextViewPosition(doc.GetLocation(offset)), VisualYPosition.LineBottom);
        var anchor = new Point(
            viewport.X + bottom.X - textView.ScrollOffset.X,
            viewport.Y + bottom.Y - textView.ScrollOffset.Y);
        var placed = ReviewIconPlacement.Find(viewport, anchor);
        Canvas.SetLeft(ui.Icon, placed.X);
        Canvas.SetTop(ui.Icon, placed.Y);
        ui.Icon.IsVisible = true;
    }

    private void PlaceMarkers(Rect viewport, TextDocument doc)
    {
        // One line can carry several comments. The marker of the smallest id comes first and every further one of the same
        // line is shifted left by <see cref="MarkerStep"/>: a fan of markers rather than several drawn on top of each other.
        // Only the lines on screen are collected, so a long history does not build a list of its whole length on every scroll.
        var items = new List<MarkerItem>(markers.Count);
        foreach (var draft in controller!.Drafts)
        {
            var line = draft.TryGetLines(out var start, out _) ? start : draft.StoredStart;
            if (OnScreen(viewport, doc, line))
            {
                items.Add(new MarkerItem(line, draft.Id, controller.IsLost(draft) ? MarkerLook.Lost : MarkerLook.Draft, draft, null));
            }
        }

        foreach (var comment in controller.Stored)
        {
            // A stored comment is open while it still waits for something (an answer, a decision); a resolved or dismissed one
            // was closed and folds to a point.
            if (OnScreen(viewport, doc, comment.StartLine))
            {
                items.Add(new MarkerItem(
                    comment.StartLine,
                    comment.Comment.Id,
                    comment.Comment.IsOpen ? MarkerLook.Sent : MarkerLook.Closed,
                    null,
                    comment));
            }
        }

        items.Sort(static (a, b) => a.Line != b.Line ? a.Line.CompareTo(b.Line) : a.Id.CompareTo(b.Id));

        var shown = 0;
        var perLine = new Dictionary<int, int>();
        foreach (var item in items)
        {
            if (shown == markers.Count)
            {
                markers.Add(CreateMarker());
            }

            perLine.TryGetValue(item.Line, out var stacked);
            perLine[item.Line] = stacked + 1;
            PlaceMarker(markers[shown++], item, viewport, LineSpan(viewport, doc, item.Line), stacked);
        }

        for (var i = shown; i < markers.Count; i++)
        {
            markers[i].Button.IsVisible = false;
            markers[i].Button.Tag = null;
        }
    }

    /// <summary>Whether the band of <paramref name="line"/> is inside the viewport at all.</summary>
    private bool OnScreen(Rect viewport, TextDocument doc, int line)
    {
        var (top, bottom) = LineSpan(viewport, doc, line);
        return bottom >= viewport.Top && top <= viewport.Bottom;
    }

    private void PlaceMarker(ReviewMarker marker, MarkerItem item, Rect viewport, (double Top, double Bottom) span, int stacked)
    {
        ApplyLook(marker, item.Look);
        var button = marker.Button;
        button.Tag = item.Draft ?? (object?)item.Stored;
        var tip = item.Draft is { } draft
            ? FirstLine(draft.Body)
            : InspectorStrings.ReviewPanelMeta(Describe(item.Stored!.Comment), FirstLine(item.Stored.Comment.Body));
        ToolTip.SetTip(button, tip);
        AutomationProperties.SetName(button, tip);
        button.Width = markerSize;
        button.Height = markerSize;
        Canvas.SetLeft(button, Math.Max(viewport.X, viewport.Right - Edge - markerSize - stacked * MarkerStep));
        Canvas.SetTop(button, Math.Clamp(span.Top + 1, viewport.Top, viewport.Bottom - markerSize));
        button.IsVisible = true;
    }

    private void PlaceComposer(Rect viewport, TextDocument doc)
    {
        int start;
        int end;
        if (viewing is { } storedComment)
        {
            (start, end) = (storedComment.StartLine, storedComment.EndLine);
        }
        else if (active is { } draft)
        {
            (start, end) = draft.TryGetLines(out var s, out var e) ? (s, e) : (draft.StoredStart, draft.StoredEnd);
        }
        else
        {
            return;
        }

        var width = Math.Min(Math.Clamp(viewport.Width - 2 * Edge - 40, 220, 560), viewport.Width - 2 * Edge);
        ui.Composer.Width = width;
        ui.Composer.MaxHeight = Math.Max(120, viewport.Height - 2 * Gap);
        ui.Composer.IsVisible = true;
        ui.Composer.Measure(new Size(width, ui.Composer.MaxHeight));
        var height = ui.Composer.DesiredSize.Height;
        var first = LineSpan(viewport, doc, start);
        var last = LineSpan(viewport, doc, end);
        var minY = viewport.Top + Gap;
        var maxY = Math.Max(minY, viewport.Bottom - Gap - height);
        var y = last.Bottom + Gap;
        if (y > maxY)
        {
            var above = first.Top - Gap - height;
            y = above >= minY ? above : maxY;
        }

        var x = Math.Max(viewport.X + Edge, Math.Min(viewport.X + Edge + 40, viewport.Right - Edge - width));
        Canvas.SetLeft(ui.Composer, x);
        Canvas.SetTop(ui.Composer, Math.Clamp(y, minY, maxY));
    }

    private ReviewMarker CreateMarker()
    {
        var glyph = new ShapePath
        {
            Data = Geometry.Parse(GlyphData),
            Width = 9,
            Height = 9,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        glyph.Classes.Add("reviewGlyph");
        var dot = new Ellipse
        {
            Width = DotSize,
            Height = DotSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
        };
        dot.Bind(Shape.FillProperty, dot.GetResourceObservable("TextMutedBrush"));
        var content = new Panel { Children = { glyph, dot } };
        var button = new Button
        {
            Width = MarkerSize,
            Height = MarkerSize,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            Content = content,
            IsVisible = false,
        };
        button.Classes.Add("reviewMarker");
        button.Click += OnMarkerClick;
        ui.Layer.Children.Add(button);
        return new ReviewMarker { Button = button, Glyph = glyph, Dot = dot };
    }

    /// <summary>
    /// How one marker reads. A draft keeps the card the overlay has always drawn; a sent comment is filled, so a comment that
    /// left this surface looks unlike one it still owns; a resolved or dismissed one folds to a muted point that still says
    /// this line was commented on. Colours come from the tokens through the button's own resource lookup, so a theme switch
    /// recolours a marker without this class knowing either theme.
    /// </summary>
    private static void ApplyLook(ReviewMarker marker, MarkerLook look)
    {
        if (marker.Look == look)
        {
            return;
        }

        marker.Look = look;
        var button = marker.Button;
        switch (look)
        {
            case MarkerLook.Draft:
            case MarkerLook.Lost:
                button.ClearValue(TemplatedControl.BackgroundProperty);
                button.ClearValue(TemplatedControl.BorderBrushProperty);
                button.ClearValue(TemplatedControl.BorderThicknessProperty);
                button.Classes.Set("lost", look == MarkerLook.Lost);
                marker.Glyph.Bind(Shape.FillProperty, button.GetResourceObservable(
                    look == MarkerLook.Lost ? "StatusErrorBrush" : "TextPrimaryBrush"));
                marker.Glyph.IsVisible = true;
                marker.Dot.IsVisible = false;
                break;

            case MarkerLook.Sent:
                button.Classes.Set("lost", false);
                button.Bind(TemplatedControl.BackgroundProperty, button.GetResourceObservable("BrandActionBrush"));
                button.Bind(TemplatedControl.BorderBrushProperty, button.GetResourceObservable("BrandInteractiveBrush"));
                button.BorderThickness = new Thickness(1);
                marker.Glyph.Bind(Shape.FillProperty, button.GetResourceObservable("TextOnBrandBrush"));
                marker.Glyph.IsVisible = true;
                marker.Dot.IsVisible = false;
                break;

            case MarkerLook.Closed:
                // A point, not a chip: no card, no border, only the muted dot and the full hit target around it.
                button.Classes.Set("lost", false);
                button.Background = Brushes.Transparent;
                button.BorderThickness = default;
                marker.Glyph.IsVisible = false;
                marker.Dot.IsVisible = true;
                break;
        }
    }

    private static string FirstLine(string body)
    {
        var end = body.IndexOfAny(['\r', '\n']);
        return end < 0 ? body : body[..end];
    }

    /// <summary>One marker to place: a draft this surface owns, or a stored comment it only shows.</summary>
    private readonly record struct MarkerItem(int Line, long Id, MarkerLook Look, ReviewDraft? Draft, StoredReview? Stored);

    private enum MarkerLook { Draft, Lost, Sent, Closed }

    /// <summary>
    /// One pooled marker: the button that is clicked, the comment glyph a draft and a sent comment draw, and the muted dot a
    /// closed one folds to. The two shapes swap inside the button, so the look can change without rebuilding the control.
    /// </summary>
    private sealed class ReviewMarker
    {
        public required Button Button { get; init; }

        public required ShapePath Glyph { get; init; }

        public required Ellipse Dot { get; init; }

        /// <summary>The look the button currently carries, so switching looks only touches the bindings that changed.</summary>
        public MarkerLook? Look { get; set; }
    }

    /// <summary>A pending review range and the document offset the floating icon hangs off (its bottom right).</summary>
    private readonly record struct PendingRange(int Start, int End, int AnchorOffset);
}
