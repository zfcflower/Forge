using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit.Rendering;
using Forge.App.Editing;
using Forge.App.Localization;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>Signature help, symbol highlights, formatting and workspace symbol search of the attached language server.</summary>
public partial class FileDocumentView
{
    /// <summary>Quiet period after the caret stopped before the occurrences of its symbol are asked for.</summary>
    private const int HighlightDelayMilliseconds = 250;

    /// <summary>Quiet period before signature help follows a caret move or an edit inside a call.</summary>
    private const int SignatureDelayMilliseconds = 150;

    /// <summary>Quiet period before the workspace is searched for what the box says.</summary>
    private const int SymbolDelayMilliseconds = 200;

    private EditorDocumentHighlightRenderer? highlightRenderer;
    private CancellationTokenSource? highlightCts;
    private CancellationTokenSource? signatureCts;
    private CancellationTokenSource? formatCts;
    private CancellationTokenSource? symbolCts;
    private EditorSignatureList? signatureList;

    /// <summary>Whether the overload list is on screen.</summary>
    internal bool IsSignatureOpen => signatureList is { IsVisible: true };

    /// <summary>Raised when the overload list became visible, so a test can wait for it.</summary>
    internal event EventHandler? SignatureOpened;

    /// <summary>The overload list as an overlay, for a test that reads what it lists.</summary>
    internal EditorSignatureList? SignatureOverlay => signatureList;
    private Popup? symbolPopup;
    private TextBox? symbolBox;
    private ListBox? symbolList;

    private void AttachLspExtras(AvaloniaEdit.Document.TextDocument document)
    {
        highlightRenderer = new EditorDocumentHighlightRenderer(document);
        Editor.TextArea.TextView.BackgroundRenderers.Add(highlightRenderer);
    }

    private void DetachLspExtras()
    {
        highlightCts?.Cancel();
        signatureCts?.Cancel();
        formatCts?.Cancel();
        CloseSignature();
        CloseSymbolSearch();
        if (highlightRenderer is { } renderer)
        {
            Editor.TextArea.TextView.BackgroundRenderers.Remove(renderer);
            renderer.Dispose();
            highlightRenderer = null;
            Editor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
        }
    }

    /// <summary>The caret moved: the highlights are about another symbol now, and an open signature may be about another call.</summary>
    private void OnCaretMovedForExtras()
    {
        if (lspModel is not { } viewModel)
        {
            return;
        }

        if (highlightRenderer is { HasHighlights: true } renderer && !renderer.Covers(Editor.CaretOffset))
        {
            renderer.Clear();
            Editor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
        }

        if (viewModel.SupportsDocumentHighlight && !Editor.IsReadOnly)
        {
            _ = ShowHighlightsAsync(viewModel);
        }

        if (IsSignatureOpen)
        {
            _ = ShowSignatureAsync(viewModel, null, retrigger: true);
        }
    }

    private async Task ShowHighlightsAsync(FileDocumentViewModel viewModel)
    {
        var generation = lspGeneration;
        var cts = ReplaceCts(ref highlightCts);
        var offset = Editor.CaretOffset;
        var versionBefore = Editor.Document?.Version;
        try
        {
            await Task.Delay(HighlightDelayMilliseconds, cts.Token).ConfigureAwait(true);
            if (Editor.CaretOffset != offset)
            {
                return;
            }

            var highlights = await viewModel.RequestDocumentHighlightsAsync(offset, cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested || !IsLspCurrent(viewModel, generation) || highlightRenderer is not { } renderer ||
                Editor.CaretOffset != offset || Editor.Document is not { } document || versionBefore is not { } before ||
                document.Version.CompareAge(before) != 0)
            {
                return;
            }

            // The word alone is not worth a mark: it is the one the caret is on.
            if (highlights is null || highlights.Ranges.Count < 2)
            {
                renderer.Clear();
            }
            else
            {
                renderer.Set(highlights.Ranges);
            }

            Editor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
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
            if (ReferenceEquals(highlightCts, cts))
            {
                highlightCts = null;
            }

            cts.Dispose();
        }
    }

    // ------------------------------------------------------------------------------------------ signature help

    /// <summary>A trigger character opens signature help; while it is open, every character updates it.</summary>
    private void OnTextEnteredForSignature(FileDocumentViewModel viewModel, string typed)
    {
        var triggers = viewModel.SignatureTriggers;
        // A server that declares no trigger characters still opens on the two characters every call passes through.
        var isTrigger = triggers.Count == 0 ? typed is "(" or "," : triggers.Contains(typed);
        if (isTrigger || IsSignatureOpen)
        {
            _ = ShowSignatureAsync(viewModel, isTrigger ? typed : null, retrigger: IsSignatureOpen);
        }
    }

