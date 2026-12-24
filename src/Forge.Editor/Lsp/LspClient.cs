using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forge.Editor.Folding;
using Forge.Editor.Highlighting;
using Forge.Editor.Text;

namespace Forge.Editor.Lsp;

public sealed record LspClientOptions
{
    /// <summary>Workspace root sent as <c>rootUri</c>; the process working directory is not affected.</summary>
    public string? WorkspacePath { get; init; }

    public IReadOnlyList<string> WorkspaceFolders { get; init; } = [];

    public string ClientName { get; init; } = "Forge";

    public string ClientVersion { get; init; } = "1.0";

    /// <summary>Language id used for documents that do not carry one.</summary>
    public string? LanguageId { get; init; }

    public JsonNode? InitializationOptions { get; init; }

    /// <summary>
    /// Server settings the client owns: pushed once with <c>workspace/didChangeConfiguration</c> after the handshake and
    /// returned for <c>workspace/configuration</c> (each requested <c>section</c> is a dotted path into this object).
    /// </summary>
    public JsonNode? Settings { get; init; }

    /// <summary>
    /// Messages the server logs. Given here rather than subscribed to on the client because a server logs while it
    /// initializes (typescript-language-server names the TypeScript it picked), before any caller holds the client.
    /// </summary>
    public Action<string>? LogMessage { get; init; }

    /// <summary>A server asked to be told about file changes; the same early-arrival reason as <see cref="LogMessage"/>.</summary>
    public Action<string, IReadOnlyList<WatchedGlob>>? WatchersRegistered { get; init; }

    public Action<string>? WatchersUnregistered { get; init; }

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Clock for the client's own time windows (readiness), injectable so tests are not timing-dependent.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    public PositionEncoding PreferredPositionEncoding { get; init; } = PositionEncoding.Utf16;

    /// <summary>Upper bound on completion items kept from one response.</summary>
    public int MaxCompletionItems { get; init; } = 1000;
}

public sealed class LspClientClosedEventArgs(Exception? reason) : EventArgs
{
    public Exception? Reason { get; } = reason;
}

/// <summary>
/// LSP protocol client for one server process: handshake, document sync, diagnostics, symbols, completion, hover,
/// definition, references and semantic tokens. All state that leaves the client is immutable.
/// </summary>
public sealed class LspClient : IAsyncDisposable
{
    private static readonly string[] s_semanticTokenTypes = [.. SemanticTokenMapper.KnownTokenTypes.Order(StringComparer.Ordinal)];

    private static readonly string[] s_semanticTokenModifiers =
    [
        "declaration",
        "definition",
        "readonly",
        "static",
        "deprecated",
        "abstract",
        "async",
        "modification",
        "documentation",
        "defaultLibrary",
    ];

    private readonly JsonRpcConnection _connection;
    private readonly LspClientOptions _options;
    private readonly LanguageServerProcess _process;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<string, SemanticTokenState> _semanticTokens = new(StringComparer.OrdinalIgnoreCase);
    private int _closed;

    private LspClient(LanguageServerProcess process, ProcessStreams streams, LspClientOptions options)
    {
        _process = process;
        _options = options;
        ConnectedAt = options.TimeProvider.GetUtcNow();
        _connection = new JsonRpcConnection(streams.Output, streams.Input, HandleServerRequestAsync);
        _connection.NotificationReceived += OnNotification;
        _connection.Closed += OnConnectionClosed;
    }

    /// <summary>When this connection was created; the settle window is measured from here.</summary>
    public DateTimeOffset ConnectedAt { get; }

    /// <summary>The clock this client's time windows read.</summary>
    public TimeProvider TimeProvider => _options.TimeProvider;

    /// <summary>True while the server has open work-done progress tokens (e.g. loading projects).</summary>
    public bool IsBusy
    {
        get
        {
            lock (progressGate)
            {
                return activeProgressTokens.Count > 0;
            }
        }
    }

    /// <summary>
    /// Whether the server's initial loading work has finished (a <c>$/progress</c> token completed) or was never reported
    /// within <see cref="SettleWindow"/>. A connection that has not settled yet can answer empty simply because it is
    /// still indexing.
    /// </summary>
    public bool IsSettled
    {
        get
        {
            lock (progressGate)
            {
                if (progressCompleted)
                {
                    return true;
                }
            }

            return _options.TimeProvider.GetUtcNow() - ConnectedAt >= SettleWindow;
        }
    }

    /// <summary>A live connection that is neither busy nor still settling: an empty answer from it is the real answer.</summary>
    public bool IsReady => IsAlive && !IsBusy && IsSettled;

    public LspServerCapabilities Capabilities { get; private set; } = null!;

    public PositionEncoding PositionEncoding { get; private set; } = PositionEncoding.Utf16;

    public DiagnosticsStore Diagnostics { get; } = new();

    public LanguageServerProcess Process => _process;

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public bool IsAlive => !IsClosed && _process.IsRunning;

    public event EventHandler<LspClientClosedEventArgs>? Closed;

    /// <summary>Messages the server logged through <c>window/logMessage</c>.</summary>
    public event Action<string>? LogMessage;

    /// <summary>Requests the server wants the client to redo, e.g. <c>workspace/semanticTokens/refresh</c>.</summary>
    public event Action<string>? RefreshRequested;

    /// <summary>
    /// Raised when the server starts and finishes its own long-running work (<c>$/progress</c>), e.g. loading a project.
    /// The editor shows it, because requests sent during that window are simply not answered yet.
    /// </summary>
    public event Action<bool>? BusyChanged;

    /// <summary>
    /// How long a fresh connection may take to report its loading work before an empty answer is treated as the real
    /// answer. A server that never sends <c>$/progress</c> settles after this window; one that does settles on its first
    /// completed progress token.
    /// </summary>
    public static readonly TimeSpan SettleWindow = TimeSpan.FromSeconds(10);

    private readonly object progressGate = new();
    private readonly HashSet<string> activeProgressTokens = new(StringComparer.Ordinal);
    private bool progressCompleted;

    public static async Task<LspClient> ConnectAsync(LanguageServerProcess process, LspClientOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(process);
        return await ConnectAsync(process, process.Start(), options, ct).ConfigureAwait(false);
    }

