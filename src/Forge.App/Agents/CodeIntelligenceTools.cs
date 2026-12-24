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
/// The three tools that put the editor's language servers in front of the model: <c>file_symbols</c>, <c>find_symbol</c> and
/// <c>find_references</c>.
/// <para>They are the model's half of a capability the product already had for people: <c>Forge.Editor</c> speaks the protocol
/// and keeps one server per (workspace, language), but until these tools existed nothing on the model side could ask it
/// anything, so a turn answered "what calls this" with <c>grep</c> (same-name false positives) and "what type is this" by
/// reading a whole file. One verb per tool and the input shape carries the routing (<see cref="FileSymbolsTool"/> takes a
/// file, <see cref="FindSymbolTool"/> a name, <see cref="FindReferencesTool"/> a place), which is the same rule the file
/// tools follow.</para>
/// <para>Every tool is read-only (no card) and every one of them opens the document it asks about: a server only answers for
/// documents it has been told about. There is no compile-diagnostics tool: a build is already the authoritative answer and
/// the model runs one when it wants one.</para>
/// </summary>
internal static class CodeIntelligenceTools
{
    /// <summary>The three tools, sharing one session pool. Stateless: each takes the session's workspace from its
    /// <see cref="ToolContext"/>, so one instance per installation serves every session.</summary>
    /// <param name="pool">The editor's servers.</param>
    /// <param name="options">Read per call, so a longer answer follows the user's inline budget without a restart.</param>
    /// <param name="delay">Waits between LSP retries; defaults to <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.
    /// Tests inject an instant waiter so the 5/10/20s schedule is asserted without real time.</param>
    public static IReadOnlyList<ITool> Create(
        LanguageSessionPool pool,
        Func<ToolOptions> options,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(options);
        var wait = delay ?? (static (span, ct) => Task.Delay(span, ct));
        return
        [
            new FileSymbolsTool(pool, options, wait),
            new FindSymbolTool(pool, options, wait),
            new FindReferencesTool(pool, options, wait),
        ];
    }

    /// <summary>
    /// The tools' names, in the order <see cref="Create"/> builds them. One list, because the <c>tools</c> page and the
    /// built-in agent permissions have to name the same tools: a copy left behind in either would drop a tool from one reader
    /// only, and nothing counts them.
    /// </summary>
    public static IReadOnlyList<string> Names => [.. CodeToolNames.All];

