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
public sealed partial class LspClient : IAsyncDisposable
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

    public Task<IReadOnlyList<LspLocation>> RequestImplementationAsync(TextDocument document, int offset, CancellationToken ct = default) =>
        RequestLocationsAsync("textDocument/implementation", document, offset, Capabilities is { SupportsImplementation: false }, null, ct);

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
