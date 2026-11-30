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
    private Popup? signaturePopup;
    private TextBlock? signatureText;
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

        if (signaturePopup is { IsOpen: true })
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
        if (triggers.Count == 0)
        {
            return;
        }

        var isTrigger = triggers.Contains(typed);
        if (isTrigger || signaturePopup is { IsOpen: true })
        {
            _ = ShowSignatureAsync(viewModel, isTrigger ? typed : null, retrigger: signaturePopup is { IsOpen: true });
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

    private void OpenSignature(EditorSignatureHelp help)
    {
        var text = signatureText ??= new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 560 };
        var muted = EditorOptionsApplier.Brush(Editor, Editor.ActualThemeVariant, "TextMutedBrush");
        text.Inlines?.Clear();
        text.Inlines ??= [];
        if (help.Count > 1)
        {
            text.Inlines.Add(new Avalonia.Controls.Documents.Run($"{help.Index + 1}/{help.Count}  ") { Foreground = muted });
        }

        text.Inlines.Add(new Avalonia.Controls.Documents.Run(help.Label[..help.ActiveStart]));
        text.Inlines.Add(new Avalonia.Controls.Documents.Run(help.Label[help.ActiveStart..help.ActiveEnd])
        {
            FontWeight = FontWeight.Bold,
            TextDecorations = TextDecorations.Underline,
        });
        text.Inlines.Add(new Avalonia.Controls.Documents.Run(help.Label[help.ActiveEnd..]));
        if (EditorLspMarkup.ToPlain(help.Documentation, 400, 6) is { Length: > 0 } documentation)
        {
            text.Inlines.Add(new Avalonia.Controls.Documents.LineBreak());
            text.Inlines.Add(new Avalonia.Controls.Documents.Run(documentation) { Foreground = muted });
        }

        var popup = signaturePopup;
        if (popup is null)
        {
            var card = new Border
            {
                Padding = new Thickness(8, 4),
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                IsHitTestVisible = false,
                Child = text,
            };
            if (EditorOptionsApplier.Brush(Editor, Editor.ActualThemeVariant, "CardBackgroundBrush") is { } background)
            {
                card.Background = background;
            }

            if (EditorOptionsApplier.Brush(Editor, Editor.ActualThemeVariant, "BorderBrush") is { } border)
            {
                card.BorderBrush = border;
            }

            popup = signaturePopup = new Popup
            {
                PlacementTarget = Editor,
                Placement = PlacementMode.Top,
                Child = card,
                IsLightDismissEnabled = false,
            };
        }

        // Above the line, so the call being typed stays in sight.
        var caret = CaretRectInEditor();
        popup.PlacementRect = new Rect(caret.X, caret.Y, 1, caret.Height);
        popup.IsOpen = true;
    }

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
        if (signaturePopup is { IsOpen: true } popup)
        {
            popup.IsOpen = false;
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

        if (!viewModel.SupportsWorkspaceSymbol)
        {
            viewModel.ReportEditorLspStatus(
                new LocText(InspectorStrings.EditorLspUnsupported, new LocText(InspectorStrings.EditorLspFeatureWorkspaceSymbol)));
            return;
        }

        CloseSymbolSearch();
        var box = new TextBox { MinWidth = 440, PlaceholderText = Loc.Instance[InspectorStrings.EditorLspSymbolPlaceholder] };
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
        var hint = new TextBlock { Text = Loc.Instance[InspectorStrings.EditorLspSymbolHint], Opacity = 0.65, FontSize = 11 };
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
                hint.Text = Loc.Instance[InspectorStrings.EditorLspSymbolHint];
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
            hint.Text = Loc.Instance[symbols is { Count: > 0 } ? InspectorStrings.EditorLspSymbolHint : InspectorStrings.EditorLspSymbolNone];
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