    private async Task ShowSignatureAsync(FileDocumentViewModel viewModel, string? trigger, bool retrigger)
    {
        var generation = lspGeneration;
        var cts = ReplaceCts(ref signatureCts);
        try
        {
            await Task.Delay(SignatureDelayMilliseconds, cts.Token).ConfigureAwait(true);
            var offset = Editor.CaretOffset;
            var help = await viewModel.RequestSignatureHelpAsync(offset, trigger, retrigger, cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested || !IsLspCurrent(viewModel, generation) || Editor.CaretOffset != offset)
            {
                return;
            }

            if (help is null)
            {
                CloseSignature();
                return;
            }

            OpenSignature(help);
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
            if (ReferenceEquals(signatureCts, cts))
            {
                signatureCts = null;
            }

            cts.Dispose();
        }
    }

    /// <summary>A manual request from the keymap or the editor menu, asked wherever the caret is.</summary>
    internal void ShowSignatureFromMenu()
    {
        if (lspModel is not { } viewModel || Editor.IsReadOnly)
        {
            return;
        }

        _ = ShowSignatureAsync(viewModel, null, retrigger: true);
    }

    /// <summary>
    /// Shows the overload list above the caret line. The list itself is <see cref="EditorSignatureList"/>: it owns the rows, the
    /// highlight and the click/↑↓ browsing. The list is an overlay in the editor's own canvas, like the hover card — a popup is
    /// placed by the platform in screen space and never appeared.
    /// </summary>
    private void OpenSignature(EditorSignatureHelp help)
    {
        if (signatureList is null)
        {
            signatureList = new EditorSignatureList(Editor) { IsVisible = false };
            SignatureLayer.Children.Add(signatureList);
        }

        var list = signatureList;
        if (!list.Show(help))
        {
            CloseSignature();
            return;
        }

        // Above the caret line, 2 px off it: the list grows away from the call, and the completion window goes the other
        // way, so the two never sit on each other. The measure is forced — a freshly filled list has no size until it is
        // measured, and placing an unmeasured list put it *at* the caret and grew it downwards.
        var caret = CaretRectInEditor();
        var available = SignatureLayer.Bounds;
        list.IsVisible = true;
        list.InvalidateMeasure();
        list.Measure(new Size(Math.Max(240, available.Width - 16), Math.Max(120, available.Height - 16)));
        var size = list.DesiredSize;
        var left = Math.Clamp(caret.X, 8, Math.Max(8, available.Width - size.Width - 8));
        var top = caret.Y - size.Height - 2;
        if (top < 8)
        {
            top = Math.Min(available.Height - size.Height - 8, caret.Bottom + 2);
        }

        Canvas.SetLeft(list, left);
        Canvas.SetTop(list, Math.Max(8, top));
        SignatureOpened?.Invoke(this, EventArgs.Empty);
    }

    private void MoveSignatureSelection(int delta) => signatureList?.Move(delta);

    /// <summary>The caret rectangle in the editor's own coordinates: it is measured in document coordinates, which the scroll offset moves.</summary>
    private Rect CaretRectInEditor()
    {
        var caret = Editor.TextArea.Caret.CalculateCaretRectangle();
        var textView = Editor.TextArea.TextView;
        var origin = textView.TranslatePoint(default, Editor) ?? default;
        return new Rect(origin.X + caret.X - textView.ScrollOffset.X, origin.Y + caret.Y - textView.ScrollOffset.Y, caret.Width, caret.Height);
    }

    private void CloseSignature()
    {
        signatureCts?.Cancel();
        if (signatureList is { IsVisible: true } list)
        {
            list.IsVisible = false;
        }
    }

    // ------------------------------------------------------------------------------------------ formatting

    internal bool CanFormatFromMenu => lspModel is { SupportsFormatting: true } && !Editor.IsReadOnly;

    internal void FormatFromMenu() => _ = FormatAsync();

    private async Task FormatAsync()
    {
        if (lspModel is not { } viewModel || Editor.Document is not { } document || Editor.IsReadOnly)
        {
            return;
        }

        var generation = lspGeneration;
        var cts = ReplaceCts(ref formatCts);
        (int Start, int End)? selection = Editor.SelectionLength > 0
            ? (Editor.SelectionStart, Editor.SelectionStart + Editor.SelectionLength)
            : null;
        try
        {
            await viewModel.FormatAsync(selection, edits => ApplyLocalEdits(document, edits), cts.Token).ConfigureAwait(true);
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
            if (ReferenceEquals(formatCts, cts))
            {
                formatCts = null;
            }

            cts.Dispose();
        }
    }

    // ------------------------------------------------------------------------------------------ workspace symbols

    private void OpenSymbolSearch()
    {
        if (lspModel is not { } viewModel)
        {
            return;
        }

        _ = OpenSymbolSearchAsync(viewModel);
    }