    /// <summary>Connects over streams the caller already took from <see cref="LanguageServerProcess.Start"/> or a restart.</summary>
    public static async Task<LspClient> ConnectAsync(
        LanguageServerProcess process,
        ProcessStreams streams,
        LspClientOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(streams);
        var settings = options ?? new LspClientOptions();
        var client = new LspClient(process, streams, settings);
        client._connection.Start();
        try
        {
            await client.InitializeAsync(ct).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static string UriFor(TextDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Path is { Length: > 0 } path
            ? LspUri.FromPath(path)
            : throw new ArgumentException("The document has no path; LSP documents must be files.", nameof(document));
    }

    public ValueTask DidOpenAsync(TextDocument document, CancellationToken ct = default) =>
        DidOpenAsync(document, document.Snapshot, ct);

    /// <summary>Opens the document with exactly <paramref name="snapshot"/>, which callers capture to keep the server text and the sync cutoff identical.</summary>
    public ValueTask DidOpenAsync(TextDocument document, TextSnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var uri = UriFor(document);
        var languageId = document.LanguageId ?? _options.LanguageId ?? "plaintext";
        return _connection.SendNotificationAsync("textDocument/didOpen", writer =>
        {
            writer.WriteStartObject();
            writer.WritePropertyName("textDocument");
            writer.WriteStartObject();
            writer.WriteString("uri", uri);
            writer.WriteString("languageId", languageId);
            writer.WriteNumber("version", snapshot.Version);
            writer.WriteString("text", snapshot.GetText());
            writer.WriteEndObject();
            writer.WriteEndObject();
        }, ct);
    }

    /// <summary>Sends the minimal change when the server supports incremental sync, otherwise the whole text.</summary>
    public ValueTask DidChangeAsync(TextDocument document, TextChangedEventArgs change, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        var uri = UriFor(document);
        if (Capabilities.SupportsIncrementalSync)
        {
            var minimal = change.MinimalChange;
            var start = change.Old.OffsetToPosition(minimal.Offset, PositionEncoding);
            var end = change.Old.OffsetToPosition(minimal.End, PositionEncoding);
            return _connection.SendNotificationAsync("textDocument/didChange", writer =>
            {
                writer.WriteStartObject();
                writer.WritePropertyName("textDocument");
                writer.WriteStartObject();
                writer.WriteString("uri", uri);
                writer.WriteNumber("version", change.New.Version);
                writer.WriteEndObject();
                writer.WritePropertyName("contentChanges");
                writer.WriteStartArray();
                writer.WriteStartObject();
                writer.WritePropertyName("range");
                WriteRange(writer, new LspRange(ToLsp(start), ToLsp(end)));
                writer.WriteString("text", minimal.Text);
                writer.WriteEndObject();
                writer.WriteEndArray();
                writer.WriteEndObject();
            }, ct);
        }

        return DidChangeFullAsync(document, ct);
    }

    /// <summary>Sends an ordered batch of incremental changes in one <c>didChange</c> notification, or the final snapshot when the server only supports full sync.</summary>
    public ValueTask DidChangeBatchAsync(TextDocument document, IReadOnlyList<TextChangedEventArgs> changes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (changes.Count == 0)
        {
            return ValueTask.CompletedTask;
        }

        if (changes.Count == 1)
        {
            return DidChangeAsync(document, changes[0], ct);
        }

        var finalSnapshot = changes[^1].New;
        if (!Capabilities.SupportsIncrementalSync)
        {
            return DidChangeFullAsync(document, finalSnapshot, ct);
        }

        var uri = UriFor(document);
        var mapped = new (LspRange Range, string Text)[changes.Count];
        for (var i = 0; i < changes.Count; i++)
        {
            var change = changes[i];
            var minimal = change.MinimalChange;
            var start = change.Old.OffsetToPosition(minimal.Offset, PositionEncoding);
            var end = change.Old.OffsetToPosition(minimal.End, PositionEncoding);
            mapped[i] = (new LspRange(ToLsp(start), ToLsp(end)), minimal.Text);
        }

        return _connection.SendNotificationAsync("textDocument/didChange", writer =>
        {
            writer.WriteStartObject();
            writer.WritePropertyName("textDocument");
            writer.WriteStartObject();
            writer.WriteString("uri", uri);
            writer.WriteNumber("version", finalSnapshot.Version);
            writer.WriteEndObject();
            writer.WritePropertyName("contentChanges");
            writer.WriteStartArray();
            foreach (var (range, text) in mapped)
            {
                writer.WriteStartObject();
                writer.WritePropertyName("range");
                WriteRange(writer, range);
                writer.WriteString("text", text);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }, ct);
    }

    /// <summary>Sends the complete document text; used when the server only supports full sync.</summary>
    public ValueTask DidChangeFullAsync(TextDocument document, CancellationToken ct = default) =>
        DidChangeFullAsync(document, document.Snapshot, ct);

    /// <summary>Sends the complete text of exactly <paramref name="snapshot"/> so a queued edit cannot leak into an older sync batch.</summary>
    public ValueTask DidChangeFullAsync(TextDocument document, TextSnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var uri = UriFor(document);
        return _connection.SendNotificationAsync("textDocument/didChange", writer =>
        {
            writer.WriteStartObject();
            writer.WritePropertyName("textDocument");
            writer.WriteStartObject();
            writer.WriteString("uri", uri);
            writer.WriteNumber("version", snapshot.Version);
            writer.WriteEndObject();
            writer.WritePropertyName("contentChanges");
            writer.WriteStartArray();
            writer.WriteStartObject();
            writer.WriteString("text", snapshot.GetText());
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }, ct);
    }

    public ValueTask DidSaveAsync(TextDocument document, bool includeText = false, CancellationToken ct = default)
    {
        var uri = UriFor(document);
        var snapshot = document.Snapshot;
        return _connection.SendNotificationAsync("textDocument/didSave", writer =>
        {
            writer.WriteStartObject();
            writer.WritePropertyName("textDocument");
            writer.WriteStartObject();
            writer.WriteString("uri", uri);
            writer.WriteEndObject();
            if (includeText)
            {
                writer.WriteString("text", snapshot.GetText());
            }

            writer.WriteEndObject();
        }, ct);
    }

    public ValueTask DidCloseAsync(TextDocument document, CancellationToken ct = default)
    {
        var uri = UriFor(document);
        _semanticTokens.TryRemove(uri, out _);
        return _connection.SendNotificationAsync("textDocument/didClose", writer =>
        {
            writer.WriteStartObject();
            writer.WritePropertyName("textDocument");
            writer.WriteStartObject();
            writer.WriteString("uri", uri);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }, ct);
    }

    /// <summary>
    /// Completion at <paramref name="offset"/>. <paramref name="triggerCharacter"/> is the character the user just typed when
    /// it is one the server declared; servers such as tsserver decide from it whether a position completes at all.
    /// </summary>
    public async Task<CompletionResult> RequestCompletionAsync(
        TextDocument document,
        int offset,
        string? triggerCharacter = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (Capabilities is { SupportsCompletion: false })
        {
            return new CompletionResult([], IsIncomplete: false);
        }

        var uri = UriFor(document);
        var position = ToLsp(document.Snapshot.OffsetToPosition(offset, PositionEncoding));
        using var timeout = CreateTimeout(ct);
        var result = await _connection.SendRequestAsync("textDocument/completion", writer =>
        {
            writer.WriteStartObject();
            WriteTextDocumentIdentifier(writer, uri);
            writer.WritePropertyName("position");
            WritePosition(writer, position);
            writer.WritePropertyName("context");
            writer.WriteStartObject();
            writer.WriteNumber("triggerKind", triggerCharacter is { Length: > 0 } ? 2 : 1);
            if (triggerCharacter is { Length: > 0 })
            {
                writer.WriteString("triggerCharacter", triggerCharacter);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }, timeout.Token).ConfigureAwait(false);
        return ParseCompletion(result);
    }

    /// <summary>
    /// Sends the item back for <c>completionItem/resolve</c>, where a server that withheld the item's extra edits (an
    /// auto-import's <c>import</c> line) produces them. Null when the server does not resolve or answered with a non-item.
    /// </summary>
    public async Task<CompletionItem?> ResolveCompletionAsync(CompletionItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (Capabilities is { SupportsCompletionResolve: false } || item.Data is not { } data)
        {
            return null;
        }

        using var timeout = CreateTimeout(ct);
        var result = await _connection.SendRequestAsync("completionItem/resolve", writer =>
        {
            // The server needs back what it sent: the label and the opaque data (plus the edit that shapes the insertion).
            writer.WriteStartObject();
            writer.WriteString("label", item.Label);
            writer.WriteNumber("kind", (int)item.Kind);
            writer.WritePropertyName("data");
            data.WriteTo(writer);
            if (item.TextEdit is { } textEdit)
            {
                writer.WritePropertyName("textEdit");
                writer.WriteStartObject();
                writer.WritePropertyName("range");
                WriteRange(writer, textEdit.Range);
                writer.WriteString("newText", textEdit.NewText);
                writer.WriteEndObject();
            }

            if (item.InsertText is { } insertText)
            {
                writer.WriteString("insertText", insertText);
            }

            if (item.SortText is { } sortText)
            {
                writer.WriteString("sortText", sortText);
            }

            if (item.FilterText is { } filterText)
            {
                writer.WriteString("filterText", filterText);
            }

            writer.WriteEndObject();
        }, timeout.Token).ConfigureAwait(false);
        return TryParseCompletionItem(result);
    }

    /// <summary>The signature the call at <paramref name="offset"/> is typing, with the parameter it is on. Null when there is none.</summary>
    public async Task<SignatureHelp?> RequestSignatureHelpAsync(
        TextDocument document,
        int offset,
        string? triggerCharacter,
        bool retrigger,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (Capabilities is { SupportsSignatureHelp: false })
        {
            return null;
        }

        var uri = UriFor(document);
        var position = ToLsp(document.Snapshot.OffsetToPosition(offset, PositionEncoding));
        using var timeout = CreateTimeout(ct);
        var result = await _connection.SendRequestAsync("textDocument/signatureHelp", writer =>
        {
            writer.WriteStartObject();
            WriteTextDocumentIdentifier(writer, uri);
            writer.WritePropertyName("position");
            WritePosition(writer, position);
            writer.WritePropertyName("context");
            writer.WriteStartObject();
            writer.WriteNumber("triggerKind", triggerCharacter is { Length: > 0 } ? 2 : retrigger ? 3 : 1);
            if (triggerCharacter is { Length: > 0 })
            {
                writer.WriteString("triggerCharacter", triggerCharacter);
            }

            writer.WriteBoolean("isRetrigger", retrigger);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }, timeout.Token).ConfigureAwait(false);
        return ParseSignatureHelp(result);
    }

    /// <summary>Every place in the document the symbol at <paramref name="offset"/> occurs.</summary>
    public async Task<IReadOnlyList<DocumentHighlight>> RequestDocumentHighlightsAsync(TextDocument document, int offset, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (Capabilities is { SupportsDocumentHighlight: false })
        {
            return [];
        }

        var uri = UriFor(document);
        var position = ToLsp(document.Snapshot.OffsetToPosition(offset, PositionEncoding));
        using var timeout = CreateTimeout(ct);
        var result = await _connection.SendRequestAsync("textDocument/documentHighlight", writer =>
        {
            writer.WriteStartObject();
            WriteTextDocumentIdentifier(writer, uri);
            writer.WritePropertyName("position");
            WritePosition(writer, position);
            writer.WriteEndObject();
        }, timeout.Token).ConfigureAwait(false);
        if (result.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var highlights = new List<DocumentHighlight>(result.GetArrayLength());
        foreach (var item in result.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("range", out var rangeElement) &&
                TryParseRangeStrict(rangeElement, out var range))
            {
                highlights.Add(new DocumentHighlight(range, ReadInt(item, "kind") ?? 1));
            }
        }

        return highlights;
    }

    /// <summary>
    /// The edits that format the document, or just <paramref name="range"/> when given. Null when the server cannot format
    /// (the capability is absent) or refused; an empty list is a real answer — already formatted.
    /// </summary>
    public async Task<IReadOnlyList<LspTextEdit>?> RequestFormattingAsync(
        TextDocument document,
        LspRange? range,
        int tabSize,
        bool insertSpaces,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var useRange = range is not null && Capabilities is { SupportsRangeFormatting: true };
        if (!useRange && Capabilities is { SupportsFormatting: false })
        {
            return null;
        }

        var uri = UriFor(document);
        using var timeout = CreateTimeout(ct);
        var result = await _connection.SendRequestAsync(useRange ? "textDocument/rangeFormatting" : "textDocument/formatting", writer =>
        {
            writer.WriteStartObject();
            WriteTextDocumentIdentifier(writer, uri);
            if (useRange)
            {
                writer.WritePropertyName("range");
                WriteRange(writer, range!.Value);
            }

            writer.WritePropertyName("options");
            writer.WriteStartObject();
            writer.WriteNumber("tabSize", tabSize);
            writer.WriteBoolean("insertSpaces", insertSpaces);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }, timeout.Token).ConfigureAwait(false);
        return result.ValueKind == JsonValueKind.Null ? null : ParseTextEdits(result);
    }

    /// <summary>Symbols of the whole workspace whose name matches <paramref name="query"/>.</summary>
    public async Task<IReadOnlyList<WorkspaceSymbolInfo>> RequestWorkspaceSymbolsAsync(string query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (Capabilities is { SupportsWorkspaceSymbol: false })
        {
            return [];
        }

        using var timeout = CreateTimeout(ct);
        var result = await _connection.SendRequestAsync("workspace/symbol", writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("query", query);
            writer.WriteEndObject();
        }, timeout.Token).ConfigureAwait(false);
        return ParseWorkspaceSymbols(result);
    }

    public async Task<IReadOnlyList<DocumentSymbol>> RequestDocumentSymbolsAsync(TextDocument document, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (Capabilities is { SupportsDocumentSymbols: false })
        {
            return [];
        }

        var uri = UriFor(document);
        using var timeout = CreateTimeout(ct);
        var result = await _connection.SendRequestAsync("textDocument/documentSymbol", writer =>
        {
            writer.WriteStartObject();
            WriteTextDocumentIdentifier(writer, uri);
            writer.WriteEndObject();
        }, timeout.Token).ConfigureAwait(false);
        return ParseSymbols(result);
    }

    public async Task<HoverInfo?> RequestHoverAsync(TextDocument document, int offset, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (Capabilities is { SupportsHover: false })
        {
            return null;
        }

        var uri = UriFor(document);
        var position = ToLsp(document.Snapshot.OffsetToPosition(offset, PositionEncoding));
        using var timeout = CreateTimeout(ct);
        var result = await _connection.SendRequestAsync("textDocument/hover", writer =>
        {
            writer.WriteStartObject();
            WriteTextDocumentIdentifier(writer, uri);
            writer.WritePropertyName("position");
            WritePosition(writer, position);
            writer.WriteEndObject();
        }, timeout.Token).ConfigureAwait(false);
        return ParseHover(result);
    }

    /// <summary>
    /// Asks the server for the document's diagnostics (<c>textDocument/diagnostic</c>, LSP 3.17). Null when the session is
    /// closed; a server without pull support answers with no diagnostics and the push notifications stay the source.
    /// </summary>
    public async Task<PulledDiagnostics?> RequestDiagnosticsAsync(
        TextDocument document,
        string? previousResultId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (IsClosed)
        {
            return null;
        }

        if (Capabilities is { SupportsDiagnosticPull: false })
        {
            return PulledDiagnostics.None;
        }

        var uri = UriFor(document);
        using var timeout = CreateTimeout(ct);
        var result = await _connection.SendRequestAsync("textDocument/diagnostic", writer =>
        {
            writer.WriteStartObject();
            WriteTextDocumentIdentifier(writer, uri);
            if (previousResultId is { Length: > 0 })
            {
                writer.WriteString("previousResultId", previousResultId);
            }

            writer.WriteEndObject();
        }, timeout.Token).ConfigureAwait(false);

        return ParsePulledDiagnostics(result);
    }

    public Task<IReadOnlyList<LspLocation>> RequestDefinitionAsync(TextDocument document, int offset, CancellationToken ct = default) =>
        RequestLocationsAsync("textDocument/definition", document, offset, Capabilities is { SupportsDefinition: false }, null, ct);

    /// <summary>
    /// Asks the server for foldable line ranges. The result uses the same shape as the structural heuristic, so the editor
    /// treats both alike; an undeclared capability is an empty result, never an error.
    /// </summary>
    public async Task<IReadOnlyList<FoldingRange>> RequestFoldingRangesAsync(TextDocument document, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (Capabilities is { SupportsFoldingRanges: false })
        {
            return [];
        }

        var uri = UriFor(document);
        using var timeout = CreateTimeout(ct);
        var result = await _connection.SendRequestAsync("textDocument/foldingRange", writer =>
        {
            writer.WriteStartObject();
            WriteTextDocumentIdentifier(writer, uri);
            writer.WriteEndObject();
        }, timeout.Token).ConfigureAwait(false);
        return ParseFoldingRanges(result);
    }

    public Task<IReadOnlyList<LspLocation>> RequestReferencesAsync(
        TextDocument document,
        int offset,
        bool includeDeclaration = true,
        CancellationToken ct = default) =>
        RequestLocationsAsync("textDocument/references", document, offset, Capabilities is { SupportsReferences: false }, includeDeclaration, ct);

    /// <summary>
    /// The code actions the server offers for <paramref name="range"/>: quick fixes for the diagnostics the caller passes
    /// back, refactorings and source actions. An empty result is a real answer (nothing applies here).
    /// </summary>
    public async Task<CodeActionResult> RequestCodeActionsAsync(
        TextDocument document,
        LspRange range,
        IReadOnlyList<LspDiagnostic>? diagnostics = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (Capabilities is { SupportsCodeActions: false })
        {
            return CodeActionResult.Empty;
        }

        var uri = UriFor(document);
        using var timeout = CreateTimeout(ct);
        var result = await _connection.SendRequestAsync("textDocument/codeAction", writer =>
        {
            writer.WriteStartObject();
            WriteTextDocumentIdentifier(writer, uri);
            writer.WritePropertyName("range");
            WriteRange(writer, range);
            writer.WritePropertyName("context");
            writer.WriteStartObject();
            writer.WritePropertyName("diagnostics");
            writer.WriteStartArray();
            if (diagnostics is not null)
            {
                foreach (var diagnostic in diagnostics)
                {
                    WriteDiagnostic(writer, diagnostic);
                }
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }, timeout.Token).ConfigureAwait(false);
        return ParseCodeActions(result);
    }

    /// <summary>
    /// Sends the action back for <c>codeAction/resolve</c>, which is where a server that only sent <c>data</c> produces the
    /// edit. Null when the server does not resolve actions or answered with something that is not an action.
    /// </summary>
    public async Task<LspCodeAction?> ResolveCodeActionAsync(LspCodeAction action, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Capabilities is { SupportsCodeActionResolve: false })
        {
            return null;
        }

        using var timeout = CreateTimeout(ct);
        var result = await _connection.SendRequestAsync("codeAction/resolve", writer => action.Raw.WriteTo(writer), timeout.Token)
            .ConfigureAwait(false);
        return TryParseCodeAction(result, out var resolved, out _) ? resolved : null;
    }

    /// <summary>
    /// Asks the server what a rename at <paramref name="offset"/> would replace, so the editor can refuse an impossible
    /// rename before it opens an input box and can seed the box with the server's own placeholder. Null means "the server
    /// has no answer" (no capability, no session, or a refusal).
    /// </summary>
    public async Task<RenamePreparation?> RequestPrepareRenameAsync(TextDocument document, int offset, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (Capabilities is { SupportsPrepareRename: false })
        {
            return null;
        }

        var uri = UriFor(document);
        var position = ToLsp(document.Snapshot.OffsetToPosition(offset, PositionEncoding));
        using var timeout = CreateTimeout(ct);
        var result = await _connection.SendRequestAsync("textDocument/prepareRename", writer =>
        {
            writer.WriteStartObject();
            WriteTextDocumentIdentifier(writer, uri);
            writer.WritePropertyName("position");
            WritePosition(writer, position);
            writer.WriteEndObject();
        }, timeout.Token).ConfigureAwait(false);
        return ParsePrepareRename(result);
    }

    /// <summary>The edit that renames the symbol at <paramref name="offset"/> to <paramref name="newName"/>; null when the server refuses.</summary>
    public async Task<WorkspaceEdit?> RequestRenameAsync(
        TextDocument document,
        int offset,
        string newName,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);
        if (Capabilities is { SupportsRename: false })
        {
            return null;
        }

        var uri = UriFor(document);
        var position = ToLsp(document.Snapshot.OffsetToPosition(offset, PositionEncoding));
        using var timeout = CreateTimeout(ct);
        var result = await _connection.SendRequestAsync("textDocument/rename", writer =>
        {
            writer.WriteStartObject();
            WriteTextDocumentIdentifier(writer, uri);
            writer.WritePropertyName("position");
            WritePosition(writer, position);
            writer.WriteString("newName", newName);
            writer.WriteEndObject();
        }, timeout.Token).ConfigureAwait(false);
        return ParseWorkspaceEdit(result, out _);
    }

    /// <summary>
    /// Inline hints (parameter names, types) for <paramref name="range"/>. The editor asks per range — the file's whole range
    /// this wave — and draws only the lines it shows.
    /// </summary>
    public async Task<IReadOnlyList<InlayHint>> RequestInlayHintsAsync(
        TextDocument document,
        LspRange range,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (Capabilities is { SupportsInlayHints: false })
        {
            return [];
        }

        var uri = UriFor(document);
        using var timeout = CreateTimeout(ct);
        var result = await _connection.SendRequestAsync("textDocument/inlayHint", writer =>
        {
            writer.WriteStartObject();
            WriteTextDocumentIdentifier(writer, uri);
            writer.WritePropertyName("range");
            WriteRange(writer, range);
            writer.WriteEndObject();
        }, timeout.Token).ConfigureAwait(false);
        return ParseInlayHints(result);
    }

    /// <summary>Sends one hint back for <c>inlayHint/resolve</c>, used only for a hint whose label the server withheld.</summary>
    public async Task<InlayHint?> ResolveInlayHintAsync(InlayHint hint, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(hint);
        if (Capabilities is { SupportsInlayHintResolve: false })
        {
            return null;
        }

        using var timeout = CreateTimeout(ct);
        var result = await _connection.SendRequestAsync("inlayHint/resolve", writer => hint.Raw.WriteTo(writer), timeout.Token)
            .ConfigureAwait(false);
        return ParseInlayHint(result);
    }

    public async Task<SemanticTokensResult> RequestSemanticTokensAsync(TextDocument document, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var capability = Capabilities.SemanticTokens;
        if (capability is null || !capability.Full)
        {
            return SemanticTokensResult.Empty();
        }

        var uri = UriFor(document);
        using var timeout = CreateTimeout(ct);

        if (capability.SupportsDelta && _semanticTokens.TryGetValue(uri, out var cached) && cached.ResultId is not null)
        {
            JsonElement delta;
            try
            {
                delta = await _connection.SendRequestAsync("textDocument/semanticTokens/full/delta", writer =>
                {
                    writer.WriteStartObject();
                    WriteTextDocumentIdentifier(writer, uri);
                    writer.WriteString("previousResultId", cached.ResultId);
                    writer.WriteEndObject();
                }, timeout.Token).ConfigureAwait(false);
            }
            catch (LspProtocolException) when (!IsClosed)
            {
                _semanticTokens.TryRemove(uri, out _);
                return await RequestSemanticTokensFullAsync(uri, capability, ct).ConfigureAwait(false);
            }

            if (delta.ValueKind == JsonValueKind.Object && delta.TryGetProperty("edits", out var editsElement) &&
                editsElement.ValueKind == JsonValueKind.Array)
            {
                var edits = ParseSemanticEdits(editsElement);
                var data = SemanticTokensDecoder.ApplyEdits(cached.Data, edits);
                var resultId = ReadResultId(delta) ?? cached.ResultId;
                _semanticTokens[uri] = new SemanticTokenState(resultId, data);
                return new SemanticTokensResult(resultId, SemanticTokensDecoder.Decode(data, capability.Legend), capability.Legend);
            }

            var fullData = SemanticTokensDecoder.ReadData(delta);
            var fullResultId = ReadResultId(delta);
            _semanticTokens[uri] = new SemanticTokenState(fullResultId, fullData);
            return new SemanticTokensResult(fullResultId, SemanticTokensDecoder.Decode(fullData, capability.Legend), capability.Legend);
        }

        return await RequestSemanticTokensFullAsync(uri, capability, ct).ConfigureAwait(false);
    }

    public async Task ShutdownAsync(CancellationToken ct = default)
    {
        if (IsClosed)
        {
            return;
        }

        try
        {
            using var timeout = CreateTimeout(ct);
            await _connection.SendRequestAsync("shutdown", null, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is LspProtocolException or OperationCanceledException or IOException)
        {
            // The exit notification below and the owner's kill are what actually end the server process.
        }

        try
        {
            await _connection.SendNotificationAsync("exit", null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is LspProtocolException or IOException)
        {
            // The connection is closing; the server's exit is enforced by its owner anyway (idle-exit kill, KillOnParentExit).
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        _lifetime.Cancel();
        _connection.NotificationReceived -= OnNotification;
        _connection.Closed -= OnConnectionClosed;
        await _connection.DisposeAsync().ConfigureAwait(false);
        _lifetime.Dispose();
    }

    private async Task InitializeAsync(CancellationToken ct)
    {
        using var timeout = CreateTimeout(ct);
        var result = await _connection.SendRequestAsync("initialize", WriteInitializeParams, timeout.Token).ConfigureAwait(false);
        Capabilities = LspServerCapabilities.Parse(result, _options.PreferredPositionEncoding);
        PositionEncoding = Capabilities.PositionEncoding;
        await _connection.SendNotificationAsync("initialized", static writer =>
        {
            writer.WriteStartObject();
            writer.WriteEndObject();
        }, timeout.Token).ConfigureAwait(false);

        // typescript-language-server checks plain JavaScript only when told to (checkJs defaults to false), and other
        // servers read their configuration the same way: the client pushes what it owns once the handshake is done.
        if (_options.Settings is { } settings)
        {
            await _connection.SendNotificationAsync("workspace/didChangeConfiguration", writer =>
            {
                writer.WriteStartObject();
                writer.WritePropertyName("settings");
                settings.WriteTo(writer);
                writer.WriteEndObject();
            }, timeout.Token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Roslyn starts with no project: until the client names a solution (<c>solution/open</c>) or projects
    /// (<c>project/open</c>) every <c>.cs</c> file is a "miscellaneous file" without diagnostics, hover or navigation.
    /// </summary>
    public ValueTask OpenSolutionAsync(string solutionUri, CancellationToken ct = default) =>
        _connection.SendNotificationAsync("solution/open", writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("solution", solutionUri);
            writer.WriteEndObject();
        }, ct);

    /// <inheritdoc cref="OpenSolutionAsync"/>
    public ValueTask OpenProjectsAsync(IReadOnlyList<string> projectUris, CancellationToken ct = default) =>
        _connection.SendNotificationAsync("project/open", writer =>
        {
            writer.WriteStartObject();
            writer.WritePropertyName("projects");
            writer.WriteStartArray();
            foreach (var uri in projectUris)
            {
                writer.WriteStringValue(uri);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }, ct);

    private void WriteInitializeParams(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteNumber("processId", Environment.ProcessId);
        writer.WritePropertyName("clientInfo");
        writer.WriteStartObject();
        writer.WriteString("name", _options.ClientName);
        writer.WriteString("version", _options.ClientVersion);
        writer.WriteEndObject();

        if (_options.WorkspacePath is { Length: > 0 } root)
        {
            writer.WriteString("rootUri", LspUri.FromPath(root));
            writer.WriteString("rootPath", System.IO.Path.GetFullPath(root));
        }
        else
        {
            writer.WriteNull("rootUri");
        }

        writer.WritePropertyName("workspaceFolders");
        writer.WriteStartArray();
        foreach (var folder in WorkspaceFolderUris())
        {
            writer.WriteStartObject();
            writer.WriteString("uri", folder);
            writer.WriteString("name", System.IO.Path.GetFileName(folder.TrimEnd('/')) is { Length: > 0 } name ? name : folder);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();

        writer.WritePropertyName("initializationOptions");
        if (_options.InitializationOptions is { } initializationOptions)
        {
            initializationOptions.WriteTo(writer);
        }
        else
        {
            writer.WriteStartObject();
            writer.WriteEndObject();
        }

        writer.WritePropertyName("capabilities");
        WriteClientCapabilities(writer);
        writer.WriteEndObject();
    }

    private static void WriteClientCapabilities(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();

        writer.WritePropertyName("workspace");
        writer.WriteStartObject();
        writer.WriteBoolean("applyEdit", false);
        writer.WritePropertyName("workspaceEdit");
        writer.WriteStartObject();
        writer.WriteBoolean("documentChanges", false);
        writer.WriteEndObject();
        writer.WriteBoolean("configuration", true);
        writer.WriteBoolean("workspaceFolders", true);
        writer.WritePropertyName("didChangeConfiguration");
        writer.WriteStartObject();
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WriteEndObject();
        // The client watches the workspace for a server that asks (client/registerCapability): its own watcher would otherwise
        // be the only thing telling it that a project file or a restored package changed on disk.
        writer.WritePropertyName("didChangeWatchedFiles");
        writer.WriteStartObject();
        writer.WriteBoolean("dynamicRegistration", true);
        writer.WriteBoolean("relativePatternSupport", true);
        writer.WriteEndObject();
        writer.WritePropertyName("symbol");
        writer.WriteStartObject();
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WriteEndObject();
        // Roslyn only sends workspace/diagnostic/refresh ("analysis finished, ask again") when the client declares this;
        // without it the first pull can be dropped as "before project load" and never repeated.
        writer.WritePropertyName("diagnostics");
        writer.WriteStartObject();
        writer.WriteBoolean("refreshSupport", true);
        writer.WriteEndObject();
        // Likewise for semantic tokens: the refresh notification is a documented request trigger, so the client must
        // declare it can handle one instead of telling well-behaved servers never to send it.
        writer.WritePropertyName("semanticTokens");
        writer.WriteStartObject();
        writer.WriteBoolean("refreshSupport", true);
        writer.WriteEndObject();
        writer.WritePropertyName("inlayHint");
        writer.WriteStartObject();
        writer.WriteBoolean("refreshSupport", true);
        writer.WriteEndObject();
        writer.WritePropertyName("codeAction");
        writer.WriteStartObject();
        writer.WriteBoolean("refreshSupport", true);
        writer.WriteEndObject();
        writer.WriteEndObject();

        writer.WritePropertyName("textDocument");
        writer.WriteStartObject();

        writer.WritePropertyName("synchronization");
        writer.WriteStartObject();
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WriteBoolean("willSave", false);
        writer.WriteBoolean("willSaveWaitUntil", false);
        writer.WriteBoolean("didSave", true);
        writer.WriteEndObject();

        writer.WritePropertyName("completion");
        writer.WriteStartObject();
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WritePropertyName("completionItem");
        writer.WriteStartObject();
        writer.WriteBoolean("snippetSupport", false);
        writer.WriteBoolean("commitCharactersSupport", false);
        writer.WritePropertyName("documentationFormat");
        writer.WriteStartArray();
        writer.WriteStringValue("markdown");
        writer.WriteStringValue("plaintext");
        writer.WriteEndArray();
        writer.WriteBoolean("deprecatedSupport", false);
        writer.WriteBoolean("preselectSupport", false);
        // A server that holds back an auto-import's edit until resolve only does so when told which properties may arrive late.
        writer.WritePropertyName("resolveSupport");
        writer.WriteStartObject();
        writer.WritePropertyName("properties");
        writer.WriteStartArray();
        writer.WriteStringValue("additionalTextEdits");
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteBoolean("contextSupport", true);
        writer.WriteEndObject();

        writer.WritePropertyName("hover");
        writer.WriteStartObject();
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WritePropertyName("contentFormat");
        writer.WriteStartArray();
        writer.WriteStringValue("markdown");
        writer.WriteStringValue("plaintext");
        writer.WriteEndArray();
        writer.WriteEndObject();

        writer.WritePropertyName("documentSymbol");
        writer.WriteStartObject();
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WriteBoolean("hierarchicalDocumentSymbolSupport", true);
        writer.WritePropertyName("symbolKind");
        writer.WriteStartObject();
        writer.WritePropertyName("valueSet");
        writer.WriteStartArray();
        for (var kind = 1; kind <= 26; kind++)
        {
            writer.WriteNumberValue(kind);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndObject();

        writer.WritePropertyName("definition");
        writer.WriteStartObject();
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WriteBoolean("linkSupport", false);
        writer.WriteEndObject();

        writer.WritePropertyName("references");
        writer.WriteStartObject();
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WriteEndObject();

        // `codeActionLiteralSupport` is what makes a server answer with CodeAction literals instead of bare Commands, and
        // `resolveSupport.properties: [edit]` says a resolved action may be the first thing that carries its edit. `data`
        // travels back untouched, which is the only correlation a server has between the two calls.
        writer.WritePropertyName("codeAction");
        writer.WriteStartObject();
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WriteBoolean("isPreferredSupport", true);
        writer.WriteBoolean("dataSupport", true);
        writer.WritePropertyName("codeActionLiteralSupport");
        writer.WriteStartObject();
        writer.WritePropertyName("codeActionKind");
        writer.WriteStartObject();
        writer.WritePropertyName("valueSet");
        writer.WriteStartArray();
        writer.WriteStringValue(string.Empty);
        writer.WriteStringValue("quickfix");
        writer.WriteStringValue("refactor");
        writer.WriteStringValue("refactor.extract");
        writer.WriteStringValue("refactor.inline");
        writer.WriteStringValue("refactor.rewrite");
        writer.WriteStringValue("source");
        writer.WriteStringValue("source.fixAll");
        writer.WriteStringValue("source.organizeImports");
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WritePropertyName("resolveSupport");
        writer.WriteStartObject();
        writer.WritePropertyName("properties");
        writer.WriteStartArray();
        writer.WriteStringValue("edit");
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndObject();

        writer.WritePropertyName("rename");
        writer.WriteStartObject();
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WriteBoolean("prepareSupport", true);
        writer.WriteEndObject();

        writer.WritePropertyName("signatureHelp");
        writer.WriteStartObject();
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WritePropertyName("signatureInformation");
        writer.WriteStartObject();
        writer.WritePropertyName("documentationFormat");
        writer.WriteStartArray();
        writer.WriteStringValue("markdown");
        writer.WriteStringValue("plaintext");
        writer.WriteEndArray();
        writer.WritePropertyName("parameterInformation");
        writer.WriteStartObject();
        writer.WriteBoolean("labelOffsetSupport", true);
        writer.WriteEndObject();
        writer.WriteBoolean("activeParameterSupport", true);
        writer.WriteEndObject();
        writer.WriteBoolean("contextSupport", true);
        writer.WriteEndObject();

        writer.WritePropertyName("documentHighlight");
        writer.WriteStartObject();
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WriteEndObject();

        writer.WritePropertyName("formatting");
        writer.WriteStartObject();
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WriteEndObject();

        writer.WritePropertyName("rangeFormatting");
        writer.WriteStartObject();
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WriteEndObject();

        // No `textEdits` support in the resolve properties: a hint is drawn text here, accepting one is not offered.
        writer.WritePropertyName("inlayHint");
        writer.WriteStartObject();
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WritePropertyName("resolveSupport");
        writer.WriteStartObject();
        writer.WritePropertyName("properties");
        writer.WriteStartArray();
        writer.WriteStringValue("tooltip");
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndObject();

        // Pull diagnostics (LSP 3.17): Roslyn only reports diagnostics when the client can ask for them, and hides its
        // diagnosticProvider capability otherwise — which is why C# had no squiggles at all.
        writer.WritePropertyName("diagnostic");
        writer.WriteStartObject();
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WriteBoolean("relatedDocumentSupport", false);
        writer.WriteEndObject();

        writer.WritePropertyName("publishDiagnostics");
        writer.WriteStartObject();
        writer.WriteBoolean("versionSupport", true);
        writer.WriteBoolean("relatedInformation", true);
        writer.WritePropertyName("tagSupport");
        writer.WriteStartObject();
        writer.WritePropertyName("valueSet");
        writer.WriteStartArray();
        writer.WriteNumberValue(1);
        writer.WriteNumberValue(2);
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndObject();

        writer.WritePropertyName("semanticTokens");
        writer.WriteStartObject();
        writer.WriteBoolean("dynamicRegistration", false);
        writer.WritePropertyName("requests");
        writer.WriteStartObject();
        writer.WritePropertyName("full");
        writer.WriteStartObject();
        writer.WriteBoolean("delta", true);
        writer.WriteEndObject();
        writer.WriteBoolean("range", false);
        writer.WriteEndObject();
        writer.WritePropertyName("tokenTypes");
        writer.WriteStartArray();
        foreach (var tokenType in s_semanticTokenTypes)
        {
            writer.WriteStringValue(tokenType);
        }

        writer.WriteEndArray();
        writer.WritePropertyName("tokenModifiers");
        writer.WriteStartArray();
        foreach (var modifier in s_semanticTokenModifiers)
        {
            writer.WriteStringValue(modifier);
        }

        writer.WriteEndArray();
        writer.WritePropertyName("formats");
        writer.WriteStartArray();
        writer.WriteStringValue("relative");
        writer.WriteEndArray();
        writer.WriteBoolean("overlappingTokenSupport", false);
        writer.WriteBoolean("multilineTokenSupport", false);
        writer.WriteEndObject();

        writer.WriteEndObject();

        writer.WritePropertyName("window");
        writer.WriteStartObject();
        // Roslyn creates a work-done token before it starts loading a project and waits for the answer; advertising no
        // progress support made project loading never begin, so C# had no diagnostics, hover or navigation.
        writer.WriteBoolean("workDoneProgress", true);
        writer.WritePropertyName("showDocument");
        writer.WriteStartObject();
        writer.WriteBoolean("support", false);
        writer.WriteEndObject();
        writer.WriteEndObject();

        writer.WritePropertyName("general");
        writer.WriteStartObject();
        writer.WritePropertyName("positionEncodings");
        writer.WriteStartArray();
        writer.WriteStringValue("utf-16");
        writer.WriteEndArray();
        writer.WriteEndObject();

        writer.WriteEndObject();
    }

    private IReadOnlyList<string> WorkspaceFolderUris()
    {
        var folders = new List<string>(_options.WorkspaceFolders.Count + 1);
        foreach (var folder in _options.WorkspaceFolders)
        {
            if (!string.IsNullOrWhiteSpace(folder))
            {
                folders.Add(LspUri.FromPath(folder));
            }
        }

        if (folders.Count == 0 && _options.WorkspacePath is { Length: > 0 } root)
        {
            folders.Add(LspUri.FromPath(root));
        }

        return folders;
    }

    private ValueTask<JsonRpcReply> HandleServerRequestAsync(string method, JsonElement parameters, CancellationToken ct) =>
        ValueTask.FromResult(method switch
        {
            "workspace/configuration" => ConfigurationReply(parameters),
            "workspace/workspaceFolders" => WorkspaceFoldersReply(),
            "workspace/applyEdit" => JsonRpcReply.Unsupported("workspace/applyEdit is not supported by this client"),
            "client/registerCapability" => RegisterCapability(parameters),
            "client/unregisterCapability" => UnregisterCapability(parameters),
            "window/workDoneProgress/create" or "window/showMessageRequest" => JsonRpcReply.Null,
            "workspace/semanticTokens/refresh" or "workspace/inlayHint/refresh" or "workspace/codeAction/refresh" or "workspace/codeLens/refresh" or "workspace/diagnostic/refresh" =>
                RefreshReply(method),
            _ => JsonRpcReply.Unsupported($"Unsupported server request '{method}'"),
        });

    /// <summary>One answer per requested item: the settings value at the item's dotted <c>section</c>, or null.</summary>
    private JsonRpcReply ConfigurationReply(JsonElement parameters)
    {
        var sections = new List<string?>();
        if (parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty("items", out var items) &&
            items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                sections.Add(item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("section", out var section) &&
                    section.ValueKind == JsonValueKind.String
                    ? section.GetString()
                    : null);
            }
        }

        var settings = _options.Settings;
        return new JsonRpcReply(writer =>
        {
            writer.WriteStartArray();
            foreach (var section in sections)
            {
                var value = SettingAt(settings, section);
                if (value is null)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    value.WriteTo(writer);
                }
            }

            writer.WriteEndArray();
        });
    }

    private static JsonNode? SettingAt(JsonNode? settings, string? section)
    {
        if (settings is null)
        {
            return null;
        }

        if (string.IsNullOrEmpty(section))
        {
            return settings;
        }

        // Servers name sections both ways: a nested object ("python" → "analysis") or one flat key ("python.analysis").
        if (settings is JsonObject flat && flat.TryGetPropertyValue(section, out var exact))
        {
            return exact;
        }

        var node = settings;
        foreach (var part in section.Split('.'))
        {
            if (node is not JsonObject obj || !obj.TryGetPropertyValue(part, out node))
            {
                return null;
            }
        }

        return node;
    }

    private JsonRpcReply WorkspaceFoldersReply()
    {
        var folders = WorkspaceFolderUris();
        return new JsonRpcReply(writer =>
        {
            writer.WriteStartArray();
            foreach (var folder in folders)
            {
                writer.WriteStartObject();
                writer.WriteString("uri", folder);
                writer.WriteString("name", System.IO.Path.GetFileName(folder.TrimEnd('/')));
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        });
    }

    /// <summary>Only file watching is acted on; every other dynamic registration is accepted and has no effect, as before.</summary>
    private JsonRpcReply RegisterCapability(JsonElement parameters)
    {
        if (_options.WatchersRegistered is { } registered && parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty("registrations", out var registrations) && registrations.ValueKind == JsonValueKind.Array)
        {
            foreach (var registration in registrations.EnumerateArray())
            {
                if (registration.ValueKind != JsonValueKind.Object ||
                    !registration.TryGetProperty("method", out var method) || method.GetString() != "workspace/didChangeWatchedFiles" ||
                    !registration.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                    !registration.TryGetProperty("registerOptions", out var options) || options.ValueKind != JsonValueKind.Object ||
                    !options.TryGetProperty("watchers", out var watchers) || watchers.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var globs = new List<WatchedGlob>(watchers.GetArrayLength());
                foreach (var watcher in watchers.EnumerateArray())
                {
                    if (watcher.ValueKind == JsonValueKind.Object && watcher.TryGetProperty("globPattern", out var pattern) &&
                        ReadGlob(pattern) is { Length: > 0 } glob)
                    {
                        globs.Add(new WatchedGlob(glob, ReadInt(watcher, "kind") ?? 7));
                    }
                }

                registered(id.GetString() ?? string.Empty, globs);
            }
        }

        return JsonRpcReply.Null;
    }

    /// <summary>
    /// A watcher's glob: a plain string, or a relative pattern (<c>baseUri</c> as a URI or a workspace folder, plus a pattern)
    /// which becomes the absolute glob it means — Roslyn registers its watchers this way.
    /// </summary>
    private static string? ReadGlob(JsonElement pattern)
    {
        if (pattern.ValueKind == JsonValueKind.String)
        {
            return pattern.GetString();
        }

        if (pattern.ValueKind != JsonValueKind.Object || !pattern.TryGetProperty("pattern", out var relative) ||
            relative.ValueKind != JsonValueKind.String || !pattern.TryGetProperty("baseUri", out var baseUri))
        {
            return null;
        }

        var uri = baseUri.ValueKind == JsonValueKind.String
            ? baseUri.GetString()
            : baseUri.ValueKind == JsonValueKind.Object && baseUri.TryGetProperty("uri", out var folder) && folder.ValueKind == JsonValueKind.String
                ? folder.GetString()
                : null;
        return LspUri.ToPath(uri) is { Length: > 0 } basePath
            ? basePath.Replace('\\', '/').TrimEnd('/') + "/" + relative.GetString()!.TrimStart('/')
            : null;
    }

    private JsonRpcReply UnregisterCapability(JsonElement parameters)
    {
        if (_options.WatchersUnregistered is { } unregistered && parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty("unregisterations", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                {
                    unregistered(id.GetString() ?? string.Empty);
                }
            }
        }

        return JsonRpcReply.Null;
    }

    /// <summary>Tells the server which files it asked about changed on disk.</summary>
    public ValueTask DidChangeWatchedFilesAsync(IReadOnlyList<WatchedFileChange> changes, CancellationToken ct = default) =>
        _connection.SendNotificationAsync("workspace/didChangeWatchedFiles", writer =>
        {
            writer.WriteStartObject();
            writer.WritePropertyName("changes");
            writer.WriteStartArray();
            foreach (var change in changes)
            {
                writer.WriteStartObject();
                writer.WriteString("uri", change.Uri);
                writer.WriteNumber("type", change.Type);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }, ct);

    private JsonRpcReply RefreshReply(string method)
    {
        RefreshRequested?.Invoke(method);
        return JsonRpcReply.Null;
    }

    private void OnConnectionClosed(Exception? reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        // No work is running on a closed connection; a stale token must not keep IsBusy true for readers of a dead client.
        bool wasBusy;
        lock (progressGate)
        {
            wasBusy = activeProgressTokens.Count > 0;
            activeProgressTokens.Clear();
        }

        if (wasBusy)
        {
            BusyChanged?.Invoke(false);
        }

        Closed?.Invoke(this, new LspClientClosedEventArgs(reason));
    }

    private void OnNotification(string method, JsonElement message)
    {
        if (!message.TryGetProperty("params", out var parameters))
        {
            return;
        }

        switch (method)
        {
            case "textDocument/publishDiagnostics":
                PublishDiagnostics(parameters);
                break;
            case "window/logMessage":
                if (parameters.TryGetProperty("message", out var logText) && logText.ValueKind == JsonValueKind.String)
                {
                    var text = logText.GetString() ?? string.Empty;
                    _options.LogMessage?.Invoke(text);
                    LogMessage?.Invoke(text);
                }

                break;
            case "$/progress":
                OnProgress(parameters);
                break;
        }
    }

    /// <summary>
    /// Tracks open work-done tokens by token id, so overlapping server work reports one busy window: a repeated
    /// <c>begin</c> for the same token does not stack, and an <c>end</c> without a matching <c>begin</c> is ignored. A token
    /// the server begins and never ends keeps the client busy for the rest of the connection; closing the connection clears
    /// the set.
    /// </summary>
    private void OnProgress(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String)
        {
            return;
        }

        var token = parameters.TryGetProperty("token", out var tokenElement)
            ? tokenElement.ValueKind switch
            {
                JsonValueKind.String => tokenElement.GetString() ?? string.Empty,
                JsonValueKind.Number => tokenElement.GetRawText(),
                _ => string.Empty,
            }
            : string.Empty;

        bool wasBusy;
        bool busy;
        lock (progressGate)
        {
            wasBusy = activeProgressTokens.Count > 0;
            switch (kind.GetString())
            {
                case "begin":
                    activeProgressTokens.Add(token);
                    break;
                case "end":
                    activeProgressTokens.Remove(token);
                    progressCompleted = true;
                    break;
                default:
                    return;
            }

            busy = activeProgressTokens.Count > 0;
        }

        if (wasBusy != busy)
        {
            BusyChanged?.Invoke(busy);
        }
    }

    private void PublishDiagnostics(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty("uri", out var uriElement) ||
            uriElement.ValueKind != JsonValueKind.String)
        {
            return;
        }

        var uri = uriElement.GetString() ?? string.Empty;
        int? version = parameters.TryGetProperty("version", out var versionElement) && versionElement.ValueKind == JsonValueKind.Number
            ? versionElement.GetInt32()
            : null;

        var diagnostics = parameters.TryGetProperty("diagnostics", out var diagnosticsElement) &&
            diagnosticsElement.ValueKind == JsonValueKind.Array
            ? ParseDiagnostics(diagnosticsElement)
            : [];

        Diagnostics.Update(uri, version, diagnostics);
    }

    private static IReadOnlyList<LspDiagnostic> ParseDiagnostics(JsonElement array)
    {
        var result = new List<LspDiagnostic>(array.GetArrayLength());
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("message", out var messageElement))
            {
                continue;
            }

            var range = item.TryGetProperty("range", out var rangeElement) ? ParseRange(rangeElement) : default;
            var severity = item.TryGetProperty("severity", out var severityElement) && severityElement.ValueKind == JsonValueKind.Number
                ? (DiagnosticSeverity)severityElement.GetInt32()
                : DiagnosticSeverity.Error;

            string? code = null;
            if (item.TryGetProperty("code", out var codeElement))
            {
                code = codeElement.ValueKind switch
                {
                    JsonValueKind.String => codeElement.GetString(),
                    JsonValueKind.Number => codeElement.GetRawText(),
                    _ => null,
                };
            }

            var source = item.TryGetProperty("source", out var sourceElement) && sourceElement.ValueKind == JsonValueKind.String
                ? sourceElement.GetString()
                : null;

            IReadOnlyList<LspDiagnosticRelatedInformation>? related = null;
            if (item.TryGetProperty("relatedInformation", out var relatedElement) && relatedElement.ValueKind == JsonValueKind.Array)
            {
                var list = new List<LspDiagnosticRelatedInformation>(relatedElement.GetArrayLength());
                foreach (var relatedItem in relatedElement.EnumerateArray())
                {
                    if (relatedItem.ValueKind == JsonValueKind.Object &&
                        relatedItem.TryGetProperty("location", out var locationElement) &&
                        relatedItem.TryGetProperty("message", out var relatedMessage))
                    {
                        list.Add(new LspDiagnosticRelatedInformation(ParseLocation(locationElement), relatedMessage.GetString() ?? string.Empty));
                    }
                }

                related = list;
            }

            IReadOnlyList<string>? tags = null;
            if (item.TryGetProperty("tags", out var tagsElement) && tagsElement.ValueKind == JsonValueKind.Array)
            {
                var list = new List<string>(tagsElement.GetArrayLength());
                foreach (var tag in tagsElement.EnumerateArray())
                {
                    if (tag.ValueKind == JsonValueKind.Number)
                    {
                        list.Add(tag.GetInt32() == 1 ? "unnecessary" : "deprecated");
                    }
                }

                tags = list;
            }

            result.Add(new LspDiagnostic(range, severity, code, source, messageElement.GetString() ?? string.Empty, related, tags));
        }

        return result;
    }

    private CompletionResult ParseCompletion(JsonElement result)
    {
        var itemsElement = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("items", out var nested) ? nested : result;
        if (itemsElement.ValueKind != JsonValueKind.Array)
        {
            return new CompletionResult([], IsIncomplete: false);
        }

        var isIncomplete = result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("isIncomplete", out var incomplete) &&
            incomplete.ValueKind == JsonValueKind.True;

        var limit = Math.Max(1, _options.MaxCompletionItems);
        // Items with defaults that change edit/format/data cannot be applied safely without the advertised itemDefaults capability;
        // an empty object `{}` or non-editing defaults (like commitCharacters) are harmless and allowed through.
        if (result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("itemDefaults", out var itemDefaults) && HasUnsupportedItemDefaults(itemDefaults))
        {
            return new CompletionResult([], isIncomplete, itemsElement.GetArrayLength());
        }

        var items = new List<CompletionItem>(Math.Min(itemsElement.GetArrayLength(), limit));
        var malformed = 0;
        foreach (var item in itemsElement.EnumerateArray())
        {
            if (items.Count >= limit)
            {
                break;
            }

            if (TryParseCompletionItem(item) is { } parsed)
            {
                items.Add(parsed);
            }
            else
            {
                malformed++;
            }
        }

        return new CompletionResult(items, isIncomplete, malformed);
    }

    /// <summary>One completion item, or null when the server sent an invalid label, kind, documentation or edit.</summary>
    private CompletionItem? TryParseCompletionItem(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("label", out var label) || label.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var kind = CompletionItemKind.Text;
        if (item.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind != JsonValueKind.Null)
        {
            if (kindElement.ValueKind != JsonValueKind.Number || !kindElement.TryGetInt32(out var kindValue) || kindValue is < 1 or > 25)
            {
                return null;
            }

            kind = (CompletionItemKind)kindValue;
        }

        var detail = item.TryGetProperty("detail", out var detailElement) && detailElement.ValueKind == JsonValueKind.String
            ? detailElement.GetString()
            : null;

        string? documentation = null;
        if (item.TryGetProperty("documentation", out var documentationElement) && documentationElement.ValueKind != JsonValueKind.Null)
        {
            if (documentationElement.ValueKind == JsonValueKind.String)
            {
                documentation = documentationElement.GetString();
            }
            else if (documentationElement.ValueKind == JsonValueKind.Object &&
                documentationElement.TryGetProperty("value", out var documentationValue) && documentationValue.ValueKind == JsonValueKind.String)
            {
                documentation = documentationValue.GetString();
            }
            else
            {
                return null;
            }
        }

        var insertText = item.TryGetProperty("insertText", out var insertElement) && insertElement.ValueKind == JsonValueKind.String
            ? insertElement.GetString()
            : null;

        // A malformed edit must never become a 0:0 replacement; the item is excluded and counted.
        if (!TryReadCompletionEdits(item, out var textEdit, out var additionalEdits, out var insertFormat))
        {
            return null;
        }

        var sortText = item.TryGetProperty("sortText", out var sortElement) && sortElement.ValueKind == JsonValueKind.String
            ? sortElement.GetString()
            : null;

        var filterText = item.TryGetProperty("filterText", out var filterElement) && filterElement.ValueKind == JsonValueKind.String
            ? filterElement.GetString()
            : null;

        // Only a server that resolves items gets its `data` kept: it is the one thing resolve needs back. The element lives in
        // the response's own (already cloned, retained) document, so keeping it copies nothing.
        JsonElement? data = Capabilities is { SupportsCompletionResolve: true } &&
            item.TryGetProperty("data", out var dataElement) && dataElement.ValueKind != JsonValueKind.Null
            ? dataElement
            : null;

        return new CompletionItem(label.GetString() ?? string.Empty, kind, detail, documentation, insertText, textEdit, sortText, insertFormat, additionalEdits, filterText, data);
    }

    private static bool TryReadCompletionEdits(
        JsonElement item,
        out LspTextEdit? textEdit,
        out IReadOnlyList<LspTextEdit>? additionalEdits,
        out InsertTextFormat format)
    {
        textEdit = null;
        additionalEdits = null;
        format = InsertTextFormat.PlainText;

        if (item.TryGetProperty("insertTextFormat", out var formatElement) && formatElement.ValueKind != JsonValueKind.Null)
        {
            if (formatElement.ValueKind != JsonValueKind.Number || !formatElement.TryGetInt32(out var formatValue) || formatValue is not (1 or 2))
            {
                return false;
            }

            format = (InsertTextFormat)formatValue;
        }

        if (item.TryGetProperty("textEdit", out var textEditElement) && textEditElement.ValueKind != JsonValueKind.Null)
        {
            textEdit = ParseTextEditStrict(textEditElement);
            if (textEdit is null)
            {
                return false;
            }
        }

        if (item.TryGetProperty("additionalTextEdits", out var additionalElement) && additionalElement.ValueKind != JsonValueKind.Null)
        {
            if (additionalElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var list = new List<LspTextEdit>(additionalElement.GetArrayLength());
            foreach (var editElement in additionalElement.EnumerateArray())
            {
                var edit = ParseTextEditStrict(editElement);
                if (edit is null)
                {
                    return false;
                }

                list.Add(edit);
            }

            additionalEdits = list.Count == 0 ? null : list;
        }

        return true;
    }

    private static LspTextEdit? ParseTextEditStrict(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("newText", out var newText) || newText.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        // InsertReplaceEdit is not accepted: the client does not advertise insertReplaceSupport.
        if (!element.TryGetProperty("range", out var rangeElement))
        {
            return null;
        }

        return TryParseRangeStrict(rangeElement, out var range) ? new LspTextEdit(range, newText.GetString() ?? string.Empty) : null;
    }

    private static bool TryParseRangeStrict(JsonElement element, out LspRange range)
    {
        range = default;
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("start", out var startElement) || !TryParsePositionStrict(startElement, out var start) ||
            !element.TryGetProperty("end", out var endElement) || !TryParsePositionStrict(endElement, out var end) ||
            end.Line < start.Line || (end.Line == start.Line && end.Character < start.Character))
        {
            return false;
        }

        range = new LspRange(start, end);
        return true;
    }

    private static bool TryParsePositionStrict(JsonElement element, out LspPosition position)
    {
        position = default;
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("line", out var line) || line.ValueKind != JsonValueKind.Number ||
            !line.TryGetInt32(out var lineValue) || lineValue < 0 ||
            !element.TryGetProperty("character", out var character) || character.ValueKind != JsonValueKind.Number ||
            !character.TryGetInt32(out var characterValue) || characterValue < 0)
        {
            return false;
        }

        position = new LspPosition(lineValue, characterValue);
        return true;
    }

    private static void WriteDiagnostic(Utf8JsonWriter writer, LspDiagnostic diagnostic)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("range");
        WriteRange(writer, diagnostic.Range);
        writer.WriteNumber("severity", (int)diagnostic.Severity);
        if (diagnostic.Code is { Length: > 0 } code)
        {
            writer.WriteString("code", code);
        }

        if (diagnostic.Source is { Length: > 0 } source)
        {
            writer.WriteString("source", source);
        }

        writer.WriteString("message", diagnostic.Message);
        writer.WriteEndObject();
    }

    /// <summary>
    /// Reads a <c>textDocument/codeAction</c> answer. An entry is offered when it carries an edit the client can apply;
    /// an entry that only carries a <c>Command</c> is counted as unsupported because this client advertises no
    /// <c>workspace/executeCommand</c>, and an entry with an unusable shape is counted so the editor can say how many were
    /// ignored instead of pretending the list is complete.
    /// </summary>
    private static CodeActionResult ParseCodeActions(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Array)
        {
            return CodeActionResult.Empty;
        }

        var items = new List<LspCodeAction>(result.GetArrayLength());
        var malformed = 0;
        var unsupported = 0;
        foreach (var entry in result.EnumerateArray())
        {
            if (TryParseCodeAction(entry, out var action, out var needsCommand))
            {
                items.Add(action!);
            }
            else if (needsCommand)
            {
                unsupported++;
            }
            else
            {
                malformed++;
            }
        }

        items.Sort(static (left, right) =>
        {
            if (left.IsPreferred != right.IsPreferred)
            {
                return left.IsPreferred ? -1 : 1;
            }

            var byKind = string.CompareOrdinal(left.Kind ?? string.Empty, right.Kind ?? string.Empty);
            return byKind != 0 ? byKind : string.CompareOrdinal(left.Title, right.Title);
        });
        return new CodeActionResult(items, malformed, unsupported);
    }

    /// <summary>
    /// One code action entry. False with <paramref name="needsCommand"/> means the entry was well-formed but is a bare
    /// <c>Command</c>; false without it means the entry is unusable.
    /// </summary>
    private static bool TryParseCodeAction(JsonElement entry, out LspCodeAction? action, out bool needsCommand)
    {
        action = null;
        needsCommand = false;
        if (entry.ValueKind != JsonValueKind.Object ||
            !entry.TryGetProperty("title", out var title) || title.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var hasCommand = entry.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.Object;
        WorkspaceEdit? edit = null;
        if (entry.TryGetProperty("edit", out var editElement) && editElement.ValueKind != JsonValueKind.Null)
        {
            edit = ParseWorkspaceEdit(editElement, out _);
            if (edit is null)
            {
                return false;
            }

            if (edit.FileCount == 0)
            {
                edit = null;
            }
        }

        // Without `data` and without an edit there is nothing to resolve either: the server answered an empty action.
        var hasData = entry.TryGetProperty("data", out var dataElement) && dataElement.ValueKind != JsonValueKind.Null;
        if (edit is null && !hasData)
        {
            needsCommand = hasCommand;
            return false;
        }

        var kind = entry.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind == JsonValueKind.String
            ? kindElement.GetString()
            : null;
        var isPreferred = entry.TryGetProperty("isPreferred", out var preferredElement) && preferredElement.ValueKind == JsonValueKind.True;
        var disabled = entry.TryGetProperty("disabled", out var disabledElement) && disabledElement.ValueKind == JsonValueKind.Object;
        var disabledReason = disabled && disabledElement.TryGetProperty("reason", out var reasonElement) &&
            reasonElement.ValueKind == JsonValueKind.String
            ? reasonElement.GetString()
            : null;

        action = new LspCodeAction(
            title.GetString() ?? string.Empty,
            kind,
            isPreferred,
            disabled,
            disabledReason,
            edit,
            hasCommand,
            entry.Clone());
        return true;
    }

    /// <summary>
    /// Reads a workspace edit from either wire form: the <c>changes</c> map of uri → edits and the 3.16
    /// <c>documentChanges</c> array of text document edits. File resource operations and edits with an unusable range are
    /// dropped into <paramref name="dropped"/>; null means the whole edit has neither form.
    /// </summary>
    private static WorkspaceEdit? ParseWorkspaceEdit(JsonElement element, out int dropped)
    {
        dropped = 0;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var hasShape = false;
        var byUri = new Dictionary<string, List<LspTextEdit>>(StringComparer.Ordinal);
        var order = new List<string>();

        void AddEdits(string uri, List<LspTextEdit> edits)
        {
            if (!byUri.TryGetValue(uri, out var list))
            {
                list = [];
                byUri[uri] = list;
                order.Add(uri);
            }

            list.AddRange(edits);
        }

        // LSP semantics: documentChanges wins when present — reading both shapes would apply the same file twice (the
        // second pass against already-modified text). Entries for one URI are merged into a single file edit so the
        // applier's overlap check spans them and the disk path reads the file once.
        if (element.TryGetProperty("documentChanges", out var documentChanges) && documentChanges.ValueKind == JsonValueKind.Array)
        {
            hasShape = true;
            foreach (var change in documentChanges.EnumerateArray())
            {
                // `create`/`rename`/`delete` carry a `kind`; this client advertises no support for them.
                if (change.ValueKind != JsonValueKind.Object ||
                    (change.TryGetProperty("kind", out var changeKind) && changeKind.ValueKind == JsonValueKind.String) ||
                    !change.TryGetProperty("textDocument", out var textDocument) || textDocument.ValueKind != JsonValueKind.Object ||
                    !textDocument.TryGetProperty("uri", out var uriElement) || uriElement.ValueKind != JsonValueKind.String ||
                    !change.TryGetProperty("edits", out var editArray))
                {
                    dropped++;
                    continue;
                }

                if (ParseTextEdits(editArray) is not { Count: > 0 } changeEdits)
                {
                    dropped++;
                    continue;
                }

                AddEdits(uriElement.GetString() ?? string.Empty, changeEdits);
            }
        }
        else if (element.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Object)
        {
            hasShape = true;
            foreach (var file in changes.EnumerateObject())
            {
                if (ParseTextEdits(file.Value) is not { Count: > 0 } edits)
                {
                    dropped++;
                    continue;
                }

                AddEdits(file.Name, edits);
            }
        }

        var files = new List<LspFileEdit>(order.Count);
        foreach (var uri in order)
        {
            files.Add(new LspFileEdit(uri, byUri[uri]));
        }

        return hasShape ? new WorkspaceEdit(files, dropped) : null;
    }

    private static List<LspTextEdit>? ParseTextEdits(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var edits = new List<LspTextEdit>(array.GetArrayLength());
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("newText", out var newText) || newText.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("range", out var rangeElement) || !TryParseRangeStrict(rangeElement, out var range))
            {
                return null;
            }

            edits.Add(new LspTextEdit(range, newText.GetString() ?? string.Empty));
        }

        return edits;
    }

    private static RenamePreparation? ParsePrepareRename(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Null || result.ValueKind == JsonValueKind.Undefined)
        {
            return null;
        }

        if (result.ValueKind == JsonValueKind.Array)
        {
            return TryParseLegacyRange(result, out var legacy) ? new RenamePreparation(legacy) : null;
        }

        if (result.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (result.TryGetProperty("defaultBehavior", out var defaultBehavior) && defaultBehavior.ValueKind == JsonValueKind.True)
        {
            return RenamePreparation.Anywhere;
        }

        if (!result.TryGetProperty("range", out var rangeElement) || !TryParseRangeStrict(rangeElement, out var range))
        {
            return null;
        }

        var placeholder = result.TryGetProperty("placeholder", out var placeholderElement) &&
            placeholderElement.ValueKind == JsonValueKind.String
            ? placeholderElement.GetString()
            : null;
        return new RenamePreparation(range, placeholder);
    }

    /// <summary>The pre-3.12 range shape of <c>prepareRename</c>: four numbers in one array.</summary>
    private static bool TryParseLegacyRange(JsonElement array, out LspRange range)
    {
        range = default;
        if (array.GetArrayLength() != 4)
        {
            return false;
        }

        var values = new int[4];
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out values[index]) || values[index] < 0)
            {
                return false;
            }

            index++;
        }

        if (values[2] < values[0] || (values[2] == values[0] && values[3] < values[1]))
        {
            return false;
        }

        range = new LspRange(new LspPosition(values[0], values[1]), new LspPosition(values[2], values[3]));
        return true;
    }

