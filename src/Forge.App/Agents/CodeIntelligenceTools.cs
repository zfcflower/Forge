using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Logging;
using Forge.Editor.Languages;
using Forge.Editor.Lsp;
using Forge.Editor.Text;
using Forge.IO;
using Forge.IO.Tools;
using ZLogger;

namespace Forge.App.Agents;

/// <summary>
/// The five tools that put the editor's language servers in front of the model: <c>file_outline</c>, <c>find_symbol</c>,
/// <c>goto_definition</c>, <c>find_references</c> and <c>diagnostics</c>.
/// <para>They are the model's half of a capability the product already had for people: <c>Forge.Editor</c> speaks the protocol,
/// keeps one server per (workspace, language) and stores diagnostics, but until these tools existed nothing on the model side
/// could ask it anything, so a turn answered "what calls this" with <c>grep</c> (same-name false positives) and "did that
/// compile" with a whole <c>dotnet build</c>. One verb per tool and the input shape carries the routing
/// (<see cref="FileOutlineTool"/> takes a file, <see cref="FindSymbolTool"/> a name, the two position tools a place), which is
/// the same rule the file tools follow.</para>
/// <para>Every tool is read-only (no card) and every one of them opens the document it asks about: a server only answers for
/// documents it has been told about, so the request opens the file, asks, and closes it again unless the editor already had
/// that very document open — in which case the editor's own instance is reused rather than a second <c>didOpen</c> sent for
/// the same URI.</para>
/// </summary>
internal static class CodeIntelligenceTools
{
    /// <summary>The five tools, sharing one session pool. Stateless: each takes the session's workspace from its
    /// <see cref="ToolContext"/>, so one instance per installation serves every session.</summary>
    /// <param name="pool">The editor's servers.</param>
    /// <param name="options">Read per call, so a longer answer follows the user's inline budget without a restart.</param>
    public static IReadOnlyList<ITool> Create(LanguageSessionPool pool, Func<ToolOptions> options)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(options);
        return
        [
            new FileOutlineTool(pool, options),
            new FindSymbolTool(pool, options),
            new GotoDefinitionTool(pool, options),
            new FindReferencesTool(pool, options),
            new DiagnosticsTool(pool, options),
        ];
    }

    /// <summary>
    /// The tools' names, in the order <see cref="Create"/> builds them. One list, because the <c>tools</c> page and the
    /// built-in agent whitelists have to name the same five: a copy left behind in either would drop a tool from one reader
    /// only, and nothing counts them.
    /// </summary>
    public static IReadOnlyList<string> Names => [.. CodeToolNames.All];

    /// <summary>
    /// Whether this workspace has a language any server could serve. Read when a host is built (the tool definitions are
    /// bytes of the cached prefix) from the pool's already-resolved registry — no I/O, so a workspace that switched every
    /// server off in <c>.forge/languages.json</c> gets no code tools at all instead of five that can only report a failure.
    /// A configured server whose binary is missing still counts: that is a fact about the machine, and the first call names
    /// it, which is more useful than a tool the model cannot see.
    /// </summary>
    public static bool Available(LanguageSessionPool pool, string? workspacePath)
    {
        ArgumentNullException.ThrowIfNull(pool);
        foreach (var language in pool.GetRegistry(workspacePath).Languages)
        {
            if (language.Server is not null)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// The shared shape of the code-intelligence tools: argument reading through <see cref="ToolJson"/>, failures turned into
/// error results (only cancellation escapes), the workspace-relative spelling of a location, and the open/ask/close
/// sequence that gives a server a document to answer about.
/// </summary>
internal abstract class CodeTool(LanguageSessionPool pool, Func<ToolOptions> options, string name, string description, string schema) : ITool
{
    /// <summary>
    /// The largest file any of these tools opens: a server would have to parse it, and a rope copy doubles it.
    /// </summary>
    private const long MaxFileBytes = 4L * 1024 * 1024;

    private const string LocationProperties =
        """
        "path":{"type":"string","description":"File to look in: workspace-relative or absolute."},
        "line":{"type":"integer","description":"1-based line the symbol sits on, as `read` or `grep` prints it.","minimum":1},
        "symbol":{"type":"string","description":"The identifier as it is written on that line; its column is found for you, so a column number is never needed."}
        """;

    public ToolDefinition Definition { get; } = new(name, description, schema);

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    protected LanguageSessionPool Pool { get; } = pool;

    /// <summary>
    /// The bounds of this call, read from the same <see cref="ToolOptions"/> the file tools read: the inline answer budget is
    /// one number the user edits (<see cref="ToolOptions.ReadMaxChars"/>, from <c>chatArtifactSpillChars</c>), so a longer
    /// budget makes these answers longer and the loop's spill threshold stays the only outer bound.
    /// </summary>
    protected ToolOptions Bounds => options();

    /// <summary>
    /// The <c>path</c>/<c>line</c>/<c>symbol</c> schema the two position-taking tools share: one shape for both, so neither
    /// can be called the other's way.
    /// </summary>
    protected const string PositionSchema =
        "{\"type\":\"object\",\"properties\":{" + LocationProperties
        + "},\"required\":[\"path\",\"line\",\"symbol\"],\"additionalProperties\":false}";

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
        }
        catch (JsonException exception)
        {
            return new ToolResult($"{Definition.Name} arguments are not valid JSON: {exception.Message}", IsError: true);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new ToolResult($"{Definition.Name} arguments must be a JSON object.", IsError: true);
            }

            try
            {
                return await InvokeCoreAsync(document.RootElement, context, ct).ConfigureAwait(false);
            }
            catch (ToolArgumentException exception)
            {
                return new ToolResult($"{Definition.Name}: {exception.Message}", IsError: true);
            }
            catch (WorkspacePathException exception)
            {
                return new ToolResult($"{Definition.Name}: {exception.Message}", IsError: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                or InvalidOperationException or NotSupportedException or DecoderFallbackException)
            {
                // A server that died, a file that vanished, a path that is not text: all of it is the answer to this call,
                // not a reason to end the turn. The message names what happened, never a bare "failed".
                return new ToolResult($"{Definition.Name} failed: {exception.Message}", IsError: true);
            }
        }
    }

    protected abstract ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, ToolContext context, CancellationToken ct);

    /// <summary>The workspace every path in the call is resolved against, with the links of its components resolved.</summary>
    protected static string Workspace(ToolContext context) =>
        WorkspacePath.ResolveRealPath(
            string.IsNullOrWhiteSpace(context.WorkingDirectory) ? Directory.GetCurrentDirectory() : context.WorkingDirectory);

    /// <summary>
    /// A file the caller named, resolved the way the read-only file tools resolve one: the workspace bound is not applied
    /// (reading outside it needs no approval), and a missing file is an argument error rather than a server question.
    /// </summary>
    protected static string ResolveFile(JsonElement arguments, ToolContext context)
    {
        var root = Workspace(context);
        var requested = ToolJson.RequiredString(arguments, "path");
        var path = WorkspacePath.ResolveReadable(root, requested);
        if (!File.Exists(path))
        {
            throw new ToolArgumentException(Directory.Exists(path)
                ? $"'{requested}' is a directory; name a file."
                : $"'{requested}' does not exist.");
        }

        var length = new FileInfo(path).Length;
        return length > MaxFileBytes
            ? throw new ToolArgumentException($"'{requested}' is {length / (1024 * 1024)} MiB; these tools open files up to 4 MiB.")
            : path;
    }

    /// <summary>
    /// Gives a server a document to answer about and hands it to <paramref name="ask"/>: the editor's own document when that
    /// very file is already open (a second <c>didOpen</c> for one URI confuses a server), otherwise a fresh one that is closed
    /// again afterwards. A failure to reach a server is a reason string, never an empty answer.
    /// </summary>
    protected static async Task<(T? Value, string? Reason)> WithDocumentAsync<T>(
        LanguageSessionPool pool,
        string workspace,
        string path,
        Func<LanguageSession, TextDocument, Task<T?>> ask,
        CancellationToken ct)
        where T : class
    {
        var (session, reason) = await SessionAsync(pool, workspace, path, ct).ConfigureAwait(false);
        if (session is null)
        {
            return (null, reason);
        }

        TextDocument? existing = null;
        foreach (var document in session.OpenDocuments)
        {
            if (document.Path is { } openPath && string.Equals(openPath, path, StringComparison.OrdinalIgnoreCase))
            {
                existing = document;
                break;
            }
        }

        if (existing is not null)
        {
            return (await ask(session, existing).ConfigureAwait(false), null);
        }

        var created = new TextDocument(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), path);
        try
        {
            await session.OpenAsync(created, ct).ConfigureAwait(false);
            return (await ask(session, created).ConfigureAwait(false), null);
        }
        finally
        {
            try
            {
                await session.CloseAsync(created, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or LspProtocolException)
            {
                // Closing a document is housekeeping on the way out: a server that already went away has nothing to close,
                // and its failure must not replace the answer this call came for.
                AppLogs.Editor.ZLogDebug($"code intelligence: closing '{path}' failed: {exception.Message}");
            }
        }
    }

    /// <summary>The started server for this file's language, or the sentence that says why there is none.</summary>
    private static async Task<(LanguageSession? Session, string? Reason)> SessionAsync(
        LanguageSessionPool pool,
        string workspace,
        string path,
        CancellationToken ct)
    {
        var registry = await pool.GetRegistryAsync(workspace, ct).ConfigureAwait(false);
        var language = registry.DetectByPath(path);
        if (language is not { Server: not null })
        {
            return (null, language is null
                ? $"no language is configured for '{Path.GetFileName(path)}', so there is nothing to ask. Check .forge/languages.json."
                : $"'{language.DisplayName ?? language.Id}' has no language server configured, so there is nothing to ask. Check .forge/languages.json.");
        }

        var session = await pool.GetSessionAsync(language, workspace, ct).ConfigureAwait(false);
        if (session is null)
        {
            return (null, $"the language server for '{language.DisplayName ?? language.Id}' could not be started "
                + $"({language.Server.Command}); `shell` a build if you need a compile result instead.");
        }

        return (session, null);
    }

    /// <summary>
    /// One location as <c>path:line:col</c>, 1-based on both axes so it matches what <c>read</c>, <c>grep</c> and the editor
    /// show; a URI that is not a file keeps the spelling the server gave it rather than turning into a failed lookup.
    /// </summary>
    protected static string Location(string workspace, string uri, LspRange range) =>
        $"{ShownPath(workspace, uri)}:{range.Start.Line + 1}:{range.Start.Character + 1}";

    /// <summary>The path a location is printed with: workspace-relative when it is inside, else the workspace itself.</summary>
    protected static string ShownPath(string workspace, string uri) =>
        LspUri.ToPath(uri) is { } path ? Display(workspace, path) : uri;

    /// <summary>The workspace-relative form of a path, or the path itself when it lies outside the workspace.</summary>
    protected static string Display(string workspace, string path) =>
        WorkspacePath.IsUnder(path, workspace) && WorkspacePath.RelativeTo(workspace, path) is { Length: > 0 } relative
            ? relative
            : path;

    /// <summary>
    /// Joins answer lines under one budget. A cut is stated with what was left out; an empty answer is stated too, because
    /// "no output" and "nothing found" must not read the same to the model.
    /// </summary>
    protected ToolResult Lines(List<string> lines, int found, string empty)
    {
        if (found == 0)
        {
            return new ToolResult(empty);
        }

        var budget = Bounds.ReadMaxChars;
        var builder = new StringBuilder(Math.Min(lines.Count * 48, budget));
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            if (builder.Length > 0 && builder.Length + line.Length + 1 > budget)
            {
                // Everything from here on is left out, and the count says how much: a cut the model cannot size reads as
                // "that was all of it". The advice stays neutral because not every one of these tools takes a limit.
                builder.Append('\n').Append($"… ({found - index} more not shown; narrow the question)");
                return new ToolResult(builder.ToString());
            }

            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append(line);
        }

        return new ToolResult(builder.ToString());
    }

    /// <summary>The name the protocol gives a symbol kind, lower case, so a result reads "method GetAsync" rather than "6".</summary>
    protected static string Kind(SymbolKind kind) => kind switch
    {
        SymbolKind.File => "file",
        SymbolKind.Module => "module",
        SymbolKind.Namespace => "namespace",
        SymbolKind.Package => "package",
        SymbolKind.Class => "class",
        SymbolKind.Method => "method",
        SymbolKind.Property => "property",
        SymbolKind.Field => "field",
        SymbolKind.Constructor => "constructor",
        SymbolKind.Enum => "enum",
        SymbolKind.Interface => "interface",
        SymbolKind.Function => "function",
        SymbolKind.Variable => "variable",
        SymbolKind.Constant => "constant",
        SymbolKind.EnumMember => "enum member",
        SymbolKind.Struct => "struct",
        SymbolKind.Event => "event",
        SymbolKind.Operator => "operator",
        SymbolKind.TypeParameter => "type parameter",
        _ => "symbol",
    };

    /// <summary>The 1-based <c>path:line:col</c> of a symbol on a line, and the offset the protocol asks for.</summary>
    /// <remarks>
    /// The model names the identifier it read, not a column, so the column is found here: <see cref="string.IndexOf(string, StringComparison)"/>
    /// on the line's text (the same text that was sent to the server, so the offset cannot disagree with it). A line without
    /// the identifier is an argument error naming the line — asking the server about some other token would answer a
    /// question nobody asked.
    /// </remarks>
    protected static (int Offset, int Line, int Column) Locate(TextSnapshot snapshot, int line, string symbol, string requested)
    {
        if (line > snapshot.LineCount)
        {
            throw new ToolArgumentException($"line {line} is past the end of '{requested}' ({snapshot.LineCount} lines).");
        }

        var index = line - 1;
        var text = snapshot.GetLineText(index);
        var column = text.IndexOf(symbol, StringComparison.Ordinal);
        if (column < 0)
        {
            var shown = text.Length > 120 ? text[..120] + "…" : text;
            throw new ToolArgumentException($"'{symbol}' is not on line {line} of '{requested}': {shown}");
        }

        return (snapshot.GetLineStart(index) + column, line, column + 1);
    }

    /// <summary>The three position arguments, read once for the two tools that take them.</summary>
    protected static (string Path, int Line, string Symbol) Position(JsonElement arguments, ToolContext context)
    {
        // The schema makes `line` required, so a missing one is a malformed call: defaulting it to line 1 would answer about
        // a place the model never named.
        if (!arguments.TryGetProperty("line", out _))
        {
            throw new ToolArgumentException("'line' is required.");
        }

        return (ResolveFile(arguments, context),
                ToolJson.OptionalInt(arguments, "line", 1, 1, int.MaxValue),
                ToolJson.RequiredString(arguments, "symbol"));
    }
}