    /// <summary>
    /// Ctrl+T on a lazily-held document brings the server up before the palette checks its capability: workspace symbols
    /// are a question the user explicitly asked.
    /// </summary>
    private async Task OpenSymbolSearchAsync(FileDocumentViewModel viewModel)
    {
        var generation = lspGeneration;
        try
        {
            await viewModel.StartEditorLspForUserActionAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ReportLspViewError(viewModel, generation, exception);
            return;
        }

        if (!IsLspCurrent(viewModel, generation) || !ReferenceEquals(lspModel, viewModel))
        {
            return;
        }

        if (!viewModel.SupportsWorkspaceSymbol)
        {
            viewModel.ReportEditorLspStatus(
                InspectorStrings.FilesEditorLspUnsupportedText(InspectorStrings.FilesEditorLspFeatureWorkspaceSymbolText()));
            return;
        }

        CloseSymbolSearch();
        var box = new TextBox { MinWidth = 440, PlaceholderText = InspectorStrings.FilesEditorLspSymbolPlaceholder };
        AutomationProperties.SetAutomationId(box, "editor-symbol-input");
        var list = new ListBox { MaxHeight = 300, IsVisible = false };
        AutomationProperties.SetAutomationId(list, "editor-symbol-list");
        list.ItemTemplate = new FuncDataTemplate<EditorLspSymbol>((symbol, _) =>
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new TextBlock { Text = symbol.Name, FontWeight = FontWeight.SemiBold });
            row.Children.Add(new TextBlock { Text = symbol.Detail, Opacity = 0.6 });
            return row;
        });
        var hint = new TextBlock { Text = InspectorStrings.FilesEditorLspSymbolHint, Opacity = 0.65, FontSize = 11 };
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(box);
        panel.Children.Add(list);
        panel.Children.Add(hint);
        var card = new Border { Padding = new Thickness(8), CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), Child = panel };
        if (EditorOptionsApplier.Brush(Editor, Editor.ActualThemeVariant, "CardBackgroundBrush") is { } background)
        {
            card.Background = background;
        }

        if (EditorOptionsApplier.Brush(Editor, Editor.ActualThemeVariant, "BorderBrush") is { } border)
        {
            card.BorderBrush = border;
        }

        box.TextChanged += (_, _) => _ = SearchSymbolsAsync(viewModel, box, list, hint);
        box.KeyDown += (_, e) => OnSymbolBoxKeyDown(viewModel, list, e);
        list.DoubleTapped += (_, _) => OpenSelectedSymbol(viewModel, list);
        var popup = new Popup
        {
            PlacementTarget = Editor,
            Placement = PlacementMode.AnchorAndGravity,
            PlacementAnchor = PopupAnchor.Top,
            PlacementGravity = PopupGravity.Bottom,
            VerticalOffset = 24,
            Child = card,
            IsLightDismissEnabled = true,
        };
        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(symbolPopup, popup))
            {
                symbolPopup = null;
                symbolBox = null;
                symbolList = null;
                symbolCts?.Cancel();
            }
        };
        symbolPopup = popup;
        symbolBox = box;
        symbolList = list;
        popup.IsOpen = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(symbolBox, box))
            {
                box.Focus();
            }
        });
    }

    private void CloseSymbolSearch()
    {
        symbolCts?.Cancel();
        var popup = symbolPopup;
        symbolPopup = null;
        symbolBox = null;
        symbolList = null;
        if (popup is not null)
        {
            popup.IsOpen = false;
        }
    }

    private async Task SearchSymbolsAsync(FileDocumentViewModel viewModel, TextBox box, ListBox list, TextBlock hint)
    {
        var generation = lspGeneration;
        var cts = ReplaceCts(ref symbolCts);
        try
        {
            var query = box.Text?.Trim() ?? string.Empty;
            if (query.Length == 0)
            {
                list.ItemsSource = null;
                list.IsVisible = false;
                hint.Text = InspectorStrings.FilesEditorLspSymbolHint;
                return;
            }

            await Task.Delay(SymbolDelayMilliseconds, cts.Token).ConfigureAwait(true);
            var symbols = await viewModel.RequestWorkspaceSymbolsAsync(query, cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested || !IsLspCurrent(viewModel, generation) || !ReferenceEquals(symbolBox, box))
            {
                return;
            }

            list.ItemsSource = symbols;
            list.IsVisible = symbols is { Count: > 0 };
            list.SelectedIndex = symbols is { Count: > 0 } ? 0 : -1;
            hint.Text = symbols is { Count: > 0 } ? InspectorStrings.FilesEditorLspSymbolHint : InspectorStrings.FilesEditorLspSymbolNone;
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
            if (ReferenceEquals(symbolCts, cts))
            {
                symbolCts = null;
            }

            cts.Dispose();
        }
    }

    private void OnSymbolBoxKeyDown(FileDocumentViewModel viewModel, ListBox list, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                CloseSymbolSearch();
                Editor.TextArea.Focus();
                break;
            case Key.Down or Key.Up when list.ItemCount > 0:
                e.Handled = true;
                list.SelectedIndex = Math.Clamp(list.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, list.ItemCount - 1);
                list.ScrollIntoView(list.SelectedIndex);
                break;
            case Key.Enter:
                e.Handled = true;
                OpenSelectedSymbol(viewModel, list);
                break;
        }
    }

    private void OpenSelectedSymbol(FileDocumentViewModel viewModel, ListBox list)
    {
        if (list.SelectedItem is not EditorLspSymbol symbol)
        {
            return;
        }

        CloseSymbolSearch();
        if (viewModel.IsEditorPath(symbol.Target.Path))
        {
            viewModel.RevealEditorPosition(symbol.Target);
        }
        else
        {
            viewModel.OpenDefinition(symbol.Target);
        }
    }
}