    private static IReadOnlyList<InlayHint> ParseInlayHints(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var hints = new List<InlayHint>(result.GetArrayLength());
        foreach (var item in result.EnumerateArray())
        {
            if (ParseInlayHint(item) is { } hint)
            {
                hints.Add(hint);
            }
        }

        hints.Sort(static (left, right) => left.Position.Line != right.Position.Line
            ? left.Position.Line.CompareTo(right.Position.Line)
            : left.Position.Character.CompareTo(right.Position.Character));
        return hints;
    }

    private static InlayHint? ParseInlayHint(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("position", out var positionElement) || !TryParsePositionStrict(positionElement, out var position))
        {
            return null;
        }

        // A label is either one string or InlayHintLabelPart[]; an empty label is kept because `inlayHint/resolve` may be
        // where the server fills it in, which is exactly the case the caller has to resolve.
        var label = string.Empty;
        List<InlayHintLabelPart>? parts = null;
        if (item.TryGetProperty("label", out var labelElement))
        {
            if (labelElement.ValueKind == JsonValueKind.String)
            {
                label = labelElement.GetString() ?? string.Empty;
            }
            else if (labelElement.ValueKind == JsonValueKind.Array)
            {
                var builder = new System.Text.StringBuilder();
                foreach (var part in labelElement.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object ||
                        !part.TryGetProperty("value", out var valueElement) ||
                        valueElement.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    var value = valueElement.GetString() ?? string.Empty;
                    if (value.Length == 0)
                    {
                        continue;
                    }

                    builder.Append(value);
                    var partTooltip = NormalizeTooltip(ReadMarkup(part, "tooltip"));
                    LspLocation? partLocation = null;
                    if (part.TryGetProperty("location", out var locationElement) &&
                        TryParseLocationStrict(locationElement, out var parsedLocation))
                    {
                        partLocation = parsedLocation;
                    }

                    (parts ??= new List<InlayHintLabelPart>(labelElement.GetArrayLength()))
                        .Add(new InlayHintLabelPart(value, partTooltip, partLocation));
                }

                label = builder.ToString();
            }
        }