/// <summary>
/// <c>file_outline</c>: one file's symbols as an indented outline with line numbers — the answer to "what is in this file"
/// that costs a fraction of reading it whole. The nesting is the server's own (a member under its type), which is the
/// structure a lexical scan cannot recover.
/// </summary>
internal sealed class FileOutlineTool(LanguageSessionPool pool, Func<ToolOptions> options)
    : CodeTool(
        pool,
        options,
        "file_outline",
        "List the symbols one file declares — names, kind and line numbers, indented by nesting — without reading the file. "
        + "Use it before reading a long file to pick the part worth reading (not a content search; use `grep` for text, "
        + "`find_symbol` for a name across the workspace). The answer comes from the file's language server, so it is exact "
        + "about which symbol contains which.",
        """{"type":"object","properties":{"path":{"type":"string","description":"File to outline: workspace-relative or absolute."}},"required":["path"],"additionalProperties":false}""")
{
    protected override async ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
    {
        var workspace = Workspace(context);
        var path = ResolveFile(arguments, context);
        var requested = Display(workspace, path);

        var (symbols, reason) = await WithDocumentAsync(
            Pool,
            workspace,
            path,
            (session, document) => session.RequestDocumentSymbolsAsync(document, ct),
            ct).ConfigureAwait(false);

        if (symbols is null)
        {
            return new ToolResult($"{reason ?? $"the language server returned nothing for '{requested}'."}", IsError: true);
        }

        var lines = new List<string>(symbols.Count * 2);
        foreach (var symbol in symbols)
        {
            Append(lines, symbol, depth: 0);
        }

        return Lines(lines, lines.Count, $"{requested}: no symbols. The server may not support outlines for this language.");

        void Append(List<string> into, DocumentSymbol symbol, int depth)
        {
            var at = symbol.SelectionRange.Start.Line + 1;
            var detail = string.IsNullOrWhiteSpace(symbol.Detail) ? string.Empty : "  " + OneLine(symbol.Detail);
            into.Add($"{at,5}  {new string(' ', depth * 2)}{symbol.Name}  [{Kind(symbol.Kind)}]{detail}");
            foreach (var child in symbol.Children)
            {
                Append(into, child, depth + 1);
            }
        }
    }

    /// <summary>A declaration's detail on one line: a signature may carry a newline, and an outline line must not.</summary>
    private static string OneLine(string text)
    {
        var flat = text.ReplaceLineEndings(" ").Trim();
        return flat.Length > 160 ? flat[..160] + "…" : flat;
    }
}

