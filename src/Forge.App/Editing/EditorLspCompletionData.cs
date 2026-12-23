using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using Forge.Editor.Lsp;

namespace Forge.App.Editing;

/// <param name="resolve">
/// Asks the server for the edits an item withheld (an auto-import's <c>import</c> line); null when the server cannot resolve.
/// </param>
internal sealed class EditorLspCompletionData(
    EditorLspCompletionItem item,
    int rank,
    EditorLspChangeLog log,
    Action applyFailed,
    Func<EditorLspCompletionItem, CancellationToken, Task<EditorLspEdit[]?>>? resolve = null) : ICompletionData, IDisposable
{
    /// <summary>Quiet period on one selected item before its edits are asked for, so scrolling the list does not ask for each row.</summary>
    private const int PrefetchDelayMilliseconds = 120;

    /// <summary>How long an accepted item waits for its late edits before they are dropped.</summary>
    private static readonly TimeSpan LateEditsTimeout = TimeSpan.FromSeconds(5);

    private string? description;
    private bool descriptionBuilt;
    private object? content;
    private CancellationTokenSource? cancel;
    private CancellationTokenSource? prefetch;
    private Task<EditorLspEdit[]?>? resolution;
    private bool committed;
    private bool disposed;

    private CancellationTokenSource EnsureCancel() => cancel ??= new CancellationTokenSource();

    /// <summary>The prefetch root, linked to the item's own so either of them can stop the answer.</summary>
    private CancellationTokenSource BeginPrefetch() => CancellationTokenSource.CreateLinkedTokenSource(EnsureCancel().Token);

    /// <summary>
    /// Releases both roots: an item that left the popup (cancelled, or never accepted) has nothing left to wait for, and a
    /// source kept alive until the GC would also keep its <c>CancelAfter</c> timer queued.
    /// </summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        if (prefetch is { } pending)
        {
            prefetch = null;
            pending.Dispose();
        }

        if (cancel is { } root)
        {
            cancel = null;
            root.Dispose();
        }
    }

    public IImage Image => null!;
    public string Text => item.FilterText;

    /// <summary>The row: a kind code, the label and the muted detail, built once when the list realizes it.</summary>
    public object Content => content ??= BuildContent(item);
    public object Description
    {
        get
        {
            if (!descriptionBuilt)
            {
                description = BuildDescription(item);
                descriptionBuilt = true;
            }

            return description!;
        }
    }
    public double Priority => -rank;

    private bool NeedsResolve => resolve is not null && item.Source is not null;

    /// <summary>Starts resolving this item while it is merely selected, so its edits are usually there by the time Enter is pressed.</summary>
    public void Prefetch()
    {
        if (NeedsResolve && resolution is null && !disposed)
        {
            prefetch = BeginPrefetch();
            resolution = ResolveAsync(PrefetchDelayMilliseconds, prefetch.Token);
        }
    }

    /// <summary>The selection moved on: a prefetch still waiting out its delay or on the wire is not wanted any more.</summary>
    public void Deselect()
    {
        if (!committed && resolution is { IsCompleted: false })
        {
            DropPrefetch();
            resolution = null;
        }
    }

    /// <summary>
    /// The popup is gone: an item that was not accepted has no use for its answer. An accepted item keeps its sources until
    /// its late edits settle — <see cref="ApplyLateAsync"/> disposes them in its own <c>finally</c> — so disposing here would
    /// drop the deadline its <c>CancelAfter</c> set and leave a stalled request with nothing to stop it.
    /// </summary>
    public void Release()
    {
        if (committed)
        {
            return;
        }

        cancel?.Cancel();
        Dispose();
    }

    /// <summary>Cancels and gives back the prefetch root; a later <see cref="Prefetch"/> (or the accepted item) starts a new one.</summary>
    private void DropPrefetch()
    {
        if (prefetch is { } pending)
        {
            prefetch = null;
            pending.Cancel();
            pending.Dispose();
        }
    }

    public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs)
    {
        if (insertionRequestEventArgs is TextInputEventArgs)
        {
            return;
        }

        var document = textArea.Document;
        if (document is null || textArea.IsReadOnly)
        {
            return;
        }

        committed = true;
        var ready = resolution is { IsCompletedSuccessfully: true, Result: { Length: > 0 } edits } ? edits : null;
        var late = NeedsResolve && ready is null && item.AdditionalEdits.Length == 0;

        // From here on every change is the popup log's successor's: the popup log covers everything up to this point, whether or
        // not the window has already closed, and the successor includes the insertion below.
        log.Dispose();
        var after = late ? new EditorLspChangeLog(document) : null;
        if (!EditorLspEditApplier.TryApply(document, textArea.Caret.Offset, ready is null ? item : item with { AdditionalEdits = ready }, log, out var caret))
        {
            after?.Dispose();
            applyFailed();
            Dispose();
            return;
        }

        textArea.Caret.Offset = caret;
        textArea.ClearSelection();
        if (after is not null)
        {
            // The text went in at once; the import follows when the server has it.
            resolution ??= ResolveAsync(0, EnsureCancel().Token);
            _ = ApplyLateAsync(document, after);
            return;
        }

        // Nothing more is coming for this item: the insertion is in and its sources have no further use.
        Dispose();
    }

    private async Task<EditorLspEdit[]?> ResolveAsync(int delayMilliseconds, CancellationToken token)
    {
        if (delayMilliseconds > 0)
        {
            await Task.Delay(delayMilliseconds, token).ConfigureAwait(true);
        }

        return await resolve!(item, token).ConfigureAwait(true);
    }

    private async Task ApplyLateAsync(TextDocument document, EditorLspChangeLog after)
    {
        try
        {
            EnsureCancel().CancelAfter(LateEditsTimeout);
            if (await resolution!.ConfigureAwait(true) is { Length: > 0 } edits &&
                !EditorLspEditApplier.TryApplyLate(document, edits, log, after))
            {
                applyFailed();
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            after.Dispose();
            Dispose();
        }
    }

    private static Control BuildContent(EditorLspCompletionItem item)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(new TextBlock
        {
            Text = KindCode(item.Kind),
            Width = 18,
            FontSize = 10,
            Opacity = 0.65,
            VerticalAlignment = VerticalAlignment.Center,
        });
        row.Children.Add(new TextBlock
        {
            Text = item.Label,
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (!string.IsNullOrEmpty(item.Detail))
        {
            row.Children.Add(new TextBlock
            {
                Text = item.Detail,
                FontSize = 11,
                Opacity = 0.65,
                Margin = new Thickness(4, 0, 0, 0),
                MaxWidth = 220,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        return row;
    }

    /// <summary>Two letters standing in for the completion kind; plain text so no icon font is needed.</summary>
    private static string KindCode(CompletionItemKind kind) => kind switch
    {
        CompletionItemKind.Method => "Me",
        CompletionItemKind.Function => "Fn",
        CompletionItemKind.Constructor => "Ct",
        CompletionItemKind.Field => "Fd",
        CompletionItemKind.Variable => "Va",
        CompletionItemKind.Class => "Cl",
        CompletionItemKind.Interface => "In",
        CompletionItemKind.Module => "Mo",
        CompletionItemKind.Property => "Pr",
        CompletionItemKind.Unit => "Un",
        CompletionItemKind.Value => "Vl",
        CompletionItemKind.Enum => "En",
        CompletionItemKind.Keyword => "Kw",
        CompletionItemKind.Snippet => "Sn",
        CompletionItemKind.Color => "Co",
        CompletionItemKind.File => "Fi",
        CompletionItemKind.Reference => "Rf",
        CompletionItemKind.Folder => "Fo",
        CompletionItemKind.EnumMember => "Em",
        CompletionItemKind.Constant => "Cn",
        CompletionItemKind.Struct => "St",
        CompletionItemKind.Event => "Ev",
        CompletionItemKind.Operator => "Op",
        CompletionItemKind.TypeParameter => "Tp",
        CompletionItemKind.Text => "Tx",
        _ => "•",
    };

    private static string? BuildDescription(EditorLspCompletionItem item)
    {
        var documentation = EditorLspMarkup.ToPlain(item.Documentation, 1200, 20);
        return (item.Detail, documentation) switch
        {
            (null or "", null or "") => null,
            (null or "", var doc) => doc,
            (var detail, null or "") => detail,
            var (detail, doc) => detail + "\n\n" + doc,
        };
    }
}
