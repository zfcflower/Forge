using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Forge.App.Editing;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Editor.Languages;
using Forge.Editor.Lsp;
using Forge.Editor.Text;
using Xunit;
using EditorDocument = AvaloniaEdit.Document.TextDocument;

namespace Forge.App.Tests;

/// <summary>
/// Regression tests for editor ↔ LSP integration: incremental batching &amp; didSave barrier, pull diagnostic resultId and
/// didClose workspace retention, empty itemDefaults, per-workspace language registries, multi-tab WorkspaceEdit with
/// target line endings, selection + diagnostic codeAction context, cross-thread server refresh dispatch, external disk
/// reload, and edit-tracking adornments.
/// </summary>
[Collection("forge-app-ui")]
public sealed class EditorLspIntegrationRegressionTests : IDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(20);
    private readonly string root = Directory.CreateTempSubdirectory("forge-editor-lsp-reg-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Multiple_edits_stay_incremental_and_didSave_waits_for_sync_barrier()
    {
        var ct = TestContext.Current.CancellationToken;
        using var server = new FlexibleLspServer();
        var file = Path.Combine(root, "sample.cs");
        var document = new TextDocument("alpha\nbeta\ngamma", file, version: 0);

        await using var session = new LanguageSession(
            new LanguageServerLaunch("scripted"),
            new LanguageSessionOptions
            {
                WorkspacePath = root,
                LanguageId = "csharp",
                ProcessFactory = (_, _) => new FlexibleProcess(server),
            });

        await session.OpenAsync(document, ct);
        await server.WaitForMethodAsync("textDocument/didOpen").WaitAsync(HangGuard, ct);

        document.Insert(0, "// ");
        document.Insert(document.Snapshot.Length, "\n// end");
        await session.SaveAsync(document, ct);

        await server.WaitForMethodAsync("textDocument/didSave").WaitAsync(HangGuard, ct);
        var sequence = server.SnapshotMessages();
        var lastChangeIndex = -1;
        var saveIndex = -1;
        var sawRangedChange = false;
        for (var i = 0; i < sequence.Count; i++)
        {
            if (sequence[i].Method == "textDocument/didChange")
            {
                lastChangeIndex = i;
                foreach (var change in sequence[i].Params.GetProperty("contentChanges").EnumerateArray())
                {
                    Assert.True(change.TryGetProperty("range", out _), "Coalesced edits should remain incremental with range.");
                    sawRangedChange = true;
                }
            }
            else if (sequence[i].Method == "textDocument/didSave")
            {
                saveIndex = i;
            }
        }

        Assert.True(sawRangedChange);
        Assert.True(lastChangeIndex >= 0 && saveIndex > lastChangeIndex, "textDocument/didChange must precede textDocument/didSave.");
    }

    [Fact]
    public async Task Pulled_diagnostics_propagate_resultId_and_didClose_preserves_workspace_diagnostics()
    {
        var ct = TestContext.Current.CancellationToken;
        using var server = new FlexibleLspServer
        {
            DiagnosticHandler = parameters =>
            {
                if (parameters.TryGetProperty("previousResultId", out var prev) && prev.GetString() == "diag-r1")
                {
                    return """{"kind":"unchanged","resultId":"diag-r1"}""";
                }

                return """{"kind":"full","resultId":"diag-r1","items":[{"range":{"start":{"line":0,"character":0},"end":{"line":0,"character":3}},"severity":1,"code":"CS0001","message":"broken"}]}""";
            },
        };

        var file = Path.Combine(root, "diag.cs");
        var document = new TextDocument("foo", file);
        var registry = LanguageRegistry.Default;
        await using var pool = new LanguageSessionPool(registry, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });
        using var workspaceDiagnostics = new WorkspaceDiagnostics(pool);

        var session = await pool.OpenDocumentAsync(root, document, ct);
        Assert.NotNull(session);

        var first = await session!.RequestDiagnosticsAsync(document, null, ct);
        Assert.NotNull(first);
        Assert.False(first!.Unchanged);
        Assert.Equal("diag-r1", first.ResultId);
        Assert.Single(first.Items);

        session.PublishDiagnostics(LspUri.FromPath(file), document.Version, first.Items);

        var second = await session.RequestDiagnosticsAsync(document, first.ResultId, ct);
        Assert.NotNull(second);
        Assert.True(second!.Unchanged);
        Assert.Equal("diag-r1", second.ResultId);

        await session.CloseAsync(document, ct);
        await server.WaitForMethodAsync("textDocument/didClose").WaitAsync(HangGuard, ct);

        var remaining = workspaceDiagnostics.Snapshot();
        var item = Assert.Single(remaining);
        Assert.Equal("CS0001", item.Code);
        Assert.Equal("broken", item.Message);
    }

    [Fact]
    public async Task Completion_accepts_empty_itemDefaults_object()
    {
        var ct = TestContext.Current.CancellationToken;
        using var server = new FlexibleLspServer
        {
            CompletionResult = """{"isIncomplete":false,"itemDefaults":{},"items":[{"label":"Alpha","kind":3}]}""",
        };

        await using var client = await LspClient.ConnectAsync(new FlexibleProcess(server), ct: ct);
        var document = new TextDocument("Al", Path.Combine(root, "a.ts"));

        var result = await client.RequestCompletionAsync(document, 2, null, ct);

        Assert.Equal(0, result.MalformedItems);
        var item = Assert.Single(result.Items);
        Assert.Equal("Alpha", item.Label);
    }

    [Fact]
    public async Task Session_pool_isolates_workspace_language_registries_and_clears_cache_on_close()
    {
        var ct = TestContext.Current.CancellationToken;
        var wsA = Path.Combine(root, "ws-a");
        var wsB = Path.Combine(root, "ws-b");
        Directory.CreateDirectory(wsA);
        Directory.CreateDirectory(wsB);

        var servers = new ConcurrentBag<FlexibleLspServer>();
        var resolverCalls = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) =>
            {
                var created = new FlexibleLspServer();
                servers.Add(created);
                return new FlexibleProcess(created);
            },
            RegistryForWorkspace = (workspace, _) =>
            {
                resolverCalls.AddOrUpdate(workspace, 1, static (_, c) => c + 1);
                var command = string.Equals(workspace, Path.GetFullPath(wsA), StringComparison.OrdinalIgnoreCase)
                    ? "server-a"
                    : "server-b";
                return ValueTask.FromResult(LanguageRegistry.Default.WithDiscoveredServers(
                [
                    new DiscoveredLanguageServer("custom", [".cst"], [], LanguageServerConfig.Create(command), "test"),
                ]));
            },
        });

        try
        {
            var sessionA = await pool.GetSessionAsync("custom", wsA, ct);
            var sessionB = await pool.GetSessionAsync("custom", wsB, ct);

            Assert.NotNull(sessionA);
            Assert.NotNull(sessionB);
            Assert.Equal("server-a", sessionA!.Launch.Command);
            Assert.Equal("server-b", sessionB!.Launch.Command);
            Assert.Equal(1, resolverCalls[Path.GetFullPath(wsA)]);
            Assert.Equal(1, resolverCalls[Path.GetFullPath(wsB)]);

            await pool.CloseWorkspaceAsync(wsA);
            Assert.Equal(LanguageSessionState.Disposed, sessionA.State);
            Assert.Equal(LanguageSessionState.Running, sessionB.State);

            // Re-opening wsA resolves its registry fresh after CloseWorkspaceAsync cleared the cache.
            var reopenedA = await pool.GetSessionAsync("custom", wsA, ct);
            Assert.NotNull(reopenedA);
            Assert.Equal(2, resolverCalls[Path.GetFullPath(wsA)]);
        }
        finally
        {
            await pool.DisposeAsync();
            foreach (var created in servers)
            {
                created.Dispose();
            }
        }
    }

    [Fact]
    public Task WorkspaceEdit_applies_to_other_open_tabs_and_preserves_disk_file_line_endings() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var fileA = Path.Combine(root, "a.cs");
        var fileB = Path.Combine(root, "b.cs");
        var fileC = Path.Combine(root, "c.cs");
        await File.WriteAllTextAsync(fileA, "var oldName = 1;\n", ct);
        await File.WriteAllTextAsync(fileB, "var x = oldName;\n", ct);
        await File.WriteAllTextAsync(fileC, "var y = oldName;\r\nvar z = 2;\r\n", ct);

        using var server = new FlexibleLspServer();
        var registry = LanguageRegistry.Default;
        await using var pool = new LanguageSessionPool(registry, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vmA = FileDocumentViewModel.Create(sessions: pool);
        var vmB = FileDocumentViewModel.Create(sessions: pool);
        try
        {
            vmA.Workspace = root;
            vmB.Workspace = root;
            vmA.FindOpenDocument = candidate => string.Equals(Path.GetFullPath(candidate), Path.GetFullPath(fileB), StringComparison.OrdinalIgnoreCase) ? vmB : null;

            await vmA.LoadAsync(fileA, ct);
            await vmB.LoadAsync(fileB, ct);
            vmA.StartEditorLsp();
            vmB.StartEditorLsp();
            await vmA.LspOpening.WaitAsync(HangGuard, ct);
            await vmB.LspOpening.WaitAsync(HangGuard, ct);

            var edit = new WorkspaceEdit(
            [
                new LspFileEdit(LspUri.FromPath(fileA), [new LspTextEdit(new LspRange(new LspPosition(0, 4), new LspPosition(0, 11)), "newName")]),
                new LspFileEdit(LspUri.FromPath(fileB), [new LspTextEdit(new LspRange(new LspPosition(0, 8), new LspPosition(0, 15)), "newName")]),
                new LspFileEdit(LspUri.FromPath(fileC), [new LspTextEdit(new LspRange(new LspPosition(0, 8), new LspPosition(0, 15)), "newName\n// added")]),
            ]);

            var result = await vmA.ApplyWorkspaceEditAsync(
                edit,
                vmA.EditorDocument!.Snapshot.Version,
                edits => Assert.True(EditorWorkspaceEditApplier.TryApply(vmA.EditorMirror!.Document, edits)),
                ct);

            Assert.Null(result.Error);
            Assert.Equal(0, result.Dropped);
            Assert.Equal(3, result.Files);
            Assert.Equal(3, result.Edits);
            Assert.Equal("var newName = 1;\n", vmA.EditorDocument!.Snapshot.GetText());
            Assert.Equal("var x = newName;\n", vmB.EditorDocument!.Snapshot.GetText());
            Assert.True(vmB.IsDirty);

            var diskC = await File.ReadAllTextAsync(fileC, ct);
            Assert.Equal("var y = newName\r\n// added;\r\nvar z = 2;\r\n", diskC);
        }
        finally
        {
            await vmA.ReleaseDocumentAsync();
            await vmB.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task CodeAction_request_includes_selection_range_and_overlapping_diagnostics() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "actions.cs");
        await File.WriteAllTextAsync(file, "int a = 1;\nint b = 2;\n", ct);

        using var server = new FlexibleLspServer();
        var registry = LanguageRegistry.Default;
        await using var pool = new LanguageSessionPool(registry, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        try
        {
            vm.Workspace = root;
            await vm.LoadAsync(file, ct);
            vm.StartEditorLsp();
            await vm.LspOpening.WaitAsync(HangGuard, ct);
            vm.BeginEditorLsp();

            var session = await pool.GetSessionAsync("csharp", root, ct);
            Assert.NotNull(session);
            session!.PublishDiagnostics(
                LspUri.FromPath(file),
                vm.EditorDocument!.Version,
                [
                    new LspDiagnostic(new LspRange(new LspPosition(0, 4), new LspPosition(0, 5)), DiagnosticSeverity.Warning, "IDE0059", "roslyn", "unused a"),
                    new LspDiagnostic(new LspRange(new LspPosition(1, 4), new LspPosition(1, 5)), DiagnosticSeverity.Error, "CS0103", "roslyn", "error on line 2"),
                ]);

            // Request actions for the selection covering "a = 1" on line 0 (offsets 4..9).
            await vm.RequestCodeActionsAsync(4, 9, ct);

            var sent = await server.WaitForMethodAsync("textDocument/codeAction").WaitAsync(HangGuard, ct);
            var range = sent.GetProperty("range");
            Assert.Equal(0, range.GetProperty("start").GetProperty("line").GetInt32());
            Assert.Equal(4, range.GetProperty("start").GetProperty("character").GetInt32());
            Assert.Equal(0, range.GetProperty("end").GetProperty("line").GetInt32());
            Assert.Equal(9, range.GetProperty("end").GetProperty("character").GetInt32());

            var diags = sent.GetProperty("context").GetProperty("diagnostics").EnumerateArray().ToArray();
            var only = Assert.Single(diags);
            Assert.Equal("IDE0059", only.GetProperty("code").GetString());
            Assert.Equal("unused a", only.GetProperty("message").GetString());
        }
        finally
        {
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Server_refresh_requests_dispatch_safely_onto_UI_thread() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "refresh.cs");
        await File.WriteAllTextAsync(file, "class C { }\n", ct);

        using var server = new FlexibleLspServer();
        var registry = LanguageRegistry.Default;
        await using var pool = new LanguageSessionPool(registry, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);
        vm.StartEditorLsp();
        await vm.LspOpening.WaitAsync(HangGuard, ct);

        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 800, Height = 600, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window);

            // Both server-initiated refresh requests run on JsonRpcConnection's background ThreadPool thread;
            // previously codeAction/refresh touched Avalonia UI controls on the pool thread and replied with -32603.
            var codeActionReply = await server.SendServerRequestAsync(9100, "workspace/codeAction/refresh").WaitAsync(HangGuard, ct);
            var diagReply = await server.SendServerRequestAsync(9101, "workspace/diagnostic/refresh").WaitAsync(HangGuard, ct);

            Assert.False(codeActionReply.TryGetProperty("error", out _), $"codeAction/refresh failed: {codeActionReply.GetRawText()}");
            Assert.False(diagReply.TryGetProperty("error", out _), $"diagnostic/refresh failed: {diagReply.GetRawText()}");
            SharedUi.Settle(window);
        }
        finally
        {
            window.Close();
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task External_file_change_reloads_clean_buffer_in_place_and_warns_dirty_buffer() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "external.txt");
        await File.WriteAllTextAsync(file, "v1\n", ct);

        var vm = FileDocumentViewModel.Create();
        try
        {
            vm.Workspace = root;
            await vm.LoadAsync(file, ct);
            var originalMirror = vm.EditorMirror;
            Assert.NotNull(originalMirror);

            // External write while buffer is clean -> updates in place, stays clean, keeps same mirror.
            await File.WriteAllTextAsync(file, "v2 from agent\n", ct);
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));
            await vm.CheckExternalChangeAsync(ct);

            Assert.Same(originalMirror, vm.EditorMirror);
            Assert.Equal("v2 from agent\n", vm.EditorDocument!.Snapshot.GetText());
            Assert.False(vm.IsDirty);
            Assert.False(vm.HasExternalChange);

            // Make buffer dirty, then modify on disk -> local edits stay intact and banner warns.
            vm.EditorMirror!.Document.Insert(0, "local ");
            Assert.True(vm.IsDirty);
            await File.WriteAllTextAsync(file, "v3 from agent\n", ct);
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(10));
            await vm.CheckExternalChangeAsync(ct);

            Assert.Equal("local v2 from agent\n", vm.EditorDocument!.Snapshot.GetText());
            Assert.True(vm.IsDirty);
            Assert.True(vm.HasExternalChange);
        }
        finally
        {
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Inlay_hints_and_diagnostic_adornments_track_edits_without_drifting_mid_line() => SharedUi.RunAsync(() =>
    {
        var doc = new EditorDocument("line1\nfoo(1)\n");
        var editor = new TextEditor { Document = doc };
        using var inlays = new EditorInlayHints(editor, doc);
        using var diagDots = new EditorDiagnosticAdornments(editor, doc);

        // Place an inlay hint at '1' (line 2, offset 10) and a diagnostic dot on line 2 (offsets 6..12).
        var hintIndex = InlayHintLineIndex.Build(
            [new EditorInlayHint(Line: 1, Offset: 10, Label: "x:", Kind: InlayHintKind.Parameter, PaddingLeft: false, PaddingRight: true)],
            lineCount: 3,
            version: 0);
        inlays.SetIndex(hintIndex);
        diagDots.SetDiagnostics([new EditorLspDiagnostic(6, 12, DiagnosticSeverity.Error, "bad", "E1", "test")]);

        // Insert a new line at offset 0 (length 6: "added\n") -> line 2 shifts to line 3, hint offset shifts 10 -> 16.
        doc.Insert(0, "added\n");

        var line3 = doc.GetLineByNumber(3);
        Assert.Equal(16, inlays.GetFirstInterestedOffset(line3.Offset));
        Assert.Equal(line3.EndOffset, diagDots.GetFirstInterestedOffset(line3.Offset));
        Assert.True(diagDots.LineHasDiagnostics(line3.EndOffset));
        Assert.False(diagDots.LineHasDiagnostics(doc.GetLineByNumber(2).EndOffset));

        // Shorten line 3 so the hint is deleted -> never returns an offset past line.EndOffset.
        doc.Remove(line3.Offset + 3, line3.Length - 3);
        Assert.Equal(-1, inlays.GetFirstInterestedOffset(line3.Offset));

        return Task.CompletedTask;
    });

    [Fact]
    public async Task Clean_EOF_server_crash_clears_client_and_restarts_with_reopened_document_before_Running()
    {
        var ct = TestContext.Current.CancellationToken;
        using var firstServer = new FlexibleLspServer();
        using var secondServer = new FlexibleLspServer();
        var serverIndex = 0;

        var file = Path.Combine(root, "crash.cs");
        var document = new TextDocument("int x = 1;", file, version: 0);

        var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<PulledDiagnostics?>? pullOnRunning = null;

        await using var session = new LanguageSession(
            new LanguageServerLaunch("scripted"),
            new LanguageSessionOptions
            {
                WorkspacePath = root,
                LanguageId = "csharp",
                ProcessFactory = (_, _) => new FlexibleProcess(() => Interlocked.Increment(ref serverIndex) == 1 ? firstServer : secondServer),
            });

        session.StateChanged += (_, _) =>
        {
            if (session.State == LanguageSessionState.Stopped)
            {
                stopped.TrySetResult(true);
            }
            else if (session.State == LanguageSessionState.Running && Volatile.Read(ref serverIndex) >= 2)
            {
                // Fire a diagnostic pull immediately upon Running (like ResumeLspLoopsAfterRecovery does) to verify
                // textDocument/didOpen was already written on the FIFO wire before State became Running.
                pullOnRunning ??= session.RequestDiagnosticsAsync(document, null, ct);
            }
        };

        await session.OpenAsync(document, ct);
        await firstServer.WaitForMethodAsync("textDocument/didOpen").WaitAsync(HangGuard, ct);

        // Simulate a clean stdout EOF crash (JsonRpcConnection.Close(null)).
        firstServer.DisconnectCleanly();
        await stopped.Task.WaitAsync(HangGuard, ct);
        Assert.Null(session.Client);

        // Editing + saving after a clean-EOF crash must recover (even while State is Starting) and reopen before Running.
        document.Insert(document.Snapshot.Length, "\nint y = 2;");
        await session.SaveAsync(document, ct);

        await secondServer.WaitForMethodAsync("textDocument/didSave").WaitAsync(HangGuard, ct);
        Assert.NotNull(pullOnRunning);
        await pullOnRunning!.WaitAsync(HangGuard, ct);

        var secondMessages = secondServer.SnapshotMessages().Select(static m => m.Method).ToList();
        var didOpenIndex = secondMessages.IndexOf("textDocument/didOpen");
        var diagIndex = secondMessages.IndexOf("textDocument/diagnostic");
        var didSaveIndex = secondMessages.IndexOf("textDocument/didSave");
        Assert.True(didOpenIndex >= 0, "Restarted server must receive textDocument/didOpen.");
        Assert.True(diagIndex > didOpenIndex, "textDocument/didOpen must precede requests triggered on StateChanged(Running).");
        Assert.True(didSaveIndex > didOpenIndex, "textDocument/didOpen must precede textDocument/didSave.");
        Assert.Equal(LanguageSessionState.Running, session.State);
    }

    [Fact]
    public Task Inlay_hints_request_uses_UTF8_end_character_when_server_negotiates_UTF8() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        // "中文" is 2 UTF-16 chars but 6 UTF-8 bytes; line 0 has 6 + 4 = 10 UTF-8 bytes ("中文 = 1").
        var file = Path.Combine(root, "utf8.cs");
        await File.WriteAllTextAsync(file, "中文 = 1", ct);

        using var server = new FlexibleLspServer { PositionEncoding = "utf-8" };
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        try
        {
            vm.Workspace = root;
            await vm.LoadAsync(file, ct);
            vm.StartEditorLsp();
            await vm.LspOpening.WaitAsync(HangGuard, ct);
            vm.BeginEditorLsp();

            var sent = await server.WaitForMethodAsync("textDocument/inlayHint").WaitAsync(HangGuard, ct);
            var end = sent.GetProperty("range").GetProperty("end");
            Assert.Equal(0, end.GetProperty("line").GetInt32());
            Assert.Equal(Encoding.UTF8.GetByteCount("中文 = 1"), end.GetProperty("character").GetInt32());
        }
        finally
        {
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    private sealed class FlexibleProcess(Func<FlexibleLspServer> serverFactory) : LanguageServerProcess(new LanguageServerLaunch("scripted"))
    {
        private bool running;

        public FlexibleProcess(FlexibleLspServer server)
            : this(() => server)
        {
        }

        public override bool IsRunning => running;

        public override ProcessStreams Start()
        {
            running = true;
            return serverFactory().Connect();
        }

        public override Task<ProcessStreams> RestartAsync(CancellationToken ct = default) => Task.FromResult(Start());

        public override ValueTask StopAsync(CancellationToken ct = default)
        {
            running = false;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public Task Typing_a_parenthesis_lists_the_overloads_in_an_overlay() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "signature.cs");
        const string source = """
            class C
            {
                void M() { Add(1, 2); }
                int Add(int left, int right) => left + right;
            }
            """;
        await File.WriteAllTextAsync(file, source, ct);

        using var server = new FlexibleLspServer
        {
            SignatureResult = """{"signatures":[{"label":"int Add(int left, int right)"},{"label":"double Add(double left, double right)"}],"activeSignature":0,"activeParameter":0}""",
        };
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);
        vm.StartEditorLsp();
        await vm.LspOpening.WaitAsync(HangGuard, ct);

        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            window.Activate();
            SharedUi.Settle(window, 6);

            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            view.SignatureOpened += (_, _) => opened.TrySetResult();

            // Type the trigger character right after "Add(": the server declared "(" as its trigger.
            view.Editor.TextArea.Focus();
            view.Editor.TextArea.Caret.Offset = view.Editor.Document.GetLineByNumber(3).Offset + 19;
            SharedUi.Settle(window, 3);
            window.KeyTextInput("(");

            await opened.Task.WaitAsync(HangGuard, ct);
            SharedUi.Settle(window, 3);

            Assert.True(view.IsSignatureOpen);
            var list = view.SignatureOverlay!;
            Assert.Equal(2, list.Count);
            Assert.Equal(0, list.ActiveIndex);

            // Clear of the caret's line — above it, and below it only when the top of the view has no room: the completion
            // window opens the other way, so the two never sit on each other.
            var layer = (Avalonia.Controls.Canvas)list.Parent!;
            var textView = view.Editor.TextArea.TextView;
            var lineTop = LineTopIn(textView, layer, 3);
            var lineBottom = LineBottomIn(textView, layer, 3);
            var listTop = Avalonia.Controls.Canvas.GetTop(list);
            Assert.True(
                listTop + list.Bounds.Height <= lineTop + 0.5 || listTop >= lineBottom - 0.5,
                $"top={listTop} height={list.Bounds.Height} line={lineTop}..{lineBottom}");
        }
        finally
        {
            window.Close();
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Problems_panel_takes_the_list_the_shell_hands_in_after_the_tab_exists() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "panel-handin.cs");
        await File.WriteAllTextAsync(file, "class C { }", ct);

        var vm = FileDocumentViewModel.Create();
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);

        using var model = new ProblemsPanelViewModel(null, _ => { }, _ => { });
        model.SetWorkspace(root, hasActiveRoot: true);

        // The tab and its bindings exist before the shell attaches the document — the order the window uses.
        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            vm.Problems = model;
            SharedUi.Settle(window, 6);

            ClickStatusLine(window, 0.40);

            Assert.Same(model, view.ProblemsView.DataContext);
            var fix = view.ProblemsView.GetVisualDescendants().OfType<Avalonia.Controls.Button>()
                .Single(button => Avalonia.Automation.AutomationProperties.GetAutomationId(button) == "problems-fix");
            Assert.Equal(InspectorStrings.ProblemsFixSelected, fix.Content);
        }
        finally
        {
            window.Close();
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Hover_card_stays_open_after_it_opens() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "hover.cs");
        await File.WriteAllTextAsync(file, "class C\n{\n    void M() { Add(1, 2); }\n    int Add(int left, int right) => left + right;\n}\n", ct);

        using var server = new FlexibleLspServer
        {
            HoverResult = """{"contents":{"kind":"markdown","value":"```csharp\nint Add(int left, int right)\n```\n\nAdds two numbers."},"range":{"start":{"line":2,"character":15},"end":{"line":2,"character":18}}}""",
        };
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);
        vm.StartEditorLsp();
        await vm.LspOpening.WaitAsync(HangGuard, ct);

        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            window.Activate();
            SharedUi.Settle(window, 6);

            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            view.HoverCardOpened += (_, _) => opened.TrySetResult();

            // Point at "Add" on line 3 (1-based); the editor's own hover timer does the rest.
            var textView = view.Editor.TextArea.TextView;
            var position = textView.GetVisualPosition(
                new AvaloniaEdit.TextViewPosition(new AvaloniaEdit.Document.TextLocation(3, 16)),
                AvaloniaEdit.Rendering.VisualYPosition.TextMiddle);
            var origin = textView.TranslatePoint(default, window)!.Value;
            window.MouseMove(new Avalonia.Point(4, 4), Avalonia.Input.RawInputModifiers.None);
            window.MouseMove(
                new Avalonia.Point(origin.X + position.X - textView.ScrollOffset.X, origin.Y + position.Y - textView.ScrollOffset.Y),
                Avalonia.Input.RawInputModifiers.None);

            await opened.Task.WaitAsync(HangGuard, ct);

            Assert.True(view.IsHoverCardOpen);
            // Opening the card used to make the editor report the pointer as gone — a light-dismiss overlay took it — which
            // armed the 220 ms grace and closed the card right after it appeared.
            Assert.False(view.IsHoverCloseScheduled);
            // Clear of the symbol's line — above it, or below it when the top of the view has no room.
            SharedUi.Settle(window, 3);
            var card = view.HoverCardView!;
            var hoverLayer = (Avalonia.Controls.Canvas)card.Parent!;
            var hoverTextView = view.Editor.TextArea.TextView;
            var symbolTop = LineTopIn(hoverTextView, hoverLayer, 3);
            var symbolBottom = LineBottomIn(hoverTextView, hoverLayer, 3);
            var cardTop = Avalonia.Controls.Canvas.GetTop(card);
            Assert.True(
                cardTop + card.Bounds.Height <= symbolTop + 0.5 || cardTop >= symbolBottom - 0.5,
                $"top={cardTop} height={card.Bounds.Height} line={symbolTop}..{symbolBottom}");

            // A card that measures to nothing is a popup nobody can see; the headless popup root never lays it out, so the
            // card is measured here instead of read off its bounds.
            card.Measure(new Avalonia.Size(900, 700));
            Assert.True(card.DesiredSize.Width >= 220 && card.DesiredSize.Height > 20, card.DesiredSize.ToString());
        }
        finally
        {
            window.Close();
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Hover_card_rests_on_the_top_edge_of_the_line_it_explains() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "hover-long.cs");
        await File.WriteAllTextAsync(
            file,
            string.Join('\n', Enumerable.Range(1, 40).Select(line => $"int Add{line}(int left, int right) => left + right;")),
            ct);

        using var server = new FlexibleLspServer
        {
            HoverResult = """{"contents":{"kind":"markdown","value":"```csharp\nint Add20(int left, int right)\n```\n\nAdds two numbers."},"range":{"start":{"line":19,"character":4},"end":{"line":19,"character":9}}}""",
        };
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);
        vm.StartEditorLsp();
        await vm.LspOpening.WaitAsync(HangGuard, ct);

        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            window.Activate();
            SharedUi.Settle(window, 6);

            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            view.HoverCardOpened += (_, _) => opened.TrySetResult();

            // Point at "Add20" on line 20: nineteen lines of code above leave the card room to sit above that line, which
            // is the case the card used to get wrong — it anchored on the line's BOTTOM edge and covered the line itself.
            var textView = view.Editor.TextArea.TextView;
            var position = textView.GetVisualPosition(
                new AvaloniaEdit.TextViewPosition(new AvaloniaEdit.Document.TextLocation(20, 6)),
                AvaloniaEdit.Rendering.VisualYPosition.TextMiddle);
            var origin = textView.TranslatePoint(default, window)!.Value;
            window.MouseMove(new Avalonia.Point(4, 4), Avalonia.Input.RawInputModifiers.None);
            window.MouseMove(
                new Avalonia.Point(origin.X + position.X - textView.ScrollOffset.X, origin.Y + position.Y - textView.ScrollOffset.Y),
                Avalonia.Input.RawInputModifiers.None);

            await opened.Task.WaitAsync(HangGuard, ct);
            SharedUi.Settle(window, 3);

            var card = view.HoverCardView!;
            var hoverLayer = (Avalonia.Controls.Canvas)card.Parent!;
            var cardTop = Avalonia.Controls.Canvas.GetTop(card);
            var lineTop = LineTopIn(view.Editor.TextArea.TextView, hoverLayer, 20);
            // Its bottom edge rests on the explained line's top edge, 2 px clear of it.
            Assert.True(
                Math.Abs(cardTop + card.Bounds.Height - (lineTop - 2)) <= 1,
                $"the card ends at {cardTop + card.Bounds.Height}, 2 px above line 20's top edge ({lineTop}) would be {lineTop - 2}");
        }
        finally
        {
            window.Close();
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Find_references_opens_over_the_symbols_line_with_rows_that_read_as_links() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "references.cs");
        await File.WriteAllTextAsync(
            file,
            string.Join('\n', Enumerable.Range(1, 40).Select(line => $"int Add{line}(int left, int right) => left + right;")),
            ct);

        // Two uses of the symbol, one on the queried line and one near the top of the file.
        var uri = new Uri(file).AbsoluteUri;
        var locations =
            "[{\"uri\":\"" + uri + "\",\"range\":{\"start\":{\"line\":19,\"character\":4},\"end\":{\"line\":19,\"character\":9}}},"
            + "{\"uri\":\"" + uri + "\",\"range\":{\"start\":{\"line\":3,\"character\":4},\"end\":{\"line\":3,\"character\":9}}}]";
        using var server = new FlexibleLspServer { ReferencesHandler = () => locations };
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);
        vm.StartEditorLsp();
        await vm.LspOpening.WaitAsync(HangGuard, ct);

        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            window.Activate();
            SharedUi.Settle(window, 6);

            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            view.ReferenceListOpened += (_, _) => opened.TrySetResult();

            // Ask for "Add20" on line 20 through the editor's own gesture, with the caret on the symbol.
            view.Editor.TextArea.Caret.Offset = view.Editor.Document!.GetOffset(20, 6);
            view.Editor.TextArea.Focus();
            SharedUi.Settle(window);
            window.KeyPress(Key.F12, Avalonia.Input.RawInputModifiers.Shift, Avalonia.Input.PhysicalKey.F12, null);
            await opened.Task.WaitAsync(HangGuard, ct);
            SharedUi.Settle(window, 3);

            // An overlay in the editor's own canvas — not a platform popup — resting on the queried line's top edge.
            var list = view.ReferencesView!;
            var layer = Assert.IsType<Avalonia.Controls.Canvas>(list.Parent);
            var listTop = Avalonia.Controls.Canvas.GetTop(list);
            var lineTop = LineTopIn(view.Editor.TextArea.TextView, layer, 20);
            // Its bottom edge rests on the queried line's top edge, 2 px clear of it — the hover card's placement exactly.
            Assert.True(
                Math.Abs(listTop + list.Bounds.Height - (lineTop - 2)) <= 1,
                $"the list ends at {listTop + list.Bounds.Height}, 2 px above line 20's top edge ({lineTop}) would be {lineTop - 2}");
            Assert.True(list.Bounds.Width > 240, $"the list collapsed to {list.Bounds.Width} wide");

            // Every row says it goes somewhere: the shared row surface under the pointer, and the hand over it. The list
            // opens on its first row, so the hover is read on the second one — a selected row keeps its own fill.
            var rows = list.GetVisualDescendants().OfType<ListBoxItem>().ToList();
            Assert.Equal(2, rows.Count);
            var row = rows[1].GetVisualDescendants().OfType<Avalonia.Controls.Border>()
                .Single(border => border.Classes.Contains("reference-row"));
            Assert.True(window.TryFindResource("SurfaceHoverBrush", window.ActualThemeVariant, out var hover), "missing resource: SurfaceHoverBrush");
            Assert.NotEqual(Ink(hover), Ink(row.Background));

            ((IPseudoClasses)row.Classes).Set(":pointerover", true);
            SharedUi.Settle(window);
            Assert.Equal(Ink(hover), Ink(row.Background));
            Assert.Equal("Hand", rows[1].Cursor?.ToString());
        }
        finally
        {
            window.Close();
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Status_line_counts_this_file_and_opens_the_problems_panel_over_the_editor() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "problems.cs");
        await File.WriteAllTextAsync(file, "class C\n{\n    int a = \"text\";\n}\n", ct);

        using var server = new FlexibleLspServer
        {
            // Pull diagnostics: one error and one warning, each on a different line of this file.
            DiagnosticHandler = static _ => """{"kind":"full","items":[{"range":{"start":{"line":2,"character":12},"end":{"line":2,"character":18}},"severity":1,"message":"cannot convert","code":"CS0029"},{"range":{"start":{"line":1,"character":0},"end":{"line":1,"character":1}},"severity":2,"message":"unreachable code","code":"CS0162"}]}""",
        };
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);
        vm.StartEditorLsp();
        await vm.LspOpening.WaitAsync(HangGuard, ct);

        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            await UntilAsync(vm, static model => model.EditorErrorCount == 1 && model.EditorWarningCount == 1, ct);
            SharedUi.Settle(window);

            // The status line carries this file's counts and nothing else's.
            Assert.Equal("1", AutomationText(window, "editor-status-errors"));
            Assert.Equal("1", AutomationText(window, "editor-status-warnings"));
            Assert.Equal("0", AutomationText(window, "editor-status-information"));
            Assert.Equal("0", AutomationText(window, "editor-status-hints"));

            var panel = AutomationControl(window, "editor-problems-panel");
            Assert.False(panel.IsVisible);

            // A click on the status line raises the panel; the same click again puts it away.
            ClickStatusLine(window, 0.40);
            Assert.True(panel.IsVisible);
            ClickStatusLine(window, 0.72);
            Assert.False(panel.IsVisible);

            // Escape is the keyboard's exit: the editor keeps the focus while the panel is open.
            ClickStatusLine(window, 0.16);
            Assert.True(panel.IsVisible);
            // The text area is what holds keyboard focus in the editor; the TextEditor itself is only a host.
            view.Editor.TextArea.Focus();
            SharedUi.Settle(window);
            window.KeyPress(Avalonia.Input.Key.Escape, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Escape, null);
            SharedUi.Settle(window);
            Assert.False(panel.IsVisible);
        }
        finally
        {
            window.Close();
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Problems_panel_top_edge_is_the_divider_a_docked_splitter_draws() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "divider.cs");
        await File.WriteAllTextAsync(file, "class C { }", ct);

        var vm = FileDocumentViewModel.Create();
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);

        using var model = new ProblemsPanelViewModel(null, _ => { }, _ => { });
        model.SetWorkspace(root, hasActiveRoot: true);

        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            vm.Problems = model;
            SharedUi.Settle(window, 6);
            ClickStatusLine(window, 0.40);

            var panel = AutomationControl(window, "editor-problems-panel");
            var grabber = AutomationControl(window, "editor-problems-grabber");
            var line = grabber.GetVisualDescendants().OfType<Avalonia.Controls.Border>()
                .Single(border => border.Classes.Contains("grabber-line"));
            Assert.True(panel.IsVisible);

            // The line IS the panel's first pixel: the counts row begins right under it, so no surface band — the white
            // strip this replaced — can sit between the code and the severity band.
            var panelTop = panel.TranslatePoint(default, window)!.Value;
            var lineTop = line.TranslatePoint(default, window)!.Value;
            Assert.Equal(1, line.Bounds.Height);
            Assert.Equal(panel.Bounds.Width, line.Bounds.Width);
            Assert.True(
                Math.Abs(panelTop.Y - lineTop.Y) <= 0.5,
                $"the line sits at {lineTop.Y}, the panel starts at {panelTop.Y}");
            var band = view.ProblemsView.GetVisualDescendants().OfType<Avalonia.Controls.Border>()
                .Single(border => border.Classes.Contains("band"));
            var bandTop = band.TranslatePoint(default, window)!.Value.Y;
            Assert.True(
                bandTop <= panelTop.Y + 1.5,
                $"the counts row starts at {bandTop}, {(bandTop - (panelTop.Y + 1)):0.#} px below where the line ends");

            // The drag band straddles the line the way a docked splitter's does: 3 px over the code above it, 3 px over
            // the counts row below it. A band wholly inside the panel is a target the pointer has to reach past the edge.
            var centreX = panelTop.X + (panel.Bounds.Width / 2);
            IInputElement? Hit(double dy) => window.InputHitTest(new Avalonia.Point(centreX, panelTop.Y + dy));
            Assert.Same(grabber, Hit(-2.5));
            Assert.Same(grabber, Hit(3.5));
            Assert.NotSame(grabber, Hit(-4));
            Assert.NotSame(grabber, Hit(5));

            // The docked splitters' own line colour at rest, the theme's interactive colour under the pointer and for the
            // whole drag — the states were dead styles while the line carried a local Background of its own.
            Assert.True(window.TryFindResource("BorderBrush", window.ActualThemeVariant, out var divider), "missing resource: BorderBrush");
            Assert.True(window.TryFindResource("BrandInteractiveBrush", window.ActualThemeVariant, out var brand), "missing resource: BrandInteractiveBrush");
            Assert.Equal(Ink(divider), Ink(line.Background));

            ((IPseudoClasses)grabber.Classes).Set(":pointerover", true);
            SharedUi.Settle(window);
            Assert.Equal(Ink(brand), Ink(line.Background));

            ((IPseudoClasses)grabber.Classes).Set(":pointerover", false);
            grabber.Classes.Set("dragging", true);
            SharedUi.Settle(window);
            Assert.Equal(Ink(brand), Ink(line.Background));

            grabber.Classes.Set("dragging", false);
            SharedUi.Settle(window);
            Assert.Equal(Ink(divider), Ink(line.Background));
        }
        finally
        {
            window.Close();
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Completion_rows_show_kind_and_detail_and_the_popup_ends_with_the_key_hint() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "completion.cs");
        await File.WriteAllTextAsync(file, "class C\n{\n    void M() { Add }\n    int Add(int left, int right) => left + right;\n}\n", ct);

        using var server = new FlexibleLspServer
        {
            CompletionResult = """{"isIncomplete":false,"items":[{"label":"Add","kind":2,"detail":"int Add(int left, int right)","sortText":"0"}]}""",
        };
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);
        vm.StartEditorLsp();
        await vm.LspOpening.WaitAsync(HangGuard, ct);

        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            window.Activate();
            SharedUi.Settle(window, 6);

            var line = view.Editor.Document.GetLineByNumber(3);
            var add = view.Editor.Document.GetText(line.Offset, line.Length).IndexOf("Add", StringComparison.Ordinal);
            view.Editor.TextArea.Focus();
            view.Editor.TextArea.Caret.Offset = line.Offset + add + 3;
            SharedUi.Settle(window, 3);

            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            view.CompletionOpened += (_, _) => opened.TrySetResult();
            view.ShowCompletionFromMenu();
            await opened.Task.WaitAsync(HangGuard, ct);
            SharedUi.Settle(window, 3);

            var popup = Assert.IsType<AvaloniaEdit.CodeCompletion.CompletionWindow>(view.CompletionPopup);
            var panel = Assert.IsType<StackPanel>(popup.Child);
            var hint = Assert.Single(panel.Children.OfType<TextBlock>());
            Assert.Equal(Loc.Instance[InspectorStrings.Keys.FilesEditorLspCompletionHint], hint.Text);

            var row = Assert.IsAssignableFrom<AvaloniaEdit.CodeCompletion.ICompletionData>(popup.CompletionList.CompletionData[0]);
            var texts = Assert.IsAssignableFrom<Control>(row.Content)
                .GetLogicalDescendants().OfType<TextBlock>().Select(text => text.Text).ToArray();
            Assert.Contains("Me", texts);
            Assert.Contains("Add", texts);
            Assert.Contains("int Add(int left, int right)", texts);
        }
        finally
        {
            window.Close();
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Signature_help_opens_on_a_parenthesis_when_the_server_declares_no_triggers() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "signature-no-triggers.cs");
        const string source = """
            class C
            {
                void M() { Add(1, 2); }
                int Add(int left, int right) => left + right;
            }
            """;
        await File.WriteAllTextAsync(file, source, ct);

        using var server = new FlexibleLspServer
        {
            SignatureTriggers = [],
            SignatureResult = """{"signatures":[{"label":"int Add(int left, int right)"}],"activeSignature":0,"activeParameter":0}""",
        };
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);
        vm.StartEditorLsp();
        await vm.LspOpening.WaitAsync(HangGuard, ct);

        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            window.Activate();
            SharedUi.Settle(window, 6);

            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            view.SignatureOpened += (_, _) => opened.TrySetResult();

            // Type the parenthesis right after "Add(": no trigger was declared, so the default "(" opens the help.
            view.Editor.TextArea.Focus();
            view.Editor.TextArea.Caret.Offset = view.Editor.Document.GetLineByNumber(3).Offset + 19;
            SharedUi.Settle(window, 3);
            window.KeyTextInput("(");

            await opened.Task.WaitAsync(HangGuard, ct);
            SharedUi.Settle(window, 3);
            Assert.True(view.IsSignatureOpen);
            Assert.Equal(1, view.SignatureOverlay!.Count);
        }
        finally
        {
            window.Close();
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Status_line_count_click_opens_the_problems_panel_on_that_filter() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "status-filter.cs");
        await File.WriteAllTextAsync(file, "class C { }\n", ct);

        var vm = FileDocumentViewModel.Create();
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);

        using var model = new ProblemsPanelViewModel(null, _ => { }, _ => { });
        model.SetWorkspace(root, hasActiveRoot: true);

        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            vm.Problems = model;
            SharedUi.Settle(window, 6);

            var errors = AutomationControl(window, "editor-status-errors");
            var point = errors.TranslatePoint(new Avalonia.Point(errors.Bounds.Width / 2, errors.Bounds.Height / 2), window)!.Value;
            window.MouseMove(new Avalonia.Point(4, 4), Avalonia.Input.RawInputModifiers.None);
            window.MouseMove(point, Avalonia.Input.RawInputModifiers.None);
            window.MouseDown(point, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.None);
            window.MouseUp(point, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.None);
            SharedUi.Settle(window);

            Assert.True(AutomationControl(window, "editor-problems-panel").IsVisible);
            Assert.True(model.IsErrorFilter);
            Assert.Same(model, view.ProblemsView.DataContext);
        }
        finally
        {
            window.Close();
            await vm.ReleaseDocumentAsync();
        }
    });
    [Fact]
    public Task Diagnostic_click_opens_the_quick_fix_menu_at_its_start_and_keeps_the_hand_cue() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "diagnostic-click.cs");
        await File.WriteAllTextAsync(file, "class C\n{\n    int value = 1;\n}\n", ct);

        using var server = new FlexibleLspServer
        {
            DiagnosticHandler = static _ => """{"kind":"full","items":[{"range":{"start":{"line":2,"character":4},"end":{"line":2,"character":7}},"severity":1,"message":"bad declaration"}]}""",
            CodeActionResult = """[{"title":"Fix it","kind":"quickfix","data":{}}]""",
        };
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);
        vm.StartEditorLsp();
        await vm.LspOpening.WaitAsync(HangGuard, ct);

        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            window.Activate();
            SharedUi.Settle(window, 6);
            await UntilAsync(vm, static model => model.EditorErrorCount == 1, ct);
            SharedUi.Settle(window, 6);

            var document = view.Editor.Document;
            var diagnosticStart = document.GetLineByNumber(3).Offset + 4;
            var textView = view.Editor.TextArea.TextView;
            var position = textView.GetVisualPosition(
                new AvaloniaEdit.TextViewPosition(document.GetLocation(diagnosticStart)),
                AvaloniaEdit.Rendering.VisualYPosition.TextMiddle);
            var origin = textView.TranslatePoint(default, window)!.Value;
            var point = new Avalonia.Point(
                origin.X + position.X - textView.ScrollOffset.X + 3,
                origin.Y + position.Y - textView.ScrollOffset.Y);

            window.MouseMove(new Avalonia.Point(4, 4), Avalonia.Input.RawInputModifiers.None);
            window.MouseMove(point, Avalonia.Input.RawInputModifiers.None);
            SharedUi.Settle(window);
            Assert.True(view.IsDiagnosticPointerOver);

            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            view.CodeActionMenuOpened += (_, _) => opened.TrySetResult();
            window.MouseDown(point, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.None);
            window.MouseUp(point, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.None);
            await opened.Task.WaitAsync(HangGuard, ct);
            SharedUi.Settle(window);

            Assert.Equal(diagnosticStart, view.Editor.TextArea.Caret.Offset);
            Assert.NotNull(view.CodeActionMenu);

            // The editor's own release ran before the deferred quick fix: no drag is left behind and moving selects nothing.
            view.CodeActionMenu!.Hide();
            SharedUi.Settle(window);
            window.MouseMove(new Avalonia.Point(point.X + 2, point.Y), Avalonia.Input.RawInputModifiers.None);
            SharedUi.Settle(window);
            Assert.Equal(string.Empty, view.Editor.SelectedText);
            Assert.True(view.IsDiagnosticPointerOver);

            // A double-click on the diagnostic selects the word and never opens (or keeps waiting for) the quick-fix list.
            var menusOpened = 1;
            view.CodeActionMenuOpened += (_, _) => menusOpened++;
            window.MouseDown(point, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.None);
            window.MouseUp(point, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.None);
            window.MouseDown(point, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.None);
            window.MouseUp(point, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.None);
            SharedUi.Settle(window, 6);
            Assert.Equal("int", view.Editor.SelectedText);
            Assert.Null(view.CodeActionMenu);
            Assert.False(view.HasPendingDiagnosticClick);
            Assert.Equal(1, menusOpened);
        }
        finally
        {
            window.Close();
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Inlay_hints_gesture_toggles_the_setting() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "inlay-toggle.cs");
        await File.WriteAllTextAsync(file, "class C\n{\n    int Add(int left, int right) => left + right;\n}\n", ct);

        using var server = new FlexibleLspServer();
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);
        vm.StartEditorLsp();
        await vm.LspOpening.WaitAsync(HangGuard, ct);

        var original = EditorSettings.Current.ShowInlayHints;
        EditorSettings.Current.ShowInlayHints = false;
        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            window.Activate();
            SharedUi.Settle(window, 6);
            view.Editor.TextArea.Focus();
            SharedUi.Settle(window, 3);

            var modifiers = Avalonia.Input.RawInputModifiers.Control | Avalonia.Input.RawInputModifiers.Alt;
            window.KeyPress(Avalonia.Input.Key.I, modifiers, Avalonia.Input.PhysicalKey.I, null);
            SharedUi.Settle(window, 3);
            Assert.True(EditorSettings.Current.ShowInlayHints);

            window.KeyPress(Avalonia.Input.Key.I, modifiers, Avalonia.Input.PhysicalKey.I, null);
            SharedUi.Settle(window, 3);
            Assert.False(EditorSettings.Current.ShowInlayHints);
        }
        finally
        {
            window.Close();
            EditorSettings.Current.ShowInlayHints = original;
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Inlay_hint_hover_opens_above_the_line_with_server_tooltip_and_closes_when_pointer_leaves() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "inlay-hover.cs");
        var lines = Enumerable.Range(1, 20).Select(i => i == 15 ? "    void M() { Add(1, 2); }" : $"    int F{i}() => {i};").ToArray();
        await File.WriteAllTextAsync(file, string.Join('\n', lines), ct);

        using var server = new FlexibleLspServer
        {
            InlayHintResult = """[{"position":{"line":14,"character":19},"label":"left:","kind":2,"paddingRight":true,"tooltip":"Argument for left parameter"}]""",
        };
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);
        vm.StartEditorLsp();
        await vm.LspOpening.WaitAsync(HangGuard, ct);

        var originalShow = EditorSettings.Current.ShowInlayHints;
        EditorSettings.Current.ShowInlayHints = true;
        var hintsLoaded = WaitForInlayHintsAsync(vm, expectedCount: 1, ct);
        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            window.Activate();
            SharedUi.Settle(window, 6);
            await hintsLoaded;
            SharedUi.Settle(window, 6);

            var hintOffset = view.Editor.Document.GetOffset(15, 20);
            Assert.True(view.InlayHintsView!.TryGetHintRect(hintOffset, 0, out var hintRect));
            var hintPoint = InlayPointInWindow(view, window, hintRect);

            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            view.HoverCardOpened += (_, _) => opened.TrySetResult();

            window.MouseMove(new Point(4, 4), RawInputModifiers.None);
            window.MouseMove(hintPoint, RawInputModifiers.None);
            await opened.Task.WaitAsync(HangGuard, ct);
            SharedUi.Settle(window, 3);

            var card = view.HoverCardView!;
            Assert.True(view.IsHoverCardOpen);
            Assert.Equal(["Argument for left parameter"], card.Body.Texts.ToArray());
            var buttons = HoverFooterButtons(card, out var footer);
            Assert.False(footer.IsVisible);
            Assert.False(buttons[0].IsVisible);
            Assert.False(buttons[1].IsVisible);

            var layer = Assert.IsType<Canvas>(card.Parent);
            var cardTop = Canvas.GetTop(card);
            var lineTop = LineTopIn(view.Editor.TextArea.TextView, layer, 15);
            Assert.True(
                Math.Abs(cardTop + card.Bounds.Height - (lineTop - 2)) <= 1,
                $"card ends at {cardTop + card.Bounds.Height}, expected 2 px above line 15 top ({lineTop})");

            var closed = WaitForHoverCardClosedAsync(card, ct);
            window.MouseMove(new Point(4, 4), RawInputModifiers.None);
            await closed;
            Assert.False(view.IsHoverCardOpen);
        }
        finally
        {
            window.Close();
            EditorSettings.Current.ShowInlayHints = originalShow;
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Inlay_hint_without_tooltip_uses_localized_fallback_by_kind_and_skips_kindless_hints() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "inlay-fallback.cs");
        await File.WriteAllTextAsync(file, "void M() { var x = Add(1, 2); }\n", ct);

        using var server = new FlexibleLspServer
        {
            InlayHintResult = """
                [
                  {"position":{"line":0,"character":16},"label":": int","kind":1,"paddingLeft":true},
                  {"position":{"line":0,"character":23},"label":"left:","kind":2,"paddingRight":true},
                  {"position":{"line":0,"character":26},"label":"note"}
                ]
                """,
        };
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);
        vm.StartEditorLsp();
        await vm.LspOpening.WaitAsync(HangGuard, ct);

        var originalShow = EditorSettings.Current.ShowInlayHints;
        EditorSettings.Current.ShowInlayHints = true;
        var hintsLoaded = WaitForInlayHintsAsync(vm, expectedCount: 3, ct);
        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            window.Activate();
            SharedUi.Settle(window, 6);
            await hintsLoaded;
            SharedUi.Settle(window, 6);

            var document = view.Editor.Document;
            Assert.True(view.InlayHintsView!.TryGetHintRect(document.GetOffset(1, 17), 0, out var typeRect));
            Assert.True(view.InlayHintsView.TryGetHintRect(document.GetOffset(1, 24), 0, out var paramRect));
            Assert.True(view.InlayHintsView.TryGetHintRect(document.GetOffset(1, 27), 0, out var plainRect));

            TaskCompletionSource opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var openCount = 0;
            view.HoverCardOpened += (_, _) =>
            {
                openCount++;
                opened.TrySetResult();
            };

            window.MouseMove(new Point(4, 4), RawInputModifiers.None);
            window.MouseMove(InlayPointInWindow(view, window, typeRect), RawInputModifiers.None);
            await opened.Task.WaitAsync(HangGuard, ct);
            SharedUi.Settle(window, 3);
            var card = view.HoverCardView!;
            Assert.Equal([EditorStrings.EditorInlayHintTypeText(LocText.Literal("int")).ToString()], card.Body.Texts.ToArray());

            opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
            window.MouseMove(InlayPointInWindow(view, window, paramRect), RawInputModifiers.None);
            await opened.Task.WaitAsync(HangGuard, ct);
            SharedUi.Settle(window, 3);
            Assert.Equal([EditorStrings.EditorInlayHintParameterText(LocText.Literal("left")).ToString()], card.Body.Texts.ToArray());

            var countBeforeKindless = openCount;
            var closed = WaitForHoverCardClosedAsync(card, ct);
            window.MouseMove(InlayPointInWindow(view, window, plainRect), RawInputModifiers.None);
            await closed;
            Assert.False(view.IsHoverCardOpen);
            Assert.Equal(countBeforeKindless, openCount);
        }
        finally
        {
            window.Close();
            EditorSettings.Current.ShowInlayHints = originalShow;
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Multipart_inlay_hint_switches_cursor_tooltip_and_footer_and_yields_to_adjacent_code() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "inlay-multipart.cs");
        await File.WriteAllTextAsync(file, "void M() { Add(1, 2); }\nint Add(int left, int right) => left + right;\n", ct);
        var uri = LspUri.FromPath(file);

        using var server = new FlexibleLspServer
        {
            HoverResult = """{"contents":{"kind":"plaintext","value":"Literal argument 1"},"range":{"start":{"line":0,"character":15},"end":{"line":0,"character":16}}}""",
            InlayHintResult = """
                [
                  {
                    "position":{"line":0,"character":15},
                    "paddingLeft":false,
                    "paddingRight":false,
                    "label":[
                      {
                        "value":"left",
                        "tooltip":"Go to left param",
                        "location":{"uri":"__URI__","range":{"start":{"line":1,"character":12},"end":{"line":1,"character":16}}}
                      },
                      {
                        "value":":",
                        "tooltip":"Separator punctuation"
                      }
                    ]
                  }
                ]
                """.Replace("__URI__", uri, StringComparison.Ordinal),
        };
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);
        vm.StartEditorLsp();
        await vm.LspOpening.WaitAsync(HangGuard, ct);

        var originalShow = EditorSettings.Current.ShowInlayHints;
        EditorSettings.Current.ShowInlayHints = true;
        var hintsLoaded = WaitForInlayHintsAsync(vm, expectedCount: 1, ct);
        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            window.Activate();
            SharedUi.Settle(window, 6);
            await hintsLoaded;
            SharedUi.Settle(window, 6);

            var textView = view.Editor.TextArea.TextView;
            var hintOffset = view.Editor.Document.GetOffset(1, 16);
            Assert.True(view.InlayHintsView!.TryGetHintRect(hintOffset, 0, out var linkRect));
            Assert.True(view.InlayHintsView.TryGetHintRect(hintOffset, 1, out var plainPartRect));

            TaskCompletionSource opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
            view.HoverCardOpened += (_, _) => opened.TrySetResult();

            window.MouseMove(new Point(4, 4), RawInputModifiers.None);
            window.MouseMove(InlayPointInWindow(view, window, linkRect), RawInputModifiers.None);
            SharedUi.Settle(window);
            Assert.True(view.IsInlayHintLinkPointerOver);
            Assert.Equal("Hand", textView.Cursor?.ToString());

            await opened.Task.WaitAsync(HangGuard, ct);
            SharedUi.Settle(window, 3);
            var card = view.HoverCardView!;
            Assert.Equal(["Go to left param"], card.Body.Texts.ToArray());
            var buttons = HoverFooterButtons(card, out var footer);
            Assert.True(footer.IsVisible);
            Assert.True(buttons[0].IsVisible);
            Assert.False(buttons[1].IsVisible);

            opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
            window.MouseMove(InlayPointInWindow(view, window, plainPartRect), RawInputModifiers.None);
            SharedUi.Settle(window);
            Assert.False(view.IsInlayHintLinkPointerOver);
            Assert.NotEqual("Hand", textView.Cursor?.ToString());

            await opened.Task.WaitAsync(HangGuard, ct);
            SharedUi.Settle(window, 3);
            Assert.Equal(["Separator punctuation"], card.Body.Texts.ToArray());
            Assert.False(footer.IsVisible);
            Assert.False(buttons[0].IsVisible);
            Assert.False(buttons[1].IsVisible);

            // Adjacent character '1' shares the exact same document offset as the zero-length hint.
            var codeDocPoint = new Point(plainPartRect.Right + 2, plainPartRect.Center.Y);
            Assert.False(view.InlayHintsView.HitTest(codeDocPoint, out _));
            var origin = textView.TranslatePoint(default, window)!.Value;
            var codePoint = new Point(origin.X + codeDocPoint.X - textView.ScrollOffset.X, origin.Y + codeDocPoint.Y - textView.ScrollOffset.Y);

            opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
            window.MouseMove(codePoint, RawInputModifiers.None);
            var hoverRequest = await server.WaitForMethodAsync("textDocument/hover").WaitAsync(HangGuard, ct);
            await opened.Task.WaitAsync(HangGuard, ct);
            SharedUi.Settle(window, 3);

            Assert.Equal(0, hoverRequest.GetProperty("position").GetProperty("line").GetInt32());
            Assert.Equal(15, hoverRequest.GetProperty("position").GetProperty("character").GetInt32());
            Assert.Equal(["Literal argument 1"], card.Body.Texts.ToArray());
            Assert.True(footer.IsVisible);
            Assert.True(buttons[0].IsVisible);
            Assert.True(buttons[1].IsVisible);
        }
        finally
        {
            window.Close();
            EditorSettings.Current.ShowInlayHints = originalShow;
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Clicking_same_file_inlay_hint_jumps_caret_to_target_offset() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "inlay-jump-same.cs");
        await File.WriteAllTextAsync(file, "void M() { Add(1, 2); }\nint Add(int left, int right) => left + right;\n", ct);
        var uri = LspUri.FromPath(file);

        using var server = new FlexibleLspServer
        {
            InlayHintResult = """
                [
                  {
                    "position":{"line":0,"character":15},
                    "label":[{"value":"left:","location":{"uri":"__URI__","range":{"start":{"line":1,"character":12},"end":{"line":1,"character":16}}}}]
                  }
                ]
                """.Replace("__URI__", uri, StringComparison.Ordinal),
        };
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);
        vm.StartEditorLsp();
        await vm.LspOpening.WaitAsync(HangGuard, ct);

        var originalShow = EditorSettings.Current.ShowInlayHints;
        EditorSettings.Current.ShowInlayHints = true;
        var hintsLoaded = WaitForInlayHintsAsync(vm, expectedCount: 1, ct);
        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            window.Activate();
            SharedUi.Settle(window, 6);
            await hintsLoaded;
            SharedUi.Settle(window, 6);

            var document = view.Editor.Document;
            var hintOffset = document.GetOffset(1, 16);
            var targetOffset = document.GetOffset(2, 13);
            Assert.True(view.InlayHintsView!.TryGetHintRect(hintOffset, 0, out var hintRect));
            var point = InlayPointInWindow(view, window, hintRect);

            view.Editor.TextArea.Caret.Offset = 0;
            var moved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var revealed = 0;
            vm.RevealRequested += (_, _) => revealed++;
            view.Editor.TextArea.Caret.PositionChanged += (_, _) =>
            {
                if (view.Editor.TextArea.Caret.Offset == targetOffset)
                {
                    moved.TrySetResult();
                }
            };

            window.MouseMove(new Point(4, 4), RawInputModifiers.None);
            window.MouseMove(point, RawInputModifiers.None);
            window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
            Assert.True(view.HasPendingInlayHintClick);

            await moved.Task.WaitAsync(HangGuard, ct);
            Assert.Equal(1, revealed);
            Assert.Equal(targetOffset, view.Editor.TextArea.Caret.Offset);
            Assert.Equal(string.Empty, view.Editor.SelectedText);
            Assert.False(view.HasPendingInlayHintClick);
        }
        finally
        {
            window.Close();
            EditorSettings.Current.ShowInlayHints = originalShow;
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Clicking_cross_file_inlay_hint_raises_definition_requested_with_exact_target() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "inlay-jump-cross.cs");
        var otherFile = Path.Combine(root, "Target.cs");
        await File.WriteAllTextAsync(file, "void M() { Add(1, 2); }\n", ct);
        var otherUri = LspUri.FromPath(otherFile);

        using var server = new FlexibleLspServer
        {
            InlayHintResult = """
                [
                  {
                    "position":{"line":0,"character":15},
                    "label":[{"value":"left:","location":{"uri":"__URI__","range":{"start":{"line":4,"character":9},"end":{"line":4,"character":13}}}}]
                  }
                ]
                """.Replace("__URI__", otherUri, StringComparison.Ordinal),
        };
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);
        vm.StartEditorLsp();
        await vm.LspOpening.WaitAsync(HangGuard, ct);

        var originalShow = EditorSettings.Current.ShowInlayHints;
        EditorSettings.Current.ShowInlayHints = true;
        var hintsLoaded = WaitForInlayHintsAsync(vm, expectedCount: 1, ct);
        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            window.Activate();
            SharedUi.Settle(window, 6);
            await hintsLoaded;
            SharedUi.Settle(window, 6);

            var hintOffset = view.Editor.Document.GetOffset(1, 16);
            Assert.True(view.InlayHintsView!.TryGetHintRect(hintOffset, 0, out var hintRect));
            var point = InlayPointInWindow(view, window, hintRect);

            view.Editor.TextArea.Caret.Offset = 0;
            var requested = new TaskCompletionSource<EditorLspDefinitionTarget>(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.DefinitionRequested += (_, target) => requested.TrySetResult(target);

            window.MouseMove(new Point(4, 4), RawInputModifiers.None);
            window.MouseMove(point, RawInputModifiers.None);
            window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);

            var actual = await requested.Task.WaitAsync(HangGuard, ct);
            Assert.Equal(
                new EditorLspDefinitionTarget(Path.GetFullPath(otherFile), new LspPosition(4, 9), PositionEncoding.Utf16),
                actual);
            // PointerPressed stays unhandled on clickable hints so drag-selection works; AvaloniaEdit puts the caret at the hint's offset.
            Assert.Equal(hintOffset, view.Editor.TextArea.Caret.Offset);
            Assert.False(view.HasPendingInlayHintClick);
        }
        finally
        {
            window.Close();
            EditorSettings.Current.ShowInlayHints = originalShow;
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Clicking_non_clickable_inlay_hint_does_not_jump_move_caret_or_open_menu() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "inlay-static.cs");
        await File.WriteAllTextAsync(file, "void M() { Add(1, 2); }\n", ct);

        using var server = new FlexibleLspServer
        {
            InlayHintResult = """[{"position":{"line":0,"character":15},"label":"left:","kind":2,"tooltip":"No location"}]""",
        };
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);
        vm.StartEditorLsp();
        await vm.LspOpening.WaitAsync(HangGuard, ct);

        var originalShow = EditorSettings.Current.ShowInlayHints;
        EditorSettings.Current.ShowInlayHints = true;
        var hintsLoaded = WaitForInlayHintsAsync(vm, expectedCount: 1, ct);
        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            window.Activate();
            SharedUi.Settle(window, 6);
            await hintsLoaded;
            SharedUi.Settle(window, 6);

            var hintOffset = view.Editor.Document.GetOffset(1, 16);
            Assert.True(view.InlayHintsView!.TryGetHintRect(hintOffset, 0, out var hintRect));
            var point = InlayPointInWindow(view, window, hintRect);

            var definitions = 0;
            var reveals = 0;
            var menus = 0;
            vm.DefinitionRequested += (_, _) => definitions++;
            vm.RevealRequested += (_, _) => reveals++;
            view.CodeActionMenuOpened += (_, _) => menus++;
            view.Editor.TextArea.Caret.Offset = 0;

            window.MouseMove(new Point(4, 4), RawInputModifiers.None);
            window.MouseMove(point, RawInputModifiers.None);
            SharedUi.Settle(window);
            Assert.False(view.IsInlayHintLinkPointerOver);

            window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
            SharedUi.Settle(window, 6);

            Assert.False(view.HasPendingInlayHintClick);
            Assert.Equal(0, view.Editor.TextArea.Caret.Offset);
            Assert.Equal(0, definitions);
            Assert.Equal(0, reveals);
            Assert.Equal(0, menus);
            Assert.Null(view.CodeActionMenu);
            Assert.False(view.IsHoverCardOpen);

            // Double-click directly on the non-clickable inlay hint must also be swallowed cleanly.
            window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
            window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
            SharedUi.Settle(window, 6);

            Assert.False(view.HasPendingInlayHintClick);
            Assert.Equal(0, view.Editor.TextArea.Caret.Offset);
            Assert.Equal(string.Empty, view.Editor.SelectedText);
            Assert.Equal(0, definitions);
            Assert.Equal(0, reveals);
            Assert.Equal(0, menus);
            Assert.Null(view.CodeActionMenu);
            Assert.False(view.IsHoverCardOpen);
        }
        finally
        {
            window.Close();
            EditorSettings.Current.ShowInlayHints = originalShow;
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Drag_selecting_and_double_clicking_around_clickable_inlay_hint_never_trigger_jump() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "inlay-gestures.cs");
        var otherFile = Path.Combine(root, "Target.cs");
        await File.WriteAllTextAsync(file, "void M() { Add(alpha, beta); }\n", ct);
        var otherUri = LspUri.FromPath(otherFile);

        using var server = new FlexibleLspServer
        {
            InlayHintResult = """
                [
                  {
                    "position":{"line":0,"character":15},
                    "paddingLeft":false,
                    "paddingRight":false,
                    "label":[{"value":"left:","location":{"uri":"__URI__","range":{"start":{"line":0,"character":0},"end":{"line":0,"character":4}}}}]
                  }
                ]
                """.Replace("__URI__", otherUri, StringComparison.Ordinal),
        };
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);
        vm.StartEditorLsp();
        await vm.LspOpening.WaitAsync(HangGuard, ct);

        var originalShow = EditorSettings.Current.ShowInlayHints;
        EditorSettings.Current.ShowInlayHints = true;
        var hintsLoaded = WaitForInlayHintsAsync(vm, expectedCount: 1, ct);
        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            window.Activate();
            SharedUi.Settle(window, 6);
            await hintsLoaded;
            SharedUi.Settle(window, 6);

            var document = view.Editor.Document;
            var textView = view.Editor.TextArea.TextView;
            var hintOffset = document.GetOffset(1, 16);
            Assert.True(view.InlayHintsView!.TryGetHintRect(hintOffset, 0, out var hintRect));
            var origin = textView.TranslatePoint(default, window)!.Value;
            Point ToWindow(Point docPoint) =>
                new(origin.X + docPoint.X - textView.ScrollOffset.X, origin.Y + docPoint.Y - textView.ScrollOffset.Y);

            var alphaEndPos = textView.GetVisualPosition(
                new AvaloniaEdit.TextViewPosition(document.GetLocation(document.GetOffset(1, 21))),
                AvaloniaEdit.Rendering.VisualYPosition.TextMiddle);
            var hintPoint = InlayPointInWindow(view, window, hintRect);
            var afterAlpha = ToWindow(new Point(alphaEndPos.X + 1, hintRect.Center.Y));
            var adjacentAlpha = ToWindow(new Point(hintRect.Right + 2, hintRect.Center.Y));

            var definitions = 0;
            var reveals = 0;
            vm.DefinitionRequested += (_, _) => definitions++;
            vm.RevealRequested += (_, _) => reveals++;

            // 1. Drag from the clickable inlay hint across "alpha".
            window.MouseMove(new Point(4, 4), RawInputModifiers.None);
            window.MouseMove(hintPoint, RawInputModifiers.None);
            window.MouseDown(hintPoint, MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(afterAlpha, RawInputModifiers.LeftMouseButton);
            window.MouseUp(afterAlpha, MouseButton.Left, RawInputModifiers.None);
            SharedUi.Settle(window, 3);
            Assert.Equal("alpha", view.Editor.SelectedText);
            Assert.False(view.HasPendingInlayHintClick);

            // 2. Drag from the left half of '(' across the inlay hint and "alpha".
            var parenStartPos = textView.GetVisualPosition(
                new AvaloniaEdit.TextViewPosition(document.GetLocation(document.GetOffset(1, 15))),
                AvaloniaEdit.Rendering.VisualYPosition.TextMiddle);
            var beforeHint = ToWindow(new Point(parenStartPos.X + 1, hintRect.Center.Y));
            window.MouseMove(beforeHint, RawInputModifiers.None);
            window.MouseDown(beforeHint, MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(afterAlpha, RawInputModifiers.LeftMouseButton);
            window.MouseUp(afterAlpha, MouseButton.Left, RawInputModifiers.None);
            SharedUi.Settle(window, 3);
            Assert.Equal("(alpha", view.Editor.SelectedText);
            Assert.False(view.HasPendingInlayHintClick);

            // 3. Double-click "alpha" immediately after the inlay hint.
            view.Editor.TextArea.ClearSelection();
            window.MouseMove(adjacentAlpha, RawInputModifiers.None);
            window.MouseDown(adjacentAlpha, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(adjacentAlpha, MouseButton.Left, RawInputModifiers.None);
            window.MouseDown(adjacentAlpha, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(adjacentAlpha, MouseButton.Left, RawInputModifiers.None);
            SharedUi.Settle(window, 6);
            Assert.Equal("alpha", view.Editor.SelectedText);
            Assert.False(view.HasPendingInlayHintClick);

            // 4. Double-click directly on the clickable inlay hint.
            window.MouseMove(hintPoint, RawInputModifiers.None);
            window.MouseDown(hintPoint, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(hintPoint, MouseButton.Left, RawInputModifiers.None);
            window.MouseDown(hintPoint, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(hintPoint, MouseButton.Left, RawInputModifiers.None);
            SharedUi.Settle(window, 6);
            Assert.False(view.HasPendingInlayHintClick);

            Assert.Equal(0, definitions);
            Assert.Equal(0, reveals);
        }
        finally
        {
            window.Close();
            EditorSettings.Current.ShowInlayHints = originalShow;
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Clearing_inlay_hints_under_resting_pointer_resets_cursor_and_closes_hover() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "inlay-clear-under-pointer.cs");
        await File.WriteAllTextAsync(file, "void M() { Add(1, 2); }\nint Add(int left, int right) => left + right;\n", ct);
        var uri = LspUri.FromPath(file);
        var serveHints = 1;
        var hintPayload = """
            [
              {
                "position":{"line":0,"character":15},
                "paddingLeft":false,
                "paddingRight":false,
                "label":[
                  {
                    "value":"left:",
                    "tooltip":"Go to left param",
                    "location":{"uri":"__URI__","range":{"start":{"line":1,"character":12},"end":{"line":1,"character":16}}}
                  }
                ]
              }
            ]
            """.Replace("__URI__", uri, StringComparison.Ordinal);

        using var server = new FlexibleLspServer
        {
            HoverResult = """{"contents":{"kind":"plaintext","value":"Literal argument 1"},"range":{"start":{"line":0,"character":15},"end":{"line":0,"character":16}}}""",
            InlayHintHandler = _ => Volatile.Read(ref serveHints) != 0 ? hintPayload : "[]",
        };
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);
        vm.StartEditorLsp();
        await vm.LspOpening.WaitAsync(HangGuard, ct);

        var originalShow = EditorSettings.Current.ShowInlayHints;
        EditorSettings.Current.ShowInlayHints = true;
        var hintsLoaded = WaitForInlayHintsAsync(vm, expectedCount: 1, ct);
        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            window.Activate();
            SharedUi.Settle(window, 6);
            await hintsLoaded;
            SharedUi.Settle(window, 6);

            var textView = view.Editor.TextArea.TextView;
            var hintOffset = view.Editor.Document.GetOffset(1, 16);
            Assert.True(view.InlayHintsView!.TryGetHintRect(hintOffset, 0, out var hintRect));
            var origin = textView.TranslatePoint(default, window)!.Value;
            // Near the left edge so the same point lands on '1' once the zero-length hint disappears.
            var samePoint = new Point(
                origin.X + hintRect.Left + 2 - textView.ScrollOffset.X,
                origin.Y + hintRect.Center.Y - textView.ScrollOffset.Y);

            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            view.HoverCardOpened += (_, _) => opened.TrySetResult();

            window.MouseMove(new Point(4, 4), RawInputModifiers.None);
            window.MouseMove(samePoint, RawInputModifiers.None);
            SharedUi.Settle(window);
            Assert.True(view.IsInlayHintLinkPointerOver);
            Assert.Equal("Hand", textView.Cursor?.ToString());

            await opened.Task.WaitAsync(HangGuard, ct);
            SharedUi.Settle(window, 3);
            var card = view.HoverCardView!;
            Assert.True(view.IsHoverCardOpen);
            Assert.Equal(["Go to left param"], card.Body.Texts.ToArray());

            var hintsCleared = WaitForInlayHintsAsync(vm, expectedCount: 0, ct);
            Volatile.Write(ref serveHints, 0);
            await server.SendServerRequestAsync(99, "workspace/inlayHint/refresh").WaitAsync(HangGuard, ct);
            await hintsCleared;
            SharedUi.Settle(window, 6);

            Assert.False(view.IsHoverCardOpen);
            Assert.False(view.IsInlayHintLinkPointerOver);
            Assert.NotEqual("Hand", textView.Cursor?.ToString());

            opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.MouseMove(samePoint, RawInputModifiers.None);
            var hoverRequest = await server.WaitForMethodAsync("textDocument/hover").WaitAsync(HangGuard, ct);
            await opened.Task.WaitAsync(HangGuard, ct);
            SharedUi.Settle(window, 3);

            Assert.Equal(0, hoverRequest.GetProperty("position").GetProperty("line").GetInt32());
            Assert.Equal(15, hoverRequest.GetProperty("position").GetProperty("character").GetInt32());
            Assert.Equal(["Literal argument 1"], card.Body.Texts.ToArray());
        }
        finally
        {
            window.Close();
            EditorSettings.Current.ShowInlayHints = originalShow;
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Scrolling_before_inlay_hover_idle_expires_cancels_pending_hover_and_cursor() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "inlay-scroll-cancel-hover.cs");
        var lines = Enumerable.Range(1, 60)
            .Select(i => i switch
            {
                5 => "    void M() { Add(1, 2); }",
                40 => "    void Target() { Call(3); }",
                _ => $"    int F{i}() => {i};",
            })
            .ToArray();
        await File.WriteAllTextAsync(file, string.Join('\n', lines), ct);
        var uri = LspUri.FromPath(file);

        using var server = new FlexibleLspServer
        {
            HoverResult = """{"contents":{"kind":"plaintext","value":"Target on line 40"},"range":{"start":{"line":39,"character":20},"end":{"line":39,"character":24}}}""",
            InlayHintResult = """
                [
                  {
                    "position":{"line":4,"character":19},
                    "paddingLeft":false,
                    "paddingRight":false,
                    "label":[
                      {
                        "value":"left:",
                        "tooltip":"Go to left param",
                        "location":{"uri":"__URI__","range":{"start":{"line":4,"character":15},"end":{"line":4,"character":18}}}
                      }
                    ]
                  }
                ]
                """.Replace("__URI__", uri, StringComparison.Ordinal),
        };
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });

        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        await vm.LoadAsync(file, ct);
        vm.StartEditorLsp();
        await vm.LspOpening.WaitAsync(HangGuard, ct);

        var originalShow = EditorSettings.Current.ShowInlayHints;
        EditorSettings.Current.ShowInlayHints = true;
        var hintsLoaded = WaitForInlayHintsAsync(vm, expectedCount: 1, ct);
        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 400, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);
            window.Activate();
            SharedUi.Settle(window, 6);
            await hintsLoaded;
            SharedUi.Settle(window, 6);

            var textView = view.Editor.TextArea.TextView;
            var hintOffset = view.Editor.Document.GetOffset(5, 20);
            Assert.True(view.InlayHintsView!.TryGetHintRect(hintOffset, 0, out var hintRect));
            var hintPoint = InlayPointInWindow(view, window, hintRect);

            var openCount = 0;
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            view.HoverCardOpened += (_, _) =>
            {
                openCount++;
                opened.TrySetResult();
            };

            window.MouseMove(new Point(4, 4), RawInputModifiers.None);
            window.MouseMove(hintPoint, RawInputModifiers.None);
            Assert.True(view.IsInlayHintLinkPointerOver);
            Assert.Equal("Hand", textView.Cursor?.ToString());

            // Scroll away before the 100 ms inlay hover idle timer expires.
            view.Editor.ScrollToLine(40);
            SharedUi.Settle(window, 6);

            Assert.False(view.IsInlayHintLinkPointerOver);
            Assert.NotEqual("Hand", textView.Cursor?.ToString());
            Assert.False(view.IsHoverCardOpen);
            Assert.Equal(0, openCount);

            // Hovering line 40 waits out the 300 ms symbol hover idle (> 100 ms inlay idle), confirming line 5 never opened.
            var callPos = textView.GetVisualPosition(
                new AvaloniaEdit.TextViewPosition(40, 22),
                AvaloniaEdit.Rendering.VisualYPosition.TextMiddle);
            var origin = textView.TranslatePoint(default, window)!.Value;
            var callPoint = new Point(
                origin.X + callPos.X - textView.ScrollOffset.X + 2,
                origin.Y + callPos.Y - textView.ScrollOffset.Y);

            window.MouseMove(new Point(4, 4), RawInputModifiers.None);
            window.MouseMove(callPoint, RawInputModifiers.None);
            var hoverRequest = await server.WaitForMethodAsync("textDocument/hover").WaitAsync(HangGuard, ct);
            await opened.Task.WaitAsync(HangGuard, ct);
            SharedUi.Settle(window, 3);

            Assert.Equal(1, openCount);
            Assert.Equal(39, hoverRequest.GetProperty("position").GetProperty("line").GetInt32());
            Assert.Equal(["Target on line 40"], view.HoverCardView!.Body.Texts.ToArray());
        }
        finally
        {
            window.Close();
            EditorSettings.Current.ShowInlayHints = originalShow;
            vm.EndEditorLsp(clearCache: true);
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task A_preview_tab_shown_in_a_view_opens_the_server_of_its_file_type_without_a_gesture() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "preview-auto.cs");
        await File.WriteAllTextAsync(file, "class C { }\n", ct);
        using var server = new FlexibleLspServer();
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            SweepInterval = TimeSpan.Zero,
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });
        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        vm.IsPreviewTab = true;
        var pins = 0;
        vm.PinPreviewTabRequested += (_, _) => pins++;
        await vm.LoadAsync(file, ct);

        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            // Showing the tab is the whole trigger: the .cs registry entry's server opens the document with no key press
            // and no edit, and the tab stays a preview tab — only the user's own action pins it.
            var opened = await server.WaitForMethodAsync("textDocument/didOpen").WaitAsync(HangGuard, ct);
            await vm.LspOpening.WaitAsync(HangGuard, ct);

            Assert.Contains(
                "preview-auto.cs",
                opened.GetProperty("textDocument").GetProperty("uri").GetString()!,
                StringComparison.Ordinal);
            Assert.Equal(1, pool.SessionCount);
            Assert.True(vm.IsPreviewTab);
            Assert.Equal(0, pins);
        }
        finally
        {
            window.Close();
            await vm.ReleaseDocumentAsync();
        }
    });

    [Fact]
    public Task Loading_another_file_into_an_attached_view_still_wires_the_language_server() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var first = Path.Combine(root, "reuse-first.cs");
        var second = Path.Combine(root, "reuse-second.cs");
        await File.WriteAllTextAsync(first, "class A { }\n", ct);
        await File.WriteAllTextAsync(second, "class B { }\n", ct);
        using var server = new FlexibleLspServer();
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, new LanguageSessionPoolOptions
        {
            SweepInterval = TimeSpan.Zero,
            ProcessFactory = (_, _) => new FlexibleProcess(server),
        });
        var vm = FileDocumentViewModel.Create(sessions: pool);
        vm.Workspace = root;
        vm.IsPreviewTab = true;
        await vm.LoadAsync(first, ct);

        var view = new FileDocumentView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);

            // The preview tab loads its next file while the view is still bound to the same view model.
            await vm.LoadAsync(second, ct, discardEdits: true);
            SharedUi.Settle(window, 6);
            vm.EditorMirror!.Document.Insert(0, "// ");
            var opened = await server.WaitForDidOpenAsync("reuse-second.cs").WaitAsync(HangGuard, ct);
            await vm.LspOpening.WaitAsync(HangGuard, ct);

            Assert.Contains("reuse-second.cs", opened.GetProperty("textDocument").GetProperty("uri").GetString()!, StringComparison.Ordinal);
            Assert.Equal(1, pool.SessionCount);
            await server.WaitForMethodAsync("textDocument/diagnostic").WaitAsync(HangGuard, ct);
        }
        finally
        {
            window.Close();
            await vm.ReleaseDocumentAsync();
        }
    });

    private static Point InlayPointInWindow(FileDocumentView view, Window window, Rect docRect)
    {
        var textView = view.Editor.TextArea.TextView;
        var origin = textView.TranslatePoint(default, window)!.Value;
        return new Point(
            origin.X + docRect.Center.X - textView.ScrollOffset.X,
            origin.Y + docRect.Center.Y - textView.ScrollOffset.Y);
    }

    private static List<Button> HoverFooterButtons(EditorHoverCard card, out StackPanel footer)
    {
        var buttons = card.GetLogicalDescendants().OfType<Button>().ToList();
        Assert.Equal(2, buttons.Count);
        footer = Assert.IsType<StackPanel>(buttons[0].Parent);
        return buttons;
    }

    private static async Task WaitForInlayHintsAsync(FileDocumentViewModel vm, int expectedCount, CancellationToken ct)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, EditorLspInlayHintsEventArgs e)
        {
            if (e.Index.HintCount == expectedCount)
            {
                reached.TrySetResult();
            }
        }

        vm.InlayHintsChanged += OnChanged;
        try
        {
            if (vm.EditorInlayHints.HintCount != expectedCount)
            {
                await reached.Task.WaitAsync(HangGuard, ct);
            }
        }
        finally
        {
            vm.InlayHintsChanged -= OnChanged;
        }

        Assert.Equal(expectedCount, vm.EditorInlayHints.HintCount);
    }

    private static async Task WaitForHoverCardClosedAsync(EditorHoverCard card, CancellationToken ct)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == Visual.IsVisibleProperty && !card.IsVisible)
            {
                closed.TrySetResult();
            }
        }

        card.PropertyChanged += OnPropertyChanged;
        try
        {
            if (card.IsVisible)
            {
                await closed.Task.WaitAsync(HangGuard, ct);
            }
        }
        finally
        {
            card.PropertyChanged -= OnPropertyChanged;
        }

        Assert.False(card.IsVisible);
    }
    /// <summary>The one colour a brush draws; the resources are all solid brushes and a style setter must name the same one.</summary>
    private static Avalonia.Media.Color Ink(object? brush) => ((Avalonia.Media.ISolidColorBrush)brush!).Color;

    /// <summary>The top of a 1-based line in <paramref name="layer"/>'s coordinates (the overlay canvases share them).</summary>
    private static double LineTopIn(AvaloniaEdit.Rendering.TextView textView, Avalonia.Visual layer, int line) =>
        LineEdgeIn(textView, layer, line, AvaloniaEdit.Rendering.VisualYPosition.LineTop);

    private static double LineBottomIn(AvaloniaEdit.Rendering.TextView textView, Avalonia.Visual layer, int line) =>
        LineEdgeIn(textView, layer, line, AvaloniaEdit.Rendering.VisualYPosition.LineBottom);

    private static double LineEdgeIn(AvaloniaEdit.Rendering.TextView textView, Avalonia.Visual layer, int line, AvaloniaEdit.Rendering.VisualYPosition edge)
    {
        var position = textView.GetVisualPosition(new AvaloniaEdit.TextViewPosition(new AvaloniaEdit.Document.TextLocation(line, 1)), edge);
        return textView.TranslatePoint(
            new Avalonia.Point(position.X - textView.ScrollOffset.X, position.Y - textView.ScrollOffset.Y),
            layer)!.Value.Y;
    }

    /// <summary>Waits on the view model's own notifications, so the dispatcher keeps pumping the pull loop's answers.</summary>
    private static async Task UntilAsync(FileDocumentViewModel model, Func<FileDocumentViewModel, bool> done, CancellationToken ct)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (done(model))
            {
                reached.TrySetResult();
            }
        }

        model.PropertyChanged += OnChanged;
        try
        {
            if (!done(model))
            {
                await reached.Task.WaitAsync(HangGuard, ct);
            }
        }
        finally
        {
            model.PropertyChanged -= OnChanged;
        }

        Assert.True(done(model), "the view model never reported the pulled diagnostics");
    }

    private static Avalonia.Controls.Control AutomationControl(Avalonia.Controls.Window window, string automationId) =>
        window.GetVisualDescendants()
            .OfType<Avalonia.Controls.Control>()
            .Single(control => Avalonia.Automation.AutomationProperties.GetAutomationId(control) == automationId);

    private static string? AutomationText(Avalonia.Controls.Window window, string automationId) =>
        AutomationControl(window, automationId) is Avalonia.Controls.TextBlock text ? text.Text : null;

    /// <summary>
    /// Clicks the status line <paramref name="along"/> of its width. Successive clicks must land far apart: the headless input
    /// source folds a second press near the first one inside the double-click interval into it, while the whole row is the hit
    /// target, so a click anywhere along it is the same gesture.
    /// </summary>
    private static void ClickStatusLine(Avalonia.Controls.Window window, double along)
    {
        var line = AutomationControl(window, "editor-status-line");
        var point = line.TranslatePoint(new Avalonia.Point(line.Bounds.Width * along, line.Bounds.Height / 2), window)!.Value;
        window.MouseMove(new Avalonia.Point(4, 4), Avalonia.Input.RawInputModifiers.None);
        window.MouseMove(point, Avalonia.Input.RawInputModifiers.None);
        window.MouseDown(point, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.None);
        window.MouseUp(point, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.None);
        SharedUi.Settle(window);
    }


    private sealed class FlexibleLspServer : IDisposable
    {
        private readonly Pipe toServer = new();
        private readonly Pipe toClient = new();
        private readonly ConcurrentQueue<(string Method, JsonElement Params)> messages = [];
        private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> firsts = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> didOpens = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> replies = new();
        private readonly SemaphoreSlim writeLock = new(1, 1);

        public void Dispose() => writeLock.Dispose();

        public Func<JsonElement, string>? DiagnosticHandler { get; init; }

        /// <summary>The answer to <c>textDocument/references</c>; a function because the URI is the test file's own.</summary>
        public Func<string>? ReferencesHandler { get; init; }

        public string CompletionResult { get; init; } = """{"isIncomplete":false,"items":[]}""";

        public string CodeActionResult { get; init; } = "[]";

        public string HoverResult { get; init; } = "null";

        public string SignatureResult { get; init; } = "null";

        public string PositionEncoding { get; init; } = "utf-16";

        public Func<JsonElement, string>? InlayHintHandler { get; init; }

        public string InlayHintResult { get; init; } = "[]";

        public Func<JsonElement, string>? InlayHintResolveHandler { get; init; }

        public bool SupportsInlayHintResolve { get; init; }

        /// <summary>The signatureHelpProvider trigger characters; empty omits the list entirely.</summary>
        public string[] SignatureTriggers { get; init; } = ["("];

        public void DisconnectCleanly() => toClient.Writer.Complete();

        public IReadOnlyList<(string Method, JsonElement Params)> SnapshotMessages() => [.. messages];

        public Task<JsonElement> WaitForMethodAsync(string method) =>
            firsts.GetOrAdd(method, static _ => new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        /// <summary>
        /// Waits for the <c>didOpen</c> of one named file. A session that already opened another file answers
        /// <see cref="WaitForMethodAsync"/> with that first document, so a test that opens a second file must name it.
        /// </summary>
        public Task<JsonElement> WaitForDidOpenAsync(string fileName) =>
            didOpens.GetOrAdd(fileName, static _ => new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        public ProcessStreams Connect()
        {
            _ = Task.Run(RunAsync);
            return new ProcessStreams(toServer.Writer.AsStream(), toClient.Reader.AsStream());
        }

        public async Task<JsonElement> SendServerRequestAsync(int id, string method)
        {
            var tcs = replies.GetOrAdd(id, static _ => new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously));
            await WriteAsync($$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}","params":null}""");
            return await tcs.Task;
        }

        private async Task RunAsync()
        {
            var input = toServer.Reader.AsStream();
            try
            {
                while (await ReadFrameAsync(input) is { } frame)
                {
                    var message = frame.RootElement;
                    var hasId = message.TryGetProperty("id", out var id);
                    if (message.TryGetProperty("method", out var methodElement))
                    {
                        var method = methodElement.GetString()!;
                        var parameters = message.TryGetProperty("params", out var p) ? p.Clone() : default;
                        messages.Enqueue((method, parameters));
                        firsts.GetOrAdd(method, static _ => new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously))
                            .TrySetResult(parameters);
                        if (method == "textDocument/didOpen" && parameters.TryGetProperty("textDocument", out var openedDocument) &&
                            openedDocument.GetProperty("uri").GetString() is { } openedUri)
                        {
                            didOpens.GetOrAdd(Path.GetFileName(openedUri), static _ => new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously))
                                .TrySetResult(parameters);
                        }
                        if (hasId)
                        {
                            var resultJson = ResultFor(method, parameters);
                            await WriteAsync($$"""{"jsonrpc":"2.0","id":{{id.GetRawText()}},"result":{{resultJson}}}""");
                        }
                    }
                    else if (hasId && id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var replyId) &&
                        replies.TryRemove(replyId, out var waiter))
                    {
                        waiter.TrySetResult(message.Clone());
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
            {
                // Pipe closed at test teardown.
            }
        }

        private string InitializeResult() =>
            """{"capabilities":{"positionEncoding":"__ENC__","textDocumentSync":2,"completionProvider":{"triggerCharacters":["."]},"codeActionProvider":true,"diagnosticProvider":{"interFileDependencies":false,"workspaceDiagnostics":false},"inlayHintProvider":__INLAY__,"hoverProvider":true,"referencesProvider":true,"signatureHelpProvider":{__SIG__},"semanticTokensProvider":{"legend":{"tokenTypes":["variable"],"tokenModifiers":[]},"full":true}}}"""
                .Replace("__ENC__", PositionEncoding, StringComparison.Ordinal)
                .Replace("__INLAY__", SupportsInlayHintResolve ? """{"resolveProvider":true}""" : "true", StringComparison.Ordinal)
                .Replace("__SIG__", SignatureTriggers.Length == 0 ? string.Empty : "\"triggerCharacters\":" + JsonSerializer.Serialize(SignatureTriggers), StringComparison.Ordinal);

        private string ResultFor(string method, JsonElement parameters) => method switch
        {
            "initialize" => InitializeResult(),
            "textDocument/completion" => CompletionResult,
            "textDocument/hover" => HoverResult,
            "textDocument/references" => ReferencesHandler?.Invoke() ?? "[]",
            "textDocument/signatureHelp" => SignatureResult,
            "textDocument/codeAction" => CodeActionResult,
            "textDocument/diagnostic" => DiagnosticHandler?.Invoke(parameters) ?? """{"kind":"full","items":[]}""",
            "textDocument/inlayHint" => InlayHintHandler?.Invoke(parameters) ?? InlayHintResult,
            "inlayHint/resolve" => InlayHintResolveHandler?.Invoke(parameters) ?? "null",
            "textDocument/semanticTokens/full" => """{"data":[]}""",
            _ => "null",
        };

        private async Task WriteAsync(string json)
        {
            var body = Encoding.UTF8.GetBytes(json);
            var output = toClient.Writer.AsStream();
            await writeLock.WaitAsync();
            try
            {
                await output.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
                await output.WriteAsync(body);
                await output.FlushAsync();
            }
            finally
            {
                writeLock.Release();
            }
        }

        private static async Task<JsonDocument?> ReadFrameAsync(Stream input)
        {
            var header = new StringBuilder();
            var single = new byte[1];
            while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await input.ReadAsync(single) == 0)
                {
                    return null;
                }

                header.Append((char)single[0]);
            }

            var length = int.Parse(header.ToString().Split("Content-Length:")[1].Split("\r\n")[0].Trim(), System.Globalization.CultureInfo.InvariantCulture);
            var body = new byte[length];
            await input.ReadExactlyAsync(body);
            return JsonDocument.Parse(body);
        }
    }
}