/// <summary>
/// <c>find_symbol</c>: where a name is declared, across the whole workspace — exact symbols with their kind and container,
/// not the same-named strings <c>grep</c> also reports.
/// </summary>
internal sealed class FindSymbolTool(LanguageSessionPool pool, Func<ToolOptions> options)
    : CodeTool(
        pool,
        options,
        "find_symbol",
        "Find declarations by name across the whole workspace: `path:line:col kind name (in container)`. Use it when you know "
        + "what something is called and want its definition (not a content search; use `grep` for text, `read` to see a body). "
        + "The match is the language server's, so a method and a same-named field are told apart.",
        """{"type":"object","properties":{"query":{"type":"string","description":"Symbol name, or a prefix of one."}},"required":["query"],"additionalProperties":false}""")
{
    protected override async ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
    {
        var workspace = Workspace(context);
        var query = ToolJson.RequiredString(arguments, "query").Trim();

        // The question is about the workspace, not a document, so no file is opened: the server indexes on its own.
        var (session, reason) = await SessionForAsync(Pool, workspace, ct).ConfigureAwait(false);
        if (session is null)
        {
            return new ToolResult(reason!, IsError: true);
        }

        var symbols = await session.RequestWorkspaceSymbolsAsync(query, ct).ConfigureAwait(false);
        if (symbols is null)
        {
            return new ToolResult(
                $"the language server did not answer for '{query}'{(session.LastError is { Length: > 0 } error ? $": {error}" : ".")}",
                IsError: true);
        }

        var lines = new List<string>(symbols.Count);
        foreach (var symbol in symbols)
        {
            var where = symbol.Range is { } range
                ? Location(workspace, symbol.Uri, range)
                : Display(workspace, LspUri.ToPath(symbol.Uri) ?? symbol.Uri);
            var container = string.IsNullOrWhiteSpace(symbol.ContainerName) ? string.Empty : $" (in {symbol.ContainerName})";
            lines.Add($"{where} {Kind(symbol.Kind)} {symbol.Name}{container}");
        }

        return Lines(
            lines,
            lines.Count,
            $"no declaration of '{query}' in this workspace. The server may index only the projects it loaded; `grep` for the name as a fallback.");
    }

    /// <summary>
    /// The workspace's server for this question. There is no file to detect a language from, so the registry's first language
    /// with a server answers: a workspace with several is served by the project's own server for symbol search, which is what
    /// the editor's "go to symbol" does too.
    /// </summary>
    private static async Task<(LanguageSession? Session, string? Reason)> SessionForAsync(
        LanguageSessionPool pool,
        string workspace,
        CancellationToken ct)
    {
        var registry = await pool.GetRegistryAsync(workspace, ct).ConfigureAwait(false);
        foreach (var language in registry.Languages)
        {
            if (language.Server is null)
            {
                continue;
            }

            var session = await pool.GetSessionAsync(language, workspace, ct).ConfigureAwait(false);
            if (session is not null)
            {
                return (session, null);
            }
        }

        return (null, "no language server is available in this workspace, so a symbol cannot be found by name. "
            + "`grep` for the name, or check .forge/languages.json.");
    }
}