    /// <summary>
    /// Whether this workspace has a language any server could serve AND at least one matching source/project signal (or an
    /// already active session). Read when a host is built (the tool definitions are bytes of the cached prefix) from the
    /// pool's already-resolved registry plus a bounded shallow scan — a workspace that switched every server off in
    /// <c>.forge/languages.json</c> or contains no code for any configured server gets no code tools at all instead of tools
    /// that can only report a failure. A configured server whose binary is missing still counts: that is a fact about the
    /// machine, and the first call names it, which is more useful than a tool the model cannot see.
    /// </summary>
    public static bool Available(LanguageSessionPool pool, string? workspacePath)
    {
        ArgumentNullException.ThrowIfNull(pool);
        var served = new List<LanguageDefinition>();
        foreach (var language in pool.GetRegistry(workspacePath).Languages)
        {
            if (language.Server is not null)
            {
                served.Add(language);
            }
        }

        if (served.Count == 0 || string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
        {
            return false;
        }

        var root = WorkspacePath.ResolveRealPath(workspacePath);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var live in pool.Sessions)
        {
            if (string.Equals(WorkspacePath.ResolveRealPath(live.WorkspacePath), root, comparison))
            {
                return true;
            }
        }

        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var manifests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var manifestExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var checkTsConfig = false;
        foreach (var language in served)
        {
            foreach (var extension in language.Extensions)
            {
                if (!string.IsNullOrEmpty(extension))
                {
                    extensions.Add(extension);
                }
            }

            switch (language.Id.ToLowerInvariant())
            {
                case "csharp":
                    manifestExts.Add(".sln");
                    manifestExts.Add(".slnx");
                    manifestExts.Add(".csproj");
                    manifestExts.Add(".fsproj");
                    manifestExts.Add(".vbproj");
                    break;
                case "typescript":
                case "javascript":
                    manifests.Add("package.json");
                    manifests.Add("jsconfig.json");
                    checkTsConfig = true;
                    break;
                case "rust":
                    manifests.Add("Cargo.toml");
                    break;
                case "go":
                    manifests.Add("go.mod");
                    manifests.Add("go.work");
                    break;
                case "python":
                    manifests.Add("pyproject.toml");
                    manifests.Add("requirements.txt");
                    manifests.Add("setup.py");
                    break;
                case "java":
                    manifests.Add("pom.xml");
                    manifests.Add("build.gradle");
                    manifests.Add("build.gradle.kts");
                    break;
            }
        }

        return HasMatchingWorkspaceFile(root, extensions, manifests, manifestExts, checkTsConfig);
    }

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "node_modules", ".forge", "artifacts", "dist", "build", "target", ".vs", ".idea", ".venv", "__pycache__",
        "coverage", "vendor", "third_party", "wwwroot",
    };

    private static readonly HashSet<string> PrioritySourceDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "src", "lib", "app", "apps", "packages", "services", "tests", "test", "cmd", "pkg", "internal",
    };

    private static bool HasMatchingWorkspaceFile(
        string root,
        HashSet<string> extensions,
        HashSet<string> manifests,
        HashSet<string> manifestExts,
        bool checkTsConfig)
    {
        const int MaxDepth = 3;
        const int MaxTotalEntries = 512;
        const int MaxFilesPerDirectory = 64;
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));
        var visited = 0;

        while (queue.Count > 0 && visited < MaxTotalEntries)
        {
            var (dir, depth) = queue.Dequeue();
            try
            {
                var filesInDir = 0;
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    if (++visited > MaxTotalEntries)
                    {
                        return false;
                    }

                    var name = Path.GetFileName(file);
                    if (!string.IsNullOrEmpty(name))
                    {
                        var ext = Path.GetExtension(name);
                        if (extensions.Contains(ext)
                            || manifestExts.Contains(ext)
                            || manifests.Contains(name)
                            || (checkTsConfig
                                && (name.Equals("tsconfig.json", StringComparison.OrdinalIgnoreCase)
                                    || (name.StartsWith("tsconfig.", StringComparison.OrdinalIgnoreCase)
                                        && ext.Equals(".json", StringComparison.OrdinalIgnoreCase)))))
                        {
                            return true;
                        }
                    }

                    if (++filesInDir >= MaxFilesPerDirectory)
                    {
                        break;
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLogs.Editor.ZLogDebug($"code intelligence: workspace file scan skipped '{dir}': {exception.Message}");
            }

            if (depth >= MaxDepth)
            {
                continue;
            }

            try
            {
                List<string>? other = null;
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    if (++visited > MaxTotalEntries)
                    {
                        return false;
                    }

                    var name = Path.GetFileName(sub);
                    if (string.IsNullOrEmpty(name) || name.StartsWith('.') || IgnoredDirectories.Contains(name))
                    {
                        continue;
                    }

                    if (PrioritySourceDirectories.Contains(name))
                    {
                        queue.Enqueue((sub, depth + 1));
                    }
                    else
                    {
                        (other ??= []).Add(sub);
                    }
                }

                if (other is not null)
                {
                    foreach (var sub in other)
                    {
                        queue.Enqueue((sub, depth + 1));
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLogs.Editor.ZLogDebug($"code intelligence: workspace directory scan skipped '{dir}': {exception.Message}");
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
internal abstract class CodeTool(
    LanguageSessionPool pool,
    Func<ToolOptions> options,
    string name,
    string description,
    string schema,
    Func<TimeSpan, CancellationToken, Task> delay) : ITool
{
    /// <summary>The waits before the three retries of an ask the server was not ready for: 5s, 10s, 20s.</summary>
    protected static readonly TimeSpan[] RetryWaits = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)];

    /// <summary>One ask's outcome: a value, a final failure sentence, or "the server was not ready — retry after the next wait".</summary>
    protected readonly record struct Attempt<T>(T? Value, string? Failure, bool Retryable, LanguageSession? Session = null)
        where T : class;

    private readonly Func<TimeSpan, CancellationToken, Task> wait = delay;

    /// <summary>
    /// The largest file any of these tools opens: a server would have to parse it, and a rope copy doubles it.
    /// </summary>
    private const long MaxFileBytes = 4L * 1024 * 1024;

    private const string LocationProperties =
        """
        "path":{"type":"string","description":"Target file path."},
        "line":{"type":"integer","description":"1-based line of the symbol.","minimum":1},
        "symbol":{"type":"string","description":"Identifier as written on that line; omit it when `column` (e.g. from a `path:line:col` result) already points at the identifier."},
        "column":{"type":"integer","description":"Optional 1-based column: picks the occurrence on the line, or the identifier when `symbol` is omitted.","minimum":1}
        """;

    /// <summary>The arguments this tool declares, read once from its own schema: an argument outside it is refused, never ignored.</summary>
    private readonly ToolArguments declared = ToolArguments.FromSchema(schema);

    public ToolDefinition Definition { get; } = new(name, description, schema);

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    protected LanguageSessionPool Pool { get; } = pool;

    /// <summary>
    /// The bounds of a direct call (one outside an agent loop), read from the same <see cref="ToolOptions"/> the file tools
    /// read. Inside a loop <see cref="ToolContext.Budget"/> is the one bound, so the answer and the loop's limit always agree.
    /// </summary>
    private ToolOptions Bounds => options();

    /// <summary>
    /// The <c>path</c>/<c>line</c>/<c>symbol</c>/<c>column</c> schema the position-taking tool uses.
    /// </summary>
    protected const string PositionSchema =
        "{\"type\":\"object\",\"properties\":{" + LocationProperties
        + "},\"required\":[\"path\",\"line\"],\"additionalProperties\":false}";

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
            return new ToolResult(ToolArgumentError.NotJson(Definition.Name, exception.Message), IsError: true);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new ToolResult(
                    ToolArgumentError.NotAnObject(Definition.Name, ToolArgumentError.KindOf(document.RootElement.ValueKind)),
                    IsError: true);
            }

            if (declared.UnknownProperty(document.RootElement, Definition.Name) is { } unknown)
            {
                return new ToolResult(unknown, IsError: true);
            }

            try
            {
                return await InvokeCoreAsync(document.RootElement, context, ct).ConfigureAwait(false);
            }
            catch (ToolArgumentException exception)
            {
                var text = exception.Fault switch
                {
                    ToolArgumentFault.Missing => ToolArgumentError.RequiredArgument(Definition.Name, exception.Parameter!),
                    ToolArgumentFault.WrongType => ToolArgumentError.WrongType(Definition.Name, exception.Parameter!, exception.Received!),
                    _ => ToolArgumentError.Refusal(Definition.Name, exception.Message),
                };
                return new ToolResult(text, IsError: true);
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
    /// The sentence a tool answers with when the request it was about to send is one its server never declared. An undeclared
    /// capability comes back from the client as an empty result, and rendering that as the answer tells the model the file
    /// declares no symbols, this place has no definition, nothing uses this name — a false statement about the code, where the
    /// truth is a statement about the server. One helper, so the tools cannot each invent a wording.
    /// </summary>
    /// <param name="session">The session that was about to be asked; its language names whose server this is.</param>
    /// <param name="capability">The protocol method, spelled as <c>initialize</c> declares it.</param>
    /// <param name="consequence">What this tool cannot do, as the tail of the sentence (no trailing period).</param>
    protected static string Unsupported(LanguageSession session, string capability, string consequence) =>
        $"{(session.LanguageId is { Length: > 0 } language ? $"the {language} language server" : "this file's language server")} "
        + $"does not implement {capability}, so it cannot {consequence}.";

    /// <summary>
    /// Asks <paramref name="ask"/> up to four times: the ask and three retries, waiting 5s, 10s and 20s between them
    /// through the injected delay (cancellable). A definitive outcome — a value, a real empty answer, a capability or
    /// argument failure — ends the loop at once; only an attempt that reports the server was not ready is retried.
    /// </summary>
    protected async Task<Attempt<T>> AskWithRetriesAsync<T>(
        Func<CancellationToken, Task<Attempt<T>>> ask,
        CancellationToken ct)
        where T : class
    {
        for (var index = 0; ; index++)
        {
            ct.ThrowIfCancellationRequested();
            var outcome = await ask(ct).ConfigureAwait(false);
            if (!outcome.Retryable || index >= RetryWaits.Length)
            {
                return outcome;
            }

            await wait(RetryWaits[index], ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether the server could not have answered a real question yet: the session is not running, its client is not
    /// alive, or it reports loading work (or has not finished its first loading report).
    /// </summary>
    protected static bool NotReady(LanguageSession session) =>
        session.State != LanguageSessionState.Running || session.Client is not { IsReady: true };

    /// <summary>
    /// Turns a list answer into an attempt: while the server is not ready neither a missing nor an empty answer is the
    /// answer, so both stay retryable; once it is ready either is final (an empty list is a real "nothing").
    /// </summary>
    protected static Attempt<IReadOnlyList<T>> Answer<T>(LanguageSession session, IReadOnlyList<T>? values)
    {
        if (values is { Count: > 0 })
        {
            return new Attempt<IReadOnlyList<T>>(values, null, Retryable: false, session);
        }

        return NotReady(session)
            ? new Attempt<IReadOnlyList<T>>(null, null, Retryable: true, session)
            : new Attempt<IReadOnlyList<T>>(values, null, Retryable: false, session);
    }

    /// <summary>
    /// The error when every attempt met a server that was not ready: names the tool, the question, the three retries and
    /// their waits, and whether the server was still loading or gave its own last error. Never reads as "nothing found".
    /// </summary>
    protected static string RetryExhausted(string tool, LanguageSession? session, string question)
    {
        var language = session?.LanguageId is { Length: > 0 } id ? id : "language";
        var server = $"the {language} language server";
        if (session?.Client is { IsAlive: true } client && (client.IsBusy || !client.IsSettled))
        {
            return $"{tool}: {server} is still loading this workspace's projects after 3 retries (5s, 10s, 20s), "
                + $"so it could not answer {question}.";
        }

        var reason = session?.LastError;
        return reason is { Length: > 0 }
            ? $"{tool}: {server} was not ready after 3 retries (5s, 10s, 20s), so it could not answer {question}: "
                + $"{FormatServerError(reason) ?? reason}."
            : $"{tool}: {server} was not ready after 3 retries (5s, 10s, 20s), so it could not answer {question}.";
    }

    /// <summary>
    /// One attempt for a file-positioned tool: gets the server for the file's language, skips the request while the server
    /// reports loading work, hands the file as it is on disk to the server (see
    /// <see cref="LanguageSession.OpenOrReuseEphemeralAsync"/>) and runs <paramref name="ask"/>. A missing language or a
    /// server that could not be started is a final failure, not a retry: nothing fixes itself by waiting.
    /// </summary>
    protected async Task<Attempt<T>> AskDocumentAsync<T>(
        string workspace,
        string path,
        Func<LanguageSession, TextDocument, CancellationToken, Task<Attempt<T>>> ask,
        CancellationToken ct)
        where T : class
    {
        var (session, reason) = await SessionAsync(Pool, workspace, path, ct).ConfigureAwait(false);
        if (session is null)
        {
            return new Attempt<T>(null, reason, Retryable: false);
        }

        if (session.Client is { IsBusy: true })
        {
            // Sending a request into loading work would answer empty; wait for the next attempt instead.
            return new Attempt<T>(null, null, Retryable: true, session);
        }

        var text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        var document = await session.OpenOrReuseEphemeralAsync(path, text, ct: ct).ConfigureAwait(false);
        if (document is null)
        {
            return new Attempt<T>(
                null,
                $"the language server for '{session.LanguageId ?? Path.GetFileName(path)}' could not open '{Path.GetFileName(path)}'.",
                Retryable: NotReady(session),
                session);
        }

        return (await ask(session, document, ct).ConfigureAwait(false)) with { Session = session };
    }

    /// <summary>Keeps only the first concise diagnostic line from a language-server error, stripping wrapper tags and stack frames.</summary>
    protected static string? FormatServerError(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string? wrapperFallback = null;
        string? diagnostic = null;
        foreach (var line in raw.AsSpan().EnumerateLines())
        {
            var cleaned = StripDiagnosticTag(line.Trim());
            if (cleaned.IsEmpty || cleaned.StartsWith("at ", StringComparison.Ordinal))
            {
                continue;
            }

            if (cleaned.StartsWith("TypeScript Server Error", StringComparison.OrdinalIgnoreCase))
            {
                wrapperFallback ??= TrimStackTail(cleaned.ToString());
                continue;
            }

            diagnostic = TrimStackTail(cleaned.ToString());
            break;
        }

        var selected = diagnostic ?? wrapperFallback;
        if (selected is null)
        {
            return null;
        }

        const int MaxErrorChars = 240;
        return selected.Length <= MaxErrorChars ? selected : string.Concat(selected.AsSpan(0, MaxErrorChars), "…");
    }

    private static ReadOnlySpan<char> StripDiagnosticTag(ReadOnlySpan<char> line)
    {
        if (line.StartsWith("<syntax>", StringComparison.OrdinalIgnoreCase))
        {
            return line["<syntax>".Length..].TrimStart();
        }

        if (line.StartsWith("<semantic>", StringComparison.OrdinalIgnoreCase))
        {
            return line["<semantic>".Length..].TrimStart();
        }

        return line;
    }

    private static string TrimStackTail(string line)
    {
        var stackAt = line.IndexOf("  at ", StringComparison.Ordinal);
        return stackAt > 0 ? line[..stackAt].TrimEnd() : line;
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
    /// "no output" and "nothing found" must not read the same to the model. A trailing source fact rides <paramref name="suffix"/>
    /// so it counts against the same byte and line budgets and stays after any cut marker.
    /// </summary>
    protected ToolResult Lines(ToolContext context, List<string> lines, int found, string empty, string? suffix = null)
    {
        var active = context.Budget is { Spills: true } loopBudget ? loopBudget : (OutputBudget?)null;
        var budget = Math.Max(1, active?.InlineBytes ?? Math.Max(1, Bounds.ReadMaxBytes));
        var maxLines = Math.Max(1, active?.MaxLines ?? OutputBudget.DefaultMaxLines);
        ToolResult Answer(string content) => new(content)
        {
            SelfBounded = !OutputText.Exceeds(content, budget, maxLines),
        };

        if (found == 0)
        {
            return Answer(suffix is null ? empty : empty + "\n" + suffix);
        }

        var tailLines = suffix is null ? 0 : 1;
        var suffixCost = suffix is null ? 0 : 1 + OutputText.ByteCount(suffix);
        var all = suffix is null ? string.Join('\n', lines) : string.Join('\n', lines) + "\n" + suffix;
        if (!OutputText.Exceeds(all, budget, maxLines))
        {
            return Answer(all);
        }

        var builder = new StringBuilder(Math.Min(all.Length, budget));
        var used = 0;
        var shown = 0;
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            var lineBytes = OutputText.ByteCount(line);
            var separator = shown == 0 ? 0 : 1;
            var remaining = lines.Count - index - 1;
            // If this line leaves more lines behind, the cut fact that may close the answer also needs one line and
            // its bytes; checking it on every candidate is what keeps the closing marker inside both budgets.
            var marker = remaining > 0
                ? HarnessMarkers.Fact($"{found - index - 1} more not shown · narrow the question")
                : null;
            var markerCost = marker is null ? 0 : 1 + OutputText.ByteCount(marker);
            if (used + separator + lineBytes + markerCost + suffixCost <= budget
                && shown + 1 + (marker is null ? 0 : 1) + tailLines <= maxLines)
            {
                if (separator == 1)
                {
                    builder.Append('\n');
                }

                builder.Append(line);
                used += separator + lineBytes;
                shown++;
                if (marker is null)
                {
                    if (suffix is not null)
                    {
                        builder.Append('\n').Append(suffix);
                    }

                    return Answer(builder.ToString());
                }

                continue;
            }

            // Everything from here on is left out, and the count says how much: a cut the model cannot size reads as
            // "that was all of it". The advice stays neutral because not every one of these tools takes a limit.
            if (shown > 0)
            {
                builder.Append('\n');
            }

            builder.Append(HarnessMarkers.Fact($"{found - shown} more not shown · narrow the question"));
            if (suffix is not null)
            {
                builder.Append('\n').Append(suffix);
            }

            return Answer(builder.ToString());
        }

        return Answer(builder.ToString());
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

    /// <summary>The 1-based <c>path:line:col</c> of a symbol on a line, the offset the protocol asks for, and its name.</summary>
    /// <remarks>
    /// The caller names the identifier it read, or points with a <paramref name="column"/> (from a <c>path:line:col</c>
    /// result) and lets the token under that column name it. A line without the identifier is an argument error naming the
    /// line — asking the server about some other token would answer a question nobody asked. When the identifier appears
    /// more than once the caller passes <paramref name="column"/>, which selects the occurrence whose text the 1-based
    /// column falls in or immediately touches; without either the call is malformed.
    /// </remarks>
    protected static (int Offset, int Line, int Column, string Symbol) Locate(
        TextSnapshot snapshot,
        int line,
        string? symbol,
        string requested,
        int? column = null)
    {
        if (line > snapshot.LineCount)
        {
            throw new ToolArgumentException($"line {line} is past the end of '{requested}' ({snapshot.LineCount} lines).");
        }

        var index = line - 1;
        var text = snapshot.GetLineText(index);
        if (symbol is null)
        {
            if (column is not { } at)
            {
                throw new ToolArgumentException("either 'symbol' or 'column' is required to pick the identifier on that line.");
            }

            var (start, length) = IdentifierSpanAt(text, at, line, requested);
            return (snapshot.GetLineStart(index) + start, line, start + 1, text.Substring(start, length));
        }

        if (text.IndexOf(symbol, StringComparison.Ordinal) < 0)
        {
            var nearby = new List<int>();
            var startLine = Math.Max(1, line - 3);
            var endLine = Math.Min(snapshot.LineCount, line + 3);
            for (var candidate = startLine; candidate <= endLine; candidate++)
            {
                if (candidate == line)
                {
                    continue;
                }

                if (IndexOfIdentifier(snapshot.GetLineText(candidate - 1), symbol) >= 0)
                {
                    nearby.Add(candidate);
                }
            }

            if (nearby.Count == 1)
            {
                var snappedLine = nearby[0];
                if (column is not null)
                {
                    throw new ToolArgumentException(
                        $"'{symbol}' is not on line {line} of '{requested}' (found nearby on line {snappedLine}); pass the exact line.");
                }

                var snappedIndex = snappedLine - 1;
                var snappedFirst = IndexOfIdentifier(snapshot.GetLineText(snappedIndex), symbol);
                return (snapshot.GetLineStart(snappedIndex) + snappedFirst, snappedLine, snappedFirst + 1, symbol);
            }

            if (nearby.Count > 1)
            {
                throw new ToolArgumentException(
                    $"'{symbol}' is not on line {line} of '{requested}' (found nearby on lines {string.Join(", ", nearby)}); pass the exact line.");
            }

            var shown = text.Length > 120 ? text[..120] + "…" : text;
            throw new ToolArgumentException($"'{symbol}' is not on line {line} of '{requested}': {shown}");
        }

        if (column is { } requestedColumn)
        {
            var start = requestedColumn - 1;
            for (var next = text.IndexOf(symbol, StringComparison.Ordinal);
                 next >= 0;
                 next = text.IndexOf(symbol, next + 1, StringComparison.Ordinal))
            {
                // The caret may sit anywhere inside the token the caller read (or right after it), so containment is the test.
                if (start >= next && start <= next + symbol.Length)
                {
                    return (snapshot.GetLineStart(index) + next, line, next + 1, symbol);
                }
            }

            throw new ToolArgumentException(
                $"'{symbol}' does not occur at column {requestedColumn} on line {line} of '{requested}'.");
        }

        var first = text.IndexOf(symbol, StringComparison.Ordinal);
        return (snapshot.GetLineStart(index) + first, line, first + 1, symbol);
    }

    /// <summary>
    /// The identifier token the 1-based <paramref name="column"/> points at: the identifier containing that column, or the
    /// one it immediately follows (a <c>path:line:col</c> pointer names the identifier's first character).
    /// </summary>
    private static (int Start, int Length) IdentifierSpanAt(string text, int column, int line, string requested)
    {
        var position = column - 1;
        int start;
        if (position < text.Length && IsIdentChar(text[position]))
        {
            start = position;
        }
        else if (position > 0 && position <= text.Length && IsIdentChar(text[position - 1]))
        {
            start = position - 1;
        }
        else
        {
            var shown = text.Length > 120 ? text[..120] + "…" : text;
            throw new ToolArgumentException($"column {column} is not on an identifier on line {line} of '{requested}': {shown}");
        }

        while (start > 0 && IsIdentChar(text[start - 1]))
        {
            start--;
        }

        var end = start;
        while (end < text.Length && IsIdentChar(text[end]))
        {
            end++;
        }

        return (start, end - start);
    }

    private static int IndexOfIdentifier(string text, string symbol)
    {
        for (var index = text.IndexOf(symbol, StringComparison.Ordinal);
             index >= 0;
             index = text.IndexOf(symbol, index + 1, StringComparison.Ordinal))
        {
            var leftOk = index == 0 || !IsIdentChar(text[index - 1]);
            var rightIndex = index + symbol.Length;
            var rightOk = rightIndex >= text.Length || !IsIdentChar(text[rightIndex]);
            if (leftOk && rightOk)
            {
                return index;
            }
        }

        return -1;
    }

    private static bool IsIdentChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_';

    /// <summary>The position arguments, read once for the tool that takes them.</summary>
    protected static (string Path, int Line, string? Symbol, int? Column) Position(JsonElement arguments, ToolContext context)
    {
        // The schema makes `line` required, so a missing one is a malformed call: defaulting it to line 1 would answer about
        // a place the model never named.
        if (!arguments.TryGetProperty("line", out _))
        {
            throw ToolArgumentException.Missing("line");
        }

        var path = ResolveFile(arguments, context);
        var line = ToolJson.OptionalInt(arguments, "line", 1, 1, int.MaxValue);
        // An omitted, null or blank `symbol` means "not given": the caller may point with `column` instead.
        var symbol = ToolJson.OptionalString(arguments, "symbol") is { } name && !string.IsNullOrWhiteSpace(name) ? name : null;
        var column = arguments.TryGetProperty("column", out var columnElement) && columnElement.ValueKind != JsonValueKind.Null
            ? ToolJson.OptionalInt(arguments, "column", 1, 1, int.MaxValue)
            : (int?)null;
        if (symbol is null && column is null)
        {
            // Without a name the column is what points at the identifier on that line; guessing one would ask the server
            // about some other token.
            throw new ToolArgumentException("either 'symbol' or 'column' is required to pick the identifier on that line.");
        }

        return (path, line, symbol, column);
    }
}

/// <summary>
/// <c>file_symbols</c>: one file's symbols as an indented outline with line numbers — the answer to "what is in this file"
/// that costs a fraction of reading it whole. The nesting is the server's own (a member under its type), which is the
/// structure a lexical scan cannot recover.
/// </summary>
internal sealed class FileSymbolsTool(LanguageSessionPool pool, Func<ToolOptions> options, Func<TimeSpan, CancellationToken, Task> wait)
    : CodeTool(
        pool,
        options,
        "file_symbols",
        "List symbols declared in a file (name, kind, line, nested) from its language server without reading it whole. "
        + "Use before reading long files (`grep` for text, `find_symbol` for declarations by name).",
        """{"type":"object","properties":{"path":{"type":"string","description":"File whose symbols to list."}},"required":["path"],"additionalProperties":false}""",
        wait)
{
    protected override async ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
    {
        var workspace = Workspace(context);
        var path = ResolveFile(arguments, context);
        var requested = Display(workspace, path);

        var outcome = await AskWithRetriesAsync<IReadOnlyList<DocumentSymbol>>(
            async token => await AskDocumentAsync<IReadOnlyList<DocumentSymbol>>(
                workspace,
                path,
                async (session, document, innerToken) =>
                {
                    if (session.Client?.Capabilities is { SupportsDocumentSymbols: false })
                    {
                        return new Attempt<IReadOnlyList<DocumentSymbol>>(
                            null,
                            $"file_symbols: {Unsupported(session, "textDocument/documentSymbol", $"list the symbols of '{requested}'")}",
                            Retryable: false);
                    }

                    return Answer(session, await session.RequestDocumentSymbolsAsync(document, innerToken).ConfigureAwait(false));
                },
                token).ConfigureAwait(false),
            ct).ConfigureAwait(false);

        if (outcome.Retryable)
        {
            return new ToolResult(RetryExhausted("file_symbols", outcome.Session, "textDocument/documentSymbol"), IsError: true);
        }

        if (outcome.Failure is not null)
        {
            return new ToolResult(outcome.Failure, IsError: true);
        }

        if (outcome.Value is not { } symbols)
        {
            return new ToolResult($"the language server returned nothing for '{requested}'.", IsError: true);
        }

        var lines = new List<string>(symbols.Count * 2);
        foreach (var symbol in symbols)
        {
            Append(lines, symbol, depth: 0);
        }

        return Lines(context, lines, lines.Count, $"{requested}: no symbols. The server returned an empty symbol list for this file.");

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
        if (flat.Length <= 160)
        {
            return flat;
        }

        // 160 UTF-16 units: never leave the high half of a surrogate pair at the cut.
        var cut = char.IsHighSurrogate(flat[159]) ? 159 : 160;
        return flat[..cut] + "…";
    }
}

/// <summary>
/// <c>find_symbol</c>: where a name is declared, as one language server sees the workspace — exact symbols with their kind
/// and container, not the same-named strings <c>grep</c> also reports.
/// </summary>
internal sealed class FindSymbolTool(LanguageSessionPool pool, Func<ToolOptions> options, Func<TimeSpan, CancellationToken, Task> wait)
    : CodeTool(
        pool,
        options,
        "find_symbol",
        "Find symbol declarations by name via one language server: `path:line:col kind name (in container)`. "
        + "Omit `language` to prefer active/workspace-matched servers then id order (multi-server workspaces name which answered). "
        + "Use when you know a symbol's name (`grep` for text, `read` for body).",
        """{"type":"object","properties":{"query":{"type":"string","description":"Symbol name or prefix."},"language":{"type":"string","description":"Optional server registry id (e.g. `csharp`, `typescript`)."}},"required":["query"],"additionalProperties":false}""",
        wait)
{
    protected override async ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
    {
        var workspace = Workspace(context);
        var query = ToolJson.RequiredString(arguments, "query").Trim();

        // One language answers, never all of them: a merge of several servers' answers would be a list nobody can attribute a
        // line to, and the ids are what the caller passes to ask another. The registry is ordered by id so the default is a
        // fact about the ids rather than about the order a dictionary happened to enumerate in.
        var registry = await Pool.GetRegistryAsync(workspace, ct).ConfigureAwait(false);
        var served = Served(registry);
        if (served.Count == 0)
        {
            return new ToolResult(
                "no language server is available in this workspace, so a symbol cannot be found by name. "
                + "`grep` for the name, or check .forge/languages.json.",
                IsError: true);
        }

        // Absent, null and blank all mean "not given": a model that fills an unused optional string with "" or
        // "   " is saying nothing, not naming a language, so it takes the same default as an omitted property instead of
        // failing on an error that teaches it nothing about the value it meant to pass.
        var requested = ToolJson.OptionalString(arguments, "language") is { } given && !string.IsNullOrWhiteSpace(given)
            ? given.Trim()
            : null;
        var chosen = requested is null
            ? null
            : served.FirstOrDefault(candidate => string.Equals(candidate.Id, requested, StringComparison.OrdinalIgnoreCase))
                ?? throw new ToolArgumentException(
                    $"'{requested}' is not a language with a server in this workspace; the ids that have one are "
                    + $"{Ids(served)}. Omit 'language' to ask the first of them.");

        // The question is about the workspace, not a document, so no file is opened: the server indexes on its own. One
        // language answers — but an omitted `language` tries the candidates in id order until one of them starts, because
        // which executables this machine has is not something the caller can know: answering "the C# server did not start"
        // to a bare query on a TypeScript-only machine would hide the server that would have answered it. A named language
        // is asked once and its failure is the answer, so the walk is only ever the default's.
        var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        (LanguageDefinition Language, LanguageSession Session)? picked = null;
        if (chosen is not null)
        {
            if (await Pool.GetSessionAsync(chosen, workspace, ct).ConfigureAwait(false) is { } started)
            {
                picked = (chosen, started);
            }
        }
        else
        {
            foreach (var candidate in OrderCandidates(served, Pool, workspace))
            {
                if (await Pool.GetSessionAsync(candidate, workspace, ct).ConfigureAwait(false) is { } started)
                {
                    picked = (candidate, started);
                    break;
                }

                failed.Add(candidate.Id);
            }
        }

        if (picked is not { } asking)
        {
            return new ToolResult(StartFailure(served, chosen), IsError: true);
        }

        var (language, session) = asking;

        // A candidate that just failed to start is not one the caller can "also ask": offering it would buy a round trip
        // that returns the sentence the default already ruled it out with.
        var others = served
            .Where(candidate => !failed.Contains(candidate.Id)
                && !string.Equals(candidate.Id, language.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();

        // The tool's own verdict carries the tool's name, the way the position tools' `failure` does; what the machine or the
        // server answers — no server here, none of them started, the server's own silence — stays unadorned, again as there.
        // Every ask the server is not ready for is retried inside Forge (5s/10s/20s) so the model never sees a cold start as
        // "no such declaration".
        var outcome = await AskWithRetriesAsync<IReadOnlyList<WorkspaceSymbolInfo>>(
            async token =>
            {
                if (session.Client is { IsBusy: true })
                {
                    return new Attempt<IReadOnlyList<WorkspaceSymbolInfo>>(null, null, Retryable: true);
                }

                if (session.Client?.Capabilities is { SupportsWorkspaceSymbol: false })
                {
                    return new Attempt<IReadOnlyList<WorkspaceSymbolInfo>>(
                        null,
                        $"find_symbol: {Unsupported(session, "workspace/symbol", "find a symbol by name")}{Asked(others)}",
                        Retryable: false);
                }

                var symbols = await session.RequestWorkspaceSymbolsAsync(query, token).ConfigureAwait(false);
                if (symbols is null)
                {
                    var rawError = session.LastError;
                    if (rawError is not null && rawError.Contains("No Project", StringComparison.OrdinalIgnoreCase))
                    {
                        return new Attempt<IReadOnlyList<WorkspaceSymbolInfo>>(
                            null,
                            $"the {language.Id} language server has no loaded project for '{query}' "
                            + $"(e.g. no tsconfig/jsconfig); use `grep` to search declarations across the workspace or `file_symbols` on a known file.{Asked(others)}",
                            Retryable: false);
                    }

                    return NotReady(session)
                        ? new Attempt<IReadOnlyList<WorkspaceSymbolInfo>>(null, null, Retryable: true)
                        : new Attempt<IReadOnlyList<WorkspaceSymbolInfo>>(
                            null,
                            $"the language server did not answer for '{query}'{(FormatServerError(rawError) is { Length: > 0 } error ? $": {error}" : ".")}{Asked(others)}",
                            Retryable: false);
                }

                return Answer(session, symbols);
            },
            ct).ConfigureAwait(false);

        if (outcome.Retryable)
        {
            return new ToolResult(
                $"{(RetryExhausted("find_symbol", outcome.Session ?? session, "workspace/symbol"))}{Asked(others)}",
                IsError: true);
        }

        if (outcome.Failure is not null)
        {
            return new ToolResult(outcome.Failure, IsError: true);
        }

        var symbols = outcome.Value!;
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
            context,
            lines,
            lines.Count,
            $"no declaration of '{query}' in this workspace, as the {language.Id} language server sees it: it may index only the "
            + $"projects it loaded; `grep` for the name as a fallback.{Asked(others)}",
            // Attribution is about the workspace, not about who was reachable: the workspace has more than one server, so a
            // line the caller cannot attribute reads as the whole workspace's answer.
            served.Count > 1 ? HarnessMarkers.Fact($"from {language.Id}") : null);
    }

    /// <summary>The languages of a registry that a server serves, in id order — the candidates this tool can ask.</summary>
    private static List<LanguageDefinition> Served(LanguageRegistry registry) =>
        [.. registry.Languages.Where(static language => language.Server is not null).OrderBy(static language => language.Id, StringComparer.Ordinal)];

    /// <summary>The ids of those languages, comma separated, for the sentence that tells the caller what it may pass.</summary>
    private static string Ids(IEnumerable<LanguageDefinition> languages) => string.Join(", ", languages.Select(static language => language.Id));

    /// <summary>
    /// Why no server answered. For a named language that is one command; for the default, every candidate the call tried,
    /// because "one of them did not start" leaves the caller unable to tell which executable this machine is missing.
    /// </summary>
    private static string StartFailure(IReadOnlyCollection<LanguageDefinition> served, LanguageDefinition? chosen) =>
        chosen is not null
            ? $"the language server for '{chosen.DisplayName ?? chosen.Id}' could not be started ({chosen.Server!.Command}); "
                + "`shell` a build if you need a compile result instead."
            : "no language server in this workspace could be started, so a symbol cannot be found by name. Tried: "
                + $"{string.Join(", ", served.Select(static language => $"{language.Id} ({language.Server!.Command})"))}. "
                + "`grep` for the name, or install one and check .forge/languages.json.";

    /// <summary>
    /// The tail naming the other languages a caller could ask, empty when this one is all the workspace has: without it the
    /// caller reads one server's silence as the workspace's.
    /// </summary>
    private static string Asked(IReadOnlyCollection<LanguageDefinition> others) =>
        others.Count == 0 ? string.Empty : $" Also served here: {Ids(others)}; pass `language` to ask one of them.";

    /// <summary>
    /// Orders <paramref name="served"/> for omitted <c>language</c>: active workspace sessions first, then languages
    /// matching root project manifests/files (disambiguating TypeScript vs JavaScript when only JS/package.json or TS
    /// config is present), then remaining candidates in registry id order.
    /// </summary>
    private static List<LanguageDefinition> OrderCandidates(
        List<LanguageDefinition> served,
        LanguageSessionPool pool,
        string workspace)
    {
        if (served.Count <= 1)
        {
            return served;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var live in pool.Sessions)
        {
            if (!string.IsNullOrWhiteSpace(live.LanguageId)
                && string.Equals(WorkspacePath.ResolveRealPath(live.WorkspacePath), workspace, comparison))
            {
                active.Add(live.LanguageId);
            }
        }

        var matched = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(workspace))
        {
            try
            {
                var hasPackageJson = false;
                var hasJsConfig = false;
                var hasTsSignal = false;
                var hasJsSignal = false;
                var rootExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var entry in Directory.EnumerateFiles(workspace))
                {
                    var name = Path.GetFileName(entry);
                    var ext = Path.GetExtension(entry);
                    if (!string.IsNullOrEmpty(ext))
                    {
                        rootExtensions.Add(ext);
                    }

                    if (string.Equals(name, "package.json", StringComparison.OrdinalIgnoreCase))
                    {
                        hasPackageJson = true;
                    }
                    else if (string.Equals(name, "jsconfig.json", StringComparison.OrdinalIgnoreCase))
                    {
                        hasJsConfig = true;
                    }
                    else if (string.Equals(name, "tsconfig.json", StringComparison.OrdinalIgnoreCase)
                        || (name.StartsWith("tsconfig.", StringComparison.OrdinalIgnoreCase)
                            && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                        || ext.Equals(".ts", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".tsx", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".mts", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".cts", StringComparison.OrdinalIgnoreCase))
                    {
                        hasTsSignal = true;
                    }
                    else if (ext.Equals(".js", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".jsx", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".mjs", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".cjs", StringComparison.OrdinalIgnoreCase))
                    {
                        hasJsSignal = true;
                    }
                    else if (ext.Equals(".sln", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
                    {
                        matched.TryAdd("csharp", 0);
                    }
                    else if (string.Equals(name, "Cargo.toml", StringComparison.OrdinalIgnoreCase))
                    {
                        matched.TryAdd("rust", 0);
                    }
                    else if (string.Equals(name, "go.mod", StringComparison.OrdinalIgnoreCase))
                    {
                        matched.TryAdd("go", 0);
                    }
                    else if (string.Equals(name, "pyproject.toml", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "requirements.txt", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "setup.py", StringComparison.OrdinalIgnoreCase))
                    {
                        matched.TryAdd("python", 0);
                    }
                    else if (string.Equals(name, "pom.xml", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "build.gradle", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "build.gradle.kts", StringComparison.OrdinalIgnoreCase))
                    {
                        matched.TryAdd("java", 0);
                    }
                }

                if (hasTsSignal)
                {
                    matched["typescript"] = 0;
                    if (hasJsSignal || hasPackageJson || hasJsConfig)
                    {
                        matched.TryAdd("javascript", 1);
                    }
                }
                else if (hasJsSignal || hasPackageJson || hasJsConfig)
                {
                    matched["javascript"] = 0;
                    matched.TryAdd("typescript", 1);
                }

                if (rootExtensions.Count > 0)
                {
                    foreach (var language in served)
                    {
                        if (matched.ContainsKey(language.Id))
                        {
                            continue;
                        }

                        foreach (var extension in language.Extensions)
                        {
                            if (rootExtensions.Contains(extension))
                            {
                                matched[language.Id] = 2;
                                break;
                            }
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLogs.Editor.ZLogDebug($"find_symbol: workspace scan skipped for '{workspace}': {exception.Message}");
            }
        }

        if (active.Count == 0 && matched.Count == 0)
        {
            return served;
        }

        var ordered = new List<LanguageDefinition>(served);
        ordered.Sort((left, right) =>
        {
            var leftActive = active.Contains(left.Id) ? 0 : 1;
            var rightActive = active.Contains(right.Id) ? 0 : 1;
            if (leftActive != rightActive)
            {
                return leftActive.CompareTo(rightActive);
            }

            var leftMatch = matched.TryGetValue(left.Id, out var lm) ? lm : int.MaxValue;
            var rightMatch = matched.TryGetValue(right.Id, out var rm) ? rm : int.MaxValue;
            if (leftMatch != rightMatch)
            {
                return leftMatch.CompareTo(rightMatch);
            }

            return string.CompareOrdinal(left.Id, right.Id);
        });
        return ordered;
    }

}

/// <summary>
/// <c>find_references</c>: every place the symbol at a position is used — the impact surface a change has, which is the one
/// question <c>grep</c> answers worst (same-named members of other types, comments, string literals).
/// </summary>
internal sealed class FindReferencesTool(LanguageSessionPool pool, Func<ToolOptions> options, Func<TimeSpan, CancellationToken, Task> wait)
    : CodeTool(
        pool,
        options,
        "find_references",
        "List all semantic uses of the symbol at a file position plus its declaration (`includeDeclaration: true`), as sorted `path:line:col`. "
        + "`symbol` is the identifier on `line`; omit it when you pass `column` from a `path:line:col` result. "
        + "Use before changing signatures/contracts.",
        PositionSchema,
        wait)
{
    protected override async ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
    {
        var workspace = Workspace(context);
        var (path, line, symbol, column) = Position(arguments, context);
        var requested = Display(workspace, path);
        var at = 0;
        var resolvedLine = line;
        var resolvedSymbol = symbol ?? string.Empty;
        var subject = symbol is { Length: > 0 } ? $"'{symbol}'" : $"column {column} of line {line}";

        var outcome = await AskWithRetriesAsync<IReadOnlyList<LspLocation>>(
            async token => await AskDocumentAsync<IReadOnlyList<LspLocation>>(
                workspace,
                path,
                async (session, document, innerToken) =>
                {
                    if (session.Client?.Capabilities is { SupportsReferences: false })
                    {
                        return new Attempt<IReadOnlyList<LspLocation>>(
                            null,
                            $"find_references: {Unsupported(session, "textDocument/references", $"list what uses {subject}")}",
                            Retryable: false);
                    }

                    int offset;
                    try
                    {
                        var located = Locate(document.Snapshot, line, symbol, requested, column);
                        offset = located.Offset;
                        resolvedLine = located.Line;
                        at = located.Column;
                        resolvedSymbol = located.Symbol;
                    }
                    catch (ToolArgumentException exception)
                    {
                        return new Attempt<IReadOnlyList<LspLocation>>(
                            null,
                            ToolArgumentError.Refusal(Definition.Name, exception.Message),
                            Retryable: false);
                    }

                    return Answer(
                        session,
                        await session.RequestReferencesAsync(document, offset, includeDeclaration: true, innerToken).ConfigureAwait(false));
                },
                token).ConfigureAwait(false),
            ct).ConfigureAwait(false);

        if (outcome.Retryable)
        {
            return new ToolResult(RetryExhausted("find_references", outcome.Session, "textDocument/references"), IsError: true);
        }

        if (outcome.Failure is not null)
        {
            return new ToolResult(outcome.Failure, IsError: true);
        }

        if (outcome.Value is not { } references)
        {
            return new ToolResult("the language server did not answer.", IsError: true);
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
            context,
            lines,
            lines.Count,
            $"no references to '{resolvedSymbol}' at {requested}:{resolvedLine}:{at}, and the declaration itself was included in the request. "
            + "The server answers only for a symbol it has bound; `find_symbol` or `grep` may still locate it.");
    }
}
