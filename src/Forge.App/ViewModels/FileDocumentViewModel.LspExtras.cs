using Forge.App.Editing;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.Editor.Lsp;
using Forge.Editor.Text;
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
            if (string.Equals(candidate.Options.WorkspacePath, workspace, StringComparison.OrdinalIgnoreCase) &&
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
        if (await PrepareEditorRequestAsync(offset, ct, silent: true).ConfigureAwait(true) is not { } request ||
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

        var signature = help.Signatures[help.ActiveSignature];
        var active = signature.ActiveParameter ?? help.ActiveParameter;
        var (start, end) = (uint)active < (uint)signature.Parameters.Count ? (signature.Parameters[active].Start, signature.Parameters[active].End) : (0, 0);
        return new EditorSignatureHelp(request.Snapshot.Version, signature.Label, start, end, signature.Documentation, help.ActiveSignature, help.Signatures.Count);
    }

    /// <summary>Every occurrence of the symbol at <paramref name="offset"/>; null (not empty) when the server has no answer.</summary>
    internal async Task<EditorLspHighlights?> RequestDocumentHighlightsAsync(int offset, CancellationToken ct)
    {
        if (await PrepareEditorRequestAsync(offset, ct, silent: true).ConfigureAwait(true) is not { } request ||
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
        if (await PrepareEditorRequestAsync(0, ct, silent: false).ConfigureAwait(true) is not { } request)
        {
            return;
        }

        if (request.Session.Client?.Capabilities is not ({ SupportsFormatting: true } or { SupportsRangeFormatting: true }))
        {
            ReportUnsupported(InspectorStrings.EditorLspFeatureFormat);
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
            SetLspStatus(new LocText(InspectorStrings.EditorLspNoResponse));
            return;
        }

        if (edits.Count == 0)
        {
            SetLspStatus(new LocText(InspectorStrings.EditorLspFormatNone));
            return;
        }

        var result = await ApplyWorkspaceEditAsync(
            new WorkspaceEdit([new LspFileEdit(LspUri.FromPath(Path), edits)]),
            request.Snapshot.Version,
            applyLocal,
            ct).ConfigureAwait(true);
        if (result.Error is null && result.Dropped == 0)
        {
            SetLspStatus(new LocText(InspectorStrings.EditorLspFormatApplied, TextFormat.Number(edits.Count)));
        }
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
    /// Workspace symbols matching <paramref name="query"/> from every server that has them; null when there is no answer at all
    /// (no server, cancelled, every one failed). A server that fails is left out of the list, not reported over the others.
    /// </summary>
    internal async Task<IReadOnlyList<EditorLspSymbol>?> RequestWorkspaceSymbolsAsync(string query, CancellationToken ct)
    {
        var servers = SymbolSessions();
        if (servers.Count == 0)
        {
            return null;
        }

        var answers = await Task.WhenAll(servers.Select(server => AskSymbolsAsync(server, query, ct))).ConfigureAwait(true);
        if (ct.IsCancellationRequested || answers.All(static answer => answer is null))
        {
            return null;
        }

        var items = new List<EditorLspSymbol>(MaxSymbolRows);
        foreach (var answer in answers)
        {
            if (answer is not { } symbols)
            {
                continue;
            }

            foreach (var symbol in symbols)
            {
                if (items.Count >= MaxSymbolRows)
                {
                    return items;
                }

                if (LspUri.ToPath(symbol.Info.Uri) is not { Length: > 0 } path)
                {
                    continue;
                }

                var detail = (symbol.Info.ContainerName, System.IO.Path.GetFileName(path)) switch
                {
                    ({ Length: > 0 } container, var file) => container + " · " + file,
                    (_, var file) => file,
                };
                items.Add(new EditorLspSymbol(
                    symbol.Info.Name, detail, symbol.Info.Kind, new EditorLspDefinitionTarget(path, symbol.Info.Range?.Start ?? default, symbol.Encoding)));
            }
        }

        return items;
    }

    private async Task<List<(WorkspaceSymbolInfo Info, PositionEncoding Encoding)>?> AskSymbolsAsync(LanguageSession server, string query, CancellationToken ct)
    {
        try
        {
            if (await server.RequestWorkspaceSymbolsAsync(query, ct).ConfigureAwait(true) is not { } symbols)
            {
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
            return null;
        }
    }

    /// <summary>The most symbol rows the list shows; a one-letter query matches half the workspace.</summary>
    internal const int MaxSymbolRows = 200;
}
