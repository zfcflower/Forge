using Forge.App.Editing;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.Editor.Lsp;
using Forge.Editor.Text;
using Forge.IO;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>Signature help, symbol highlights, formatting, late completion edits and workspace symbols of the attached server.</summary>
internal sealed partial class FileDocumentViewModel
{
    /// <summary>The characters that open or keep signature help; empty when there is no session or the server has none.</summary>
    internal IReadOnlyList<string> SignatureTriggers =>
        session?.Client?.Capabilities is { SupportsSignatureHelp: true, SignatureTriggerCharacters: { } triggers } ? triggers : [];

    internal bool SupportsDocumentHighlight => session?.Client?.Capabilities is { SupportsDocumentHighlight: true };

    internal bool SupportsFormatting => session?.Client?.Capabilities is { SupportsFormatting: true } or { SupportsRangeFormatting: true };

    internal bool SupportsWorkspaceSymbol => SymbolSessions().Count > 0;

    /// <summary>
    /// The running servers of this workspace that search symbols, whatever language this file is: a symbol is wanted from every
    /// language of the project, so a <c>.json</c> tab still finds C# types once a C# file has started its server.
    /// </summary>
    private List<LanguageSession> SymbolSessions()
    {
        var found = new List<LanguageSession>();
        if (openWorkspace is not { } workspace || sessions is not { } pool)
        {
            return found;
        }

        foreach (var candidate in pool.Sessions)
        {
            if (WorkspacePath.SamePath(candidate.Options.WorkspacePath, workspace) &&
                candidate.Client?.Capabilities is { SupportsWorkspaceSymbol: true })
            {
                found.Add(candidate);
            }
        }

        return found;
    }