        InlayHintKind? kind = null;
        if (item.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind == JsonValueKind.Number &&
            kindElement.TryGetInt32(out var kindValue) && kindValue is 1 or 2)
        {
            kind = (InlayHintKind)kindValue;
        }

        var tooltip = NormalizeTooltip(ReadMarkup(item, "tooltip"));

        return new InlayHint(
            position,
            label,
            kind,
            item.TryGetProperty("paddingLeft", out var paddingLeft) && paddingLeft.ValueKind == JsonValueKind.True,
            item.TryGetProperty("paddingRight", out var paddingRight) && paddingRight.ValueKind == JsonValueKind.True,
            item.Clone(),
            tooltip,
            parts);
    }

    private static string? NormalizeTooltip(string? tooltip) =>
        string.IsNullOrWhiteSpace(tooltip) ? null : tooltip;

    private static bool TryParseLocationStrict(JsonElement element, out LspLocation location)
    {
        location = default;
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("uri", out var uriElement) ||
            uriElement.ValueKind != JsonValueKind.String ||
            uriElement.GetString() is not { Length: > 0 } uri ||
            !element.TryGetProperty("range", out var rangeElement) ||
            !TryParseRangeStrict(rangeElement, out var range))
        {
            return false;
        }

        location = new LspLocation(uri, range);
        return true;
    }

    /// <summary>
    /// Reads <c>textDocument/foldingRange</c> results. A range whose lines are inverted, out of order or identical is
    /// dropped rather than folded into a wrong section; the server's optional reason chooses the drawing kind.
    /// </summary>
    private static IReadOnlyList<FoldingRange> ParseFoldingRanges(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var ranges = new List<Folding.FoldingRange>(result.GetArrayLength());
        foreach (var item in result.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("startLine", out var startElement) || startElement.ValueKind != JsonValueKind.Number ||
                !item.TryGetProperty("endLine", out var endElement) || endElement.ValueKind != JsonValueKind.Number ||
                !startElement.TryGetInt32(out var start) || !endElement.TryGetInt32(out var end) ||
                start < 0 || end < 0 || end <= start)
            {
                continue;
            }

            var kind = FoldingKind.Block;
            if (item.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind == JsonValueKind.String &&
                kindElement.GetString() is "region" or "imports" or "comment")
            {
                kind = FoldingKind.Region;
            }

            var endLine = end;
            // An endLine that points at the first line of the next block hides a fold marker that belongs to it.
            if (item.TryGetProperty("endCharacter", out var endCharacter) && endCharacter.ValueKind == JsonValueKind.Number &&
                endCharacter.TryGetInt32(out var endCharacterValue) && endCharacterValue == 0)
            {
                endLine--;
            }

            if (endLine > start)
            {
                ranges.Add(new FoldingRange(start, endLine, kind));
            }
        }

        if (ranges.Count == 0)
        {
            return [];
        }

        ranges.Sort(static (a, b) => a.StartLine != b.StartLine ? a.StartLine.CompareTo(b.StartLine) : b.EndLine.CompareTo(a.EndLine));
        var kept = new List<FoldingRange>(ranges.Count);
        var previousStart = -1;
        foreach (var range in ranges)
        {
            if (range.StartLine == previousStart)
            {
                continue;
            }

            previousStart = range.StartLine;
            kept.Add(range);
        }

        return kept;
    }

    /// <summary>
    /// Reads a <c>textDocument/diagnostic</c> result: the 3.17 object (<c>kind: "full"</c> with <c>items</c>, or
    /// <c>kind: "unchanged"</c>) as well as the older bare array of diagnostics.
    /// </summary>
    private static PulledDiagnostics ParsePulledDiagnostics(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Array)
        {
            return new PulledDiagnostics(false, ParseDiagnostics(result), 0);
        }

        if (result.ValueKind != JsonValueKind.Object)
        {
            return PulledDiagnostics.None;
        }

        var kind = result.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind == JsonValueKind.String
            ? kindElement.GetString()
            : null;
        var resultId = result.TryGetProperty("resultId", out var idElement) && idElement.ValueKind == JsonValueKind.String
            ? idElement.GetString()
            : null;
        if (string.Equals(kind, "unchanged", StringComparison.Ordinal))
        {
            return new PulledDiagnostics(true, [], 0, resultId);
        }

        if (result.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            return new PulledDiagnostics(false, ParseDiagnostics(items), 0, resultId);
        }

        return PulledDiagnostics.None;
    }

    private static bool HasUnsupportedItemDefaults(JsonElement itemDefaults)
    {
        if (itemDefaults.ValueKind == JsonValueKind.Null || itemDefaults.ValueKind == JsonValueKind.Undefined)
        {
            return false;
        }

        if (itemDefaults.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        foreach (var property in itemDefaults.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Null &&
                property.Name is "editRange" or "insertTextFormat" or "insertTextMode" or "data")
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<DocumentSymbol> ParseSymbols(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var symbols = new List<DocumentSymbol>(result.GetArrayLength());
        foreach (var item in result.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("name", out var name))
            {
                continue;
            }

            if (item.TryGetProperty("location", out var location))
            {
                var range = location.TryGetProperty("range", out var locationRange) ? ParseRange(locationRange) : default;
                symbols.Add(new DocumentSymbol(
                    name.GetString() ?? string.Empty,
                    null,
                    ReadSymbolKind(item),
                    range,
                    range,
                    []));
                continue;
            }

            symbols.Add(ParseSymbol(item));
        }

        return symbols;
    }

    private static DocumentSymbol ParseSymbol(JsonElement item)
    {
        var kind = ReadSymbolKind(item);
        var range = item.TryGetProperty("range", out var rangeElement) ? ParseRange(rangeElement) : default;
        var selection = item.TryGetProperty("selectionRange", out var selectionElement) ? ParseRange(selectionElement) : range;
        var detail = item.TryGetProperty("detail", out var detailElement) && detailElement.ValueKind == JsonValueKind.String
            ? detailElement.GetString()
            : null;

        IReadOnlyList<DocumentSymbol> children = [];
        if (item.TryGetProperty("children", out var childrenElement) && childrenElement.ValueKind == JsonValueKind.Array)
        {
            var list = new List<DocumentSymbol>(childrenElement.GetArrayLength());
            foreach (var child in childrenElement.EnumerateArray())
            {
                if (child.ValueKind == JsonValueKind.Object && child.TryGetProperty("name", out _))
                {
                    list.Add(ParseSymbol(child));
                }
            }

            children = list;
        }

        return new DocumentSymbol(
            item.TryGetProperty("name", out var name) ? name.GetString() ?? string.Empty : string.Empty,
            detail,
            kind,
            range,
            selection,
            children);
    }

    private static SymbolKind ReadSymbolKind(JsonElement item) =>
        item.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind == JsonValueKind.Number
            ? (SymbolKind)kindElement.GetInt32()
            : SymbolKind.Unknown;

    private static SignatureHelp? ParseSignatureHelp(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("signatures", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var signatures = new List<SignatureInfo>(array.GetArrayLength());
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("label", out var labelElement) || labelElement.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var label = labelElement.GetString() ?? string.Empty;
            var parameters = new List<LspRange1D>();
            if (item.TryGetProperty("parameters", out var parameterArray) && parameterArray.ValueKind == JsonValueKind.Array)
            {
                var searchFrom = 0;
                foreach (var parameter in parameterArray.EnumerateArray())
                {
                    parameters.Add(ParseParameterLabel(parameter, label, ref searchFrom));
                }
            }

            signatures.Add(new SignatureInfo(label, ReadMarkup(item, "documentation"), parameters, ReadInt(item, "activeParameter")));
        }

        if (signatures.Count == 0)
        {
            return null;
        }

        var active = Math.Clamp(ReadInt(result, "activeSignature") ?? 0, 0, signatures.Count - 1);
        return new SignatureHelp(signatures, active, ReadInt(result, "activeParameter") ?? 0);
    }

    /// <summary>A parameter's span in the signature label: a <c>[start, end]</c> pair, or the parameter text found after the previous one.</summary>
    private static LspRange1D ParseParameterLabel(JsonElement parameter, string signature, ref int searchFrom)
    {
        if (parameter.ValueKind == JsonValueKind.Object && parameter.TryGetProperty("label", out var label))
        {
            if (label.ValueKind == JsonValueKind.Array && label.GetArrayLength() == 2 &&
                label[0].TryGetInt32(out var start) && label[1].TryGetInt32(out var end) &&
                start >= 0 && end >= start && end <= signature.Length)
            {
                searchFrom = end;
                return new LspRange1D(start, end);
            }

            if (label.ValueKind == JsonValueKind.String && label.GetString() is { Length: > 0 } text &&
                signature.IndexOf(text, searchFrom, StringComparison.Ordinal) is var index and >= 0)
            {
                searchFrom = index + text.Length;
                return new LspRange1D(index, index + text.Length);
            }
        }

        return new LspRange1D(0, 0);
    }

    private static int? ReadInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    private static string? ReadMarkup(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Object when value.TryGetProperty("value", out var text) && text.ValueKind == JsonValueKind.String => text.GetString(),
            _ => null,
        };
    }

    private static IReadOnlyList<WorkspaceSymbolInfo> ParseWorkspaceSymbols(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var symbols = new List<WorkspaceSymbolInfo>(result.GetArrayLength());
        foreach (var item in result.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("location", out var location) || location.ValueKind != JsonValueKind.Object ||
                !location.TryGetProperty("uri", out var uri) || uri.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            LspRange? range = location.TryGetProperty("range", out var rangeElement) && TryParseRangeStrict(rangeElement, out var parsed) ? parsed : null;
            var kind = ReadInt(item, "kind") is { } kindValue and >= 1 and <= 26 ? (SymbolKind)kindValue : SymbolKind.Unknown;
            var container = item.TryGetProperty("containerName", out var containerElement) && containerElement.ValueKind == JsonValueKind.String
                ? containerElement.GetString()
                : null;
            symbols.Add(new WorkspaceSymbolInfo(name.GetString() ?? string.Empty, kind, container, uri.GetString() ?? string.Empty, range));
        }

        return symbols;
    }

    private static HoverInfo? ParseHover(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("contents", out var contents))
        {
            return null;
        }

        var markup = contents.ValueKind switch
        {
            JsonValueKind.String => contents.GetString() ?? string.Empty,
            JsonValueKind.Object when contents.TryGetProperty("value", out var value) => value.GetString() ?? string.Empty,
            JsonValueKind.Array => string.Join(
                "\n\n",
                contents.EnumerateArray().Select(static item => item.ValueKind == JsonValueKind.String
                    ? item.GetString() ?? string.Empty
                    : item.ValueKind == JsonValueKind.Object && item.TryGetProperty("value", out var text) ? text.GetString() ?? string.Empty : string.Empty)),
            _ => string.Empty,
        };

        if (markup.Length == 0)
        {
            return null;
        }

        var kind = contents.ValueKind == JsonValueKind.Object &&
            contents.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind == JsonValueKind.String
            ? kindElement.GetString()
            : null;
        LspRange? range = result.TryGetProperty("range", out var rangeElement) ? ParseRange(rangeElement) : null;
        return new HoverInfo(markup, range, kind);
    }

    private async Task<IReadOnlyList<LspLocation>> RequestLocationsAsync(
        string method,
        TextDocument document,
        int offset,
        bool unsupported,
        bool? includeDeclaration,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (unsupported)
        {
            return [];
        }

        var uri = UriFor(document);
        var position = ToLsp(document.Snapshot.OffsetToPosition(offset, PositionEncoding));
        using var timeout = CreateTimeout(ct);
        var result = await _connection.SendRequestAsync(method, writer =>
        {
            writer.WriteStartObject();
            WriteTextDocumentIdentifier(writer, uri);
            writer.WritePropertyName("position");
            WritePosition(writer, position);
            if (includeDeclaration is { } declaration)
            {
                writer.WritePropertyName("context");
                writer.WriteStartObject();
                writer.WriteBoolean("includeDeclaration", declaration);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }, timeout.Token).ConfigureAwait(false);

        return ParseLocations(result);
    }

    private static IReadOnlyList<LspLocation> ParseLocations(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Null || result.ValueKind == JsonValueKind.Undefined)
        {
            return [];
        }

        if (result.ValueKind == JsonValueKind.Array)
        {
            var list = new List<LspLocation>(result.GetArrayLength());
            foreach (var item in result.EnumerateArray())
            {
                AddLocation(item, list);
            }

            return list;
        }

        var single = new List<LspLocation>(1);
        AddLocation(result, single);
        return single;
    }

    private static void AddLocation(JsonElement item, List<LspLocation> list)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (item.TryGetProperty("targetUri", out var targetUri))
        {
            var targetRange = item.TryGetProperty("targetSelectionRange", out var selection)
                ? ParseRange(selection)
                : item.TryGetProperty("targetRange", out var range) ? ParseRange(range) : default;
            list.Add(new LspLocation(targetUri.GetString() ?? string.Empty, targetRange));
            return;
        }

        list.Add(ParseLocation(item));
    }

    private static LspLocation ParseLocation(JsonElement item)
    {
        var uri = item.TryGetProperty("uri", out var uriElement) ? uriElement.GetString() ?? string.Empty : string.Empty;
        var range = item.TryGetProperty("range", out var rangeElement) ? ParseRange(rangeElement) : default;
        return new LspLocation(uri, range);
    }

    private async Task<SemanticTokensResult> RequestSemanticTokensFullAsync(string uri, SemanticTokensCapability capability, CancellationToken ct)
    {
        using var timeout = CreateTimeout(ct);
        var result = await _connection.SendRequestAsync("textDocument/semanticTokens/full", writer =>
        {
            writer.WriteStartObject();
            WriteTextDocumentIdentifier(writer, uri);
            writer.WriteEndObject();
        }, timeout.Token).ConfigureAwait(false);

        var data = SemanticTokensDecoder.ReadData(result);
        var resultId = ReadResultId(result);
        _semanticTokens[uri] = new SemanticTokenState(resultId, data);
        return new SemanticTokensResult(resultId, SemanticTokensDecoder.Decode(data, capability.Legend), capability.Legend);
    }

    private static IReadOnlyList<SemanticTokensEdit> ParseSemanticEdits(JsonElement edits)
    {
        var list = new List<SemanticTokensEdit>(edits.GetArrayLength());
        foreach (var edit in edits.EnumerateArray())
        {
            if (edit.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var start = edit.TryGetProperty("start", out var startElement) ? startElement.GetInt32() : 0;
            var deleteCount = edit.TryGetProperty("deleteCount", out var deleteElement) ? deleteElement.GetInt32() : 0;
            var data = edit.TryGetProperty("data", out var dataElement) && dataElement.ValueKind == JsonValueKind.Array
                ? SemanticTokensDecoder.ReadIntArray(dataElement)
                : null;
            list.Add(new SemanticTokensEdit(start, deleteCount, data));
        }

        return list;
    }

    private static string? ReadResultId(JsonElement result) =>
        result.ValueKind == JsonValueKind.Object && result.TryGetProperty("resultId", out var resultId) &&
        resultId.ValueKind == JsonValueKind.String
            ? resultId.GetString()
            : null;

    private CancellationTokenSource CreateTimeout(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        cts.CancelAfter(_options.RequestTimeout);
        return cts;
    }

    private static LspPosition ToLsp(LinePosition position) => new(position.Line, position.Character);

    private static LspRange ParseRange(JsonElement element)
    {
        var start = element.TryGetProperty("start", out var startElement) ? ParsePosition(startElement) : default;
        var end = element.TryGetProperty("end", out var endElement) ? ParsePosition(endElement) : default;
        return new LspRange(start, end);
    }

    private static LspPosition ParsePosition(JsonElement element)
    {
        var line = element.TryGetProperty("line", out var lineElement) && lineElement.ValueKind == JsonValueKind.Number ? lineElement.GetInt32() : 0;
        var character = element.TryGetProperty("character", out var characterElement) && characterElement.ValueKind == JsonValueKind.Number
            ? characterElement.GetInt32()
            : 0;
        return new LspPosition(line, character);
    }

    private static void WritePosition(Utf8JsonWriter writer, LspPosition position)
    {
        writer.WriteStartObject();
        writer.WriteNumber("line", position.Line);
        writer.WriteNumber("character", position.Character);
        writer.WriteEndObject();
    }

    private static void WriteRange(Utf8JsonWriter writer, LspRange range)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("start");
        WritePosition(writer, range.Start);
        writer.WritePropertyName("end");
        WritePosition(writer, range.End);
        writer.WriteEndObject();
    }

    private static void WriteTextDocumentIdentifier(Utf8JsonWriter writer, string uri)
    {
        writer.WritePropertyName("textDocument");
        writer.WriteStartObject();
        writer.WriteString("uri", uri);
        writer.WriteEndObject();
    }

    private sealed record SemanticTokenState(string? ResultId, int[] Data);
}
