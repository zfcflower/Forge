using System.Globalization;
using System.Text;
using CushtyUI;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Editor.Highlighting;
using Forge.Editor.Languages;
using Forge.Editor.Lsp;
using Forge.Editor.Text;
using EditorTextDocument = Forge.Editor.Text.TextDocument;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private sealed class CodeLspReferenceRow
    {
        public required string Display { get; init; }
        public required string FullPath { get; init; }
        public required int Line { get; init; }
        public required int EndLine { get; init; }
    }

    private sealed class CodeLspSymbolRow
    {
        public required string Display { get; init; }
        public required int Line { get; init; }
        public required int Column { get; init; }
    }

    private sealed class CodeLspWorkspaceSymbolRow
    {
        public required string Display { get; init; }
        public required string Detail { get; init; }
        public required string FullPath { get; init; }
        public required int Line { get; init; }
        public required int EndLine { get; init; }
    }

    private sealed class CodeLspDocument
    {
        public required CodeTabState State { get; init; }
        public required EditorTextDocument Document { get; init; }
        public required string FullPath { get; init; }
        public required string WorkspacePath { get; init; }
        public CancellationTokenSource Cts { get; } = new();
        public LanguageSessionPool? Pool;
        public LanguageSession? Session;
        public bool Attached;
        public bool AttachStarted;
        public bool AttachScheduled;
        public double AttachDueTime;
        public bool Disposed;
        public string StatusLabel { get; set; } = "starting";
        public string ServerLine { get; set; } = string.Empty;
        public string NoticeLine { get; set; } = string.Empty;
        public string BannerLine { get; set; } = string.Empty;
        public bool BannerDismissed;
        public int DiagnosticsFilter;
        public bool SignatureOpen;
        public SignatureHelp? Signature;
        public int SignatureIndex;
        public bool WorkspaceSymbolOpen;
        public TextEditor WorkspaceSymbolEditor { get; } = new() { Multiline = false };
        public List<CodeLspWorkspaceSymbolRow> WorkspaceSymbolRows { get; set; } = [];
        public int WorkspaceSymbolIndex;
        public long WorkspaceSymbolGeneration;
        public IReadOnlyList<LspDiagnostic> Diagnostics { get; set; } = [];
        public List<TextMark> Marks { get; set; } = [];
        public int ErrorCount;
        public int WarningCount;
        public int InfoCount;
        public int HintCount;
        public string? LastResultId;
        public long DiagnosticsGeneration;
        public long CompletionGeneration;
        public List<TextMatch> HighlightMatches { get; set; } = [];
        public long HighlightGeneration;
        public SemanticLineIndex SemanticIndex { get; set; } = SemanticLineIndex.Empty;
        public long SemanticGeneration;
        public bool SemanticScheduled;
        public double SemanticDueTime;
        public ForgeInlayHintIndex InlayHints { get; set; } = ForgeInlayHintIndex.Empty;
        public (int Start, int End)? FetchedInlayRange;
        public long InlayGeneration;
        public bool InlayScheduled;
        public double InlayDueTime;
        public int LinePointerBlock = -1;
        public int HoverIdleOffset = -1;
        public long? HoverIdleInlayKey;
        public int HoverIdleInlayPart;
        public bool HoverIdleScheduled;
        public double HoverIdleDueTime;
        public bool HoverCloseScheduled;
        public double HoverCloseDueTime;
        public int HoverAnchorOffset = -1;
        public int HoverAnchorStart = -1;
        public int HoverAnchorEnd = -1;
        public int HoverStartLine = -1;
        public long? HoverInlayKey;
        public ForgeLspTarget? HoverInlayTarget;
        public string HoverInlayText = string.Empty;
        public bool HoverIsMarkdown = true;
        public bool HoverShowDefinition = true;
        public bool HoverShowReferences = true;
        public int HoverRequestVersion = -1;
        public int HoverPendingOffset = -1;
        public long HoverRequestGeneration;
        public string HoverText { get; set; } = string.Empty;
        public MarkdownDocument? HoverDocument { get; set; }
        public PointerState HoverCardPointer { get; } = new();
        public bool HoverOpen;
        public float HoverOpacity = 1f;
        public float HoverFadeFrom = 1f;
        public float HoverFadeTo = 1f;
        public double HoverFadeStart;
        public double HoverFadeEnd;
        public bool HoverFadeActive;
        public bool HoverFadeClosing;
        public List<CompletionItem> CompletionItems { get; set; } = [];
        public List<CompletionItem> CompletionAllItems { get; set; } = [];
        public int CompletionIndex;
        public int CompletionStart;
        public int CompletionVersion = -1;
        public bool CompletionOpen;
        public bool CompletionPending;
        public List<CodeLspReferenceRow> ReferenceRows { get; set; } = [];
        public bool ReferencesOpen;
        public List<LspCodeAction> CodeActions { get; set; } = [];
        public bool CodeActionsOpen;
        public bool HasCodeActions;
        public int CodeActionRangeStart = -1;
        public int CodeActionRangeEnd = -1;
        public bool CodeActionScheduled;
        public double CodeActionDueTime;
        public long CodeActionGeneration;
        public List<CodeLspSymbolRow> SymbolRows { get; set; } = [];
        public bool SymbolsOpen;
        public bool DiagnosticsOpen;
        public float DiagnosticsPanelHeight = 320f;
        public float DiagnosticsPanelDragStartHeight;
        public readonly PointerDrag DiagnosticsPanelDrag = new();
        public bool RenameOpen;
        public int RenameOffset;
        public int RenameVersion = -1;
        public string RenamePlaceholder { get; set; } = string.Empty;
        public readonly TextEditor RenameEditor = new() { Multiline = false };
    }

    private readonly Dictionary<CodeTabState, CodeLspDocument> _codeLspDocuments = [];
    private LanguageSessionPool? _codeLspPool;
    private Task<LanguageSessionPool>? _codeLspPoolTask;
    private int _uiThreadId = Environment.CurrentManagedThreadId;

    private Task<T> RunOnUiThreadAsync<T>(Func<T> action)
    {
        if (_isDisposing)
        {
            return Task.FromException<T>(new ObjectDisposedException(nameof(ForgeWorkbenchPrototypeApp)));
        }

        if (Environment.CurrentManagedThreadId == _uiThreadId)
        {
            try
            {
                return Task.FromResult(action());
            }
            catch (Exception ex)
            {
                return Task.FromException<T>(ex);
            }
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        EnqueueUiUpdate(() =>
        {
            try
            {
                tcs.TrySetResult(action());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    private Task RunOnUiThreadAsync(Action action)
    {
        if (_isDisposing)
        {
            return Task.FromException(new ObjectDisposedException(nameof(ForgeWorkbenchPrototypeApp)));
        }

        if (Environment.CurrentManagedThreadId == _uiThreadId)
        {
            try
            {
                action();
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EnqueueUiUpdate(() =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    private static string NewLineStyleOf(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                return i > 0 && text[i - 1] == '\r' ? "\r\n" : "\n";
            }
        }

        return "\n";
    }

    private static string NormalizeNewlinesTo(string text, string newLine)
    {
        if (text.Length == 0 || (!text.Contains('\n') && !text.Contains('\r')))
        {
            return text;
        }

        var builder = new StringBuilder(text.Length + 16);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch is '\r' or '\n')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                builder.Append(newLine);
            }
            else
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    private static void CloseCodeLspCompletion(CodeTabState state, CodeLspDocument doc)
    {
        doc.CompletionOpen = false;
        doc.CompletionPending = false;
        doc.CompletionItems = [];
        doc.CompletionAllItems = [];
        state.Editor.Suggesting = false;
    }

    private static void DismissCodeLspCompletion(CodeLspDocument doc)
    {
        Interlocked.Increment(ref doc.CompletionGeneration);
        CloseCodeLspCompletion(doc.State, doc);
    }

    private void ClearCompletionPending(CodeLspDocument doc, long generation)
    {
        if (doc.Disposed || generation != Interlocked.Read(ref doc.CompletionGeneration))
        {
            return;
        }

        EnqueueUiUpdate(() =>
        {
            if (!doc.Disposed && generation == Interlocked.Read(ref doc.CompletionGeneration))
            {
                doc.CompletionPending = false;
            }
        });
    }

    private void CloseCodeLspCompletionForState(CodeTabState state)
    {
        if (!_codeLspDocuments.TryGetValue(state, out var doc) || doc.Disposed)
        {
            return;
        }

        var wasOpen = doc.CompletionOpen || doc.CompletionPending || state.Editor.Suggesting;
        Interlocked.Increment(ref doc.CompletionGeneration);
        CloseCodeLspCompletion(state, doc);
        if (wasOpen)
        {
            Invalidate();
        }
    }

    private void CloseCodeLspCodeActionsForState(CodeTabState state)
    {
        if (!_codeLspDocuments.TryGetValue(state, out var doc) || doc.Disposed)
        {
            return;
        }

        doc.HasCodeActions = false;
        doc.CodeActionsOpen = false;
        doc.CodeActionGeneration++;
        doc.CodeActionScheduled = false;
        Invalidate();
    }

    private CodeLspDocument GetOrCreateCodeLspDocument(CodeTabState state)
    {
        if (_codeLspDocuments.TryGetValue(state, out var existing))
        {
            return existing;
        }

        var fullPath = string.IsNullOrWhiteSpace(state.FullPath) ? state.RelativePath : state.FullPath;
        var workspace = state.WorkspaceRoot
            ?? _activeLiveSession?.WorkspacePath
            ?? _backend?.Paths.WorkspaceDirectory
            ?? (Path.GetDirectoryName(fullPath) is { Length: > 0 } dir ? dir : ".");
        var document = new EditorTextDocument(state.Editor.Value, fullPath, maxUndoEntries: 1);
        var doc = new CodeLspDocument
        {
            State = state,
            Document = document,
            FullPath = fullPath,
            WorkspacePath = workspace,
        };
        _codeLspDocuments[state] = doc;
        return doc;
    }

    private bool HasCodeActionsForState(CodeTabState state) =>
        !state.IsReadOnly && _codeLspDocuments.TryGetValue(state, out var doc) && !doc.Disposed && doc.HasCodeActions;

    private bool IsLspStateDisplayed(CodeTabState state)
    {
        for (var i = 0; i < _previewTabs.Count; i++)
        {
            var tab = _previewTabs[i];
            if (ReferenceEquals(tab.Code, state) && (tab.IsFloating || ReferenceEquals(tab, ActivePreviewTab)))
            {
                return true;
            }
        }

        return false;
    }

    private void EnsureCodeLspForState(CodeTabState state)
    {
        var doc = GetOrCreateCodeLspDocument(state);
        if (doc.Disposed || !IsLspStateDisplayed(state))
        {
            return;
        }

        EnsureCodeFoldingForState(state);
        if (doc.AttachStarted)
        {
            if (doc.SemanticScheduled && doc.Session is not null)
            {
                At(doc.SemanticDueTime, CodeLspSemanticDueCommand);
            }

            if (doc.InlayScheduled && doc.Session is not null)
            {
                At(doc.InlayDueTime, CodeLspInlayDueCommand);
            }

            if (doc.HoverIdleScheduled)
            {
                At(doc.HoverIdleDueTime, CodeLspHoverIdleDueCommand);
            }

            if (doc.HoverCloseScheduled)
            {
                At(doc.HoverCloseDueTime, CodeLspHoverCloseDueCommand);
            }

            if (doc.CodeActionScheduled && doc.Session is not null)
            {
                At(doc.CodeActionDueTime, CodeLspCodeActionDueCommand);
            }

            if (doc.HoverFadeActive)
            {
                At(Math.Min(Now + 0.016, doc.HoverFadeEnd), CodeLspHoverFadeDueCommand);
            }

            return;
        }

        // Old FileDocumentView activation quiet period: a server starts once the tab is still on screen after 300 ms,
        // so clicking through files never launches a server per file passed over.
        if (!doc.AttachScheduled)
        {
            doc.AttachScheduled = true;
            doc.AttachDueTime = Now + 0.3;
        }

        // CushtyUI timers only live while each render asks for them again.
        At(doc.AttachDueTime, CodeLspAttachDueCommand);
    }

    [Command]
    private void CodeLspSemanticDue()
    {
        var now = Now;
        foreach (var doc in _codeLspDocuments.Values)
        {
            if (doc.Disposed || !doc.SemanticScheduled || doc.Session is null)
            {
                continue;
            }

            if (now + 0.001 < doc.SemanticDueTime)
            {
                Invalidate();
                continue;
            }

            doc.SemanticScheduled = false;
            RequestCodeLspSemanticTokens(doc);
        }
    }

    private void ScheduleCodeLspSemanticTokens(CodeLspDocument doc)
    {
        if (doc.Disposed || doc.Session is not { } session || session.Client?.Capabilities is not { SemanticTokens: not null })
        {
            return;
        }

        doc.SemanticScheduled = true;
        doc.SemanticDueTime = Now + 0.2;
    }

    private void RequestCodeLspSemanticTokens(CodeLspDocument doc)
    {
        if (doc.Disposed || doc.Session is not { } session || session.Client?.Capabilities is not { SemanticTokens: not null })
        {
            return;
        }

        doc.SemanticScheduled = false;
        SyncCodeLspText(doc.State);
        var generation = Interlocked.Increment(ref doc.SemanticGeneration);
        _ = RequestLspSemanticTokensAsync(doc, session, generation);
    }

    private async Task RequestLspSemanticTokensAsync(CodeLspDocument doc, LanguageSession session, long generation)
    {
        try
        {
            var answer = await session.RequestSemanticTokensWithSnapshotAsync(doc.Document, doc.Cts.Token).ConfigureAwait(false);
            if (answer is not { } received || doc.Disposed || generation != Interlocked.Read(ref doc.SemanticGeneration))
            {
                return;
            }

            var encoding = session.Client?.PositionEncoding ?? received.Snapshot.PositionEncoding;
            var index = SemanticTokenMap.ToLineIndex(received.Result, received.Snapshot, encoding, doc.SemanticIndex);
            if (doc.Disposed || generation != Interlocked.Read(ref doc.SemanticGeneration))
            {
                return;
            }

            EnqueueUiUpdate(() =>
            {
                if (doc.Disposed || generation != Interlocked.Read(ref doc.SemanticGeneration))
                {
                    return;
                }

                doc.SemanticIndex = index;
                RebuildCodeDisplayRuns(doc.State);
                Invalidate();
            });
        }
        catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
        {
            Forge.Logging.ForgeLog.Debug("lsp", $"operation cancelled for '{doc.FullPath}'");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"semantic tokens failed for '{doc.FullPath}': {ex.Message}");
        }
    }

    private static int SemanticTokenLook(TokenCategory category) => TokenCategoryGroups.Group(category) switch
    {
        TokenCategoryGroup.None => -1,
        TokenCategoryGroup.Invalid => 9,
        var group => (int)group,
    };

    private static void AppendStyledRun(List<StyledRun> runs, int start, int length, int look)
    {
        if (length <= 0)
        {
            return;
        }

        if (runs.Count > 0)
        {
            var last = runs[^1];
            if (last.Start + last.Length == start && last.Look == look)
            {
                runs[^1] = new StyledRun(last.Start, last.Length + length, look);
                return;
            }
        }

        runs.Add(new StyledRun(start, length, look));
    }

    private void RebuildCodeDisplayRuns(CodeTabState state)
    {
        if (!_codeLspDocuments.TryGetValue(state, out var doc) || doc.Disposed || doc.SemanticIndex.IsEmpty)
        {
            state.UseDisplayRuns = false;
            state.DisplayRuns.Clear();
            state.SemanticRuns.Clear();
            return;
        }

        var snapshot = doc.Document.Snapshot;
        var index = doc.SemanticIndex;
        var semanticRuns = state.SemanticRuns;
        semanticRuns.Clear();
        var lines = Math.Min(index.LineCount, snapshot.LineCount);
        for (var line = 0; line < lines; line++)
        {
            var tokens = index.GetLine(line);
            if (tokens.IsEmpty)
            {
                continue;
            }

            var lineStart = snapshot.GetLineStart(line);
            var lineEnd = snapshot.GetLineEnd(line);
            for (var t = 0; t < tokens.Length; t++)
            {
                var token = tokens[t];
                var look = SemanticTokenLook(token.Category);
                if (look < 0)
                {
                    continue;
                }

                var start = lineStart + token.Start;
                if (start >= lineEnd)
                {
                    continue;
                }

                var end = Math.Min(lineEnd, start + token.Length);
                if (end <= start)
                {
                    continue;
                }

                semanticRuns.Add(new StyledRun(start, end - start, look));
            }
        }

        var displayRuns = state.DisplayRuns;
        displayRuns.Clear();
        var syntaxRuns = state.SyntaxRuns;
        int cursor = 0, syntaxIndex = 0, semanticIndex = 0;
        while (true)
        {
            while (syntaxIndex < syntaxRuns.Count && syntaxRuns[syntaxIndex].Start + syntaxRuns[syntaxIndex].Length <= cursor)
            {
                syntaxIndex++;
            }

            while (semanticIndex < semanticRuns.Count && semanticRuns[semanticIndex].Start + semanticRuns[semanticIndex].Length <= cursor)
            {
                semanticIndex++;
            }

            var hasSyntax = syntaxIndex < syntaxRuns.Count;
            var hasSemantic = semanticIndex < semanticRuns.Count;
            if (!hasSyntax && !hasSemantic)
            {
                break;
            }

            var syntaxStart = hasSyntax ? syntaxRuns[syntaxIndex].Start : int.MaxValue;
            var semanticStart = hasSemantic ? semanticRuns[semanticIndex].Start : int.MaxValue;
            if (syntaxStart > cursor && semanticStart > cursor)
            {
                cursor = Math.Min(syntaxStart, semanticStart);
                continue;
            }

            if (hasSemantic && semanticStart <= cursor)
            {
                var semanticEnd = semanticRuns[semanticIndex].Start + semanticRuns[semanticIndex].Length;
                if (semanticEnd <= cursor)
                {
                    semanticIndex++;
                    continue;
                }

                AppendStyledRun(displayRuns, cursor, semanticEnd - cursor, semanticRuns[semanticIndex].Look);
                cursor = semanticEnd;
                continue;
            }

            if (hasSyntax && syntaxStart <= cursor)
            {
                var syntaxEnd = syntaxRuns[syntaxIndex].Start + syntaxRuns[syntaxIndex].Length;
                if (syntaxEnd <= cursor)
                {
                    syntaxIndex++;
                    continue;
                }

                var end = syntaxEnd;
                if (hasSemantic && semanticStart < end)
                {
                    end = semanticStart;
                }

                AppendStyledRun(displayRuns, cursor, end - cursor, syntaxRuns[syntaxIndex].Look);
                cursor = end;
                continue;
            }

            cursor++;
        }

        state.UseDisplayRuns = displayRuns.Count > 0;
    }

    private void StartCodeLspNow(CodeLspDocument doc)
    {
        if (doc.Disposed || doc.AttachStarted)
        {
            return;
        }

        doc.AttachScheduled = false;
        doc.AttachStarted = true;
        _ = AttachCodeLspAsync(doc);
    }

    [Command]
    private void CodeLspAttachDue()
    {
        var now = Now;
        foreach (var doc in _codeLspDocuments.Values)
        {
            if (doc.Disposed || doc.AttachStarted || !doc.AttachScheduled)
            {
                continue;
            }

            if (now + 0.001 < doc.AttachDueTime)
            {
                Invalidate();
                continue;
            }

            doc.AttachScheduled = false;
            if (IsLspStateDisplayed(doc.State))
            {
                doc.AttachStarted = true;
                _ = AttachCodeLspAsync(doc);
            }
        }
    }

    private Task<LanguageSessionPool> GetCodeLspPoolAsync() => _codeLspPoolTask ??= CreateCodeLspPoolAsync();

    private async Task<LanguageSessionPool> CreateCodeLspPoolAsync()
    {
        var registry = await LanguageRegistry.LoadAsync(null).ConfigureAwait(false);
        IReadOnlyList<DiscoveredLanguageServer> discovered = [];
        try
        {
            discovered = LanguageServerDiscovery.Discover();
            registry = registry.WithDiscoveredServers(discovered);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", "language server discovery failed: " + ex.Message);
        }

        var discoveredSnapshot = discovered;
        ValueTask<LanguageRegistry> ResolveWorkspace(string workspace, CancellationToken ct) =>
            ResolveWorkspaceLanguagesAsync(workspace, discoveredSnapshot, ct);

        var pool = new LanguageSessionPool(registry, new LanguageSessionPoolOptions
        {
            Log = static message => Forge.Logging.ForgeLog.Warn("lsp", message),
            RegistryForWorkspace = ResolveWorkspace,
        });
        if (Volatile.Read(ref _disposedFlag) != 0 || _isDisposing)
        {
            pool.Abort();
            return pool;
        }

        Volatile.Write(ref _codeLspPool, pool);
        return pool;
    }

    private static async ValueTask<LanguageRegistry> ResolveWorkspaceLanguagesAsync(
        string workspace,
        IReadOnlyList<DiscoveredLanguageServer> discovered,
        CancellationToken ct)
    {
        var loaded = await LanguageRegistry.LoadAsync(workspace, ct: ct).ConfigureAwait(false);
        return loaded.WithDiscoveredServers(discovered);
    }

    private async Task AttachCodeLspAsync(CodeLspDocument doc)
    {
        try
        {
            var pool = await GetCodeLspPoolAsync().ConfigureAwait(false);
            doc.Pool = pool;
            var registry = await pool.GetRegistryAsync(doc.WorkspacePath, doc.Cts.Token).ConfigureAwait(false);
            var language = registry.DetectByPath(doc.FullPath);
            var languageId = language?.Id ?? registry.DetectLanguageId(doc.FullPath);
            if (language is null || languageId is null)
            {
                EnqueueUiUpdate(() =>
                {
                    doc.StatusLabel = "no language";
                    doc.NoticeLine = Loc.Instance["files.editorLsp.none"];
                    Invalidate();
                });
                return;
            }

            doc.Document.LanguageId = languageId;
            var session = await pool.OpenDocumentAsync(doc.WorkspacePath, doc.Document, doc.Cts.Token).ConfigureAwait(false);
            if (session is null)
            {
                EnqueueUiUpdate(() =>
                {
                    doc.StatusLabel = "unavailable";
                    doc.NoticeLine = Loc.Instance["files.lsp.stopped"];
                    doc.BannerLine = Loc.Instance.Format("files.lsp.banner.stopped", languageId, Loc.Instance["files.lsp.stopped"]);
                    Invalidate();
                });
                return;
            }

            if (doc.Disposed || doc.Cts.IsCancellationRequested)
            {
                await pool.CloseDocumentAsync(doc.WorkspacePath, doc.Document, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            EnqueueUiUpdate(() =>
            {
                if (doc.Disposed || doc.Cts.IsCancellationRequested)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await pool.CloseDocumentAsync(doc.WorkspacePath, doc.Document, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            Forge.Logging.ForgeLog.Warn("lsp", $"closing cancelled document failed: {ex.Message}");
                        }
                    });
                    return;
                }

                doc.Session = session;
                doc.Attached = true;
                doc.StatusLabel = "running";
                session.DiagnosticsChanged += OnLspSessionDiagnosticsChanged;
                session.DiagnosticsRefreshRequested += OnLspSessionDiagnosticsRefreshRequested;
                session.SemanticTokensRefreshRequested += OnLspSessionSemanticTokensRefreshRequested;
                session.InlayHintsRefreshRequested += OnLspSessionInlayHintsRefreshRequested;
                session.CodeActionsRefreshRequested += OnLspSessionCodeActionsRefreshRequested;
                session.StateChanged += OnLspSessionStateChanged;
                session.BusyChanged += OnLspSessionBusyChanged;
                doc.DiagnosticsOpen = false;
                doc.ServerLine = FormatLspServerLine(session);
                doc.NoticeLine = string.Empty;
                doc.BannerLine = string.Empty;
                if (session.Diagnostics.GetForPath(doc.FullPath) is { } current
                    && (current.Version is not { } version || version == doc.Document.Snapshot.Version))
                {
                    ApplyLspDiagnostics(doc, current.Diagnostics);
                }

                RequestCodeLspHighlights(doc.State);
                RequestCodeLspSemanticTokens(doc);
                ScheduleCodeLspInlayHints(doc, immediate: true);
                ScheduleCodeFolding(doc.State, immediate: true);
                doc.CodeActionRangeStart = -1;
                doc.CodeActionRangeEnd = -1;
                ScheduleCodeLspCodeActions(doc.State, immediate: true);
                Invalidate();
                _ = PullLspDiagnosticsAsync(doc);
            });
        }
        catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
        {
            Forge.Logging.ForgeLog.Debug("lsp", $"operation cancelled for '{doc.FullPath}'");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"attaching LSP to '{doc.FullPath}' failed: {ex.Message}");
            EnqueueUiUpdate(() =>
            {
                doc.StatusLabel = "unavailable";
                doc.NoticeLine = Loc.Instance.Format("files.lsp.unavailable", ex.Message);
                doc.BannerLine = doc.NoticeLine;
                Invalidate();
            });
        }
    }

    private static string FormatLspServerLine(LanguageSession session)
    {
        var origin = session.Options.ServerOrigin;
        if (string.IsNullOrWhiteSpace(origin))
        {
            return string.Empty;
        }

        var name = Path.GetFileName(session.Launch.Command);
        var args = session.Launch.Arguments;
        var stem = Path.GetFileNameWithoutExtension(name);
        if (args is { Count: > 0 }
            && (string.Equals(stem, "dotnet", StringComparison.OrdinalIgnoreCase)
                || string.Equals(stem, "node", StringComparison.OrdinalIgnoreCase)))
        {
            name = Path.GetFileName(args[0]);
        }

        return Loc.Instance.Format("files.lsp.server", name, origin);
    }

    private void OnLspSessionBusyChanged(object? sender, bool busy)
    {
        if (sender is not LanguageSession session)
        {
            return;
        }

        EnqueueUiUpdate(() =>
        {
            foreach (var doc in _codeLspDocuments.Values)
            {
                if (!ReferenceEquals(doc.Session, session))
                {
                    continue;
                }

                doc.NoticeLine = busy ? Loc.Instance["files.lsp.loading"] : string.Empty;
                doc.ServerLine = FormatLspServerLine(session);
                Invalidate();
            }
        });
    }

    private void OnLspSessionDiagnosticsChanged(object? sender, DiagnosticsChangedEventArgs e)
    {
        if (sender is not LanguageSession session)
        {
            return;
        }

        var uri = e.Snapshot.Uri;
        var diagnostics = e.Snapshot.Diagnostics;
        EnqueueUiUpdate(() =>
        {
            foreach (var doc in _codeLspDocuments.Values)
            {
                if (!ReferenceEquals(doc.Session, session))
                {
                    continue;
                }

                if (!LspUri.SameFile(uri, doc.FullPath))
                {
                    continue;
                }

                if (e.Snapshot.Version is { } version && version != doc.Document.Snapshot.Version)
                {
                    continue;
                }

                ApplyLspDiagnostics(doc, e.Removed ? [] : diagnostics);
            }
        });
    }

    private void OnLspSessionSemanticTokensRefreshRequested(object? sender, EventArgs e)
    {
        if (sender is not LanguageSession session)
        {
            return;
        }

        EnqueueUiUpdate(() =>
        {
            foreach (var doc in _codeLspDocuments.Values)
            {
                if (ReferenceEquals(doc.Session, session))
                {
                    ScheduleCodeLspSemanticTokens(doc);
                }
            }

            Invalidate();
        });
    }

    private void OnLspSessionDiagnosticsRefreshRequested(object? sender, EventArgs e)
    {
        if (sender is not LanguageSession session)
        {
            return;
        }

        EnqueueUiUpdate(() =>
        {
            foreach (var doc in _codeLspDocuments.Values)
            {
                if (ReferenceEquals(doc.Session, session))
                {
                    _ = PullLspDiagnosticsAsync(doc);
                }
            }
        });
    }

    private void OnLspSessionStateChanged(object? sender, EventArgs e)
    {
        if (sender is not LanguageSession session)
        {
            return;
        }

        EnqueueUiUpdate(() =>
        {
            foreach (var doc in _codeLspDocuments.Values)
            {
                if (!ReferenceEquals(doc.Session, session))
                {
                    continue;
                }

                doc.StatusLabel = session.State switch
                {
                    LanguageSessionState.Running => "running",
                    LanguageSessionState.Starting => "starting",
                    LanguageSessionState.Unavailable => "unavailable",
                    LanguageSessionState.Disposed => "closed",
                    _ => "stopped",
                };
                if (session.State == LanguageSessionState.Running)
                {
                    doc.ServerLine = FormatLspServerLine(session);
                    doc.NoticeLine = string.Empty;
                    RequestCodeLspHighlights(doc.State);
                    RequestCodeLspSemanticTokens(doc);
                    ScheduleCodeLspInlayHints(doc, immediate: true);
                    ScheduleCodeFolding(doc.State, immediate: true);
                    doc.CodeActionRangeStart = -1;
                    doc.CodeActionRangeEnd = -1;
                    ScheduleCodeLspCodeActions(doc.State, immediate: true);
                }
                else
                {
                    doc.InlayScheduled = false;
                    doc.InlayHints = ForgeInlayHintIndex.Empty;
                    doc.HasCodeActions = false;
                    doc.CodeActionScheduled = false;
                    doc.CodeActionGeneration++;
                    if (session.State == LanguageSessionState.Unavailable)
                    {
                        var reason = session.LastError ?? Loc.Instance["files.lsp.stopped"];
                        doc.NoticeLine = Loc.Instance.Format("files.lsp.unavailable", reason);
                        doc.BannerLine = doc.NoticeLine;
                    }
                }

                Invalidate();
            }
        });
    }

    private async Task PullLspDiagnosticsAsync(CodeLspDocument doc)
    {
        var session = doc.Session;
        if (session is null || doc.Disposed)
        {
            return;
        }

        var caps = session.Client?.Capabilities;
        if (caps is not { SupportsDiagnosticPull: true })
        {
            return;
        }

        var generation = Interlocked.Increment(ref doc.DiagnosticsGeneration);
        try
        {
            var pulled = await session.RequestDiagnosticsAsync(doc.Document, doc.LastResultId, doc.Cts.Token).ConfigureAwait(false);
            if (pulled is null || pulled.Unchanged || doc.Disposed)
            {
                return;
            }

            doc.LastResultId = pulled.ResultId;
            session.PublishDiagnostics(LspUri.FromPath(doc.FullPath), doc.Document.Version, pulled.Items);
            EnqueueUiUpdate(() =>
            {
                if (generation == Interlocked.Read(ref doc.DiagnosticsGeneration) && !doc.Disposed)
                {
                    ApplyLspDiagnostics(doc, pulled.Items);
                }
            });
        }
        catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
        {
            Forge.Logging.ForgeLog.Debug("lsp", $"operation cancelled for '{doc.FullPath}'");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"diagnostics request failed for '{doc.FullPath}': {ex.Message}");
        }
    }

    private void ApplyLspDiagnostics(CodeLspDocument doc, IReadOnlyList<LspDiagnostic> diagnostics)
    {
        doc.Diagnostics = diagnostics;
        var snapshot = doc.Document.Snapshot;
        var encoding = doc.Session?.PositionEncoding ?? snapshot.PositionEncoding;
        var marks = new List<TextMark>(diagnostics.Count);
        var errors = 0;
        var warnings = 0;
        var infos = 0;
        var hints = 0;
        for (var i = 0; i < diagnostics.Count; i++)
        {
            var diagnostic = diagnostics[i];
            switch (diagnostic.Severity)
            {
                case DiagnosticSeverity.Error:
                    errors++;
                    break;
                case DiagnosticSeverity.Warning:
                    warnings++;
                    break;
                case DiagnosticSeverity.Information:
                    infos++;
                    break;
                default:
                    hints++;
                    break;
            }

            if (!TryMapLspRange(snapshot, diagnostic.Range, encoding, out var start, out var end))
            {
                continue;
            }

            if (end <= start)
            {
                if (start < snapshot.Length && snapshot[start] is not ('\r' or '\n'))
                {
                    end = start + 1;
                }
                else if (start > 0 && snapshot[start - 1] is not ('\r' or '\n'))
                {
                    start--;
                }
                else
                {
                    continue;
                }
            }

            var kind = diagnostic.Severity switch
            {
                DiagnosticSeverity.Error => NoticeKind.Error,
                DiagnosticSeverity.Warning => NoticeKind.Warning,
                DiagnosticSeverity.Information => NoticeKind.Info,
                _ => NoticeKind.Neutral,
            };
            marks.Add(new TextMark(start, end - start, kind));
        }

        if (marks.Count > 1)
        {
            marks.Sort(static (left, right) => left.Start.CompareTo(right.Start));
        }

        doc.Marks = marks;
        doc.ErrorCount = errors;
        doc.WarningCount = warnings;
        doc.InfoCount = infos;
        doc.HintCount = hints;
        Invalidate();
    }

    private static bool TryMapLspRange(TextSnapshot snapshot, LspRange range, PositionEncoding encoding, out int start, out int end)
    {
        start = 0;
        end = 0;
        if (range.Start.Line < 0 || range.Start.Character < 0 || range.End.Line < 0 || range.End.Character < 0 ||
            range.Start.Line >= snapshot.LineCount)
        {
            return false;
        }

        start = snapshot.OffsetOfCharacter(range.Start.Line, range.Start.Character, encoding);
        if (range.End.Line < snapshot.LineCount)
        {
            end = snapshot.OffsetOfCharacter(range.End.Line, range.End.Character, encoding);
        }
        else if (range.End.Line == snapshot.LineCount && range.End.Character == 0)
        {
            end = snapshot.Length;
        }
        else
        {
            return false;
        }

        return end >= start;
    }

    private void SyncCodeLspText(CodeTabState state, string? newTextOverride = null)
    {
        if (!_codeLspDocuments.TryGetValue(state, out var doc) || doc.Disposed)
        {
            return;
        }

        var newText = newTextOverride ?? state.Editor.Value;
        var snapshot = doc.Document.Snapshot;
        var oldText = snapshot.GetText();
        if (string.Equals(oldText, newText, StringComparison.Ordinal))
        {
            return;
        }

        var prefix = 0;
        var maxPrefix = Math.Min(oldText.Length, newText.Length);
        while (prefix < maxPrefix && oldText[prefix] == newText[prefix])
        {
            prefix++;
        }

        var oldSuffix = oldText.Length;
        var newSuffix = newText.Length;
        while (oldSuffix > prefix && newSuffix > prefix && oldText[oldSuffix - 1] == newText[newSuffix - 1])
        {
            oldSuffix--;
            newSuffix--;
        }

        var removed = oldSuffix - prefix;
        var inserted = newText.Substring(prefix, newSuffix - prefix);
        doc.Document.Replace(prefix, removed, inserted);
        doc.LastResultId = null;
        if (doc.HighlightMatches.Count > 0)
        {
            doc.HighlightMatches.Clear();
            Interlocked.Increment(ref doc.HighlightGeneration);
            RefreshCodeDisplayMatches(state);
        }
    }

    private void RefreshCodeDisplayMatches(CodeTabState state, bool revealCurrent = false)
    {
        state.DisplayMatches.Clear();
        var highlights = _codeLspDocuments.TryGetValue(state, out var doc) && !doc.Disposed
            ? doc.HighlightMatches
            : null;
        var highlightCount = highlights?.Count ?? 0;
        if (highlightCount > 0)
        {
            state.DisplayMatches.AddRange(highlights!);
        }

        var findCount = state.FindMatches.Count;
        TextMatch? currentMatch = null;
        if (findCount > 0)
        {
            currentMatch = state.FindMatches[Math.Clamp(state.CurrentMatchIndex, 0, findCount - 1)];
            state.DisplayMatches.AddRange(state.FindMatches);
        }

        if (state.DisplayMatches.Count > 1)
        {
            state.DisplayMatches.Sort(static (left, right) =>
            {
                var byStart = left.Start.CompareTo(right.Start);
                return byStart != 0 ? byStart : left.Length.CompareTo(right.Length);
            });
        }

        var current = -1;
        if (currentMatch is { } match)
        {
            for (var i = 0; i < state.DisplayMatches.Count; i++)
            {
                if (state.DisplayMatches[i].Equals(match))
                {
                    current = i;
                    break;
                }
            }
        }

        state.DisplayMatchCurrent = current;
        if (revealCurrent)
        {
            state.DisplayMatchVersion++;
        }

        state.Editor.SetHighlights(state.DisplayMatches, state.DisplayMatchCurrent, state.DisplayMatchVersion);
    }

    [Command]
    private void CodeLspDocumentHighlight()
    {
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        RequestCodeLspHighlights(state);
    }

    private void RequestCodeLspHighlights(CodeTabState state)
    {
        if (!_codeLspDocuments.TryGetValue(state, out var doc) || doc.Disposed || doc.Session is not { } session)
        {
            return;
        }

        if (session.Client?.Capabilities is { SupportsDocumentHighlight: false })
        {
            return;
        }

        SyncCodeLspText(state);
        var offset = Math.Clamp(state.Editor.Caret, 0, doc.Document.Snapshot.Length);
        var generation = Interlocked.Increment(ref doc.HighlightGeneration);
        _ = RequestLspDocumentHighlightsAsync(doc, session, offset, generation);
    }

    private async Task RequestLspDocumentHighlightsAsync(CodeLspDocument doc, LanguageSession session, int offset, long generation)
    {
        try
        {
            var highlights = await session.RequestDocumentHighlightsAsync(doc.Document, offset, doc.Cts.Token).ConfigureAwait(false);
            if (doc.Disposed || generation != Interlocked.Read(ref doc.HighlightGeneration))
            {
                return;
            }

            var matches = new List<TextMatch>(highlights?.Count ?? 0);
            if (highlights is not null)
            {
                var snapshot = doc.Document.Snapshot;
                var encoding = session.PositionEncoding;
                for (var i = 0; i < highlights.Count; i++)
                {
                    if (TryMapLspRange(snapshot, highlights[i].Range, encoding, out var start, out var end) && end > start)
                    {
                        matches.Add(new TextMatch(start, end - start));
                    }
                }
            }

            EnqueueUiUpdate(() =>
            {
                if (doc.Disposed || generation != Interlocked.Read(ref doc.HighlightGeneration))
                {
                    return;
                }

                doc.HighlightMatches = matches;
                RefreshCodeDisplayMatches(doc.State);
                Invalidate();
            });
        }
        catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
        {
            Forge.Logging.ForgeLog.Debug("lsp", $"operation cancelled for '{doc.FullPath}'");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"document highlights failed for '{doc.FullPath}': {ex.Message}");
        }
    }

    private void OnCodeLspTextChanged(CodeTabState state, string newText)
    {
        SyncCodeLspText(state, newText);
        RequestCodeLspHighlights(state);
        if (_codeLspDocuments.TryGetValue(state, out var semanticDoc))
        {
            ScheduleCodeLspSemanticTokens(semanticDoc);
            ScheduleCodeLspInlayHints(semanticDoc, immediate: false);
            semanticDoc.HasCodeActions = false;
            semanticDoc.CodeActionRangeStart = -1;
            semanticDoc.CodeActionRangeEnd = -1;
            semanticDoc.CodeActionsOpen = false;
            if (semanticDoc.RenameOpen)
            {
                semanticDoc.RenameOpen = false;
                SetLspNotice(semanticDoc, Loc.Instance["files.editorLsp.edit.documentChanged"], isError: true);
            }
            ScheduleCodeLspCodeActions(state, immediate: false);
        }

        if (!_codeLspDocuments.TryGetValue(state, out var doc) || doc.Disposed || !doc.Attached || doc.Session is not { } session)
        {
            return;
        }

        var wasPending = doc.CompletionPending;
        var wasOpen = doc.CompletionOpen;
        Interlocked.Increment(ref doc.CompletionGeneration);
        doc.CompletionPending = false;
        if (state.IsReadOnly || session.Client?.Capabilities is not { SupportsCompletion: true })
        {
            CloseCodeLspCompletion(state, doc);
            return;
        }

        var snapshot = doc.Document.Snapshot;
        var offset = Math.Clamp(state.Editor.Caret, 0, snapshot.Length);
        if (offset <= 0 || offset > snapshot.Length)
        {
            CloseCodeLspCompletion(state, doc);
            return;
        }

        var previous = snapshot[offset - 1];
        var triggers = session.Client.Capabilities.CompletionTriggerCharacters;
        var trigger = false;
        if (triggers is { Count: > 0 })
        {
            for (var i = 0; i < triggers.Count; i++)
            {
                if (triggers[i].Length == 1 && triggers[i][0] == previous)
                {
                    trigger = true;
                    break;
                }
            }
        }

        var wordChar = char.IsLetterOrDigit(previous) || previous == '_';
        var dotTrigger = previous == '.' && triggers is { Count: > 0 };
        var isTrigger = trigger || dotTrigger;
        if (wasOpen)
        {
            if (wordChar)
            {
                if ((doc.CompletionVersion == snapshot.Version || !CompletionHasComplexEdits(doc))
                    && FilterCompletionForPrefix(doc, state, snapshot))
                {
                    Invalidate();
                    return;
                }

                CloseCodeLspCompletion(state, doc);
                Invalidate();
                _ = RequestLspCompletionAsync(doc, session, automatic: true);
                return;
            }

            CloseCodeLspCompletion(state, doc);
            if (!isTrigger)
            {
                Invalidate();
                return;
            }
        }
        else if (!wordChar && !isTrigger)
        {
            CloseCodeLspCompletion(state, doc);
            return;
        }

        // Automatic word completion only on an identifier start boundary or a server trigger character.
        // While a request is pending, keep refreshing it as the identifier grows.
        if (wordChar && offset >= 2)
        {
            var before = snapshot[offset - 2];
            if ((char.IsLetterOrDigit(before) || before is '_' or '$') && !wasPending)
            {
                return;
            }
        }

        _ = RequestLspCompletionAsync(doc, session, automatic: true);
    }

    private static bool CompletionHasComplexEdits(CodeLspDocument doc)
    {
        for (var i = 0; i < doc.CompletionAllItems.Count; i++)
        {
            var item = doc.CompletionAllItems[i];
            if (item.TextEdit is not null || item.AdditionalTextEdits is { Count: > 0 })
            {
                return true;
            }
        }

        return false;
    }

    private static bool FilterCompletionForPrefix(CodeLspDocument doc, CodeTabState state, TextSnapshot snapshot)
    {
        if (doc.CompletionAllItems.Count == 0)
        {
            return false;
        }

        var caret = Math.Clamp(state.Editor.Caret, 0, snapshot.Length);
        var start = LspWordStart(snapshot, caret);
        if (start != doc.CompletionStart || caret < start)
        {
            return false;
        }

        var prefix = caret > start ? snapshot.GetText(start, caret - start) : string.Empty;
        var filtered = new List<CompletionItem>(doc.CompletionAllItems.Count);
        for (var i = 0; i < doc.CompletionAllItems.Count; i++)
        {
            var item = doc.CompletionAllItems[i];
            var filter = item.FilterText ?? item.Label;
            if (filter.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                filtered.Add(item);
            }
        }

        if (filtered.Count == 0)
        {
            return false;
        }

        doc.CompletionItems = filtered;
        doc.CompletionIndex = 0;
        return true;
    }

    private static int LspWordStart(TextSnapshot snapshot, int offset)
    {
        var start = Math.Clamp(offset, 0, snapshot.Length);
        while (start > 0)
        {
            var ch = snapshot[start - 1];
            if (!char.IsLetterOrDigit(ch) && ch != '_')
            {
                break;
            }

            start--;
        }

        return start;
    }

    private async Task RequestLspCompletionAsync(CodeLspDocument doc, LanguageSession session, bool automatic)
    {
        if (doc.Disposed)
        {
            return;
        }

        var snapshot = doc.Document.Snapshot;
        var version = snapshot.Version;
        var offset = Math.Clamp(doc.State.Editor.Caret, 0, snapshot.Length);
        var generation = Interlocked.Increment(ref doc.CompletionGeneration);
        doc.CompletionPending = true;
        try
        {
            var result = await session.RequestCompletionAsync(doc.Document, offset, triggerCharacter: null, doc.Cts.Token).ConfigureAwait(false);
            if (doc.Disposed || generation != Interlocked.Read(ref doc.CompletionGeneration))
            {
                return;
            }

            EnqueueUiUpdate(() =>
            {
                if (doc.Disposed || generation != Interlocked.Read(ref doc.CompletionGeneration))
                {
                    return;
                }

                doc.CompletionPending = false;
                if (result is null)
                {
                    return;
                }

                if (doc.Document.Snapshot.Version != version || doc.State.Editor.Caret != offset)
                {
                    CloseCodeLspCompletion(doc.State, doc);
                    Invalidate();
                    return;
                }

                if (result.MalformedItems > 0)
                {
                    doc.NoticeLine = Loc.Instance.Format("files.editorLsp.invalidItems", result.MalformedItems.ToString(CultureInfo.InvariantCulture));
                }

                if (result.Items.Count == 0)
                {
                    if (automatic)
                    {
                        CloseCodeLspCompletion(doc.State, doc);
                        Invalidate();
                        return;
                    }

                    ApplyWordCompletion(doc, offset);
                    Invalidate();
                    return;
                }

                doc.CompletionAllItems = [.. result.Items];
                doc.CompletionVersion = version;
                doc.CompletionStart = LspWordStart(doc.Document.Snapshot, offset);
                doc.CompletionIndex = 0;
                if (!FilterCompletionForPrefix(doc, doc.State, doc.Document.Snapshot))
                {
                    CloseCodeLspCompletion(doc.State, doc);
                    Invalidate();
                    return;
                }

                doc.CompletionOpen = true;
                doc.State.Editor.Suggesting = true;
                Invalidate();
            });
        }
        catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
        {
            Forge.Logging.ForgeLog.Debug("lsp", $"completion cancelled for '{doc.FullPath}'");
            ClearCompletionPending(doc, generation);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"completion failed for '{doc.FullPath}': {ex.Message}");
            ClearCompletionPending(doc, generation);
        }
    }

    private static void ApplyWordCompletion(CodeLspDocument doc, int offset)
    {
        var snapshot = doc.Document.Snapshot;
        var start = LspWordStart(snapshot, offset);
        var prefix = start < offset ? snapshot.GetText(start, offset - start) : string.Empty;
        var words = new HashSet<string>(StringComparer.Ordinal);
        var text = snapshot.GetText();
        var i = 0;
        while (i < text.Length)
        {
            if (!char.IsLetter(text[i]) && text[i] != '_')
            {
                i++;
                continue;
            }

            var wordStart = i;
            while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
            {
                i++;
            }

            var length = i - wordStart;
            if (length <= 1 || length > 80)
            {
                continue;
            }

            var word = text.Substring(wordStart, length);
            if (prefix.Length > 0 && !word.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            words.Add(word);
        }

        var items = new List<CompletionItem>(words.Count);
        foreach (var word in words)
        {
            items.Add(new CompletionItem(word, CompletionItemKind.Text, null, null, word, null, null));
        }

        items.Sort(static (a, b) => string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase));
        if (items.Count == 0)
        {
            doc.CompletionOpen = false;
            doc.State.Editor.Suggesting = false;
            return;
        }

        doc.CompletionItems = items;
        doc.CompletionAllItems = items;
        doc.CompletionIndex = 0;
        doc.CompletionStart = start;
        doc.CompletionVersion = doc.Document.Snapshot.Version;
        doc.CompletionOpen = true;
        doc.CompletionPending = false;
        doc.State.Editor.Suggesting = true;
    }

    [Command]
    private void CodeLspCompletion()
    {
        CloseActiveCodeEditorMenu();
        if (ActiveCodeState is not { } state || state.IsReadOnly)
        {
            return;
        }

        PinPreviewForSemanticAction(state);
        var doc = GetOrCreateCodeLspDocument(state);
        CloseCodeLspCompletionForState(state);
        StartCodeLspNow(doc);
        SyncCodeLspText(state);
        if (doc.Session is not { } session)
        {
            ApplyWordCompletion(doc, Math.Clamp(state.Editor.Caret, 0, doc.Document.Snapshot.Length));
            Invalidate();
            return;
        }

        if (session.Client?.Capabilities is { SupportsCompletion: false })
        {
            SetLspNotice(doc, Loc.Instance.Format("files.editorLsp.unsupported", FeatureName("files.editorLsp.feature.completion")), isError: true);
            Invalidate();
            return;
        }

        _ = RequestLspCompletionAsync(doc, session, automatic: false);
    }

    [Command]
    private void CodeLspDismissCompletion()
    {
        if (ActiveCodeState is { } state)
        {
            CloseCodeLspCompletionForState(state);
        }
    }

    [Command]
    private void CodeLspNextCompletion()
    {
        var doc = ActiveCodeLspDocument();
        if (doc is { CompletionOpen: true, CompletionItems.Count: > 0 })
        {
            doc.CompletionIndex = (doc.CompletionIndex + 1) % doc.CompletionItems.Count;
        }
    }

    [Command]
    private void CodeLspPrevCompletion()
    {
        var doc = ActiveCodeLspDocument();
        if (doc is { CompletionOpen: true, CompletionItems.Count: > 0 })
        {
            doc.CompletionIndex = (doc.CompletionIndex - 1 + doc.CompletionItems.Count) % doc.CompletionItems.Count;
        }
    }

    [Command]
    private void CodeLspAcceptCompletion()
    {
        var doc = ActiveCodeLspDocument();
        if (doc is not { CompletionOpen: true, CompletionItems.Count: > 0 } || ActiveCodeState is not { } state)
        {
            return;
        }

        if (state.IsReadOnly)
        {
            CloseCodeLspCompletionForState(state);
            return;
        }

        var index = Math.Clamp(doc.CompletionIndex, 0, doc.CompletionItems.Count - 1);
        StartAcceptLspCompletion(doc, state, doc.CompletionItems[index]);
    }

    [Command]
    private void CodeLspSelectCompletion(int index)
    {
        var doc = ActiveCodeLspDocument();
        if (doc is not { CompletionOpen: true } || ActiveCodeState is not { } state || index < 0 || index >= doc.CompletionItems.Count)
        {
            return;
        }

        if (state.IsReadOnly)
        {
            CloseCodeLspCompletionForState(state);
            return;
        }

        doc.CompletionIndex = index;
        StartAcceptLspCompletion(doc, state, doc.CompletionItems[index]);
    }

    private void StartAcceptLspCompletion(CodeLspDocument doc, CodeTabState state, CompletionItem item)
    {
        var version = doc.Document.Snapshot.Version;
        var caret = state.Editor.Caret;
        var start = doc.CompletionStart;
        if (doc.CompletionVersion != version && (item.TextEdit is not null || item.AdditionalTextEdits is { Count: > 0 }))
        {
            CloseCodeLspCompletionForState(state);
            return;
        }

        var generation = Interlocked.Increment(ref doc.CompletionGeneration);
        CloseCodeLspCompletion(state, doc);
        Invalidate();
        _ = AcceptLspCompletionAsync(doc, state, item, version, caret, start, generation);
    }

    private async Task AcceptLspCompletionAsync(
        CodeLspDocument doc,
        CodeTabState state,
        CompletionItem item,
        int version,
        int caret,
        int start,
        long generation)
    {
        if (doc.Disposed)
        {
            return;
        }

        var resolved = item;
        if (item.NeedsResolve && doc.Session is { } resolveSession)
        {
            try
            {
                resolved = await resolveSession.ResolveCompletionAsync(item, doc.Cts.Token).ConfigureAwait(false) ?? item;
            }
            catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
            {
                Forge.Logging.ForgeLog.Debug("lsp", $"completion resolve cancelled for '{doc.FullPath}'");
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Forge.Logging.ForgeLog.Warn("lsp", $"completion resolve failed: {ex.Message}");
            }
        }

        EnqueueUiUpdate(() =>
        {
            if (doc.Disposed || generation != Interlocked.Read(ref doc.CompletionGeneration))
            {
                return;
            }

            if (state.IsReadOnly || doc.Document.Snapshot.Version != version || state.Editor.Caret != caret || doc.CompletionStart != start)
            {
                Invalidate();
                return;
            }

            ApplyLspCompletionItem(state, doc, resolved, start);
            Invalidate();
        });
    }

    private static string SnippetToPlainText(string text)
    {
        if (text.IndexOf('$') < 0)
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\\' && i + 1 < text.Length && text[i + 1] is '$' or '}' or '\\')
            {
                sb.Append(text[++i]);
                continue;
            }

            if (ch == '$' && i + 1 < text.Length && text[i + 1] == '{')
            {
                var close = text.IndexOf('}', i + 2);
                if (close > i)
                {
                    var inner = text.Substring(i + 2, close - i - 2);
                    var colon = inner.IndexOf(':');
                    if (colon < 0)
                    {
                        var defaultText = inner.IndexOf('|');
                        if (defaultText > 0)
                        {
                            var endPipe = inner.IndexOf('|', defaultText + 1);
                            if (endPipe > defaultText)
                            {
                                sb.Append(inner.AsSpan(defaultText + 1, endPipe - defaultText - 1));
                            }
                        }
                    }
                    else
                    {
                        sb.Append(inner.AsSpan(colon + 1));
                    }

                    i = close;
                    continue;
                }
            }

            if (ch == '$' && i + 1 < text.Length && char.IsDigit(text[i + 1]))
            {
                i++;
                while (i + 1 < text.Length && char.IsDigit(text[i + 1]))
                {
                    i++;
                }

                continue;
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static void RejectCompletionEdit(CodeLspDocument doc, string reason)
    {
        Forge.Logging.ForgeLog.Warn("lsp", $"{reason} for '{doc.FullPath}'");
        SetLspNotice(doc, Loc.Instance["files.editorLsp.applyFailed"], isError: true);
    }

    private bool ApplyLspCompletionItem(CodeTabState state, CodeLspDocument doc, CompletionItem item, int completionStart)
    {
        if (state.IsReadOnly)
        {
            return false;
        }

        var snapshot = doc.Document.Snapshot;
        var encoding = doc.Session?.PositionEncoding ?? snapshot.PositionEncoding;
        if (doc.CompletionVersion != snapshot.Version && (item.TextEdit is not null || item.AdditionalTextEdits is { Count: > 0 }))
        {
            RejectCompletionEdit(doc, "completion item is stale");
            return false;
        }

        var text = item.TextEdit?.NewText ?? item.InsertText ?? item.Label;
        if (item.InsertTextFormat == InsertTextFormat.Snippet)
        {
            text = SnippetToPlainText(text);
        }

        var start = Math.Clamp(completionStart, 0, snapshot.Length);
        var end = Math.Clamp(state.Editor.Caret, 0, snapshot.Length);
        var edits = new List<LspTextEdit>(1 + (item.AdditionalTextEdits?.Count ?? 0));
        int mainStart;
        int mainEnd;
        if (item.TextEdit is { } edit)
        {
            if (!TryMapLspRange(snapshot, edit.Range, encoding, out var editStart, out var editEnd)
                || editStart < 0 || editEnd < editStart || editEnd > snapshot.Length)
            {
                RejectCompletionEdit(doc, "completion text edit did not map");
                return false;
            }

            mainStart = editStart;
            mainEnd = editEnd;
            edits.Add(new LspTextEdit(edit.Range, text));
        }
        else
        {
            if (end < start)
            {
                RejectCompletionEdit(doc, "completion caret before completion start");
                return false;
            }

            mainStart = start;
            mainEnd = end;
            var startPos = snapshot.OffsetToPosition(start, encoding);
            var endPos = snapshot.OffsetToPosition(end, encoding);
            var range = new LspRange(new LspPosition(startPos.Line, startPos.Character), new LspPosition(endPos.Line, endPos.Character));
            edits.Add(new LspTextEdit(range, text));
        }

        if (item.AdditionalTextEdits is { Count: > 0 } additional)
        {
            edits.AddRange(additional);
        }

        if (!TryMapTextEdits(snapshot, edits, encoding, out var mapped, out _, out var failure))
        {
            RejectCompletionEdit(doc, failure);
            return false;
        }

        var originalText = snapshot.GetText();
        var newLine = NewLineStyleOf(originalText);
        var updated = ApplyMappedTextEdits(snapshot, mapped, newLine);
        var adjustedStart = mainStart;
        if (item.AdditionalTextEdits is { Count: > 0 } extras)
        {
            for (var i = 0; i < extras.Count; i++)
            {
                var extraEdit = extras[i];
                if (TryMapLspRange(snapshot, extraEdit.Range, encoding, out var extraStart, out var extraEnd) && extraEnd <= mainStart)
                {
                    adjustedStart += NormalizeNewlinesTo(extraEdit.NewText, newLine).Length - (extraEnd - extraStart);
                }
            }
        }

        var caret = Math.Clamp(adjustedStart + NormalizeNewlinesTo(text, newLine).Length, 0, updated.Length);
        return ApplyProgrammaticCodeEdit(state, updated, caret);
    }

    private bool ApplyProgrammaticCodeEdit(CodeTabState state, string newText, int caret = -1)
    {
        if (state.IsReadOnly)
        {
            return false;
        }

        var editor = state.Editor;
        var selectionStart = caret >= 0 ? caret : editor.Anchor;
        var selectionEnd = caret >= 0 ? caret : editor.Caret;
        if (!editor.ReplacePreservingNewlines(0, editor.Length, newText, selectionStart, selectionEnd))
        {
            return false;
        }

        var appliedText = editor.Value;
        state.LastTextVersion = editor.TextVersion;
        state.LastCaret = editor.Caret;
        state.LastAnchor = editor.Anchor;
        state.SyntaxRuns = ForgeSyntaxHighlighter.Tokenize(appliedText, state.Language);
        state.EditVersion++;
        state.IsDirty = true;
        var query = state.FindEditor.Text.ToString();
        if (!string.IsNullOrEmpty(query))
        {
            state.FindMatches = ForgeSyntaxHighlighter.FindMatches(appliedText, query, out var truncated);
            state.FindTruncated = truncated;
            state.CurrentMatchIndex = state.FindMatches.Count > 0
                ? Math.Clamp(state.CurrentMatchIndex, 0, state.FindMatches.Count - 1)
                : 0;
        }
        else
        {
            state.FindMatches = [];
            state.FindTruncated = false;
            state.CurrentMatchIndex = 0;
        }

        SyncCodeLspText(state, appliedText);
        if (_codeLspDocuments.TryGetValue(state, out var doc) && !doc.Disposed)
        {
            InvalidateCodeLspAfterProgrammaticEdit(doc);
        }

        RefreshCodeDisplayMatches(state);
        RebuildCodeDisplayRuns(state);
        MarkPreviewTabDirty(state);
        ScheduleCodeFolding(state, immediate: false);
        return true;
    }

    private void InvalidateCodeLspAfterProgrammaticEdit(CodeLspDocument doc)
    {
        DismissCodeLspCompletion(doc);
        CloseCodeHover(doc);
        doc.HasCodeActions = false;
        doc.CodeActions = [];
        doc.CodeActionsOpen = false;
        doc.CodeActionRangeStart = -1;
        doc.CodeActionRangeEnd = -1;
        doc.CodeActionScheduled = false;
        doc.CodeActionGeneration++;
        doc.HighlightMatches.Clear();
        Interlocked.Increment(ref doc.HighlightGeneration);
        doc.SemanticIndex = SemanticLineIndex.Empty;
        Interlocked.Increment(ref doc.SemanticGeneration);
        doc.SemanticScheduled = false;
        doc.ReferencesOpen = false;
        doc.SymbolsOpen = false;
        doc.DiagnosticsOpen = false;
        doc.RenameOpen = false;
        doc.SignatureOpen = false;
        doc.WorkspaceSymbolOpen = false;
        doc.Marks = [];
        doc.ErrorCount = 0;
        doc.WarningCount = 0;
        doc.InfoCount = 0;
        doc.HintCount = 0;
        ScheduleCodeLspSemanticTokens(doc);
        ScheduleCodeLspInlayHints(doc, immediate: false);
        ScheduleCodeLspCodeActions(doc.State, immediate: false);
        if (doc.Session is not null)
        {
            _ = PullLspDiagnosticsAsync(doc);
        }
    }

    private void MarkPreviewTabDirty(CodeTabState state)
    {
        for (var i = 0; i < _previewTabs.Count; i++)
        {
            var preview = _previewTabs[i];
            if (!ReferenceEquals(preview.Code, state))
            {
                continue;
            }

            if (preview.IsReusable)
            {
                preview.IsReusable = false;
                preview.Id = PinnedPreviewId(preview.FullPath);
            }

            RefreshPreviewTabTitle(preview);
            return;
        }

        for (var i = 0; i < _tabs.Count; i++)
        {
            if (ReferenceEquals(_tabs[i].CodeState, state))
            {
                _tabs[i] = new WorkbenchTab
                {
                    Id = _tabs[i].Id,
                    Title = _tabs[i].Title,
                    Kind = _tabs[i].Kind,
                    Icon = _tabs[i].Icon,
                    Tone = _tabs[i].Tone,
                    CanClose = _tabs[i].CanClose,
                    DragKey = _tabs[i].DragKey,
                    IsDirty = true,
                    CodePreview = _tabs[i].CodePreview,
                    CodeState = state,
                };
                return;
            }
        }
    }

    [Command]
    private void CodeLspHover()
    {
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        PinPreviewForSemanticAction(state);
        var doc = GetOrCreateCodeLspDocument(state);
        StartCodeLspNow(doc);
        SyncCodeLspText(state);
        if (doc.Session is not { } session)
        {
            ReportLspUnavailable(doc);
            return;
        }

        if (session.Client?.Capabilities is { SupportsHover: false })
        {
            SetLspNotice(doc, Loc.Instance.Format("files.editorLsp.unsupported", FeatureName("files.editorLsp.feature.hover")), isError: true);
            Invalidate();
            return;
        }

        CancelCodeHoverIdle(doc);
        CancelCodeHoverClose(doc);
        _ = RequestLspHoverAsync(doc, session);
    }

    private async Task RequestLspHoverAsync(CodeLspDocument doc, LanguageSession session)
    {
        if (doc.Disposed)
        {
            return;
        }

        var offset = Math.Clamp(doc.State.Editor.Caret, 0, doc.Document.Snapshot.Length);
        var snapshot = doc.Document.Snapshot;
        var version = snapshot.Version;
        var generation = Interlocked.Increment(ref doc.HoverRequestGeneration);
        try
        {
            var info = await session.RequestHoverAsync(doc.Document, offset, doc.Cts.Token).ConfigureAwait(false);
            if (doc.Disposed || generation != Interlocked.Read(ref doc.HoverRequestGeneration) ||
                version != doc.Document.Snapshot.Version)
            {
                return;
            }

            var markup = info?.Markup ?? string.Empty;
            if (markup.Length > 4000)
            {
                markup = markup[..4000];
            }

            var encoding = session.PositionEncoding;
            var start = offset;
            var end = offset;
            if (info?.Range is { } range && TryMapLspRange(snapshot, range, encoding, out var mappedStart, out var mappedEnd))
            {
                start = mappedStart;
                end = mappedEnd;
            }

            var hasDiagnostic = false;
            for (var i = 0; i < doc.Diagnostics.Count; i++)
            {
                if (TryMapLspRange(snapshot, doc.Diagnostics[i].Range, encoding, out var dStart, out var dEnd) &&
                    offset >= dStart && offset <= Math.Max(dStart, dEnd))
                {
                    hasDiagnostic = true;
                    start = Math.Min(start, dStart);
                    end = Math.Max(end, dEnd);
                }
            }

            if (!hasDiagnostic && string.IsNullOrWhiteSpace(markup))
            {
                EnqueueUiUpdate(() =>
                {
                    if (!doc.Disposed && generation == Interlocked.Read(ref doc.HoverRequestGeneration))
                    {
                        CloseCodeHover(doc);
                        Invalidate();
                    }
                });
                return;
            }

            var parsed = string.IsNullOrWhiteSpace(markup)
                ? null
                : MarkdownDocument.Parse(ForgeMath.PreprocessMarkdownForMath(markup));
            var line = snapshot.OffsetToPosition(Math.Clamp(start, 0, snapshot.Length), encoding).Line;
            EnqueueUiUpdate(() =>
            {
                if (doc.Disposed || generation != Interlocked.Read(ref doc.HoverRequestGeneration))
                {
                    return;
                }

                doc.HoverText = markup;
                doc.HoverDocument = parsed;
                doc.HoverIsMarkdown = true;
                doc.HoverInlayKey = null;
                doc.HoverInlayTarget = null;
                doc.HoverInlayText = string.Empty;
                doc.HoverShowDefinition = true;
                doc.HoverShowReferences = true;
                doc.HoverAnchorOffset = offset;
                doc.HoverAnchorStart = start;
                doc.HoverAnchorEnd = end;
                doc.HoverStartLine = line;
                OpenCodeHover(doc);
                CancelCodeHoverClose(doc);
                Invalidate();
            });
        }
        catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
        {
            Forge.Logging.ForgeLog.Debug("lsp", $"operation cancelled for '{doc.FullPath}'");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"hover failed for '{doc.FullPath}': {ex.Message}");
        }
    }

    [Command]
    private void CodeLspHoverClose()
    {
        if (ActiveCodeLspDocument() is { } doc)
        {
            CloseCodeHover(doc);
            Invalidate();
        }
    }

    [Command]
    private void CodeLspHoverCardPointer()
    {
        if (ActiveCodeLspDocument() is not { } doc)
        {
            return;
        }

        if (doc.HoverCardPointer.Inside)
        {
            CancelCodeHoverClose(doc);
            if (doc.HoverFadeClosing)
            {
                OpenCodeHover(doc);
                Invalidate();
            }
        }
        else
        {
            ScheduleCodeHoverClose(doc, HoverCloseGraceSeconds);
        }
    }

    [Command]
    private void CodeLspHoverDefinition()
    {
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        var doc = GetOrCreateCodeLspDocument(state);
        var target = doc.HoverInlayTarget;
        var offset = doc.HoverAnchorStart >= 0
            ? doc.HoverAnchorStart
            : doc.HoverAnchorOffset >= 0 ? doc.HoverAnchorOffset : state.Editor.Caret;
        CloseCodeHover(doc);
        Invalidate();
        if (target is not null)
        {
            NavigateToLspTarget(doc, target);
            return;
        }

        PinPreviewForSemanticAction(state);
        StartCodeLspNow(doc);
        SyncCodeLspText(state);
        if (doc.Session is not { } session)
        {
            ReportLspUnavailable(doc);
            return;
        }

        if (session.Client?.Capabilities is { SupportsDefinition: false })
        {
            SetLspNotice(doc, Loc.Instance.Format("files.editorLsp.unsupported", FeatureName("files.editorLsp.feature.definition")), isError: true);
            Invalidate();
            return;
        }

        _ = RequestLspDefinitionAsync(doc, session, offset);
    }

    [Command]
    private void CodeLspHoverReferences()
    {
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        var doc = GetOrCreateCodeLspDocument(state);
        var offset = doc.HoverAnchorStart >= 0
            ? doc.HoverAnchorStart
            : doc.HoverAnchorOffset >= 0 ? doc.HoverAnchorOffset : state.Editor.Caret;
        CloseCodeHover(doc);
        Invalidate();
        PinPreviewForSemanticAction(state);
        StartCodeLspNow(doc);
        SyncCodeLspText(state);
        if (doc.Session is not { } session)
        {
            ReportLspUnavailable(doc);
            return;
        }

        if (session.Client?.Capabilities is { SupportsReferences: false })
        {
            SetLspNotice(doc, Loc.Instance.Format("files.editorLsp.unsupported", FeatureName("files.editorLsp.feature.references")), isError: true);
            Invalidate();
            return;
        }

        _ = RequestLspReferencesAsync(doc, session, offset);
    }

    [Command]
    private void CodeLspDefinition()
    {
        CloseActiveCodeEditorMenu();
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        PinPreviewForSemanticAction(state);
        var doc = GetOrCreateCodeLspDocument(state);
        StartCodeLspNow(doc);
        SyncCodeLspText(state);
        if (doc.Session is not { } session)
        {
            ReportLspUnavailable(doc);
            return;
        }

        if (session.Client?.Capabilities is { SupportsDefinition: false })
        {
            SetLspNotice(doc, Loc.Instance.Format("files.editorLsp.unsupported", FeatureName("files.editorLsp.feature.definition")), isError: true);
            Invalidate();
            return;
        }

        _ = RequestLspDefinitionAsync(doc, session);
    }

    [Command]
    private void CodeLspImplementation()
    {
        CloseActiveCodeEditorMenu();
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        PinPreviewForSemanticAction(state);
        var doc = GetOrCreateCodeLspDocument(state);
        StartCodeLspNow(doc);
        SyncCodeLspText(state);
        if (doc.Session is not { } session)
        {
            ReportLspUnavailable(doc);
            return;
        }

        if (session.Client?.Capabilities is { SupportsImplementation: false })
        {
            SetLspNotice(doc, Loc.Instance.Format("files.editorLsp.unsupported", FeatureName("files.editorLsp.feature.implementation")), isError: true);
            Invalidate();
            return;
        }

        _ = RequestLspImplementationAsync(doc, session);
    }

    private Task RequestLspDefinitionAsync(CodeLspDocument doc, LanguageSession session, int? offsetOverride = null) =>
        RequestLspLocationsAsync(doc, session, implementation: false, offsetOverride);

    private Task RequestLspImplementationAsync(CodeLspDocument doc, LanguageSession session, int? offsetOverride = null) =>
        RequestLspLocationsAsync(doc, session, implementation: true, offsetOverride);

    private async Task RequestLspLocationsAsync(
        CodeLspDocument doc,
        LanguageSession session,
        bool implementation,
        int? offsetOverride)
    {
        var offset = Math.Clamp(offsetOverride ?? doc.State.Editor.Caret, 0, doc.Document.Snapshot.Length);
        var noneKey = implementation ? "files.editorLsp.implementation.none" : "files.editorLsp.definition.none";
        var multipleKey = implementation ? "files.editorLsp.implementation.multiple" : "files.editorLsp.definition.multiple";
        var remoteKey = implementation ? "files.editorLsp.implementation.remote" : "files.editorLsp.definition.remote";
        try
        {
            var locations = implementation
                ? await session.RequestImplementationAsync(doc.Document, offset, doc.Cts.Token).ConfigureAwait(false)
                : await session.RequestDefinitionAsync(doc.Document, offset, doc.Cts.Token).ConfigureAwait(false);
            if (locations is null || doc.Disposed)
            {
                EnqueueUiUpdate(() =>
                {
                    if (!doc.Disposed)
                    {
                        SetLspNotice(doc, Loc.Instance["files.editorLsp.noResponse"], isError: true);
                        Invalidate();
                    }
                });
                return;
            }

            if (locations.Count == 0)
            {
                EnqueueUiUpdate(() =>
                {
                    if (!doc.Disposed)
                    {
                        SetLspNotice(doc, Loc.Instance[noneKey]);
                        Invalidate();
                    }
                });
                return;
            }

            var targetIndex = -1;
            string? targetPath = null;
            for (var i = 0; i < locations.Count; i++)
            {
                var path = LspUri.ToPath(locations[i].Uri);
                if (!string.IsNullOrEmpty(path))
                {
                    targetIndex = i;
                    targetPath = path;
                    break;
                }
            }

            if (targetPath is null)
            {
                var remoteUri = locations[0].Uri;
                EnqueueUiUpdate(() =>
                {
                    if (!doc.Disposed)
                    {
                        SetLspNotice(doc, Loc.Instance.Format(remoteKey, remoteUri));
                        Invalidate();
                    }
                });
                return;
            }

            var target = locations[targetIndex];
            var line = target.Range.Start.Line + 1;
            var endLine = Math.Max(line, target.Range.End.Line + 1);
            var workspace = doc.WorkspacePath;
            var relative = ComputeRelativePreviewPath(workspace, targetPath);
            EnqueueUiUpdate(() =>
            {
                if (doc.Disposed)
                {
                    return;
                }

                if (locations.Count > 1)
                {
                    SetLspNotice(doc, Loc.Instance.Format(multipleKey, locations.Count.ToString(CultureInfo.InvariantCulture)));
                }

                if (PathComparison.Equals(Path.GetFullPath(targetPath), Path.GetFullPath(doc.FullPath)))
                {
                    var revealed = RevealCodeLines(doc.State, line, endLine);
                    if (revealed > 0)
                    {
                        ScrollToCodeLine(doc.State, revealed - 1);
                    }

                    Invalidate();
                    return;
                }

                OpenPreviewFileTab(targetPath, relative, workspaceRootOverride: workspace, newTab: true, revealStartLine: line, revealEndLine: endLine);
            });
        }
        catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
        {
            Forge.Logging.ForgeLog.Debug("lsp", $"operation cancelled for '{doc.FullPath}'");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"navigation failed for '{doc.FullPath}': {ex.Message}");
            EnqueueUiUpdate(() =>
            {
                if (!doc.Disposed)
                {
                    SetLspNotice(doc, Loc.Instance["files.editorLsp.noResponse"], isError: true);
                    Invalidate();
                }
            });
        }
    }

    private static string ComputeRelativePreviewPath(string workspace, string fullPath)
    {
        try
        {
            var relative = Path.GetRelativePath(workspace, fullPath);
            if (!string.IsNullOrWhiteSpace(relative) && !relative.StartsWith("..", StringComparison.Ordinal))
            {
                return NormalizeRelativePath(relative);
            }
        }
        catch (ArgumentException ex)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"could not compute relative path for '{fullPath}': {ex.Message}");
        }

        return fullPath.Replace('\\', '/');
    }

    [Command]
    private void CodeLspReferences()
    {
        CloseActiveCodeEditorMenu();
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        PinPreviewForSemanticAction(state);
        var doc = GetOrCreateCodeLspDocument(state);
        StartCodeLspNow(doc);
        SyncCodeLspText(state);
        if (doc.Session is not { } session)
        {
            ReportLspUnavailable(doc);
            return;
        }

        if (session.Client?.Capabilities is { SupportsReferences: false })
        {
            SetLspNotice(doc, Loc.Instance.Format("files.editorLsp.unsupported", FeatureName("files.editorLsp.feature.references")), isError: true);
            Invalidate();
            return;
        }

        _ = RequestLspReferencesAsync(doc, session);
    }

    private async Task RequestLspReferencesAsync(CodeLspDocument doc, LanguageSession session, int? offsetOverride = null)
    {
        var offset = Math.Clamp(offsetOverride ?? doc.State.Editor.Caret, 0, doc.Document.Snapshot.Length);
        try
        {
            var locations = await session.RequestReferencesAsync(doc.Document, offset, includeDeclaration: true, doc.Cts.Token).ConfigureAwait(false);
            if (locations is null || doc.Disposed)
            {
                EnqueueUiUpdate(() =>
                {
                    if (!doc.Disposed)
                    {
                        SetLspNotice(doc, Loc.Instance["files.editorLsp.noResponse"], isError: true);
                        Invalidate();
                    }
                });
                return;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var mapped = new List<(string Path, int Line, int EndLine, int Column)>(locations.Count);
            for (var i = 0; i < locations.Count; i++)
            {
                var location = locations[i];
                var path = LspUri.ToPath(location.Uri);
                if (string.IsNullOrEmpty(path))
                {
                    continue;
                }

                var line = location.Range.Start.Line + 1;
                var endLine = Math.Max(line, location.Range.End.Line + 1);
                var column = location.Range.Start.Character + 1;
                var key = string.Create(CultureInfo.InvariantCulture, $"{path}:{line}:{column}");
                if (!seen.Add(key))
                {
                    continue;
                }

                mapped.Add((path, line, endLine, column));
            }

            mapped.Sort((a, b) =>
            {
                var aOwn = string.Equals(a.Path, doc.FullPath, StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                var bOwn = string.Equals(b.Path, doc.FullPath, StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                var byOwn = aOwn.CompareTo(bOwn);
                if (byOwn != 0)
                {
                    return byOwn;
                }

                var byPath = string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
                if (byPath != 0)
                {
                    return byPath;
                }

                var byLine = a.Line.CompareTo(b.Line);
                return byLine != 0 ? byLine : a.Column.CompareTo(b.Column);
            });

            var rows = new List<CodeLspReferenceRow>(Math.Min(mapped.Count, 2000));
            for (var i = 0; i < mapped.Count && i < 2000; i++)
            {
                var (path, line, endLine, column) = mapped[i];
                var name = Path.GetFileName(path);
                rows.Add(new CodeLspReferenceRow
                {
                    Display = string.Create(CultureInfo.InvariantCulture, $"{name}  L{line}:{column}"),
                    FullPath = path,
                    Line = line,
                    EndLine = endLine,
                });
            }

            EnqueueUiUpdate(() =>
            {
                if (doc.Disposed)
                {
                    return;
                }

                doc.ReferenceRows = rows;
                doc.ReferencesOpen = rows.Count > 0;
                CloseCodeHover(doc);
                DismissCodeLspCompletion(doc);
                doc.CodeActionsOpen = false;
                doc.SymbolsOpen = false;
                doc.DiagnosticsOpen = false;
                doc.SignatureOpen = false;
                doc.WorkspaceSymbolOpen = false;
                SetLspNotice(doc, rows.Count == 0
                    ? Loc.Instance["files.editorLsp.references.none"]
                    : Loc.Instance.Format(rows.Count == 1 ? "files.editorLsp.references.count.one" : "files.editorLsp.references.count.other", rows.Count.ToString(CultureInfo.InvariantCulture)));
                Invalidate();
            });
        }
        catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
        {
            Forge.Logging.ForgeLog.Debug("lsp", $"operation cancelled for '{doc.FullPath}'");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"references failed for '{doc.FullPath}': {ex.Message}");
        }
    }

    [Command]
    private void CodeLspSelectReference(int index)
    {
        var doc = ActiveCodeLspDocument();
        if (doc is null || index < 0 || index >= doc.ReferenceRows.Count)
        {
            return;
        }

        var row = doc.ReferenceRows[index];
        doc.ReferencesOpen = false;
        var workspace = doc.WorkspacePath;
        if (string.Equals(Path.GetFullPath(row.FullPath), Path.GetFullPath(doc.FullPath), StringComparison.OrdinalIgnoreCase))
        {
            var revealed = RevealCodeLines(doc.State, row.Line, row.EndLine);
            if (revealed > 0)
            {
                ScrollToCodeLine(doc.State, revealed - 1);
            }

            return;
        }

        var relative = ComputeRelativePreviewPath(workspace, row.FullPath);
        OpenPreviewFileTab(row.FullPath, relative, workspaceRootOverride: workspace, newTab: true, revealStartLine: row.Line, revealEndLine: row.EndLine);
    }

    [Command]
    private void CodeLspRename()
    {
        CloseActiveCodeEditorMenu();
        if (ActiveCodeState is not { } state || state.IsReadOnly)
        {
            return;
        }

        PinPreviewForSemanticAction(state);
        var doc = GetOrCreateCodeLspDocument(state);
        StartCodeLspNow(doc);
        SyncCodeLspText(state);
        if (doc.Session is not { } session)
        {
            ReportLspUnavailable(doc);
            return;
        }

        if (session.Client?.Capabilities is { SupportsRename: false })
        {
            SetLspNotice(doc, Loc.Instance.Format("files.editorLsp.unsupported", FeatureName("files.editorLsp.feature.rename")), isError: true);
            Invalidate();
            return;
        }

        var offset = Math.Clamp(state.Editor.Caret, 0, doc.Document.Snapshot.Length);
        var snapshot = doc.Document.Snapshot;
        var start = LspWordStart(snapshot, offset);
        var end = offset;
        while (end < snapshot.Length && (char.IsLetterOrDigit(snapshot[end]) || snapshot[end] == '_'))
        {
            end++;
        }

        var word = end > start ? snapshot.GetText(start, end - start) : string.Empty;
        var version = snapshot.Version;
        var caret = state.Editor.Caret;
        doc.RenameOffset = offset;
        doc.RenameVersion = version;
        if (session.Client?.Capabilities is { SupportsPrepareRename: true })
        {
            _ = PrepareLspRenameAsync(doc, session, word, version, caret);
        }
        else
        {
            OpenLspRenamePanel(doc, word);
        }
    }

    private async Task PrepareLspRenameAsync(CodeLspDocument doc, LanguageSession session, string fallbackWord, int version, int caret)
    {
        try
        {
            var preparation = await session.RequestPrepareRenameAsync(doc.Document, doc.RenameOffset, doc.Cts.Token).ConfigureAwait(false);
            if (doc.Disposed)
            {
                return;
            }

            if (preparation is null)
            {
                EnqueueUiUpdate(() =>
                {
                    if (!doc.Disposed)
                    {
                        SetLspNotice(doc, Loc.Instance["files.editorLsp.rename.none"]);
                        Invalidate();
                    }
                });
                return;
            }

            EnqueueUiUpdate(() =>
            {
                if (doc.Disposed || doc.State.IsReadOnly)
                {
                    return;
                }

                if (doc.Document.Snapshot.Version != version)
                {
                    SetLspNotice(doc, Loc.Instance["files.editorLsp.edit.documentChanged"], isError: true);
                    Invalidate();
                    return;
                }

                if (doc.State.Editor.Caret != caret)
                {
                    return;
                }

                OpenLspRenamePanel(doc, preparation.Placeholder ?? fallbackWord);
                Invalidate();
            });
        }
        catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
        {
            Forge.Logging.ForgeLog.Debug("lsp", $"prepare rename cancelled for '{doc.FullPath}'");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"prepare rename failed for '{doc.FullPath}': {ex.Message}");
        }
    }

    private void OpenLspRenamePanel(CodeLspDocument doc, string seed)
    {
        if (doc.State.IsReadOnly)
        {
            return;
        }

        doc.RenamePlaceholder = seed;
        doc.RenameEditor.SetText(seed);
        doc.RenameEditor.SelectAll();
        doc.RenameOpen = true;
        CloseCodeHover(doc);
        DismissCodeLspCompletion(doc);
        doc.ReferencesOpen = false;
        doc.CodeActionsOpen = false;
        doc.SymbolsOpen = false;
        doc.DiagnosticsOpen = false;
        doc.SignatureOpen = false;
        doc.WorkspaceSymbolOpen = false;
        Focus("lsp_rename_input");
    }

    [Command]
    private void CodeLspRenameCancel()
    {
        if (ActiveCodeLspDocument() is { } doc)
        {
            doc.RenameOpen = false;
        }
    }

    [Command]
    private void CodeLspRenameSubmit()
    {
        var doc = ActiveCodeLspDocument();
        if (doc is not { RenameOpen: true } || doc.Session is not { } session || doc.State.IsReadOnly)
        {
            return;
        }

        var newName = doc.RenameEditor.Value.Trim();
        if (newName.Length == 0 || string.Equals(newName, doc.RenamePlaceholder, StringComparison.Ordinal))
        {
            doc.RenameOpen = false;
            return;
        }

        var version = doc.RenameVersion;
        if (version != doc.Document.Snapshot.Version)
        {
            doc.RenameOpen = false;
            SetLspNotice(doc, Loc.Instance["files.editorLsp.edit.documentChanged"], isError: true);
            Invalidate();
            return;
        }

        doc.RenameOpen = false;
        _ = RequestLspRenameAsync(doc, session, newName, version);
    }

    private async Task RequestLspRenameAsync(CodeLspDocument doc, LanguageSession session, string newName, int version)
    {
        try
        {
            var edit = await session.RequestRenameAsync(doc.Document, doc.RenameOffset, newName, doc.Cts.Token).ConfigureAwait(false);
            if (edit is null || doc.Disposed)
            {
                EnqueueUiUpdate(() =>
                {
                    if (!doc.Disposed)
                    {
                        SetLspNotice(doc, Loc.Instance["files.editorLsp.action.noEdit"]);
                        Invalidate();
                    }
                });
                return;
            }

            await ApplyLspWorkspaceEditAsync(doc, edit, version).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
        {
            Forge.Logging.ForgeLog.Debug("lsp", $"rename cancelled for '{doc.FullPath}'");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"rename failed for '{doc.FullPath}': {ex.Message}");
            EnqueueUiUpdate(() =>
            {
                if (!doc.Disposed)
                {
                    SetLspNotice(doc, Loc.Instance.Format("files.lsp.unavailable", ex.Message), isError: true);
                    Invalidate();
                }
            });
        }
    }

    [Command]
    private void CodeLspCodeActions()
    {
        CloseActiveCodeEditorMenu();
        if (ActiveCodeState is not { } state || state.IsReadOnly)
        {
            return;
        }

        ShowCodeLspCodeActions(state);
    }

    [Command]
    private void CodeLspDiagnosticClick(int offset)
    {
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        var clamped = Math.Clamp(offset, 0, state.Editor.Length);
        state.Editor.Select(clamped, clamped);
        state.LastCaret = state.Editor.Caret;
        state.LastAnchor = state.Editor.Anchor;
        ShowCodeLspCodeActions(state);
    }

    private void ShowCodeLspCodeActions(CodeTabState state)
    {
        if (state.IsReadOnly)
        {
            return;
        }

        PinPreviewForSemanticAction(state);
        var doc = GetOrCreateCodeLspDocument(state);
        StartCodeLspNow(doc);
        SyncCodeLspText(state);
        if (doc.Session is not { } session)
        {
            ReportLspUnavailable(doc);
            return;
        }

        if (session.Client?.Capabilities is { SupportsCodeActions: false })
        {
            SetLspNotice(doc, Loc.Instance["files.editorLsp.codeAction.none"]);
            Invalidate();
            return;
        }

        var snapshot = doc.Document.Snapshot;
        var startOffset = Math.Clamp(Math.Min(state.Editor.SelectionStart, state.Editor.SelectionEnd), 0, snapshot.Length);
        var endOffset = Math.Clamp(Math.Max(state.Editor.SelectionStart, state.Editor.SelectionEnd), startOffset, snapshot.Length);
        if (doc.CodeActionRangeStart == startOffset && doc.CodeActionRangeEnd == endOffset && doc.CodeActions.Count > 0)
        {
            doc.CodeActionScheduled = false;
            doc.CodeActionGeneration++;
            doc.NoticeLine = string.Empty;
            CloseCodeHover(doc);
            DismissCodeLspCompletion(doc);
            doc.ReferencesOpen = false;
            doc.SymbolsOpen = false;
            doc.DiagnosticsOpen = false;
            doc.SignatureOpen = false;
            doc.WorkspaceSymbolOpen = false;
            doc.CodeActionsOpen = true;
            Invalidate();
            return;
        }

        doc.CodeActionScheduled = false;
        doc.CodeActionGeneration++;
        _ = RequestLspCodeActionsAsync(doc, session, startOffset, endOffset, showUi: true);
    }

    private void ScheduleCodeLspCodeActions(CodeTabState state, bool immediate)
    {
        if (!_codeLspDocuments.TryGetValue(state, out var doc) || doc.Disposed)
        {
            return;
        }

        var session = doc.Session;
        if (session?.Client?.Capabilities is not { SupportsCodeActions: true } || state.IsReadOnly)
        {
            if (doc.HasCodeActions || doc.CodeActionScheduled)
            {
                doc.HasCodeActions = false;
                doc.CodeActionScheduled = false;
                doc.CodeActionGeneration++;
                Invalidate();
            }

            return;
        }

        var snapshot = doc.Document.Snapshot;
        var start = Math.Clamp(Math.Min(state.Editor.SelectionStart, state.Editor.SelectionEnd), 0, snapshot.Length);
        var end = Math.Clamp(Math.Max(state.Editor.SelectionStart, state.Editor.SelectionEnd), start, snapshot.Length);
        if (!immediate && doc.CodeActionRangeStart == start && doc.CodeActionRangeEnd == end)
        {
            return;
        }

        doc.CodeActionGeneration++;
        doc.CodeActionScheduled = true;
        doc.CodeActionDueTime = Now + (immediate ? 0d : 0.3d);
        Invalidate();
    }

    [Command]
    private void CodeLspCodeActionDue()
    {
        var now = Now;
        foreach (var doc in _codeLspDocuments.Values)
        {
            if (doc.Disposed || !doc.CodeActionScheduled || doc.Session is not { } session)
            {
                continue;
            }

            if (now + 0.001 < doc.CodeActionDueTime)
            {
                Invalidate();
                continue;
            }

            doc.CodeActionScheduled = false;
            var snapshot = doc.Document.Snapshot;
            var start = Math.Clamp(Math.Min(doc.State.Editor.SelectionStart, doc.State.Editor.SelectionEnd), 0, snapshot.Length);
            var end = Math.Clamp(Math.Max(doc.State.Editor.SelectionStart, doc.State.Editor.SelectionEnd), start, snapshot.Length);
            _ = RequestLspCodeActionsAsync(doc, session, start, end, showUi: false);
        }
    }

    private async Task RequestLspCodeActionsAsync(CodeLspDocument doc, LanguageSession session, int startOffset, int endOffset, bool showUi)
    {
        var snapshot = doc.Document.Snapshot;
        var version = snapshot.Version;
        var generation = doc.CodeActionGeneration;
        var encoding = session.PositionEncoding;
        var startPos = snapshot.OffsetToPosition(startOffset, encoding);
        var endPos = snapshot.OffsetToPosition(endOffset, encoding);
        var range = new LspRange(new LspPosition(startPos.Line, startPos.Character), new LspPosition(endPos.Line, endPos.Character));
        var diagnostics = new List<LspDiagnostic>();
        for (var i = 0; i < doc.Diagnostics.Count; i++)
        {
            var diagnostic = doc.Diagnostics[i];
            if (TryMapLspRange(snapshot, diagnostic.Range, encoding, out var dStart, out var dEnd)
                && dStart <= endOffset && dEnd >= startOffset)
            {
                diagnostics.Add(diagnostic);
            }
        }

        try
        {
            var result = await session.RequestCodeActionsAsync(doc.Document, range, diagnostics.Count > 0 ? diagnostics : null, doc.Cts.Token).ConfigureAwait(false);
            if (doc.Disposed)
            {
                return;
            }

            if (result is null)
            {
                EnqueueUiUpdate(() =>
                {
                    if (doc.Disposed || generation != doc.CodeActionGeneration || version != doc.Document.Snapshot.Version)
                    {
                        return;
                    }

                    doc.CodeActions = [];
                    doc.HasCodeActions = false;
                    doc.CodeActionRangeStart = startOffset;
                    doc.CodeActionRangeEnd = endOffset;
                    doc.CodeActionScheduled = false;
                    doc.CodeActionsOpen = false;
                    if (showUi)
                    {
                        SetLspNotice(doc, Loc.Instance["files.editorLsp.noResponse"], isError: true);
                    }

                    Invalidate();
                });
                return;
            }

            var actions = new List<LspCodeAction>();
            for (var i = 0; i < result.Items.Count; i++)
            {
                var action = result.Items[i];
                if (!action.Disabled && !action.HasCommand)
                {
                    actions.Add(action);
                }
            }

            var unsupported = result.Unsupported + result.Malformed;
            EnqueueUiUpdate(() =>
            {
                if (doc.Disposed || generation != doc.CodeActionGeneration || version != doc.Document.Snapshot.Version)
                {
                    return;
                }

                var currentSnapshot = doc.Document.Snapshot;
                var currentStart = Math.Clamp(Math.Min(doc.State.Editor.SelectionStart, doc.State.Editor.SelectionEnd), 0, currentSnapshot.Length);
                var currentEnd = Math.Clamp(Math.Max(doc.State.Editor.SelectionStart, doc.State.Editor.SelectionEnd), currentStart, currentSnapshot.Length);
                if (currentStart != startOffset || currentEnd != endOffset)
                {
                    return;
                }

                doc.CodeActions = actions;
                doc.HasCodeActions = actions.Count > 0;
                doc.CodeActionRangeStart = startOffset;
                doc.CodeActionRangeEnd = endOffset;
                doc.CodeActionScheduled = false;
                doc.CodeActionsOpen = showUi && actions.Count > 0;
                if (showUi)
                {
                    CloseCodeHover(doc);
                    DismissCodeLspCompletion(doc);
                    doc.ReferencesOpen = false;
                    doc.SymbolsOpen = false;
                    doc.DiagnosticsOpen = false;
                    doc.SignatureOpen = false;
                    doc.WorkspaceSymbolOpen = false;
                    if (actions.Count == 0)
                    {
                        SetLspNotice(doc, unsupported > 0
                            ? Loc.Instance.Format("files.editorLsp.actions.ignored", unsupported.ToString(CultureInfo.InvariantCulture))
                            : Loc.Instance["files.editorLsp.codeAction.none"]);
                    }
                    else
                    {
                        doc.NoticeLine = string.Empty;
                    }
                }

                Invalidate();
            });
        }
        catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
        {
            Forge.Logging.ForgeLog.Debug("lsp", $"operation cancelled for '{doc.FullPath}'");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"code actions failed for '{doc.FullPath}': {ex.Message}");
            if (showUi)
            {
                EnqueueUiUpdate(() =>
                {
                    if (!doc.Disposed && generation == doc.CodeActionGeneration)
                    {
                        SetLspNotice(doc, Loc.Instance["files.editorLsp.noResponse"], isError: true);
                        Invalidate();
                    }
                });
            }
        }
    }

    [Command]
    private void CodeLspSelectCodeAction(int index)
    {
        var doc = ActiveCodeLspDocument();
        if (doc is null || index < 0 || index >= doc.CodeActions.Count || doc.Session is not { } session)
        {
            return;
        }

        var action = doc.CodeActions[index];
        doc.CodeActionsOpen = false;
        _ = ExecuteLspCodeActionAsync(doc, session, action);
    }

    private async Task ExecuteLspCodeActionAsync(CodeLspDocument doc, LanguageSession session, LspCodeAction action)
    {
        if (doc.Disposed || doc.State.IsReadOnly)
        {
            return;
        }

        var version = doc.Document.Snapshot.Version;
        try
        {
            if (action.NeedsResolve)
            {
                action = await session.ResolveCodeActionAsync(action, doc.Cts.Token).ConfigureAwait(false) ?? action;
            }

            if (action.Edit is { } edit)
            {
                await ApplyLspWorkspaceEditAsync(doc, edit, version).ConfigureAwait(false);
            }
            else
            {
                EnqueueUiUpdate(() =>
                {
                    if (!doc.Disposed)
                    {
                        SetLspNotice(doc, Loc.Instance["files.editorLsp.action.noEdit"]);
                        Invalidate();
                    }
                });
            }
        }
        catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
        {
            Forge.Logging.ForgeLog.Debug("lsp", $"operation cancelled for '{doc.FullPath}'");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"applying code action failed: {ex.Message}");
            EnqueueUiUpdate(() =>
            {
                if (!doc.Disposed)
                {
                    SetLspNotice(doc, Loc.Instance.Format("files.lsp.unavailable", ex.Message), isError: true);
                    Invalidate();
                }
            });
        }
    }

    [Command]
    private void CodeLspFormat()
    {
        CloseActiveCodeEditorMenu();
        if (ActiveCodeState is not { } state || state.IsReadOnly)
        {
            return;
        }

        PinPreviewForSemanticAction(state);
        var doc = GetOrCreateCodeLspDocument(state);
        StartCodeLspNow(doc);
        SyncCodeLspText(state);
        if (doc.Session is not { } session)
        {
            ReportLspUnavailable(doc);
            return;
        }

        var caps = session.Client?.Capabilities;
        if (caps is { SupportsFormatting: false, SupportsRangeFormatting: false })
        {
            SetLspNotice(doc, Loc.Instance.Format("files.editorLsp.unsupported", FeatureName("files.editorLsp.feature.format")), isError: true);
            Invalidate();
            return;
        }

        _ = RequestLspFormatAsync(doc, session);
    }

    private async Task RequestLspFormatAsync(CodeLspDocument doc, LanguageSession session)
    {
        var snapshot = doc.Document.Snapshot;
        var version = snapshot.Version;
        var encoding = session.PositionEncoding;
        var fullRange = new LspRange(
            new LspPosition(0, 0),
            new LspPosition(snapshot.LineCount, 0));
        LspRange? range = null;
        var caps = session.Client?.Capabilities;
        if (caps is { SupportsRangeFormatting: true })
        {
            var startOffset = Math.Clamp(Math.Min(doc.State.Editor.SelectionStart, doc.State.Editor.SelectionEnd), 0, snapshot.Length);
            var endOffset = Math.Clamp(Math.Max(doc.State.Editor.SelectionStart, doc.State.Editor.SelectionEnd), startOffset, snapshot.Length);
            if (endOffset > startOffset)
            {
                var startPos = snapshot.OffsetToPosition(startOffset, encoding);
                var endPos = snapshot.OffsetToPosition(endOffset, encoding);
                range = new LspRange(new LspPosition(startPos.Line, startPos.Character), new LspPosition(endPos.Line, endPos.Character));
            }
            else if (caps is { SupportsFormatting: false })
            {
                range = fullRange;
            }
        }

        try
        {
            var edits = await session.RequestFormattingAsync(doc.Document, range, 4, true, doc.Cts.Token).ConfigureAwait(false);
            if (doc.Disposed)
            {
                return;
            }

            if (edits is null)
            {
                EnqueueUiUpdate(() =>
                {
                    if (!doc.Disposed)
                    {
                        SetLspNotice(doc, Loc.Instance["files.editorLsp.noResponse"], isError: true);
                        Invalidate();
                    }
                });
                return;
            }

            if (edits.Count == 0)
            {
                EnqueueUiUpdate(() =>
                {
                    if (!doc.Disposed)
                    {
                        SetLspNotice(doc, Loc.Instance["files.editorLsp.format.none"]);
                        Invalidate();
                    }
                });
                return;
            }

            EnqueueUiUpdate(() =>
            {
                if (doc.Disposed)
                {
                    return;
                }

                if (doc.State.IsReadOnly)
                {
                    SetLspNotice(doc, Loc.Instance["files.editorLsp.edit.cancelled"]);
                    Invalidate();
                    return;
                }

                if (doc.Document.Snapshot.Version != version)
                {
                    SetLspNotice(doc, Loc.Instance["files.editorLsp.edit.documentChanged"], isError: true);
                    Invalidate();
                    return;
                }

                if (!TryMapTextEdits(snapshot, edits, encoding, out var mapped, out var unapplied, out var failure))
                {
                    Forge.Logging.ForgeLog.Warn("lsp", $"formatting edits could not be applied for '{doc.FullPath}': {failure}");
                    SetLspNotice(doc, Loc.Instance.Format("files.editorLsp.edit.partial", unapplied.ToString(CultureInfo.InvariantCulture)), isError: true);
                    Invalidate();
                    return;
                }

                var newLine = NewLineStyleOf(snapshot.GetText());
                var newText = ApplyMappedTextEdits(snapshot, mapped, newLine);
                if (string.Equals(newText, doc.State.Editor.Value, StringComparison.Ordinal))
                {
                    SetLspNotice(doc, Loc.Instance["files.editorLsp.format.none"]);
                    Invalidate();
                    return;
                }

                if (!ApplyProgrammaticCodeEdit(doc.State, newText))
                {
                    SetLspNotice(doc, Loc.Instance["files.editorLsp.edit.cancelled"]);
                    Invalidate();
                    return;
                }

                SetLspNotice(doc, Loc.Instance.Format("files.editorLsp.format.applied", edits.Count.ToString(CultureInfo.InvariantCulture)));
                Invalidate();
            });
        }
        catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
        {
            Forge.Logging.ForgeLog.Debug("lsp", $"formatting cancelled for '{doc.FullPath}'");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"formatting failed for '{doc.FullPath}': {ex.Message}");
            EnqueueUiUpdate(() =>
            {
                if (!doc.Disposed)
                {
                    SetLspNotice(doc, Loc.Instance["files.editorLsp.noResponse"], isError: true);
                    Invalidate();
                }
            });
        }
    }

    private readonly record struct MappedTextEdit(int Start, int End, string Text);

    private static bool TryMapTextEdits(
        TextSnapshot snapshot,
        IReadOnlyList<LspTextEdit> edits,
        PositionEncoding encoding,
        out List<MappedTextEdit> mapped,
        out int unapplied,
        out string failure)
    {
        mapped = new List<MappedTextEdit>(edits.Count);
        var failed = 0;
        for (var i = 0; i < edits.Count; i++)
        {
            var edit = edits[i];
            if (!TryMapLspRange(snapshot, edit.Range, encoding, out var start, out var end)
                || start < 0 || end < start || end > snapshot.Length)
            {
                failed++;
                continue;
            }

            mapped.Add(new MappedTextEdit(start, end, edit.NewText));
        }

        if (failed > 0)
        {
            mapped.Clear();
            unapplied = edits.Count;
            failure = $"{failed} edit(s) did not map";
            return false;
        }

        mapped.Sort(static (a, b) =>
        {
            var byStart = a.Start.CompareTo(b.Start);
            return byStart != 0 ? byStart : a.End.CompareTo(b.End);
        });
        for (var i = 1; i < mapped.Count; i++)
        {
            if (mapped[i].Start < mapped[i - 1].End)
            {
                mapped.Clear();
                unapplied = edits.Count;
                failure = "edits overlap";
                return false;
            }
        }

        unapplied = 0;
        failure = string.Empty;
        return true;
    }

    private static string ApplyMappedTextEdits(TextSnapshot snapshot, List<MappedTextEdit> mapped, string newLine)
    {
        if (mapped.Count == 0)
        {
            return snapshot.GetText();
        }

        var builder = new StringBuilder(snapshot.GetText());
        for (var i = mapped.Count - 1; i >= 0; i--)
        {
            var edit = mapped[i];
            builder.Remove(edit.Start, edit.End - edit.Start);
            builder.Insert(edit.Start, NormalizeNewlinesTo(edit.Text, newLine));
        }

        return builder.ToString();
    }

    private sealed class WorkspaceEditTarget
    {
        public required string Path { get; init; }
        public required LspFileEdit File { get; init; }
        public CodeTabState? OpenState { get; init; }
        public string Original { get; init; } = string.Empty;
        public int TextVersion { get; init; }
    }

    private sealed class PendingOpenEdit
    {
        public required WorkspaceEditTarget Target { get; init; }
        public required string NewText { get; init; }
    }

    private sealed class PendingDiskEdit
    {
        public required WorkspaceEditTarget Target { get; init; }
        public required string Original { get; init; }
        public required string Updated { get; init; }
        public required TextFileFormat Format { get; init; }
    }

    private async Task ApplyLspWorkspaceEditAsync(CodeLspDocument doc, WorkspaceEdit edit, int? expectedVersion = null)
    {
        if (doc.Disposed)
        {
            return;
        }

        var session = doc.Session;
        var encoding = session?.PositionEncoding ?? PositionEncoding.Utf16;
        List<WorkspaceEditTarget>? targets;
        try
        {
            targets = await RunOnUiThreadAsync(() =>
            {
                if (doc.Disposed)
                {
                    return null;
                }

                if (doc.State.IsReadOnly)
                {
                    SetLspNotice(doc, Loc.Instance["files.editorLsp.edit.cancelled"]);
                    Invalidate();
                    return null;
                }

                if (expectedVersion is { } expected && doc.Document.Snapshot.Version != expected)
                {
                    SetLspNotice(doc, Loc.Instance["files.editorLsp.edit.documentChanged"], isError: true);
                    Invalidate();
                    return null;
                }

                var list = new List<WorkspaceEditTarget>(edit.Files.Count);
                for (var i = 0; i < edit.Files.Count; i++)
                {
                    var file = edit.Files[i];
                    var path = LspUri.ToPath(file.Uri);
                    if (string.IsNullOrEmpty(path))
                    {
                        continue;
                    }

                    var openState = FindOpenCodeStateByPath(path);
                    list.Add(openState is null
                        ? new WorkspaceEditTarget { Path = path, File = file }
                        : new WorkspaceEditTarget
                        {
                            Path = path,
                            File = file,
                            OpenState = openState,
                            Original = openState.Editor.Value,
                            TextVersion = openState.Editor.TextVersion,
                        });
                }

                return list;
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"could not capture workspace edit targets: {ex.Message}");
            return;
        }

        if (targets is null)
        {
            return;
        }

        var pendingOpen = new List<PendingOpenEdit>();
        var pendingDisk = new List<PendingDiskEdit>();
        var failedEdits = 0;
        var conflict = false;
        foreach (var target in targets)
        {
            if (doc.Disposed)
            {
                return;
            }

            var file = target.File;
            if (target.OpenState is { } openState)
            {
                if (openState.IsReadOnly)
                {
                    failedEdits += file.Edits.Count;
                    Forge.Logging.ForgeLog.Warn("lsp", $"workspace edit skipped read-only '{target.Path}'");
                    continue;
                }

                var snapshot = TextSnapshot.FromText(target.Original, 0, encoding);
                if (!TryMapTextEdits(snapshot, file.Edits, encoding, out var mapped, out var unapplied, out var failure))
                {
                    failedEdits += unapplied;
                    Forge.Logging.ForgeLog.Warn("lsp", $"workspace edit for '{target.Path}' could not apply: {failure}");
                    continue;
                }

                var newLine = NewLineStyleOf(target.Original);
                var newText = ApplyMappedTextEdits(snapshot, mapped, newLine);
                if (string.Equals(newText, target.Original, StringComparison.Ordinal))
                {
                    continue;
                }

                pendingOpen.Add(new PendingOpenEdit { Target = target, NewText = newText });
                continue;
            }

            TextFileData data;
            try
            {
                data = await TextFileCodec.ReadAsync(target.Path, doc.Cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
            {
                Forge.Logging.ForgeLog.Debug("lsp", $"workspace edit cancelled while reading '{target.Path}'");
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failedEdits += file.Edits.Count;
                Forge.Logging.ForgeLog.Warn("lsp", $"could not read '{target.Path}' for workspace edit: {ex.Message}");
                continue;
            }

            if (data.IsBinary)
            {
                failedEdits += file.Edits.Count;
                Forge.Logging.ForgeLog.Warn("lsp", $"workspace edit skipped binary file '{target.Path}'");
                continue;
            }

            var original = data.Text;
            var diskSnapshot = TextSnapshot.FromText(original, 0, encoding);
            if (!TryMapTextEdits(diskSnapshot, file.Edits, encoding, out var diskMapped, out var diskUnapplied, out var diskFailure))
            {
                failedEdits += diskUnapplied;
                Forge.Logging.ForgeLog.Warn("lsp", $"workspace edit for '{target.Path}' could not apply: {diskFailure}");
                continue;
            }

            var diskNewLine = data.Format.LineEnding switch
            {
                LineEnding.CrLf => "\r\n",
                LineEnding.Lf => "\n",
                _ => NewLineStyleOf(original),
            };
            var updated = ApplyMappedTextEdits(diskSnapshot, diskMapped, diskNewLine);
            if (string.Equals(updated, original, StringComparison.Ordinal))
            {
                continue;
            }

            pendingDisk.Add(new PendingDiskEdit
            {
                Target = target,
                Original = original,
                Updated = updated,
                Format = data.Format,
            });
        }

        var diskToWrite = new List<PendingDiskEdit>(pendingDisk);
        var aborted = false;
        try
        {
            await RunOnUiThreadAsync(() =>
            {
                if (doc.Disposed)
                {
                    aborted = true;
                    return;
                }

                if (doc.State.IsReadOnly)
                {
                    aborted = true;
                    SetLspNotice(doc, Loc.Instance["files.editorLsp.edit.cancelled"]);
                    Invalidate();
                    return;
                }

                if (expectedVersion is { } expected && doc.Document.Snapshot.Version != expected)
                {
                    aborted = true;
                    SetLspNotice(doc, Loc.Instance["files.editorLsp.edit.documentChanged"], isError: true);
                    Invalidate();
                    return;
                }

                for (var i = diskToWrite.Count - 1; i >= 0; i--)
                {
                    var pending = diskToWrite[i];
                    if (FindOpenCodeStateByPath(pending.Target.Path) is not null)
                    {
                        failedEdits += pending.Target.File.Edits.Count;
                        conflict = true;
                        Forge.Logging.ForgeLog.Warn("lsp", $"workspace edit skipped '{pending.Target.Path}' because the file is open");
                        diskToWrite.RemoveAt(i);
                    }
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"could not validate workspace edit targets: {ex.Message}");
            return;
        }

        if (aborted)
        {
            return;
        }

        var appliedFiles = 0;
        var appliedEdits = 0;
        var diskChanged = false;
        foreach (var pending in diskToWrite)
        {
            if (doc.Disposed)
            {
                return;
            }

            var path = pending.Target.Path;
            var edits = pending.Target.File.Edits;
            try
            {
                var current = await TextFileCodec.ReadAsync(path, doc.Cts.Token).ConfigureAwait(false);
                if (current.IsBinary || !string.Equals(current.Text, pending.Original, StringComparison.Ordinal))
                {
                    failedEdits += edits.Count;
                    conflict = true;
                    Forge.Logging.ForgeLog.Warn("lsp", $"workspace edit skipped '{path}' after external change");
                    continue;
                }

                await TextFileCodec.WriteAsync(
                    path,
                    TextSnapshot.FromText(pending.Updated, 0, encoding),
                    pending.Format,
                    doc.Cts.Token).ConfigureAwait(false);
                appliedFiles++;
                appliedEdits += edits.Count;
                diskChanged = true;
                try
                {
                    await doc.Pool!.GetRegistryAsync(doc.WorkspacePath, doc.Cts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    Forge.Logging.ForgeLog.Warn("lsp", "workspace registry refresh failed after edit: " + ex.Message);
                }
            }
            catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
            {
                Forge.Logging.ForgeLog.Debug("lsp", $"workspace edit cancelled while writing '{path}'");
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failedEdits += edits.Count;
                Forge.Logging.ForgeLog.Warn("lsp", $"could not write '{path}' for workspace edit: {ex.Message}");
            }
        }

        if (pendingOpen.Count > 0)
        {
            try
            {
                await RunOnUiThreadAsync(() =>
                {
                    foreach (var pending in pendingOpen)
                    {
                        if (doc.Disposed)
                        {
                            break;
                        }

                        var target = pending.Target;
                        var openState = target.OpenState!;
                        var current = FindOpenCodeStateByPath(target.Path);
                        if (!ReferenceEquals(current, openState) || openState.IsReadOnly ||
                            openState.Editor.TextVersion != target.TextVersion ||
                            !string.Equals(openState.Editor.Value, target.Original, StringComparison.Ordinal))
                        {
                            failedEdits += target.File.Edits.Count;
                            conflict = true;
                            Forge.Logging.ForgeLog.Warn("lsp", $"workspace edit skipped '{target.Path}' because the open document changed");
                            continue;
                        }

                        if (!ApplyProgrammaticCodeEdit(openState, pending.NewText))
                        {
                            failedEdits += target.File.Edits.Count;
                            continue;
                        }

                        appliedFiles++;
                        appliedEdits += target.File.Edits.Count;
                        RefreshPreviewTitleForCodeState(openState);
                    }

                    if (diskChanged)
                    {
                        RefreshLiveGitSnapshot();
                    }

                    Invalidate();
                }).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Forge.Logging.ForgeLog.Warn("lsp", $"could not apply workspace edit to open documents: {ex.Message}");
                return;
            }
        }

        EnqueueUiUpdate(() =>
        {
            if (doc.Disposed)
            {
                return;
            }

            if (diskChanged && pendingOpen.Count == 0)
            {
                RefreshLiveGitSnapshot();
            }

            var message = Loc.Instance.Format(
                "files.editorLsp.edit.applied",
                appliedFiles.ToString(CultureInfo.InvariantCulture),
                appliedEdits.ToString(CultureInfo.InvariantCulture));
            var partial = failedEdits + edit.UnsupportedOperations;
            if (partial > 0)
            {
                message += " " + Loc.Instance.Format("files.editorLsp.edit.partial", partial.ToString(CultureInfo.InvariantCulture));
            }

            if (appliedFiles == 0 && conflict)
            {
                message = Loc.Instance["files.editorLsp.edit.documentChanged"];
            }

            SetLspNotice(doc, message, isError: conflict || (appliedFiles == 0 && partial > 0));
            Invalidate();
        });
    }

    private CodeTabState? FindOpenCodeStateByPath(string fullPath)
    {
        var full = NormalizePreviewFullPath(fullPath);
        for (var i = 0; i < _previewTabs.Count; i++)
        {
            if (_previewTabs[i].Code is { } previewCode &&
                string.Equals(NormalizePreviewFullPath(previewCode.FullPath), full, StringComparison.OrdinalIgnoreCase))
            {
                return previewCode;
            }
        }

        for (var i = 0; i < _tabs.Count; i++)
        {
            if (_tabs[i].CodeState is { } code &&
                string.Equals(NormalizePreviewFullPath(code.FullPath), full, StringComparison.OrdinalIgnoreCase))
            {
                return code;
            }
        }

        return null;
    }

    [Command]
    private void CodeLspSymbols()
    {
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        PinPreviewForSemanticAction(state);
        var doc = GetOrCreateCodeLspDocument(state);
        StartCodeLspNow(doc);
        SyncCodeLspText(state);
        if (doc.Session is not { } session)
        {
            ReportLspUnavailable(doc);
            return;
        }

        if (session.Client?.Capabilities is { SupportsDocumentSymbols: false })
        {
            SetLspNotice(doc, Loc.Instance["files.editorLsp.noResponse"], isError: true);
            Invalidate();
            return;
        }

        _ = RequestLspSymbolsAsync(doc, session);
    }

    private async Task RequestLspSymbolsAsync(CodeLspDocument doc, LanguageSession session)
    {
        try
        {
            var symbols = await session.RequestDocumentSymbolsAsync(doc.Document, doc.Cts.Token).ConfigureAwait(false);
            if (symbols is null || doc.Disposed)
            {
                EnqueueUiUpdate(() =>
                {
                    if (!doc.Disposed)
                    {
                        SetLspNotice(doc, Loc.Instance["files.editorLsp.noResponse"], isError: true);
                        Invalidate();
                    }
                });
                return;
            }

            var rows = new List<CodeLspSymbolRow>();
            void AddSymbols(IReadOnlyList<DocumentSymbol> list, int depth)
            {
                for (var i = 0; i < list.Count && rows.Count < 1000; i++)
                {
                    var symbol = list[i];
                    var indent = depth > 0 ? new string(' ', depth * 2) : string.Empty;
                    rows.Add(new CodeLspSymbolRow
                    {
                        Display = indent + symbol.Name + (string.IsNullOrEmpty(symbol.Detail) ? string.Empty : "  " + symbol.Detail),
                        Line = symbol.SelectionRange.Start.Line + 1,
                        Column = symbol.SelectionRange.Start.Character + 1,
                    });
                    if (symbol.Children.Count > 0)
                    {
                        AddSymbols(symbol.Children, depth + 1);
                    }
                }
            }

            AddSymbols(symbols, 0);
            EnqueueUiUpdate(() =>
            {
                if (doc.Disposed)
                {
                    return;
                }

                doc.SymbolRows = rows;
                doc.SymbolsOpen = rows.Count > 0;
                CloseCodeHover(doc);
                DismissCodeLspCompletion(doc);
                doc.ReferencesOpen = false;
                doc.CodeActionsOpen = false;
                doc.DiagnosticsOpen = false;
                doc.SignatureOpen = false;
                doc.WorkspaceSymbolOpen = false;
                SetLspNotice(doc, rows.Count == 0 ? Loc.Instance["files.editorLsp.symbol.none"] : string.Create(CultureInfo.InvariantCulture, $"{rows.Count} symbols"));
                Invalidate();
            });
        }
        catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
        {
            Forge.Logging.ForgeLog.Debug("lsp", $"operation cancelled for '{doc.FullPath}'");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"document symbols failed for '{doc.FullPath}': {ex.Message}");
        }
    }

    [Command]
    private void CodeLspSelectSymbol(int index)
    {
        var doc = ActiveCodeLspDocument();
        if (doc is null || index < 0 || index >= doc.SymbolRows.Count)
        {
            return;
        }

        var row = doc.SymbolRows[index];
        doc.SymbolsOpen = false;
        var revealed = RevealCodeLines(doc.State, row.Line, row.Line);
        if (revealed > 0)
        {
            ScrollToCodeLine(doc.State, revealed - 1);
        }
    }

    [Command]
    private void CodeLspDiagnostics()
    {
        if (ActiveCodeLspDocument() is not { } doc)
        {
            return;
        }

        doc.DiagnosticsOpen = !doc.DiagnosticsOpen;
        CloseCodeHover(doc);
        DismissCodeLspCompletion(doc);
        doc.ReferencesOpen = false;
        doc.CodeActionsOpen = false;
        doc.SymbolsOpen = false;
    }

    [Command]
    private void CodeLspSetDiagnosticFilter(int filter)
    {
        if (ActiveCodeLspDocument() is { } doc)
        {
            doc.DiagnosticsFilter = Math.Clamp(filter, 0, 4);
            doc.DiagnosticsOpen = true;
            Invalidate();
        }
    }

    [Command]
    private void CodeLspCloseDiagnostics()
    {
        if (ActiveCodeLspDocument() is { } doc)
        {
            doc.DiagnosticsOpen = false;
        }
    }

    [Command]
    private void CodeLspDragDiagnosticsPanel()
    {
        if (ActiveCodeLspDocument() is not { } doc)
        {
            return;
        }

        if (doc.DiagnosticsPanelDrag.Phase == DragPhase.Down)
        {
            doc.DiagnosticsPanelDragStartHeight = doc.DiagnosticsPanelHeight;
        }
        else if (doc.DiagnosticsPanelDrag.Phase == DragPhase.Move)
        {
            var floating = FindFloatingPreviewAppForState(doc.State);
            var editorHeight = floating is not null
                ? floating.BoundsOf(ForgeCodeDiffView.CodeEditorFieldId).Height
                : BoundsOf(ForgeCodeDiffView.CodeEditorFieldId).Height;
            var maxHeight = MathF.Max(160f, (editorHeight > 0f ? editorHeight : 360f) - 120f);
            var deltaY = doc.DiagnosticsPanelDrag.WindowPoint.Y - doc.DiagnosticsPanelDrag.StartWindowPoint.Y;
            doc.DiagnosticsPanelHeight = Math.Clamp(doc.DiagnosticsPanelDragStartHeight - deltaY, 160f, maxHeight);
            Invalidate();
        }
    }

    [Command]
    private void CodeLspSelectDiagnostic(int index)
    {
        var doc = ActiveCodeLspDocument();
        if (doc is null || index < 0 || index >= doc.Diagnostics.Count)
        {
            return;
        }

        SyncCodeLspText(doc.State);
        var diagnostic = doc.Diagnostics[index];
        var snapshot = doc.Document.Snapshot;
        var encoding = doc.Session?.PositionEncoding ?? snapshot.PositionEncoding;
        var offset = -1;
        if (TryMapLspRange(snapshot, diagnostic.Range, encoding, out var start, out _))
        {
            offset = start;
        }

        if (offset < 0)
        {
            offset = EditorLineStartOffset(doc.State, diagnostic.Range.Start.Line + 1);
        }

        RevealCodeOffset(doc.State, offset);
    }

    private void RevealCodeOffset(CodeTabState state, int offset)
    {
        var editor = state.Editor;
        offset = Math.Clamp(offset, 0, editor.Length);
        var line = editor.BlockOf(offset);
        editor.UnfoldContaining(line);
        editor.Select(offset, offset);
        state.LastCaret = editor.Caret;
        state.LastAnchor = editor.Anchor;
        ScrollToCodeLine(state, line);
        Invalidate();
    }

    [Command]
    private void CodeLspDismissPopups()
    {
        if (ActiveCodeLspDocument() is not { } doc)
        {
            return;
        }

        CloseCodeHover(doc);
        DismissCodeLspCompletion(doc);
        doc.ReferencesOpen = false;
        doc.CodeActionsOpen = false;
        doc.SymbolsOpen = false;
        doc.DiagnosticsOpen = false;
        doc.RenameOpen = false;
        doc.SignatureOpen = false;
        doc.WorkspaceSymbolOpen = false;
        Invalidate();
    }

    [Command]
    private void CodeLspSignatureHelp()
    {
        CloseActiveCodeEditorMenu();
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        PinPreviewForSemanticAction(state);
        var doc = GetOrCreateCodeLspDocument(state);
        StartCodeLspNow(doc);
        SyncCodeLspText(state);
        if (doc.Session is not { } session)
        {
            ReportLspUnavailable(doc);
            return;
        }

        if (session.Client?.Capabilities is { SupportsSignatureHelp: false })
        {
            SetLspNotice(doc, Loc.Instance["files.editorLsp.noResponse"], isError: true);
            Invalidate();
            return;
        }

        var offset = Math.Clamp(state.Editor.Caret, 0, doc.Document.Snapshot.Length);
        string? trigger = null;
        if (offset > 0)
        {
            var previous = doc.Document.Snapshot[offset - 1];
            if (previous is '(' or ',')
            {
                trigger = previous.ToString();
            }
        }

        _ = RequestLspSignatureHelpAsync(doc, session, trigger);
    }

    private async Task RequestLspSignatureHelpAsync(CodeLspDocument doc, LanguageSession session, string? trigger)
    {
        try
        {
            var help = await session.RequestSignatureHelpAsync(doc.Document, doc.State.Editor.Caret, trigger, retrigger: true, doc.Cts.Token).ConfigureAwait(false);
            if (doc.Disposed)
            {
                return;
            }

            EnqueueUiUpdate(() =>
            {
                if (doc.Disposed)
                {
                    return;
                }

                if (help is null || help.Signatures.Count == 0)
                {
                    doc.SignatureOpen = false;
                    doc.Signature = null;
                    Invalidate();
                    return;
                }

                doc.Signature = help;
                doc.SignatureIndex = Math.Clamp(help.ActiveSignature, 0, help.Signatures.Count - 1);
                doc.SignatureOpen = true;
                CloseCodeHover(doc);
                DismissCodeLspCompletion(doc);
                doc.ReferencesOpen = false;
                doc.CodeActionsOpen = false;
                doc.SymbolsOpen = false;
                doc.DiagnosticsOpen = false;
                doc.WorkspaceSymbolOpen = false;
                Invalidate();
            });
        }
        catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
        {
            Forge.Logging.ForgeLog.Debug("lsp", $"operation cancelled for '{doc.FullPath}'");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"signature help failed for '{doc.FullPath}': {ex.Message}");
        }
    }

    [Command]
    private void CodeLspSignatureNext()
    {
        if (ActiveCodeLspDocument() is { SignatureOpen: true, Signature: { } signature } doc)
        {
            doc.SignatureIndex = (doc.SignatureIndex + 1) % Math.Max(1, signature.Signatures.Count);
        }
    }

    [Command]
    private void CodeLspSignaturePrev()
    {
        if (ActiveCodeLspDocument() is { SignatureOpen: true, Signature: { } signature } doc)
        {
            doc.SignatureIndex = (doc.SignatureIndex - 1 + Math.Max(1, signature.Signatures.Count)) % Math.Max(1, signature.Signatures.Count);
        }
    }

    [Command]
    private void CodeLspSelectSignature(int index)
    {
        if (ActiveCodeLspDocument() is { SignatureOpen: true, Signature: { } signature } doc
            && index >= 0 && index < signature.Signatures.Count)
        {
            doc.SignatureIndex = index;
        }
    }

    [Command]
    private void CodeLspWorkspaceSymbol()
    {
        CloseActiveCodeEditorMenu();
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        PinPreviewForSemanticAction(state);
        var doc = GetOrCreateCodeLspDocument(state);
        StartCodeLspNow(doc);
        SyncCodeLspText(state);
        if (doc.Session is not { } session)
        {
            ReportLspUnavailable(doc);
            return;
        }

        if (session.Client?.Capabilities is { SupportsWorkspaceSymbol: false })
        {
            SetLspNotice(doc, Loc.Instance.Format("files.editorLsp.unsupported", FeatureName("files.editorLsp.feature.workspaceSymbol")), isError: true);
            Invalidate();
            return;
        }

        doc.WorkspaceSymbolOpen = true;
        doc.WorkspaceSymbolRows = [];
        doc.WorkspaceSymbolIndex = 0;
        doc.WorkspaceSymbolEditor.SetText(string.Empty);
        CloseCodeHover(doc);
        DismissCodeLspCompletion(doc);
        doc.ReferencesOpen = false;
        doc.CodeActionsOpen = false;
        doc.SymbolsOpen = false;
        doc.DiagnosticsOpen = false;
        doc.SignatureOpen = false;
        doc.RenameOpen = false;
        Focus("lsp_symbol_input");
        _ = RequestLspWorkspaceSymbolsAsync(doc, session, string.Empty);
    }

    [Command]
    private void CodeLspWorkspaceSymbolChanged()
    {
        if (ActiveCodeLspDocument() is not { WorkspaceSymbolOpen: true } doc || doc.Session is not { } session)
        {
            return;
        }

        _ = RequestLspWorkspaceSymbolsAsync(doc, session, doc.WorkspaceSymbolEditor.Value);
    }

    [Command]
    private void CodeLspWorkspaceSymbolNext()
    {
        if (ActiveCodeLspDocument() is { WorkspaceSymbolOpen: true, WorkspaceSymbolRows.Count: > 0 } doc)
        {
            doc.WorkspaceSymbolIndex = (doc.WorkspaceSymbolIndex + 1) % doc.WorkspaceSymbolRows.Count;
        }
    }

    [Command]
    private void CodeLspWorkspaceSymbolPrev()
    {
        if (ActiveCodeLspDocument() is { WorkspaceSymbolOpen: true, WorkspaceSymbolRows.Count: > 0 } doc)
        {
            doc.WorkspaceSymbolIndex = (doc.WorkspaceSymbolIndex - 1 + doc.WorkspaceSymbolRows.Count) % doc.WorkspaceSymbolRows.Count;
        }
    }

    [Command]
    private void CodeLspWorkspaceSymbolAccept()
    {
        if (ActiveCodeLspDocument() is { WorkspaceSymbolOpen: true, WorkspaceSymbolRows.Count: > 0 } doc)
        {
            CodeLspSelectWorkspaceSymbol(doc.WorkspaceSymbolIndex);
        }
    }

    [Command]
    private void CodeLspWorkspaceSymbolClose()
    {
        if (ActiveCodeLspDocument() is { } doc)
        {
            doc.WorkspaceSymbolOpen = false;
        }
    }

    private async Task RequestLspWorkspaceSymbolsAsync(CodeLspDocument doc, LanguageSession session, string query)
    {
        var generation = Interlocked.Increment(ref doc.WorkspaceSymbolGeneration);
        try
        {
            var symbols = await session.RequestWorkspaceSymbolsAsync(query, doc.Cts.Token).ConfigureAwait(false);
            if (symbols is null || doc.Disposed || generation != Interlocked.Read(ref doc.WorkspaceSymbolGeneration))
            {
                return;
            }

            var rows = new List<CodeLspWorkspaceSymbolRow>(Math.Min(symbols.Count, 200));
            for (var i = 0; i < symbols.Count && rows.Count < 200; i++)
            {
                var symbol = symbols[i];
                var path = LspUri.ToPath(symbol.Uri);
                if (string.IsNullOrEmpty(path))
                {
                    continue;
                }

                var range = symbol.Range;
                var line = range is { } r ? r.Start.Line + 1 : 1;
                var endLine = range is { } e ? Math.Max(line, e.End.Line + 1) : line;
                var fileName = Path.GetFileName(path);
                var detail = string.IsNullOrWhiteSpace(symbol.ContainerName) ? fileName : symbol.ContainerName + " · " + fileName;
                rows.Add(new CodeLspWorkspaceSymbolRow
                {
                    Display = symbol.Name,
                    Detail = detail,
                    FullPath = path,
                    Line = line,
                    EndLine = endLine,
                });
            }

            EnqueueUiUpdate(() =>
            {
                if (doc.Disposed || generation != Interlocked.Read(ref doc.WorkspaceSymbolGeneration))
                {
                    return;
                }

                doc.WorkspaceSymbolRows = rows;
                doc.WorkspaceSymbolIndex = Math.Clamp(doc.WorkspaceSymbolIndex, 0, Math.Max(0, rows.Count - 1));
                Invalidate();
            });
        }
        catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
        {
            Forge.Logging.ForgeLog.Debug("lsp", $"operation cancelled for '{doc.FullPath}'");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"workspace symbols failed for '{doc.FullPath}': {ex.Message}");
        }
    }

    [Command]
    private void CodeLspSelectWorkspaceSymbol(int index)
    {
        var doc = ActiveCodeLspDocument();
        if (doc is null || index < 0 || index >= doc.WorkspaceSymbolRows.Count)
        {
            return;
        }

        var row = doc.WorkspaceSymbolRows[index];
        doc.WorkspaceSymbolOpen = false;
        var workspace = doc.WorkspacePath;
        if (string.Equals(Path.GetFullPath(row.FullPath), Path.GetFullPath(doc.FullPath), StringComparison.OrdinalIgnoreCase))
        {
            var revealed = RevealCodeLines(doc.State, row.Line, row.EndLine);
            if (revealed > 0)
            {
                ScrollToCodeLine(doc.State, revealed - 1);
            }

            return;
        }

        var relative = ComputeRelativePreviewPath(workspace, row.FullPath);
        OpenPreviewFileTab(row.FullPath, relative, workspaceRootOverride: workspace, newTab: true, revealStartLine: row.Line, revealEndLine: row.EndLine);
    }

    private CodeLspDocument? ActiveCodeLspDocument()
    {
        if (ActiveCodeState is not { } state)
        {
            return null;
        }

        return GetOrCreateCodeLspDocument(state);
    }

    private IReadOnlyList<TextMark>? MarksForCodeState(CodeTabState state) =>
        _codeLspDocuments.TryGetValue(state, out var doc) ? doc.Marks : null;

    private bool IsLspCompletionOpenFor(CodeTabState state) =>
        _codeLspDocuments.TryGetValue(state, out var doc) && doc.CompletionOpen;

    private ForgeEditorLspState LspUiStateFor(CodeTabState state)
    {
        if (!_codeLspDocuments.TryGetValue(state, out var doc))
        {
            return ForgeEditorLspState.None;
        }

        return new ForgeEditorLspState(
            doc.ErrorCount,
            doc.WarningCount,
            doc.InfoCount,
            doc.HintCount,
            doc.ServerLine,
            doc.NoticeLine,
            doc.BannerDismissed ? null : doc.BannerLine);
    }

    private static void SetLspNotice(CodeLspDocument doc, string notice, bool isError = false)
    {
        doc.NoticeLine = notice;
        if (isError)
        {
            doc.BannerLine = string.Empty;
        }
    }

    private void ReportLspUnavailable(CodeLspDocument doc)
    {
        if (doc.AttachStarted && !doc.Attached)
        {
            doc.NoticeLine = Loc.Instance["files.lsp.loading"];
        }
        else
        {
            StartCodeLspNow(doc);
            doc.NoticeLine = Loc.Instance["files.lsp.loading"];
        }

        Invalidate();
    }

    [Command]
    private void CodeLspDismissBanner()
    {
        if (ActiveCodeLspDocument() is { } doc)
        {
            doc.BannerDismissed = true;
            doc.BannerLine = string.Empty;
        }
    }

    private static string FeatureName(string key) => Loc.Instance[key];

    private static void RequireFeature(CodeLspDocument doc, bool supported, string featureKey)
    {
        if (!supported)
        {
            SetLspNotice(doc, Loc.Instance.Format("files.editorLsp.unsupported", FeatureName(featureKey)), isError: true);
        }
    }

    private void PinPreviewForSemanticAction(CodeTabState state)
    {
        if (ActivePreviewTab is { IsReusable: true, Code: { } code } tab && ReferenceEquals(code, state))
        {
            MarkPreviewTabDirty(state);
        }
    }

    private void SyncCodeLspOnSave(CodeTabState state)
    {
        if (!_codeLspDocuments.TryGetValue(state, out var doc) || doc.Disposed || doc.Session is not { } session)
        {
            return;
        }

        SyncCodeLspText(state);
        _ = Task.Run(async () =>
        {
            try
            {
                await session.SaveAsync(doc.Document, doc.Cts.Token).ConfigureAwait(false);
                doc.Document.MarkSaved();
            }
            catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
            {
                Forge.Logging.ForgeLog.Debug("lsp", $"save notification cancelled for '{doc.FullPath}'");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Forge.Logging.ForgeLog.Warn("lsp", $"save notification failed for '{doc.FullPath}': {ex.Message}");
            }
        });
    }

    private void DisposeCodeLspForState(CodeTabState state)
    {
        if (!_codeLspDocuments.Remove(state, out var doc))
        {
            return;
        }

        DisposeCodeLspDocument(doc);
    }

    private void DisposeCodeLspDocument(CodeLspDocument doc)
    {
        if (doc.Disposed)
        {
            return;
        }

        doc.Disposed = true;
        doc.Cts.Cancel();
        doc.SemanticScheduled = false;
        doc.SemanticIndex = SemanticLineIndex.Empty;
        doc.State.UseDisplayRuns = false;
        doc.State.DisplayRuns.Clear();
        doc.State.SemanticRuns.Clear();
        doc.InlayScheduled = false;
        doc.InlayHints = ForgeInlayHintIndex.Empty;
        doc.State.FoldingScheduled = false;
        doc.State.FoldingGeneration++;
        if (doc.Session is { } session)
        {
            session.DiagnosticsChanged -= OnLspSessionDiagnosticsChanged;
            session.DiagnosticsRefreshRequested -= OnLspSessionDiagnosticsRefreshRequested;
            session.SemanticTokensRefreshRequested -= OnLspSessionSemanticTokensRefreshRequested;
            session.InlayHintsRefreshRequested -= OnLspSessionInlayHintsRefreshRequested;
            session.CodeActionsRefreshRequested -= OnLspSessionCodeActionsRefreshRequested;
            session.StateChanged -= OnLspSessionStateChanged;
            session.BusyChanged -= OnLspSessionBusyChanged;
            var pool = doc.Pool;
            var document = doc.Document;
            var workspace = doc.WorkspacePath;
            if (pool is not null)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await pool.CloseDocumentAsync(workspace, document, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        Forge.Logging.ForgeLog.Warn("lsp", $"closing document failed: {ex.Message}");
                    }
                });
            }
        }

        doc.Cts.Dispose();
    }

    private void DisposeCodeLsp()
    {
        foreach (var doc in _codeLspDocuments.Values)
        {
            DisposeCodeLspDocument(doc);
        }

        _codeLspDocuments.Clear();
        var pool = Interlocked.Exchange(ref _codeLspPool, null);
        pool?.Abort();
        if (pool is null && _codeLspPoolTask is { } pendingPoolTask)
        {
            _ = pendingPoolTask.ContinueWith(
                static t =>
                {
                    if (t.IsCompletedSuccessfully)
                    {
                        t.Result.Abort();
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        _codeLspPoolTask = null;
    }

    private static bool MatchesDiagnosticFilter(CodeLspDocument doc, LspDiagnostic diagnostic)
    {
        return doc.DiagnosticsFilter switch
        {
            1 => diagnostic.Severity == DiagnosticSeverity.Error,
            2 => diagnostic.Severity == DiagnosticSeverity.Warning,
            3 => diagnostic.Severity == DiagnosticSeverity.Information,
            4 => diagnostic.Severity == DiagnosticSeverity.Hint,
            _ => true,
        };
    }

    private static string CompletionKindCode(CompletionItemKind kind) => kind switch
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
        CompletionItemKind.Constant => "Co",
        CompletionItemKind.Struct => "St",
        CompletionItemKind.EnumMember => "Em",
        CompletionItemKind.File => "Fi",
        CompletionItemKind.Folder => "Fo",
        CompletionItemKind.Event => "Ev",
        CompletionItemKind.Operator => "Op",
        _ => "Tx",
    };

    private static string DiagnosticSeverityKey(DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Error => "files.editorLsp.severity.error",
        DiagnosticSeverity.Warning => "files.editorLsp.severity.warning",
        DiagnosticSeverity.Information => "files.editorLsp.severity.information",
        _ => "files.editorLsp.severity.hint",
    };

    private static void RenderLspHoverDiagnostics(Ui<Command> ui, ForgePalette p, CodeLspDocument doc, int offset)
    {
        if (doc.Diagnostics.Count == 0)
        {
            return;
        }

        var snapshot = doc.Document.Snapshot;
        var encoding = doc.Session?.PositionEncoding ?? snapshot.PositionEncoding;
        var at = Math.Clamp(offset, 0, snapshot.Length);
        var atLine = snapshot.GetLineAtOffset(at);
        var atLineEnd = snapshot.GetLineEnd(atLine);
        for (var i = 0; i < doc.Diagnostics.Count; i++)
        {
            var diagnostic = doc.Diagnostics[i];
            if (!TryMapLspRange(snapshot, diagnostic.Range, encoding, out var start, out var end))
            {
                continue;
            }

            if (at < start || at > Math.Max(start, end))
            {
                if (at != atLineEnd || snapshot.GetLineAtOffset(Math.Clamp(start, 0, snapshot.Length)) != atLine)
                {
                    continue;
                }
            }

            var color = diagnostic.Severity switch
            {
                DiagnosticSeverity.Error => p.StatusError,
                DiagnosticSeverity.Warning => p.StatusWarning,
                DiagnosticSeverity.Information => p.StatusInfo,
                _ => p.TextMuted,
            };
            var codeSuffix = string.IsNullOrEmpty(diagnostic.Code) ? string.Empty : " [" + diagnostic.Code + "]";
            var severityLabel = Loc.Instance[DiagnosticSeverityKey(diagnostic.Severity)];
            var diagnosticLine = severityLabel + ": " + diagnostic.Message + codeSuffix;
            ui.Text(diagnosticLine, id: 8150 + i)
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(color)
                .Wrap();
        }
    }

    private void RenderCodeLspHoverOverlay(
        Ui<Command> ui,
        ForgePalette p,
        CodeTabState state,
        CodeLspDocument doc,
        IForgeFloatingWindowMetrics? windowMetrics)
    {
        if (!doc.HoverOpen)
        {
            return;
        }

        var anchorOffset = Math.Clamp(
            doc.HoverAnchorOffset >= 0 ? doc.HoverAnchorOffset : state.Editor.Caret,
            0,
            state.Editor.Length);
        var anchorPoint = CodeEditorWindowPointForOffset(state, anchorOffset, windowMetrics, lineBottom: false);
        var pointX = anchorPoint.X;
        var pointY = anchorPoint.Y - 2f;

        using (ui.Popup(PopupPlacement.Above, id: "lsp_hover_card")
            .At(pointX, pointY)
            .Opacity(doc.HoverOpacity)
            .OnDismiss(CodeLspHoverCloseCommand)
            .MinWidth(220f)
            .MaxWidth(560f)
            .Pad(new Edges(10f, 8f, 10f, 8f))
            .Gap(8f)
            .Fill(p.CardBg)
            .Border(1f, p.BorderStrong)
            .Radius(8f)
            .OnPointerMove(doc.HoverCardPointer, CodeLspHoverCardPointerCommand))
        {
            using (ui.Column().FillWidth().MaxWidth(540f).Gap(8f))
            {
                using (ui.Column()
                    .FillWidth()
                    .MaxHeight(260f)
                    .Gap(8f)
                    .ScrollY()
                    .Scrollbars(ForgeMetrics.ScrollBarSize, false)
                    .Selectable(true))
                {
                    RenderLspHoverDiagnostics(ui, p, doc, anchorOffset);
                    if (doc.HoverIsMarkdown && doc.HoverDocument is not null)
                    {
                        var richStyle = ForgeTranscript.GetRichTextStyle(p) with { WrapCode = true };
                        ForgeTranscript.RenderMarkdownDocument(ui, p, doc.HoverDocument, richStyle, default, rowIndex: 8100);
                    }
                    else if (doc.HoverInlayText.Length > 0)
                    {
                        ui.Text(doc.HoverInlayText)
                            .FontSize(ForgeMetrics.FontSizeSm)
                            .TextColor(p.TextPrimary)
                            .Wrap();
                    }
                }

                if (doc.HoverShowDefinition || doc.HoverShowReferences)
                {
                    using (ui.Row().FillWidth().Gap(6f).JustifyEnd().ItemsCenter())
                    {
                        if (doc.HoverShowDefinition)
                        {
                            ui.ForgeButton(
                                Loc.Instance["inspector.editorLsp.hover.definition"],
                                CodeLspHoverDefinitionCommand,
                                tier: ForgeButtonTier.Outlined,
                                size: ForgeButtonSize.Small);
                        }

                        if (doc.HoverShowReferences)
                        {
                            ui.ForgeButton(
                                Loc.Instance["inspector.editorLsp.hover.references"],
                                CodeLspHoverReferencesCommand,
                                tier: ForgeButtonTier.Outlined,
                                size: ForgeButtonSize.Small);
                        }
                    }
                }
            }
        }
    }

    private void RenderCodeLspPanels(Ui<Command> ui, ForgePalette p, CodeTabState state, IForgeFloatingWindowMetrics? windowMetrics = null)
    {
        if (!_codeLspDocuments.TryGetValue(state, out var doc))
        {
            return;
        }

        RenderCodeLspHoverOverlay(ui, p, state, doc, windowMetrics);

        if (doc.RenameOpen)
        {
            using (ui.Column(id: "lsp_rename_panel")
                .FillWidth()
                .Pad(new Edges(10f, 6f, 10f, 6f))
                .Gap(4f)
                .Fill(p.SurfaceSubtle)
                .BorderTop(1f, p.Border))
            {
                using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
                {
                    ui.Text(Loc.Instance["files.editorLsp.feature.rename"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary);
                    RenderedTextInputs.Editor<Command>("lsp_rename_input", doc.RenameEditor);
                    ui.TextField(doc.RenameEditor, Loc.Instance["files.editorLsp.rename.prompt"], id: "lsp_rename_input", label: Loc.Instance["files.editorLsp.rename.prompt"])
                        .Height(24f)
                        .Width(220f)
                        .Font(ForgeFonts.Code)
                        .FontSize(ForgeMetrics.FontSizeSm)
                        .OnKey(Keys.Enter, CodeLspRenameSubmitCommand)
                        .OnKey(Keys.Escape, CodeLspRenameCancelCommand);
                    ui.ForgeButton(Loc.Instance["files.editorLsp.feature.rename"], CodeLspRenameSubmitCommand, ForgeButtonTier.Primary, size: ForgeButtonSize.Compact);
                    ui.ForgeButton(ForgeReviewText.CancelLabel, CodeLspRenameCancelCommand, ForgeButtonTier.Flat, size: ForgeButtonSize.Compact);
                }

                ui.Text(Loc.Instance["files.editorLsp.rename.hint"]).FontSize(ForgeMetrics.FontSize2xs).TextColor(p.TextMuted);
            }
        }

        if (doc.SignatureOpen && doc.Signature is { } signature)
        {
            var activeIndex = Math.Clamp(doc.SignatureIndex, 0, signature.Signatures.Count - 1);
            using (ui.Column(id: "lsp_signature_panel")
                .FillWidth()
                .MaxHeight(180f)
                .Pad(new Edges(8f, 4f, 8f, 4f))
                .Gap(2f)
                .Fill(p.SurfaceSubtle)
                .BorderTop(1f, p.Border))
            {
                using (ui.Row().FillWidth().Gap(8f).ItemsCenter())
                {
                    ui.Text(Loc.Instance["inspector.editorSignature.overloads"])
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .UiBold()
                        .TextColor(p.TextSecondary);
                    ui.Text(string.Create(CultureInfo.InvariantCulture, $"{activeIndex + 1}/{signature.Signatures.Count}"))
                        .Font(ForgeFonts.Code)
                        .FontSize(ForgeMetrics.FontSize2xs)
                        .TextColor(p.TextMuted);
                    ui.Spacer();
                    ui.Text(Loc.Instance["inspector.editorSignature.hint"])
                        .FontSize(ForgeMetrics.FontSize2xs)
                        .TextColor(p.TextMuted);
                }

                using (ui.Column().FillWidth().MaxHeight(140f).ScrollY().Scrollbars(ForgeMetrics.ScrollBarSize, false))
                {
                    for (var i = 0; i < signature.Signatures.Count && i < 40; i++)
                    {
                        var item = signature.Signatures[i];
                        var selected = i == activeIndex;
                        var row = ui.Row(id: 6000 + i, role: Role.Button, label: item.Label)
                            .FillWidth()
                            .MinHeight(24f)
                            .PadX(6f)
                            .Gap(8f)
                            .Radius(ForgeMetrics.RadiusSm)
                            .Fill(selected ? p.SurfaceSelected : ColorF.Transparent)
                            .HoverFill(p.SurfaceHover)
                            .Cursor(PointerCursor.Pointer)
                            .ItemsCenter()
                            .OnClick(CodeLspSelectSignatureCommand(i));
                        if (selected)
                        {
                            row.BorderStart(2f, p.BrandAction);
                        }

                        using (row)
                        {
                            ui.Text(string.Create(CultureInfo.InvariantCulture, $"{i + 1}."))
                                .Font(ForgeFonts.Code)
                                .FontSize(ForgeMetrics.FontSize2xs)
                                .TextColor(p.TextMuted);
                            ui.Text(item.Label, id: 6050 + i)
                                .Font(ForgeFonts.Code)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(selected ? p.BrandAction : p.TextPrimary)
                                .Ellipsis()
                                .Grow()
                                .MinWidth(0f);
                        }

                        if (selected && !string.IsNullOrWhiteSpace(item.Documentation))
                        {
                            ui.Text(item.Documentation, id: 6100 + i)
                                .FontSize(ForgeMetrics.FontSize2xs)
                                .TextColor(p.TextSecondary)
                                .Wrap()
                                .PadX(6f);
                        }
                    }
                }
            }
        }

        if (doc.CompletionOpen && doc.CompletionItems.Count > 0)
        {
            var completionStart = Math.Clamp(doc.CompletionStart, 0, state.Editor.Length);
            var anchor = CodeEditorWindowPointForOffset(state, completionStart, windowMetrics, lineBottom: true);
            using (ui.Popup(PopupPlacement.Below, id: "lsp_completion_panel")
                .At(anchor.X, anchor.Y + 2f)
                .OnDismiss(CodeLspDismissPopupsCommand)
                .Width(320f)
                .MaxHeight(240f)
                .Pad(new Edges(4f, 4f, 4f, 4f))
                .Gap(2f)
                .Fill(p.CardBg)
                .Border(1f, p.Border)
                .Radius(ForgeMetrics.RadiusOverlay)
                .Shadow(p.ShadowPopover))
            {
                using (ui.Column().FillWidth().MaxHeight(196f).ScrollY().Scrollbars(ForgeMetrics.ScrollBarSize, false))
                {
                    const int visibleRows = 7;
                    var itemCount = doc.CompletionItems.Count;
                    var windowStart = itemCount <= visibleRows
                        ? 0
                        : Math.Clamp(doc.CompletionIndex - 3, 0, itemCount - visibleRows);
                    var windowEnd = Math.Min(itemCount, windowStart + visibleRows);
                    for (var i = windowStart; i < windowEnd; i++)
                    {
                        var item = doc.CompletionItems[i];
                        var selected = i == doc.CompletionIndex;
                        var rowIndex = i - windowStart;
                        using (ui.Row(id: 5000 + rowIndex, role: Role.Button, label: item.Label)
                            .FillWidth()
                            .MinHeight(24f)
                            .PadX(6f)
                            .Gap(8f)
                            .Radius(ForgeMetrics.RadiusSm)
                            .Fill(selected ? p.SurfaceSelected : ColorF.Transparent)
                            .HoverFill(p.SurfaceHover)
                            .Cursor(PointerCursor.Pointer)
                            .ItemsCenter()
                            .OnClick(CodeLspSelectCompletionCommand(i)))
                        {
                            ui.Text(CompletionKindCode(item.Kind), id: 5050 + rowIndex)
                                .Font(ForgeFonts.Code)
                                .FontSize(ForgeMetrics.FontSize2xs)
                                .TextColor(p.TextMuted)
                                .Width(18f)
                                .KeepSize();
                            ui.Text(item.Label, id: 5100 + rowIndex)
                                .Font(ForgeFonts.Code)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(selected ? p.BrandAction : p.TextPrimary);
                            if (!string.IsNullOrEmpty(item.Detail))
                            {
                                ui.Text(item.Detail, id: 5300 + rowIndex)
                                    .FontSize(ForgeMetrics.FontSize2xs)
                                    .TextColor(p.TextMuted)
                                    .Ellipsis()
                                    .Grow()
                                    .MinWidth(0f);
                            }
                        }
                    }
                }

                ui.Text(Loc.Instance["files.editorLsp.completionHint"])
                    .FontSize(ForgeMetrics.FontSize2xs)
                    .TextColor(p.TextMuted)
                    .PadX(4f);
            }
        }

        if (doc.ReferencesOpen && doc.ReferenceRows.Count > 0)
        {
            var countText = Loc.Instance.Format(
                doc.ReferenceRows.Count == 1 ? "files.editorLsp.references.count.one" : "files.editorLsp.references.count.other",
                doc.ReferenceRows.Count.ToString(CultureInfo.InvariantCulture));
            RenderLspListPanel(ui, p, "lsp_references_panel", countText, Loc.Instance["files.editorLsp.references.hint"], doc.ReferenceRows.Count, static (doc, i) => doc.ReferenceRows[i].Display, doc, CodeLspSelectReferenceCommand);
        }

        if (doc.CodeActionsOpen && doc.CodeActions.Count > 0)
        {
            var caret = Math.Clamp(state.Editor.Caret, 0, state.Editor.Length);
            var lineIndex = state.Editor.Length == 0 ? 0 : state.Editor.BlockOf(caret);
            var lineStart = state.Editor.BlockStart(lineIndex);
            var anchor = CodeEditorWindowPointForOffset(state, lineStart, windowMetrics, lineBottom: true);
            var editorBounds = windowMetrics is not null
                ? windowMetrics.BoundsOf(ForgeCodeDiffView.CodeEditorFieldId)
                : BoundsOf(ForgeCodeDiffView.CodeEditorFieldId);
            var gutter = ForgeCodeDiffView.MeasureCodeGutter(
                state.Editor.BlockCount,
                ForgeMetrics.FontSizeCode,
                state.ShowLineNumbers,
                _editorAutoFolding);
            var anchorX = editorBounds.Width > 0f
                ? editorBounds.X + ForgeCodeDiffView.CodeEditorPadLeft + gutter.TextLeft - (ForgeCodeDiffView.CodeActionMarginWidth * 0.5f)
                : anchor.X;
            using (ui.ForgeFlyout(
                CodeLspDismissPopupsCommand,
                placement: PopupPlacement.Below,
                minWidth: 220f,
                maxWidth: 420f,
                maxHeight: 240f,
                id: "lsp_code_actions_panel",
                role: Role.Menu,
                anchorBounds: new RectF(anchorX, anchor.Y, 1f, 1f)))
            {
                for (var i = 0; i < doc.CodeActions.Count && i < 200; i++)
                {
                    ui.ForgeMenuRow(doc.CodeActions[i].Title, CodeLspSelectCodeActionCommand(i), id: 8000 + i);
                }
            }
        }

        if (doc.SymbolsOpen && doc.SymbolRows.Count > 0)
        {
            RenderLspListPanel(ui, p, "lsp_symbols_panel", Loc.Instance["files.editorLsp.symbol.hint"], string.Empty, doc.SymbolRows.Count, static (doc, i) => doc.SymbolRows[i].Display, doc, CodeLspSelectSymbolCommand);
        }

        if (doc.WorkspaceSymbolOpen)
        {
            using (ui.Column(id: "lsp_workspace_symbol_panel")
                .FillWidth()
                .MaxHeight(240f)
                .Pad(new Edges(8f, 6f, 8f, 6f))
                .Gap(4f)
                .Fill(p.SurfaceSubtle)
                .BorderTop(1f, p.Border))
            {
                RenderedTextInputs.Editor<Command>("lsp_symbol_input", doc.WorkspaceSymbolEditor, onChange: CodeLspWorkspaceSymbolChangedCommand);
                ui.TextField(doc.WorkspaceSymbolEditor, Loc.Instance["files.editorLsp.symbol.placeholder"], id: "lsp_symbol_input", label: Loc.Instance["files.editorLsp.symbol.placeholder"])
                    .FillWidth()
                    .Height(26f)
                    .Font(ForgeFonts.Code)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .OnChange(CodeLspWorkspaceSymbolChangedCommand)
                    .OnKey(Keys.Enter, CodeLspWorkspaceSymbolAcceptCommand)
                    .OnKey(Keys.Down, CodeLspWorkspaceSymbolNextCommand)
                    .OnKey(Keys.Up, CodeLspWorkspaceSymbolPrevCommand)
                    .OnKey(Keys.Escape, CodeLspWorkspaceSymbolCloseCommand);

                if (doc.WorkspaceSymbolRows.Count == 0)
                {
                    ui.Text(doc.WorkspaceSymbolEditor.Value.Length > 0 ? Loc.Instance["files.editorLsp.symbol.none"] : Loc.Instance["files.editorLsp.symbol.hint"])
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted)
                        .PadX(4f);
                }
                else
                {
                    using (ui.Column().FillWidth().MaxHeight(170f).ScrollY().Scrollbars(ForgeMetrics.ScrollBarSize, false))
                    {
                        for (var i = 0; i < doc.WorkspaceSymbolRows.Count && i < 200; i++)
                        {
                            var row = doc.WorkspaceSymbolRows[i];
                            var selected = i == doc.WorkspaceSymbolIndex;
                            using (ui.Row(id: 8500 + i, role: Role.Button, label: row.Display)
                                .FillWidth()
                                .MinHeight(24f)
                                .PadX(6f)
                                .Gap(8f)
                                .Radius(ForgeMetrics.RadiusSm)
                                .Fill(selected ? p.SurfaceSelected : ColorF.Transparent)
                                .HoverFill(p.SurfaceHover)
                                .Cursor(PointerCursor.Pointer)
                                .ItemsCenter()
                                .OnClick(CodeLspSelectWorkspaceSymbolCommand(i)))
                            {
                                ui.Text(row.Display, id: 8600 + i)
                                    .FontSize(ForgeMetrics.FontSizeXs)
                                    .TextColor(selected ? p.BrandAction : p.TextPrimary);
                                ui.Text(row.Detail, id: 8800 + i)
                                    .Font(ForgeFonts.Code)
                                    .FontSize(ForgeMetrics.FontSize2xs)
                                    .TextColor(p.TextMuted)
                                    .Ellipsis()
                                    .Grow()
                                    .MinWidth(0f);
                            }
                        }
                    }

                    ui.Text(Loc.Instance["files.editorLsp.symbol.hint"])
                        .FontSize(ForgeMetrics.FontSize2xs)
                        .TextColor(p.TextMuted)
                        .PadX(4f);
                }
            }
        }

        if (doc.DiagnosticsOpen)
        {
            RenderCodeLspDiagnosticsPanel(ui, p, doc, windowMetrics);
        }
    }

    private void RenderCodeLspDiagnosticsPanel(
        Ui<Command> ui,
        ForgePalette p,
        CodeLspDocument doc,
        IForgeFloatingWindowMetrics? windowMetrics)
    {
        var editorBounds = windowMetrics is not null
            ? windowMetrics.BoundsOf(ForgeCodeDiffView.CodeEditorFieldId)
            : BoundsOf(ForgeCodeDiffView.CodeEditorFieldId);
        var availableHeight = editorBounds.Height > 0f ? editorBounds.Height : 360f;
        var maxPanelHeight = MathF.Max(160f, availableHeight - 120f);
        var panelHeight = Math.Clamp(doc.DiagnosticsPanelHeight, 160f, maxPanelHeight);
        using (ui.Column(id: "lsp_diagnostics_panel", role: Role.Region, label: Loc.Instance["inspector.editorProblems.open"])
            .Pin(Align.Start, Align.End, 0f, -24f)
            .FillWidth()
            .Height(panelHeight)
            .Fill(p.SidebarBg)
            .BorderTop(1f, p.Border)
            .OnKey(Keys.Escape, CodeLspCloseDiagnosticsCommand))
        {
            using (ui.Row()
                .FillWidth()
                .Height(ForgeMetrics.BandHeight)
                .Pad(new Edges(6f, 0f, 6f, 0f))
                .Gap(4f)
                .Fill(p.PanelBand)
                .BorderBottom(1f, p.Border)
                .ItemsCenter())
            {
                ui.ForgeBandTab(
                    Loc.Instance["problems.filter.all"],
                    doc.DiagnosticsFilter == 0,
                    CodeLspSetDiagnosticFilterCommand(0),
                    count: doc.Diagnostics.Count,
                    tooltip: Loc.Instance["problems.filter.all"],
                    id: "problems-all");
                ui.ForgeBandTab(
                    Loc.Instance["problems.filter.errors"],
                    doc.DiagnosticsFilter == 1,
                    CodeLspSetDiagnosticFilterCommand(1),
                    count: doc.ErrorCount,
                    tooltip: Loc.Instance["problems.filter.errors"],
                    id: "problems-errors");
                ui.ForgeBandTab(
                    Loc.Instance["problems.filter.warnings"],
                    doc.DiagnosticsFilter == 2,
                    CodeLspSetDiagnosticFilterCommand(2),
                    count: doc.WarningCount,
                    tooltip: Loc.Instance["problems.filter.warnings"],
                    id: "problems-warnings");
                ui.ForgeBandTab(
                    Loc.Instance["problems.filter.information"],
                    doc.DiagnosticsFilter == 3,
                    CodeLspSetDiagnosticFilterCommand(3),
                    count: doc.InfoCount,
                    tooltip: Loc.Instance["problems.filter.information"],
                    id: "problems-information");
                ui.ForgeBandTab(
                    Loc.Instance["problems.filter.hints"],
                    doc.DiagnosticsFilter == 4,
                    CodeLspSetDiagnosticFilterCommand(4),
                    count: doc.HintCount,
                    tooltip: Loc.Instance["problems.filter.hints"],
                    id: "problems-hints");
                ui.Spacer();
                ui.ForgeIconButton(
                    ForgeIcons.Close,
                    Loc.Instance["problems.close"],
                    CodeLspCloseDiagnosticsCommand,
                    size: ForgeIconButtonSize.Small,
                    tooltip: Loc.Instance["problems.close"],
                    id: "problems-close");
            }

            var relative = doc.State.RelativePath;
            var slash = relative.LastIndexOf('/');
            if (slash < 0)
            {
                slash = relative.LastIndexOf('\\');
            }

            var fileName = slash >= 0 && slash + 1 < relative.Length ? relative[(slash + 1)..] : relative;
            var directory = slash > 0 ? relative[..slash] : string.Empty;
            var anyVisible = false;
            using (ui.Column()
                .Grow()
                .MinWidth(0f)
                .MinHeight(0f)
                .Pad(new Edges(8f, 8f, 8f, 8f))
                .Gap(2f)
                .ScrollY()
                .Scrollbars(ForgeMetrics.ScrollBarSize, false))
            {
                for (var i = 0; i < doc.Diagnostics.Count && i < 1000; i++)
                {
                    var diagnostic = doc.Diagnostics[i];
                    if (!MatchesDiagnosticFilter(doc, diagnostic))
                    {
                        continue;
                    }

                    anyVisible = true;
                    var line = diagnostic.Range.Start.Line + 1;
                    var col = diagnostic.Range.Start.Character + 1;
                    var severityColor = diagnostic.Severity switch
                    {
                        DiagnosticSeverity.Error => p.StatusError,
                        DiagnosticSeverity.Warning => p.StatusWarning,
                        DiagnosticSeverity.Information => p.StatusInfo,
                        _ => p.TextMuted,
                    };
                    using (ui.Row(id: 7000 + i, role: Role.Button, label: diagnostic.Message)
                        .FillWidth()
                        .MinHeight(38f)
                        .Pad(new Edges(8f, 4f, 8f, 4f))
                        .Gap(8f)
                        .Radius(ForgeMetrics.RadiusSm)
                        .HoverFill(p.SurfaceHover)
                        .Cursor(PointerCursor.Pointer)
                        .Tooltip(diagnostic.Message)
                        .ItemsCenter()
                        .KeepsFocus()
                        .OnClick(CodeLspSelectDiagnosticCommand(i)))
                    {
                        ui.Box().Width(3f).Height(22f).Radius(1.5f).Fill(severityColor).KeepSize();
                        using (ui.Column().Grow().MinWidth(0f).Gap(1f))
                        {
                            using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
                            {
                                ui.Text(fileName)
                                    .Font(ForgeFonts.Code)
                                    .FontSize(ForgeMetrics.FontSizeSm)
                                    .TextColor(p.TextPrimary)
                                    .Ellipsis();
                                if (directory.Length > 0)
                                {
                                    ui.Text(directory)
                                        .Font(ForgeFonts.Code)
                                        .FontSize(ForgeMetrics.FontSize2xs)
                                        .TextColor(p.TextMuted)
                                        .Ellipsis()
                                        .Grow()
                                        .MinWidth(0f);
                                }
                                else
                                {
                                    ui.Spacer();
                                }

                                ui.Text(string.Create(CultureInfo.InvariantCulture, $"L{line}:{col}"), id: 7100 + i)
                                    .Font(ForgeFonts.Code)
                                    .FontSize(ForgeMetrics.FontSize2xs)
                                    .TextColor(p.TextSecondary);
                                if (!string.IsNullOrEmpty(diagnostic.Code))
                                {
                                    ui.Text(diagnostic.Code, id: 7200 + i)
                                        .Font(ForgeFonts.Code)
                                        .FontSize(ForgeMetrics.FontSize2xs)
                                        .TextColor(p.TextMuted);
                                }
                            }

                            ui.Text(diagnostic.Message, id: 7300 + i)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(diagnostic.Severity == DiagnosticSeverity.Error ? p.StatusError : p.TextSecondary)
                                .Ellipsis();
                        }
                    }
                }

                if (!anyVisible)
                {
                    ui.Text(Loc.Instance["problems.none"])
                        .FontSize(ForgeMetrics.FontSizeSm)
                        .TextColor(p.TextMuted)
                        .Wrap()
                        .Pad(new Edges(8f, 8f, 8f, 8f));
                }
            }

            using (ui.Row(id: "editor-problems-grabber", role: Role.Separator, label: Loc.Instance["layout.resizeHeight"])
                .Pin(Align.Start, Align.Start, 0f, -3f)
                .FillWidth()
                .Height(7f)
                .PadTop(3f)
                .Fill(ColorF.Transparent)
                .HoverFill(ColorF.Transparent)
                .Cursor(PointerCursor.ResizeVertical)
                .OnDrag(doc.DiagnosticsPanelDrag, CodeLspDragDiagnosticsPanelCommand))
            {
                ui.Box()
                    .FillWidth()
                    .Height(1f)
                    .Fill(doc.DiagnosticsPanelDrag.Held ? p.BrandAction : p.Border)
                    .HoverFill(p.BrandAction)
                    .PressedFill(p.BrandAction)
                    .SharesHover();
            }
        }
    }

    private delegate string LspRowText(CodeLspDocument doc, int index);

    private static void RenderLspListPanel(
        Ui<Command> ui,
        ForgePalette p,
        ElementId panelId,
        string heading,
        string hint,
        int count,
        LspRowText text,
        CodeLspDocument doc,
        Func<int, Command> command)
    {
        using (ui.Column(id: panelId)
            .FillWidth()
            .MaxHeight(200f)
            .Pad(new Edges(6f, 4f, 6f, 4f))
            .Gap(2f)
            .Fill(p.SurfaceSubtle)
            .BorderTop(1f, p.Border))
        {
            ui.Text(heading).FontSize(ForgeMetrics.FontSizeXs).UiBold().TextColor(p.TextSecondary).PadX(4f);
            using (ui.Column().FillWidth().MaxHeight(150f).ScrollY().Scrollbars(ForgeMetrics.ScrollBarSize, false))
            {
                for (var i = 0; i < count && i < 300; i++)
                {
                    var label = text(doc, i);
                    using (ui.Row(id: 8000 + i, role: Role.Button, label: label)
                        .FillWidth()
                        .MinHeight(24f)
                        .PadX(6f)
                        .Radius(ForgeMetrics.RadiusSm)
                        .HoverFill(p.SurfaceHover)
                        .Cursor(PointerCursor.Pointer)
                        .ItemsCenter()
                        .OnClick(command(i)))
                    {
                        ui.Text(label, id: 8100 + i)
                            .Font(ForgeFonts.Code)
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextPrimary)
                            .Ellipsis()
                            .Grow()
                            .MinWidth(0f);
                    }
                }
            }

            if (hint.Length > 0)
            {
                ui.Text(hint).FontSize(ForgeMetrics.FontSize2xs).TextColor(p.TextMuted).PadX(4f);
            }
        }
    }
}