/// <summary>
/// <c>goto_definition</c>: the one place the symbol under a position is declared — the "where does this come from" the model
/// otherwise guesses from a same-named declaration somewhere in the tree.
/// </summary>
internal sealed class GotoDefinitionTool(LanguageSessionPool pool, Func<ToolOptions> options)
    : CodeTool(
        pool,
        options,
        "goto_definition",
        "Find where the symbol at a place is defined: `path:line:col` of its declaration. Name the identifier as it is written "
        + "on that line (the column is found for you). Use it to learn what an unfamiliar call or type actually is; "
        + "`find_references` is the opposite question (who uses it), `find_symbol` searches by name across the workspace.",
        PositionSchema)
{
    protected override async ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
    {
        var workspace = Workspace(context);
        var (path, line, symbol) = Position(arguments, context);
        var requested = Display(workspace, path);
        var located = (Offset: 0, Line: line, Column: 0);
        var failure = (string?)null;

        var (locations, reason) = await WithDocumentAsync(
            Pool,
            workspace,
            path,
            async (session, document) =>
            {
                try
                {
                    located = Locate(document.Snapshot, line, symbol, requested);
                }
                catch (ToolArgumentException exception)
                {
                    failure = exception.Message;
                    return [];
                }

                return await session.RequestDefinitionAsync(document, located.Offset, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        if (failure is not null)
        {
            return new ToolResult($"goto_definition: {failure}", IsError: true);
        }

        if (locations is null)
        {
            return new ToolResult($"{reason ?? "the language server did not answer."}", IsError: true);
        }

        var lines = new List<string>(locations.Count);
        foreach (var location in locations)
        {
            lines.Add(Location(workspace, location.Uri, location.Range));
        }

        return Lines(
            lines,
            lines.Count,
            $"no definition found for '{symbol}' at {requested}:{line}:{located.Column}. "
            + "The server answers only for symbols it has resolved; `find_symbol` or `grep` may still locate it.");
    }
}

/// <summary>
/// <c>find_references</c>: every place the symbol at a position is used — the impact surface a change has, which is the one
/// question <c>grep</c> answers worst (same-named members of other types, comments, string literals).
/// </summary>
internal sealed class FindReferencesTool(LanguageSessionPool pool, Func<ToolOptions> options)
    : CodeTool(
        pool,
        options,
        "find_references",
        "List every place the symbol at a place is used, one `path:line:col` per reference, sorted by file and line. Name the identifier "
        + "as written on that line (the column is found for you). Use it before changing a signature or a contract to see who "
        + "it breaks; `goto_definition` is the opposite question (where it is declared), and the answer is the server's own "
        + "binding, not a same-name text match.",
        PositionSchema)
{
    protected override async ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
    {
        var workspace = Workspace(context);
        var (path, line, symbol) = Position(arguments, context);
        var requested = Display(workspace, path);
        var failure = (string?)null;
        var column = 0;

        var (references, reason) = await WithDocumentAsync(
            Pool,
            workspace,
            path,
            async (session, document) =>
            {
                int offset;
                try
                {
                    var located = Locate(document.Snapshot, line, symbol, requested);
                    offset = located.Offset;
                    column = located.Column;
                }
                catch (ToolArgumentException exception)
                {
                    failure = exception.Message;
                    return [];
                }

                return await session.RequestReferencesAsync(document, offset, includeDeclaration: true, ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        if (failure is not null)
        {
            return new ToolResult($"find_references: {failure}", IsError: true);
        }

        if (references is null)
        {
            return new ToolResult($"{reason ?? "the language server did not answer."}", IsError: true);
        }

        var lines = new List<string>(references.Count);
        var ordered = new List<LspLocation>(references);
        // By path, then line, then column - numerically, not as rendered text: a lexical sort of "file:10:5" against
        // "file:2:5" puts line 10 before line 2, which is the order nobody reads and the order the description promises not to
        // give. The declaration is not singled out: the protocol does not say which reference is one (forge-app-agents).
        ordered.Sort(static (left, right) =>
        {
            var byPath = string.CompareOrdinal(left.Uri, right.Uri);
            if (byPath != 0)
            {
                return byPath;
            }

            var byLine = left.Range.Start.Line.CompareTo(right.Range.Start.Line);
            return byLine != 0 ? byLine : left.Range.Start.Character.CompareTo(right.Range.Start.Character);
        });

        foreach (var reference in ordered)
        {
            lines.Add(Location(workspace, reference.Uri, reference.Range));
        }

        return Lines(
            lines,
            lines.Count,
            $"no references to '{symbol}' at {requested}:{line}:{column}. A symbol that is only declared has none.");
    }
}

/// <summary>
/// <c>diagnostics</c>: the file's compile errors and warnings right now, without a build. This is the half of the loop that
/// turns "I think that fixed it" into "the server agrees", which used to cost a whole <c>dotnet build</c> per attempt.
/// </summary>
internal sealed class DiagnosticsTool(LanguageSessionPool pool, Func<ToolOptions> options)
    : CodeTool(
        pool,
        options,
        "diagnostics",
        "Report one file's compile errors, warnings and hints — `path:line:col severity message [code]` — asking its language "
        + "server directly instead of running a build. Call it after editing to check the change compiles, before claiming a "
        + "fix works. Some servers publish results asynchronously after opening a file, so an empty answer right after a large "
        + "edit can lag behind the edit; `shell` a build when the answer must be authoritative.",
        """{"type":"object","properties":{"path":{"type":"string","description":"File to check: workspace-relative or absolute."},"severity":{"type":"string","enum":["error","warning","all"],"description":"Lowest severity to report: `error`, `warning` (errors and warnings, the default) or `all` (hints too)."}},"required":["path"],"additionalProperties":false}""")
{
    protected override async ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
    {
        var workspace = Workspace(context);
        var path = ResolveFile(arguments, context);
        var requested = Display(workspace, path);
        var threshold = ToolJson.OptionalString(arguments, "severity")?.Trim().ToLowerInvariant() switch
        {
            null or "" or "warning" => DiagnosticSeverity.Warning,
            "error" => DiagnosticSeverity.Error,
            "all" => DiagnosticSeverity.Hint,
            var other => throw new ToolArgumentException($"'severity' is '{other}'; it must be error, warning or all."),
        };

        var failure = (string?)null;
        var (diagnostics, reason) = await WithDocumentAsync(
            Pool,
            workspace,
            path,
            async (session, document) =>
            {
                // Two disjoint records (forge-app-agents/R4). A server that declares `diagnosticProvider` answers pull, and
                // its answer is the document's complete set - an empty one says "clean", which is precisely the answer this
                // tool exists to give after an edit. A server without it keeps no such record, so the pushes it sent while
                // the document was open are all there is. Merging the two would re-report an error the edit already fixed.
                if (session.Capabilities?.SupportsDiagnosticPull == true)
                {
                    var pulled = await session.RequestDiagnosticsAsync(document, null, ct).ConfigureAwait(false);
                    if (pulled is null)
                    {
                        // Not an empty answer: `null` means the pull did not happen at all (the session crashed, lost its
                        // lease, or the protocol broke, and `LastError` says which). Reading the push record instead would
                        // serve a set this tool's own contract forbids serving next to a pull - and it would be exactly the
                        // error the edit already fixed. The failure is the answer.
                        failure = $"diagnostics: the language server did not answer for '{requested}'"
                            + (session.LastError is { Length: > 0 } error ? $": {error}" : ".");
                        return null;
                    }

                    return pulled.Items;
                }

                return session.Diagnostics.GetForPath(path)?.Diagnostics ?? [];
            },
            ct).ConfigureAwait(false);

        if (failure is not null)
        {
            return new ToolResult(failure, IsError: true);
        }

        var reported = diagnostics is null
            ? null
            : Filter(diagnostics, threshold);

        if (reported is null)
        {
            return new ToolResult($"{reason ?? "the language server did not answer."}", IsError: true);
        }

        var lines = new List<string>(reported.Count);
        foreach (var diagnostic in reported)
        {
            var code = string.IsNullOrWhiteSpace(diagnostic.Code) ? string.Empty : $" [{diagnostic.Code}]";
            var at = $"{requested}:{diagnostic.Range.Start.Line + 1}:{diagnostic.Range.Start.Character + 1}";
            lines.Add($"{at} {Severity(diagnostic.Severity)} {Flatten(diagnostic.Message)}{code}");
        }

        return Lines(
            lines,
            lines.Count,
            $"{requested}: no {threshold switch { DiagnosticSeverity.Error => "errors", DiagnosticSeverity.Warning => "errors or warnings", _ => "diagnostics" }}.");
    }

    /// <summary>The diagnostics at or above <paramref name="threshold"/>, errors first and then by position: what a caller fixes in order.</summary>
    private static List<LspDiagnostic> Filter(IReadOnlyList<LspDiagnostic> diagnostics, DiagnosticSeverity threshold)
    {
        var kept = new List<LspDiagnostic>(diagnostics.Count);
        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.Severity <= threshold)
            {
                kept.Add(diagnostic);
            }
        }

        kept.Sort(static (left, right) =>
        {
            var bySeverity = left.Severity.CompareTo(right.Severity);
            if (bySeverity != 0)
            {
                return bySeverity;
            }

            var byLine = left.Range.Start.Line.CompareTo(right.Range.Start.Line);
            return byLine != 0 ? byLine : left.Range.Start.Character.CompareTo(right.Range.Start.Character);
        });

        return kept;
    }

    private static string Severity(DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Error => "error",
        DiagnosticSeverity.Warning => "warning",
        DiagnosticSeverity.Information => "info",
        _ => "hint",
    };

    /// <summary>A message on one line: a compiler explanation is often two sentences with a newline between them.</summary>
    private static string Flatten(string message) =>
        message.ReplaceLineEndings(" ").Trim() is var flat && flat.Length > 500 ? flat[..500] + "…" : message.ReplaceLineEndings(" ").Trim();
}