    /// <summary>
    /// The signature of the call the caret is inside, with the parameter it is on; null when there is none, no session, or the
    /// answer is already stale. Silent: nobody asked for it, so nothing is written to the status line.
    /// </summary>
    internal async Task<EditorSignatureHelp?> RequestSignatureHelpAsync(int offset, string? triggerCharacter, bool retrigger, CancellationToken ct)
    {
        if (await PrepareEditorRequestAsync(offset, silent: true, userAsked: true, ct).ConfigureAwait(true) is not { } request ||
            request.Session.Client?.Capabilities is not { SupportsSignatureHelp: true })
        {
            return null;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, request.Token);
        SignatureHelp? help;
        try
        {
            help = await request.Session.RequestSignatureHelpAsync(request.Document, offset, triggerCharacter, retrigger, linked.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception) when (IsLspFailure(exception))
        {
            AppLogs.File.ZLogWarning($"signature help failed: {exception.Message}");
            return null;
        }

        if (help is null || linked.IsCancellationRequested || !IsEditorRequestCurrent(request))
        {
            return null;
        }

        if (help.Signatures.Count == 0)
        {
            return null;
        }

        var signatures = new List<EditorSignature>(help.Signatures.Count);
        foreach (var signature in help.Signatures)
        {
            // A signature may pin its own active parameter; otherwise the answer's index applies to all of them.
            var active = signature.ActiveParameter ?? help.ActiveParameter;
            var (start, end) = (uint)active < (uint)signature.Parameters.Count
                ? (signature.Parameters[active].Start, signature.Parameters[active].End)
                : (0, 0);
            signatures.Add(new EditorSignature(signature.Label, start, end, signature.Documentation));
        }

        return new EditorSignatureHelp(
            request.Snapshot.Version,
            signatures,
            Math.Clamp(help.ActiveSignature, 0, signatures.Count - 1));
    }

    /// <summary>Every occurrence of the symbol at <paramref name="offset"/>; null (not empty) when the server has no answer.</summary>
    internal async Task<EditorLspHighlights?> RequestDocumentHighlightsAsync(int offset, CancellationToken ct)
    {
        if (await PrepareEditorRequestAsync(offset, silent: true, userAsked: false, ct).ConfigureAwait(true) is not { } request ||
            request.Session.Client?.Capabilities is not { SupportsDocumentHighlight: true })
        {
            return null;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, request.Token);
        IReadOnlyList<DocumentHighlight>? highlights;
        try
        {
            highlights = await request.Session.RequestDocumentHighlightsAsync(request.Document, offset, linked.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception) when (IsLspFailure(exception))
        {
            AppLogs.File.ZLogWarning($"document highlights failed: {exception.Message}");
            return null;
        }

        if (highlights is null || linked.IsCancellationRequested || !IsEditorRequestCurrent(request))
        {
            return null;
        }

        var encoding = EncodingOf(request);
        var ranges = new List<(int Start, int End)>(highlights.Count);
        foreach (var highlight in highlights)
        {
            if (EditorLspMapping.TryStrictOffset(request.Snapshot, highlight.Range.Start, encoding, out var start) &&
                EditorLspMapping.TryStrictOffset(request.Snapshot, highlight.Range.End, encoding, out var end) && end > start)
            {
                ranges.Add((start, end));
            }
        }

        return new EditorLspHighlights(request.Snapshot.Version, ranges);
    }

    /// <summary>
    /// Formats the document (or <paramref name="selection"/> when the server formats ranges) and applies the result as one
    /// edit through <paramref name="applyLocal"/>. Everything the user needs to know goes on the status line.
    /// </summary>
    internal async Task FormatAsync((int Start, int End)? selection, Action<IReadOnlyList<EditorLspEdit>> applyLocal, CancellationToken ct)
    {
        if (await PrepareEditorRequestAsync(0, silent: false, userAsked: true, ct).ConfigureAwait(true) is not { } request)
        {
            return;
        }

        if (request.Session.Client?.Capabilities is not ({ SupportsFormatting: true } or { SupportsRangeFormatting: true }))
        {
            ReportUnsupported(InspectorStrings.Keys.FilesEditorLspFeatureFormat);
            return;
        }

        var encoding = EncodingOf(request);
        LspRange? range = selection is { } picked
            ? new LspRange(ToLspPosition(request.Snapshot, picked.Start, encoding), ToLspPosition(request.Snapshot, picked.End, encoding))
            : null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, request.Token);
        IReadOnlyList<LspTextEdit>? edits;
        try
        {
            edits = await request.Session.RequestFormattingAsync(
                request.Document, range, EditorSettings.Current.IndentationSize, EditorSettings.Current.TabsToSpaces, linked.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception) when (IsLspFailure(exception))
        {
            ReportEditorLspFailure(exception, request, linked.Token);
            return;
        }

        if (linked.IsCancellationRequested || !IsEditorRequestCurrent(request))
        {
            return;
        }

        if (edits is null)
        {
            SetLspStatus(InspectorStrings.FilesEditorLspNoResponseText());
            return;
        }

        if (edits.Count == 0)
        {
            SetLspStatus(InspectorStrings.FilesEditorLspFormatNoneText());
            return;
        }

        await ApplyWorkspaceEditAsync(
            new WorkspaceEdit([new LspFileEdit(LspUri.FromPath(Path), edits)]),
            request.Snapshot.Version,
            applyLocal,
            ct,
            InspectorStrings.FilesEditorLspFormatAppliedText(TextFormat.Number(edits.Count))).ConfigureAwait(true);
    }

    /// <summary>
    /// The edits an accepted completion item brings with it (the <c>import</c> of an auto-imported name), asked for after the
    /// server withheld them. Null when the server has none or the edits no longer map.
    /// </summary>
    internal async Task<EditorLspEdit[]?> ResolveCompletionEditsAsync(EditorLspCompletionItem item, EditorLspResolveContext context, CancellationToken ct)
    {
        if (item.Source is not { } source || session is not { } active)
        {
            return null;
        }

        try
        {
            var resolved = await active.ResolveCompletionAsync(source, ct).ConfigureAwait(true);
            if (resolved?.AdditionalTextEdits is not { Count: > 0 } extra)
            {
                return null;
            }

            var edits = new EditorLspEdit[extra.Count];
            for (var i = 0; i < edits.Length; i++)
            {
                if (!EditorLspMapping.TryMapEdit(extra[i], context.Snapshot, context.Encoding, context.NewLine, out edits[i]))
                {
                    return null;
                }
            }

            return edits;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception) when (IsLspFailure(exception))
        {
            AppLogs.File.ZLogWarning($"completion resolve failed: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// Workspace symbols matching <paramref name="query"/> from every server that has them, merged one row per server in turn so
    /// a server with many matches cannot fill the list alone; null when there is no answer at all (no server, cancelled, every one
    /// failed). A server that fails is left out of the list; when none answered and one failed, the user who asked is told.
    /// </summary>
    internal async Task<IReadOnlyList<EditorLspSymbol>?> RequestWorkspaceSymbolsAsync(string query, CancellationToken ct)
    {
        // Ctrl+T is a question the user asked: a document whose server has not started yet starts it now, as F12 does.
        await StartEditorLspForUserActionAsync(ct).ConfigureAwait(true);
        var servers = SymbolSessions();
        if (servers.Count == 0)
        {
            return null;
        }

        var failures = new List<string>();
        var answers = await Task.WhenAll(servers.Select(server => AskSymbolsAsync(server, query, failures, ct))).ConfigureAwait(true);
        if (ct.IsCancellationRequested)
        {
            return null;
        }

        var lists = answers.OfType<List<(WorkspaceSymbolInfo Info, PositionEncoding Encoding)>>().ToList();
        if (lists.Count == 0)
        {
            if (failures.Count > 0)
            {
                AppLogs.File.ZLogWarning($"workspace symbols: every server failed: {failures[0]}");
                SetLspStatus(InspectorStrings.FilesLspUnavailableText(LocText.Literal(failures[0])));
            }

            return null;
        }

        var items = new List<EditorLspSymbol>(MaxSymbolRows);
        for (var row = 0; items.Count < MaxSymbolRows && lists.Any(list => row < list.Count); row++)
        {
            foreach (var list in lists)
            {
                if (row < list.Count && items.Count < MaxSymbolRows && ToSymbol(list[row]) is { } item)
                {
                    items.Add(item);
                }
            }
        }

        return items;
    }

    private static EditorLspSymbol? ToSymbol((WorkspaceSymbolInfo Info, PositionEncoding Encoding) symbol)
    {
        if (LspUri.ToPath(symbol.Info.Uri) is not { Length: > 0 } path)
        {
            return null;
        }

        var detail = (symbol.Info.ContainerName, System.IO.Path.GetFileName(path)) switch
        {
            ({ Length: > 0 } container, var file) => container + " · " + file,
            (_, var file) => file,
        };
        return new EditorLspSymbol(
            symbol.Info.Name, detail, symbol.Info.Kind, new EditorLspDefinitionTarget(path, symbol.Info.Range?.Start ?? default, symbol.Encoding));
    }

    private static async Task<List<(WorkspaceSymbolInfo Info, PositionEncoding Encoding)>?> AskSymbolsAsync(
        LanguageSession server, string query, List<string> failures, CancellationToken ct)
    {
        try
        {
            if (await server.RequestWorkspaceSymbolsAsync(query, ct).ConfigureAwait(true) is not { } symbols)
            {
                // The session answers a failed request with null and keeps the reason; a server that merely has nothing answers an empty list.
                if (server.LastError is { Length: > 0 } reason)
                {
                    failures.Add(reason);
                }

                return null;
            }

            var encoding = server.Client?.PositionEncoding ?? PositionEncoding.Utf16;
            return [.. symbols.Select(symbol => (symbol, encoding))];
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception) when (IsLspFailure(exception))
        {
            AppLogs.File.ZLogWarning($"workspace symbols failed: {exception.Message}");
            failures.Add(exception.Message);
            return null;
        }
    }

    /// <summary>The most symbol rows the list shows; a one-letter query matches half the workspace.</summary>
    internal const int MaxSymbolRows = 200;
}
