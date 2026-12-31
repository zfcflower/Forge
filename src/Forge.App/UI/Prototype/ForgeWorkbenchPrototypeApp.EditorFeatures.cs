using System.Globalization;
using System.Text;
using System.Xml;
using CushtyUI;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.App.Backend;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Editor.Folding;
using Forge.Editor.Lsp;
using Forge.Editor.Text;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private const int InlayViewportMarginLines = 50;
    private const int MaxInlayHintResolves = 32;
    private const int HighlightLimit = 1 << 20;
    private const float HoverIdleSymbolSeconds = 0.3f;
    private const float HoverIdleDiagnosticSeconds = 0.1f;
    private const float HoverCloseGraceSeconds = 0.25f;
    private const float HoverCloseDelaySeconds = 0.12f;

    private static readonly HashSet<string> XmlFoldingExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".xml", ".xaml", ".axaml", ".svg", ".html", ".htm", ".xhtml", ".csproj", ".vbproj", ".fsproj", ".props", ".targets",
        ".resx", ".xsd", ".xsl", ".xslt", ".plist", ".storyboard", ".xib", ".nuspec", ".rss", ".atom", ".wsdl", ".config",
        ".manifest", ".dtd", ".rdf",
    };

    private static readonly HashSet<string> IndentFoldingExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".py", ".pyi", ".pyw", ".yaml", ".yml", ".fs", ".fsi", ".fsx", ".nim", ".nims", ".coffee", ".haml", ".sass", ".styl",
        ".gd", ".hcl", ".tf", ".tfvars", ".nix", ".rego",
    };

    private static readonly HashSet<string> BraceFoldingExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".csx", ".java", ".js", ".mjs", ".cjs", ".jsx", ".ts", ".mts", ".cts", ".tsx", ".json", ".jsonc", ".json5",
        ".css", ".scss", ".less", ".rs", ".go", ".c", ".h", ".cc", ".cpp", ".cxx", ".hpp", ".hh", ".hxx", ".m", ".mm",
        ".swift", ".kt", ".kts", ".php", ".phtml", ".sql", ".proto", ".gradle", ".groovy", ".dart", ".scala", ".sc", ".ps1",
        ".psm1", ".psd1", ".zig", ".v", ".sv", ".sol", ".glsl", ".vert", ".frag", ".hlsl", ".shader", ".razor", ".cshtml",
        ".vue", ".svelte", ".toml", ".ini", ".cfg", ".conf",
    };

    private readonly record struct FoldingShape(FoldingSyntax Syntax, bool Xml);

    private static bool IsCSharpPath(string? path)
    {
        var extension = string.IsNullOrEmpty(path) ? string.Empty : Path.GetExtension(path);
        return string.Equals(extension, ".cs", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".csx", StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyEditorIndentationPreferences()
    {
        var size = Math.Clamp(_editorIndentationSize, 1, 8);
        foreach (var state in AllCodeStates())
        {
            state.Editor.IndentationSize = size;
            state.Editor.TabsToSpaces = _editorTabsToSpaces;
            state.Editor.UseCSharpIndentation = IsCSharpPath(state.RelativePath);
        }
    }

    private static FoldingShape FoldingShapeForPath(string? path)
    {
        var extension = string.IsNullOrEmpty(path) ? string.Empty : Path.GetExtension(path);
        if (extension.Length == 0)
        {
            return new FoldingShape(FoldingSyntax.Region, Xml: false);
        }

        if (XmlFoldingExtensions.Contains(extension))
        {
            return new FoldingShape(FoldingSyntax.Region, Xml: true);
        }

        if (IndentFoldingExtensions.Contains(extension))
        {
            return new FoldingShape(FoldingSyntax.Indent, Xml: false);
        }

        return BraceFoldingExtensions.Contains(extension)
            ? new FoldingShape(FoldingSyntax.Braces, Xml: false)
            : new FoldingShape(FoldingSyntax.Region, Xml: false);
    }

    private IEnumerable<CodeTabState> AllCodeStates()
    {
        for (var i = 0; i < _previewTabs.Count; i++)
        {
            if (_previewTabs[i].Code is { } code)
            {
                yield return code;
            }
        }

        for (var i = 0; i < _tabs.Count; i++)
        {
            if (_tabs[i].CodeState is { } code)
            {
                yield return code;
            }
        }
    }

    private ForgeInlayHintIndex? InlayHintsForCodeState(CodeTabState state) =>
        _codeLspDocuments.TryGetValue(state, out var doc) && !doc.Disposed ? doc.InlayHints : null;

    // ─── Folding ────────────────────────────────────────────────────────────────

    private void EnsureCodeFoldingForState(CodeTabState state)
    {
        if (!_editorAutoFolding)
        {
            if (state.Editor.FoldingEnabled)
            {
                state.Editor.SetFoldingRanges(null, false);
            }

            state.FoldingInitialized = false;
            state.FoldingScheduled = false;
            return;
        }

        if (!state.FoldingInitialized)
        {
            state.FoldingInitialized = true;
            ScheduleCodeFolding(state, immediate: true);
        }

        if (state.FoldingScheduled)
        {
            At(state.FoldingDueTime, CodeFoldingDueCommand);
        }
    }

    private void ScheduleCodeFolding(CodeTabState state, bool immediate)
    {
        if (!_editorAutoFolding)
        {
            state.Editor.SetFoldingRanges(null, false);
            state.FoldingScheduled = false;
            return;
        }

        state.FoldingGeneration++;
        state.FoldingScheduled = true;
        state.FoldingDueTime = Now + (immediate ? 0d : 0.25d);
    }

    [Command]
    private void CodeFoldingDue()
    {
        var now = Now;
        foreach (var state in AllCodeStates())
        {
            if (!state.FoldingScheduled)
            {
                continue;
            }

            if (!_editorAutoFolding)
            {
                state.FoldingScheduled = false;
                state.Editor.SetFoldingRanges(null, false);
                continue;
            }

            if (now + 0.001 < state.FoldingDueTime)
            {
                Invalidate();
                continue;
            }

            state.FoldingScheduled = false;
            var generation = ++state.FoldingGeneration;
            _ = RecomputeFoldingAsync(state, generation);
        }
    }

    private async Task RecomputeFoldingAsync(CodeTabState state, long generation)
    {
        var version = state.Editor.TextVersion;
        var text = state.Editor.Value;
        var snapshot = TextSnapshot.FromText(text);
        IReadOnlyList<FoldingRange>? ranges = null;
        var tooLarge = false;
        try
        {
            if (snapshot.LineCount > StructuralFolding.MaxLines)
            {
                ranges = [];
                tooLarge = true;
            }
            else
            {
                if (_codeLspDocuments.TryGetValue(state, out var doc) && doc.Session is { } session &&
                    session.Client?.Capabilities is { SupportsFoldingRanges: true })
                {
                    SyncCodeLspText(state);
                    try
                    {
                        ranges = await session.RequestFoldingRangesAsync(doc.Document, doc.Cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
                    {
                        Forge.Logging.ForgeLog.Debug("lsp", $"folding ranges cancelled for '{doc.FullPath}'");
                        return;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        Forge.Logging.ForgeLog.Warn("lsp", $"folding ranges failed for '{doc.FullPath}': {ex.Message}");
                        ranges = null;
                    }
                }

                if (ranges is null)
                {
                    var shape = FoldingShapeForPath(state.RelativePath);
                    ranges = shape.Xml
                        ? await Task.Run(() => ComputeXmlFoldingRanges(text, state.RelativePath)).ConfigureAwait(false)
                        : await Task.Run(() => StructuralFolding.Compute(snapshot, shape.Syntax)).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            Forge.Logging.ForgeLog.Debug("editor", $"folding cancelled for '{state.RelativePath}'");
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("editor", $"folding failed for '{state.RelativePath}': {ex.Message}");
            return;
        }

        EnqueueUiUpdate(() =>
        {
            if (generation != state.FoldingGeneration || version != state.Editor.TextVersion || !_editorAutoFolding)
            {
                return;
            }

            if (tooLarge && _codeLspDocuments.TryGetValue(state, out var noticeDoc))
            {
                noticeDoc.NoticeLine = Loc.Instance.Format("editor.fold.tooLarge", StructuralFolding.MaxLines);
            }

            state.Editor.SetFoldingRanges(ranges, enabled: true);
            Invalidate();
        });
    }

    private static IReadOnlyList<FoldingRange> ComputeXmlFoldingRanges(string text, string path)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(text));
            var stack = new Stack<int>();
            var ranges = new List<FoldingRange>();
            while (reader.Read())
            {
                switch (reader.NodeType)
                {
                    case XmlNodeType.Element:
                        if (!reader.IsEmptyElement && reader is IXmlLineInfo startInfo && startInfo.HasLineInfo())
                        {
                            stack.Push(startInfo.LineNumber - 1);
                        }

                        break;
                    case XmlNodeType.EndElement:
                        if (stack.Count > 0 && reader is IXmlLineInfo endInfo && endInfo.HasLineInfo())
                        {
                            var startLine = stack.Pop();
                            var endLine = endInfo.LineNumber - 1;
                            if (endLine > startLine)
                            {
                                ranges.Add(new FoldingRange(startLine, endLine));
                            }
                        }

                        break;
                    case XmlNodeType.Comment:
                        if (reader is IXmlLineInfo commentInfo && commentInfo.HasLineInfo() &&
                            reader.Value is { } comment && comment.AsSpan().Contains('\n'))
                        {
                            var newlines = 0;
                            for (var i = 0; i < comment.Length; i++)
                            {
                                if (comment[i] == '\n')
                                {
                                    newlines++;
                                }
                            }

                            var startLine = commentInfo.LineNumber - 1;
                            ranges.Add(new FoldingRange(startLine, startLine + newlines));
                        }

                        break;
                }
            }

            ranges.Sort(static (a, b) => a.StartLine.CompareTo(b.StartLine));
            return ranges;
        }
        catch (XmlException ex)
        {
            Forge.Logging.ForgeLog.Warn("editor", $"XML folding failed for '{path}': {ex.Message}");
            return [];
        }
    }

    [Command]
    private void CodeEditorToggleFoldAtLine(int line)
    {
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        var index = state.Editor.FoldIndexStartingAt(line);
        if (index < 0)
        {
            return;
        }

        state.Editor.ToggleFoldAt(index);
        state.LastCaret = state.Editor.Caret;
        state.LastAnchor = state.Editor.Anchor;
        Invalidate();
    }

    [Command]
    private void CodeEditorToggleFold()
    {
        CloseActiveCodeEditorMenu();
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        if (state.Editor.ToggleFoldAtCaret())
        {
            state.LastCaret = state.Editor.Caret;
            state.LastAnchor = state.Editor.Anchor;
            Invalidate();
        }
    }

    [Command]
    private void CodeEditorFoldAll()
    {
        CloseActiveCodeEditorMenu();
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        state.Editor.FoldAll();
        state.LastCaret = state.Editor.Caret;
        state.LastAnchor = state.Editor.Anchor;
        Invalidate();
    }

    [Command]
    private void CodeEditorUnfoldAll()
    {
        CloseActiveCodeEditorMenu();
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        state.Editor.UnfoldAll();
        Invalidate();
    }

    [Command]
    private void CodeEditorToggleAutoFolding()
    {
        if (ActiveCodeState is { } state)
        {
            CloseCodeEditorMenu(state);
        }

        _editorAutoFolding = !_editorAutoFolding;
        ApplyEditorFeaturePreferences(foldingChanged: true, inlayChanged: false);
        PersistEditorFeaturePreferences();
        Invalidate();
    }

    [Command]
    private void CodeEditorToggleInlayHints()
    {
        if (ActiveCodeState is { } state)
        {
            CloseCodeEditorMenu(state);
        }

        _editorShowInlayHints = !_editorShowInlayHints;
        ApplyEditorFeaturePreferences(foldingChanged: false, inlayChanged: true);
        PersistEditorFeaturePreferences();
        Invalidate();
    }

    private void ApplyEditorFeaturePreferences(bool foldingChanged, bool inlayChanged)
    {
        if (foldingChanged)
        {
            foreach (var state in AllCodeStates())
            {
                if (_editorAutoFolding)
                {
                    state.FoldingInitialized = true;
                    ScheduleCodeFolding(state, immediate: true);
                }
                else
                {
                    state.FoldingInitialized = false;
                    state.FoldingGeneration++;
                    state.FoldingScheduled = false;
                    state.Editor.SetFoldingRanges(null, false);
                }
            }
        }

        if (inlayChanged && _editorShowInlayHints)
        {
            foreach (var doc in _codeLspDocuments.Values)
            {
                if (!doc.Disposed && doc.Session is not null)
                {
                    ScheduleCodeLspInlayHints(doc, immediate: true);
                }
            }
        }
    }

    [Command]
    private void CodeEditorToggleDisplayOption(int option)
    {
        if (ActiveCodeState is not { } state)
        {
            return;
        }

        CloseCodeEditorMenu(state);
        switch (option)
        {
            case 0:
                _editorShowSpaces = !_editorShowSpaces;
                break;
            case 1:
                _editorShowTabs = !_editorShowTabs;
                break;
            case 2:
                _editorShowEndOfLine = !_editorShowEndOfLine;
                break;
            case 3:
                _editorShowControlCharacters = !_editorShowControlCharacters;
                break;
            case 4:
                _editorHighlightCurrentLine = !_editorHighlightCurrentLine;
                break;
            case 5:
                _editorScrollBelowDocument = !_editorScrollBelowDocument;
                break;
            case 6:
                _editorHyperlinks = !_editorHyperlinks;
                ApplyEditorDisplayPreferences();
                break;
            default:
                return;
        }

        PersistEditorFeaturePreferences();
        Invalidate();
    }

    private void PersistEditorFeaturePreferences()
    {
        var settingsPath = _backend?.Paths.SettingsPath;
        if (string.IsNullOrWhiteSpace(settingsPath))
        {
            return;
        }

        var (savedOk, savedMessage, preferences) = ForgeSettingsStore.UpdatePreferencesSnapshot(settingsPath, current => current with
        {
            EditorAutoFolding = _editorAutoFolding,
            EditorShowInlayHints = _editorShowInlayHints,
            EditorShowSpaces = _editorShowSpaces,
            EditorShowTabs = _editorShowTabs,
            EditorShowEndOfLine = _editorShowEndOfLine,
            EditorShowControlCharacters = _editorShowControlCharacters,
            EditorHighlightCurrentLine = _editorHighlightCurrentLine,
            EditorScrollBelowDocument = _editorScrollBelowDocument,
            EditorHyperlinks = _editorHyperlinks,
        });
        _backend!.Runtime.UpdatePreferences(preferences);
        _settingsWindowApp?.SyncEditorPreferencesFromWorkbench(preferences);
        if (!savedOk)
        {
            Forge.Logging.ForgeLog.Warn("settings", "saving editor feature preferences failed: " + savedMessage);
        }
    }

    // ─── Inlay hints ────────────────────────────────────────────────────────────

    private void ScheduleCodeLspInlayHints(CodeLspDocument doc, bool immediate)
    {
        if (doc.Disposed || doc.Session is not { } session ||
            session.Client?.Capabilities is not { SupportsInlayHints: true })
        {
            return;
        }

        doc.InlayScheduled = true;
        doc.InlayDueTime = Now + (immediate ? 0d : 0.5d);
    }

    [Command]
    private void CodeLspInlayDue()
    {
        var now = Now;
        foreach (var doc in _codeLspDocuments.Values)
        {
            if (doc.Disposed || !doc.InlayScheduled || doc.Session is null)
            {
                continue;
            }

            if (now + 0.001 < doc.InlayDueTime)
            {
                Invalidate();
                continue;
            }

            doc.InlayScheduled = false;
            RequestCodeLspInlayHints(doc);
        }
    }

    private void OnLspSessionInlayHintsRefreshRequested(object? sender, EventArgs e)
    {
        if (sender is not LanguageSession session)
        {
            return;
        }

        EnqueueUiUpdate(() =>
        {
            foreach (var doc in _codeLspDocuments.Values)
            {
                if (!doc.Disposed && ReferenceEquals(doc.Session, session))
                {
                    doc.InlayScheduled = true;
                    doc.InlayDueTime = Now;
                }
            }

            Invalidate();
        });
    }

    private void OnLspSessionCodeActionsRefreshRequested(object? sender, EventArgs e)
    {
        if (sender is not LanguageSession session)
        {
            return;
        }

        EnqueueUiUpdate(() =>
        {
            foreach (var doc in _codeLspDocuments.Values)
            {
                if (!doc.Disposed && ReferenceEquals(doc.Session, session))
                {
                    doc.CodeActionRangeStart = -1;
                    doc.CodeActionRangeEnd = -1;
                    ScheduleCodeLspCodeActions(doc.State, immediate: true);
                }
            }

            Invalidate();
        });
    }

    private void RequestCodeLspInlayHints(CodeLspDocument doc)
    {
        if (doc.Disposed)
        {
            return;
        }

        var session = doc.Session;
        if (session is null || session.Client?.Capabilities is not { SupportsInlayHints: true })
        {
            doc.InlayHints = ForgeInlayHintIndex.Empty;
            return;
        }

        doc.InlayScheduled = false;
        SyncCodeLspText(doc.State);
        var snapshot = doc.Document.Snapshot;
        if (snapshot.Length > HighlightLimit)
        {
            if (!doc.InlayHints.IsEmpty)
            {
                doc.InlayHints = ForgeInlayHintIndex.Empty;
                Invalidate();
            }

            return;
        }

        var generation = Interlocked.Increment(ref doc.InlayGeneration);
        var encoding = session.PositionEncoding;
        var lastLine = Math.Max(0, snapshot.LineCount - 1);
        var startLine = 0;
        var endLine = lastLine;
        if (CodeVisibleLineRange(doc.State, out var firstVisible, out var lastVisible))
        {
            startLine = Math.Clamp(firstVisible - InlayViewportMarginLines, 0, lastLine);
            endLine = Math.Clamp(lastVisible + InlayViewportMarginLines, startLine, lastLine);
        }

        var endChar = snapshot.LineCount > 0
            ? snapshot.GetCharacterOffset(snapshot.GetLineEnd(endLine), encoding)
            : 0;
        var range = new LspRange(new LspPosition(startLine, 0), new LspPosition(endLine, endChar));
        _ = RequestLspInlayHintsAsync(doc, session, snapshot, range, encoding, generation);
    }

    private ForgeFloatingPanelWindowApp? FindFloatingPreviewAppForState(CodeTabState state)
    {
        foreach (var entry in _floatingItemApps)
        {
            if (entry.Key.Kind != ForgeFloatingItemKind.PreviewTab)
            {
                continue;
            }

            var idx = FindPreviewTabIndexById(entry.Key.TabId);
            if (idx >= 0 && ReferenceEquals(_previewTabs[idx].Code, state))
            {
                return entry.Value;
            }
        }

        return null;
    }

    private bool CodeVisibleLineRange(CodeTabState state, out int startLine, out int endLine)
    {
        startLine = 0;
        endLine = 0;
        if (state.Editor.BlockCount == 0)
        {
            return false;
        }

        var floating = FindFloatingPreviewAppForState(state);
        var offset = floating is not null
            ? floating.ScrollOffsetOf(ForgeCodeDiffView.CodeEditorFieldId)
            : ScrollOffsetOf(ForgeCodeDiffView.CodeEditorFieldId);
        var bounds = floating is not null
            ? floating.BoundsOf(ForgeCodeDiffView.CodeEditorFieldId)
            : BoundsOf(ForgeCodeDiffView.CodeEditorFieldId);
        var lineHeight = MathF.Max(1f, MathF.Round(ForgeMetrics.FontSizeCode * (18f / 13f)));
        var viewport = bounds.Height > 0f ? bounds.Height : 360f;
        var first = Math.Max(0, (int)(offset.Y / lineHeight));
        var visibleCount = Math.Max(1, (int)MathF.Ceiling(viewport / lineHeight));
        startLine = Math.Min(first, Math.Max(0, state.Editor.BlockCount - 1));
        endLine = Math.Min(state.Editor.BlockCount - 1, startLine + visibleCount);
        return true;
    }

    private async Task RequestLspInlayHintsAsync(
        CodeLspDocument doc,
        LanguageSession session,
        TextSnapshot snapshot,
        LspRange range,
        PositionEncoding encoding,
        long generation)
    {
        try
        {
            var hints = await session.RequestInlayHintsAsync(doc.Document, range, doc.Cts.Token).ConfigureAwait(false);
            if (hints is null || doc.Disposed || generation != Interlocked.Read(ref doc.InlayGeneration))
            {
                return;
            }

            if (hints.Count > 0 && session.Client?.Capabilities is { SupportsInlayHintResolve: true })
            {
                hints = await ResolveInlayHintLabelsAsync(session, hints, doc.Cts.Token).ConfigureAwait(false);
            }

            var index = await Task.Run(() => MapInlayHints(hints, snapshot, encoding), doc.Cts.Token).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                if (doc.Disposed || generation != Interlocked.Read(ref doc.InlayGeneration))
                {
                    return;
                }

                doc.InlayHints = index;
                doc.FetchedInlayRange = (range.Start.Line, range.End.Line);
                Invalidate();
            });
            if (index.Version != doc.Document.Snapshot.Version)
            {
                ScheduleCodeLspInlayHints(doc, immediate: false);
            }
        }
        catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
        {
            Forge.Logging.ForgeLog.Debug("lsp", $"inlay hints cancelled for '{doc.FullPath}'");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("lsp", $"inlay hints failed for '{doc.FullPath}': {ex.Message}");
        }
    }

    private static async Task<IReadOnlyList<InlayHint>> ResolveInlayHintLabelsAsync(
        LanguageSession session,
        IReadOnlyList<InlayHint> hints,
        CancellationToken token)
    {
        List<InlayHint>? resolved = null;
        var budget = MaxInlayHintResolves;
        for (var i = 0; i < hints.Count; i++)
        {
            var hint = hints[i];
            if (!hint.NeedsResolve || budget-- <= 0)
            {
                continue;
            }

            InlayHint? answer;
            try
            {
                answer = await session.ResolveInlayHintAsync(hint, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Forge.Logging.ForgeLog.Warn("lsp", $"inlay hint resolve failed: {ex.Message}");
                continue;
            }

            if (answer is not { Label.Length: > 0 } labelled)
            {
                continue;
            }

            resolved ??= [.. hints];
            resolved[i] = labelled;
        }

        return resolved ?? hints;
    }

    private static ForgeInlayHintIndex MapInlayHints(
        IReadOnlyList<InlayHint> hints,
        TextSnapshot snapshot,
        PositionEncoding encoding)
    {
        var mapped = new List<ForgeInlayHint>(hints.Count);
        for (var i = 0; i < hints.Count; i++)
        {
            var hint = hints[i];
            if (!TryStrictLspOffset(snapshot, hint.Position, encoding, out var offset))
            {
                continue;
            }

            var hintTooltip = ToPlainLspMarkup(hint.Tooltip, 1200, 20);
            List<ForgeInlayHintPart>? parts = null;
            if (hint.Parts is { Count: > 0 } rawParts)
            {
                var mappedParts = new List<ForgeInlayHintPart>(rawParts.Count);
                for (var p = 0; p < rawParts.Count; p++)
                {
                    var part = rawParts[p];
                    if (part.Value.Length == 0)
                    {
                        continue;
                    }

                    var partTooltip = ToPlainLspMarkup(part.Tooltip, 1200, 20) ?? hintTooltip;
                    mappedParts.Add(new ForgeInlayHintPart(part.Value, partTooltip, ToLspDefinitionTarget(part.Location, encoding)));
                }

                if (mappedParts.Count > 0)
                {
                    parts = mappedParts;
                }
            }

            mapped.Add(new ForgeInlayHint(
                hint.Position.Line,
                offset,
                hint.Label,
                ForgeInlayHintIndex.FormatLabel(hint.Label, hint.PaddingLeft, hint.PaddingRight),
                hint.Kind,
                hint.PaddingLeft,
                hint.PaddingRight,
                hintTooltip,
                parts));
        }

        return ForgeInlayHintIndex.Build(mapped, snapshot.LineCount, snapshot.Version);
    }

    private static bool TryStrictLspOffset(TextSnapshot snapshot, LspPosition position, PositionEncoding encoding, out int offset)
    {
        offset = 0;
        if (position.Line < 0 || position.Character < 0 || position.Line >= snapshot.LineCount)
        {
            return false;
        }

        offset = snapshot.OffsetOfCharacter(position.Line, position.Character, encoding);
        var actual = snapshot.OffsetToPosition(offset, encoding);
        return actual.Line == position.Line && actual.Character == position.Character;
    }

    private static ForgeLspTarget? ToLspDefinitionTarget(LspLocation? location, PositionEncoding encoding)
    {
        if (location is not { } loc ||
            loc.Range.Start.Line < 0 || loc.Range.Start.Character < 0 ||
            LspUri.ToPath(loc.Uri) is not { Length: > 0 } targetPath)
        {
            return null;
        }

        return new ForgeLspTarget(targetPath, loc.Range.Start.Line, loc.Range.Start.Character, encoding);
    }

    private static string? ToPlainLspMarkup(string? markup, int maxChars = 4000, int maxLines = 40)
    {
        if (string.IsNullOrWhiteSpace(markup))
        {
            return null;
        }

        var builder = new StringBuilder(Math.Min(markup.Length, maxChars));
        var inFence = false;
        var previousBlank = true;
        var lines = 0;
        foreach (var rawSpan in markup.AsSpan().EnumerateLines())
        {
            var lineSpan = rawSpan.TrimEnd(" \t");
            if (lineSpan.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }

            string line;
            if (!inFence)
            {
                var trimmed = lineSpan.TrimStart();
                if (trimmed.StartsWith('#'))
                {
                    lineSpan = trimmed.TrimStart('#').TrimStart();
                }

                line = lineSpan.ToString();
                line = StripMarkdownLinks(line)
                    .Replace("**", string.Empty, StringComparison.Ordinal)
                    .Replace("`", string.Empty, StringComparison.Ordinal);
            }
            else
            {
                line = lineSpan.ToString();
            }

            line = RemoveControlCharacters(line);
            if (line.Length == 0)
            {
                if (previousBlank)
                {
                    continue;
                }

                previousBlank = true;
            }
            else
            {
                previousBlank = false;
            }

            if (lines >= maxLines || builder.Length + line.Length > maxChars)
            {
                builder.Append("\n…");
                break;
            }

            if (lines > 0)
            {
                builder.Append('\n');
            }

            builder.Append(line);
            lines++;
        }

        var text = builder.ToString().TrimEnd();
        return text.Length == 0 ? null : text;
    }

    private static string StripMarkdownLinks(string line)
    {
        if (line.IndexOf('[', StringComparison.Ordinal) < 0)
        {
            return line;
        }

        var builder = new StringBuilder(line.Length);
        var i = 0;
        while (i < line.Length)
        {
            if (line[i] == '[')
            {
                var middle = line.IndexOf("](", i + 1, StringComparison.Ordinal);
                var end = middle < 0 ? -1 : line.IndexOf(')', middle + 2);
                if (middle > 0 && end > middle)
                {
                    builder.Append(line, i + 1, middle - i - 1);
                    i = end + 1;
                    continue;
                }
            }

            builder.Append(line[i]);
            i++;
        }

        return builder.ToString();
    }

    private static string RemoveControlCharacters(string line)
    {
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (char.IsControl(c) && c != '\t')
            {
                var cleaned = new StringBuilder(line.Length - 1);
                cleaned.Append(line, 0, i);
                for (var j = i + 1; j < line.Length; j++)
                {
                    var ch = line[j];
                    if (!char.IsControl(ch) || ch == '\t')
                    {
                        cleaned.Append(ch);
                    }
                }

                return cleaned.ToString();
            }
        }

        return line;
    }

    // ─── Pointer hover ──────────────────────────────────────────────────────────

    [Command]
    private void CodeEditorScrolled()
    {
        if (ActiveCodeState is { } state && _codeLspDocuments.TryGetValue(state, out var doc) && !doc.Disposed &&
            doc.Session is not null)
        {
            if (CodeVisibleLineRange(state, out var first, out var last))
            {
                var fetched = doc.FetchedInlayRange;
                if (fetched is not { } range || first < range.Start || last > range.End)
                {
                    ScheduleCodeLspInlayHints(doc, immediate: false);
                }
            }

            if (doc.HoverOpen)
            {
                CloseCodeHover(doc);
            }

            CancelCodeHoverIdle(doc);
        }

        Invalidate();
        foreach (var entry in _floatingItemApps)
        {
            entry.Value.Invalidate();
        }
    }

    [Command]
    private void CodeEditorLineHover(int block)
    {
        var state = ActiveCodeState;
        if (state is null || !state.LinePointer.Inside)
        {
            foreach (var candidate in AllCodeStates())
            {
                if (candidate.LinePointer.Inside)
                {
                    state = candidate;
                    break;
                }
            }
        }

        if (state is null)
        {
            return;
        }

        if (!_codeLspDocuments.TryGetValue(state, out var doc) || doc.Disposed)
        {
            return;
        }

        if (!state.LinePointer.Inside)
        {
            doc.LinePointerBlock = -1;
            CancelCodeHoverIdle(doc);
            ScheduleCodeHoverClose(doc, HoverCloseDelaySeconds);
            return;
        }

        if (doc.CompletionOpen)
        {
            CancelCodeHoverIdle(doc);
            return;
        }

        var gutter = ForgeCodeDiffView.MeasureCodeGutter(
            state.Editor.BlockCount,
            ForgeMetrics.FontSizeCode,
            state.ShowLineNumbers,
            _editorAutoFolding);
        var offset = OffsetAtPointerBlock(state, block, state.LinePointer.Point.X - gutter.TextLeft, state.LinePointer.Point.Y);
        doc.LinePointerBlock = block;
        doc.HoverIdleInlayKey = null;
        doc.HoverIdleInlayPart = 0;
        if (doc.HoverOpen && doc.HoverInlayKey is not null)
        {
            ScheduleCodeHoverClose(doc, HoverCloseGraceSeconds);
        }

        if (doc.HoverOpen && doc.HoverInlayKey is null && offset >= doc.HoverAnchorStart && offset <= doc.HoverAnchorEnd)
        {
            CancelCodeHoverClose(doc);
            return;
        }

        if (doc.HoverPendingOffset == offset ||
            (doc.HoverIdleScheduled && doc.HoverIdleOffset == offset))
        {
            return;
        }

        if (!HasHoverTarget(doc, offset))
        {
            CancelCodeHoverIdle(doc);
            ScheduleCodeHoverClose(doc, HoverCloseDelaySeconds);
            return;
        }

        doc.HoverIdleOffset = offset;
        doc.HoverIdleScheduled = true;
        doc.HoverIdleDueTime = Now + (DiagnosticAtOffset(doc, offset) ? HoverIdleDiagnosticSeconds : HoverIdleSymbolSeconds);
        CancelCodeHoverRequest(doc);
        Invalidate();
    }

    [Command]
    private void CodeEditorInlayHover(long key)
    {
        if (ActiveCodeState is not { } state || !_codeLspDocuments.TryGetValue(state, out var doc) || doc.Disposed)
        {
            return;
        }

        if (!state.InlayPointer.Inside)
        {
            CancelCodeHoverIdle(doc);
            if (doc.HoverInlayKey == key)
            {
                ScheduleCodeHoverClose(doc, HoverCloseGraceSeconds);
            }

            return;
        }

        if (doc.CompletionOpen)
        {
            CancelCodeHoverIdle(doc);
            return;
        }

        if (doc.HoverOpen && doc.HoverInlayKey == key)
        {
            CancelCodeHoverClose(doc);
            return;
        }

        if (doc.HoverIdleScheduled && doc.HoverIdleInlayKey == key)
        {
            return;
        }

        doc.HoverIdleOffset = -1;
        doc.HoverIdleInlayKey = key;
        doc.HoverIdleInlayPart = 0;
        doc.HoverIdleScheduled = true;
        doc.HoverIdleDueTime = Now + HoverIdleDiagnosticSeconds;
        CancelCodeHoverRequest(doc);
        Invalidate();
    }

    [Command]
    private void CodeEditorInlayClick(long key)
    {
        if (ActiveCodeState is not { } state || !_codeLspDocuments.TryGetValue(state, out var doc) || doc.Disposed)
        {
            return;
        }

        var hint = FindInlayHint(doc, key);
        if (hint is null)
        {
            return;
        }

        ForgeInlayHintPart? part = null;
        ForgeInlayHintIndex.UnpackKey(key, out _, out _, out var partIndex);
        if (hint.Parts is { Count: > 0 } parts && partIndex > 0 && partIndex <= parts.Count)
        {
            part = parts[partIndex - 1];
        }

        var target = part?.Target;
        if (target is null)
        {
            return;
        }

        CloseCodeHover(doc);
        NavigateToLspTarget(doc, target);
    }

    private static int OffsetAtPointerBlock(CodeTabState state, int block, float x, float y)
    {
        var editor = state.Editor;
        if (block < 0 || block >= editor.BlockCount)
        {
            return Math.Clamp(editor.Caret, 0, editor.Length);
        }

        var start = editor.BlockStart(block);
        var end = editor.BlockEnd(block);
        if (state.EditorMetrics.GetLine(block) is { HasLayout: true } line &&
            ForgeCodeEditorMetrics.TryHitTest(line, x, y, out var measured))
        {
            return Math.Clamp(start + measured, start, end);
        }

        var cellWidth = MathF.Max(1f, ForgeMetrics.FontSizeCode * 0.6f);
        var columns = Math.Max(0, (int)MathF.Round(x / cellWidth));
        var local = Math.Min(columns, end - start);
        return Math.Clamp(start + local, 0, editor.Length);
    }

    private static bool DiagnosticAtOffset(CodeLspDocument doc, int offset)
    {
        if (doc.Diagnostics.Count == 0)
        {
            return false;
        }

        var snapshot = doc.Document.Snapshot;
        var encoding = doc.Session?.PositionEncoding ?? snapshot.PositionEncoding;
        var clamped = Math.Clamp(offset, 0, snapshot.Length);
        var line = snapshot.GetLineAtOffset(clamped);
        var lineEnd = snapshot.GetLineEnd(line);
        for (var i = 0; i < doc.Diagnostics.Count; i++)
        {
            if (!TryMapLspRange(snapshot, doc.Diagnostics[i].Range, encoding, out var start, out var end))
            {
                continue;
            }

            if (clamped >= start && clamped <= Math.Max(start, end))
            {
                return true;
            }

            if (clamped == lineEnd && snapshot.GetLineAtOffset(Math.Clamp(start, 0, snapshot.Length)) == line)
            {
                return true;
            }
        }

        return false;
    }

    private static void CancelCodeHoverIdle(CodeLspDocument doc)
    {
        doc.HoverIdleScheduled = false;
        doc.HoverIdleOffset = -1;
        doc.HoverIdleInlayKey = null;
        doc.HoverIdleInlayPart = 0;
    }

    private static void CancelCodeHoverRequest(CodeLspDocument doc)
    {
        doc.HoverRequestGeneration++;
        doc.HoverRequestVersion = -1;
        doc.HoverPendingOffset = -1;
    }

    private static void CancelCodeHoverClose(CodeLspDocument doc)
    {
        doc.HoverCloseScheduled = false;
    }

    private void ScheduleCodeHoverClose(CodeLspDocument doc, float delaySeconds)
    {
        if (!doc.HoverOpen)
        {
            return;
        }

        doc.HoverCloseScheduled = true;
        doc.HoverCloseDueTime = Now + delaySeconds;
        Invalidate();
    }

    [Command]
    private void CodeLspHoverIdleDue()
    {
        var now = Now;
        foreach (var doc in _codeLspDocuments.Values)
        {
            if (doc.Disposed || !doc.HoverIdleScheduled)
            {
                continue;
            }

            if (now + 0.001 < doc.HoverIdleDueTime)
            {
                Invalidate();
                continue;
            }

            doc.HoverIdleScheduled = false;
            if (doc.HoverIdleInlayKey is { } key)
            {
                TryShowInlayHover(doc, key);
            }
            else if (doc.HoverIdleOffset >= 0)
            {
                TryShowPointerHover(doc, doc.HoverIdleOffset);
            }

            doc.HoverIdleOffset = -1;
            doc.HoverIdleInlayKey = null;
            doc.HoverIdleInlayPart = 0;
        }
    }

    [Command]
    private void CodeLspHoverCloseDue()
    {
        var now = Now;
        foreach (var doc in _codeLspDocuments.Values)
        {
            if (doc.Disposed || !doc.HoverCloseScheduled)
            {
                continue;
            }

            if (now + 0.001 < doc.HoverCloseDueTime)
            {
                Invalidate();
                continue;
            }

            doc.HoverCloseScheduled = false;
            if (PointerIsIn("lsp_hover_card"))
            {
                continue;
            }

            FadeOutCodeHover(doc);
        }
    }

    [Command]
    private void CodeLspHoverFadeDue()
    {
        var now = Now;
        foreach (var doc in _codeLspDocuments.Values)
        {
            if (doc.Disposed || !doc.HoverFadeActive)
            {
                continue;
            }

            var duration = doc.HoverFadeEnd - doc.HoverFadeStart;
            var t = duration <= 0d ? 1f : (float)Math.Clamp((now - doc.HoverFadeStart) / duration, 0d, 1d);
            doc.HoverOpacity = doc.HoverFadeFrom + ((doc.HoverFadeTo - doc.HoverFadeFrom) * t);
            if (t >= 1f)
            {
                doc.HoverFadeActive = false;
                doc.HoverOpacity = doc.HoverFadeTo;
                if (doc.HoverFadeClosing && doc.HoverFadeTo <= 0f)
                {
                    doc.HoverFadeClosing = false;
                    CloseCodeHover(doc);
                }
            }

            Invalidate();
        }
    }

    private void OpenCodeHover(CodeLspDocument doc)
    {
        if (!doc.HoverOpen)
        {
            doc.HoverOpen = true;
            StartCodeHoverFade(doc, 0f, 1f);
            return;
        }

        doc.HoverFadeClosing = false;
        if (doc.HoverFadeActive || doc.HoverOpacity < 1f)
        {
            StartCodeHoverFade(doc, doc.HoverOpacity, 1f);
        }
    }

    private void FadeOutCodeHover(CodeLspDocument doc)
    {
        if (!doc.HoverOpen || doc.HoverFadeClosing)
        {
            return;
        }

        doc.HoverFadeClosing = true;
        StartCodeHoverFade(doc, doc.HoverOpacity, 0f);
        Invalidate();
    }

    private void StartCodeHoverFade(CodeLspDocument doc, float from, float to)
    {
        doc.HoverFadeFrom = from;
        doc.HoverFadeTo = to;
        doc.HoverOpacity = from;
        doc.HoverFadeStart = Now;
        doc.HoverFadeEnd = Now + 0.1d;
        doc.HoverFadeActive = true;
    }

    private void TryShowInlayHover(CodeLspDocument doc, long key)
    {
        if (doc.Disposed || doc.CompletionOpen)
        {
            return;
        }

        var hint = FindInlayHint(doc, key);
        if (hint is null)
        {
            return;
        }

        ForgeInlayHintIndex.UnpackKey(key, out _, out _, out var partIndex);
        ForgeInlayHintPart? part = null;
        if (hint.Parts is { Count: > 0 } parts && partIndex > 0 && partIndex <= parts.Count)
        {
            part = parts[partIndex - 1];
        }

        var tooltip = part?.Tooltip ?? hint.Tooltip ?? FallbackInlayTooltip(hint, part);
        if (string.IsNullOrWhiteSpace(tooltip))
        {
            CloseCodeHover(doc);
            return;
        }

        CancelCodeHoverRequest(doc);
        CancelCodeHoverClose(doc);
        OpenCodeHover(doc);
        doc.HoverIsMarkdown = false;
        doc.HoverText = tooltip;
        doc.HoverDocument = null;
        doc.HoverInlayKey = key;
        doc.HoverInlayTarget = part?.Target;
        doc.HoverInlayText = tooltip;
        doc.HoverShowDefinition = part?.Target is not null;
        doc.HoverShowReferences = false;
        doc.HoverAnchorOffset = hint.Offset;
        doc.HoverAnchorStart = hint.Offset;
        doc.HoverAnchorEnd = hint.Offset;
        doc.HoverStartLine = hint.Line;
        Invalidate();
    }

    private static string? FallbackInlayTooltip(ForgeInlayHint hint, ForgeInlayHintPart? part)
    {
        if (hint.Kind is not (InlayHintKind.Parameter or InlayHintKind.Type))
        {
            return null;
        }

        var raw = part?.Text ?? hint.Label;
        var name = raw.AsSpan().Trim();
        name = hint.Kind == InlayHintKind.Type
            ? name.TrimStart(':').Trim()
            : name.TrimEnd(':').Trim();
        if (name.Length == 0)
        {
            name = hint.Label.AsSpan().Trim();
            name = hint.Kind == InlayHintKind.Type
                ? name.TrimStart(':').Trim()
                : name.TrimEnd(':').Trim();
        }

        if (name.Length == 0)
        {
            return null;
        }

        var key = hint.Kind == InlayHintKind.Type ? "editor.inlayHint.type" : "editor.inlayHint.parameter";
        return Loc.Instance.Format(key, name.ToString());
    }

    private static ForgeInlayHint? FindInlayHint(CodeLspDocument doc, long key)
    {
        ForgeInlayHintIndex.UnpackKey(key, out var line, out var offset, out var part);
        var hints = doc.InlayHints.GetLine(line);
        for (var i = 0; i < hints.Length; i++)
        {
            if (hints[i].Offset == offset)
            {
                return hints[i];
            }
        }

        return null;
    }

    private void TryShowPointerHover(CodeLspDocument doc, int offset)
    {
        if (doc.Disposed || doc.CompletionOpen)
        {
            return;
        }

        if (!HasHoverTarget(doc, offset))
        {
            ScheduleCodeHoverClose(doc, HoverCloseDelaySeconds);
            return;
        }

        if (doc.Session is not { } session)
        {
            if (!DiagnosticAtOffset(doc, offset))
            {
                return;
            }

            CancelCodeHoverRequest(doc);
            CancelCodeHoverClose(doc);
            OpenCodeHover(doc);
            doc.HoverIsMarkdown = true;
            doc.HoverText = string.Empty;
            doc.HoverDocument = null;
            doc.HoverInlayKey = null;
            doc.HoverInlayTarget = null;
            doc.HoverInlayText = string.Empty;
            doc.HoverShowDefinition = false;
            doc.HoverShowReferences = false;
            doc.HoverAnchorOffset = offset;
            doc.HoverAnchorStart = offset;
            doc.HoverAnchorEnd = offset;
            doc.HoverStartLine = doc.State.Editor.BlockOf(Math.Clamp(offset, 0, doc.State.Editor.Length));
            Invalidate();
            return;
        }

        _ = RequestPointerHoverAsync(doc, session, offset);
    }

    private static bool HasHoverTarget(CodeLspDocument doc, int offset)
    {
        if (DiagnosticAtOffset(doc, offset))
        {
            return true;
        }

        var snapshot = doc.Document.Snapshot;
        var at = Math.Clamp(offset, 0, snapshot.Length);
        var here = at < snapshot.Length ? snapshot[at] : '\0';
        var before = at > 0 ? snapshot[at - 1] : '\0';
        return !(char.IsWhiteSpace(here) && char.IsWhiteSpace(before));
    }

    private async Task RequestPointerHoverAsync(CodeLspDocument doc, LanguageSession session, int offset)
    {
        var snapshot = doc.Document.Snapshot;
        var version = snapshot.Version;
        var generation = Interlocked.Increment(ref doc.HoverRequestGeneration);
        doc.HoverRequestVersion = version;
        doc.HoverPendingOffset = offset;
        try
        {
            var hover = await session.RequestHoverAsync(doc.Document, offset, doc.Cts.Token).ConfigureAwait(false);
            if (doc.Disposed || generation != Interlocked.Read(ref doc.HoverRequestGeneration) ||
                version != doc.Document.Snapshot.Version)
            {
                if (generation == Interlocked.Read(ref doc.HoverRequestGeneration))
                {
                    doc.HoverPendingOffset = -1;
                }

                return;
            }

            doc.HoverPendingOffset = -1;

            var markup = hover?.Markup ?? string.Empty;
            if (markup.Length > 4000)
            {
                markup = markup[..4000];
            }

            var encoding = session.PositionEncoding;
            var start = offset;
            var end = offset;
            if (hover?.Range is { } range && TryMapLspRange(snapshot, range, encoding, out var mappedStart, out var mappedEnd))
            {
                start = mappedStart;
                end = mappedEnd;
            }

            var hasDiagnostic = false;
            var hoverAt = Math.Clamp(offset, 0, snapshot.Length);
            var hoverLine = snapshot.GetLineAtOffset(hoverAt);
            var hoverLineEnd = snapshot.GetLineEnd(hoverLine);
            for (var i = 0; i < doc.Diagnostics.Count; i++)
            {
                var diagnostic = doc.Diagnostics[i];
                if (!TryMapLspRange(snapshot, diagnostic.Range, encoding, out var dStart, out var dEnd))
                {
                    continue;
                }

                var covers = offset >= dStart && offset <= Math.Max(dStart, dEnd);
                var badge = offset == hoverLineEnd &&
                    snapshot.GetLineAtOffset(Math.Clamp(dStart, 0, snapshot.Length)) == hoverLine;
                if (!covers && !badge)
                {
                    continue;
                }

                hasDiagnostic = true;
                start = Math.Min(start, dStart);
                end = Math.Max(end, dEnd);
            }

            if (!hasDiagnostic && string.IsNullOrWhiteSpace(markup))
            {
                EnqueueUiUpdate(() =>
                {
                    if (!doc.Disposed && generation == Interlocked.Read(ref doc.HoverRequestGeneration))
                    {
                        CloseCodeHover(doc);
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
                if (doc.Disposed || generation != Interlocked.Read(ref doc.HoverRequestGeneration) ||
                    BlockHoverLineMapChanged(doc, offset))
                {
                    return;
                }

                var pointerInside = doc.State.LinePointer.Inside;
                var pointerOffset = pointerInside && doc.LinePointerBlock >= 0
                    ? OffsetAtPointerBlock(doc.State, doc.LinePointerBlock, doc.State.LinePointer.Point.X, doc.State.LinePointer.Point.Y)
                    : -1;
                if (!PointerIsIn("lsp_hover_card") &&
                    (!pointerInside || (pointerOffset != offset && (pointerOffset < start || pointerOffset > end))))
                {
                    return;
                }

                OpenCodeHover(doc);
                doc.HoverIsMarkdown = true;
                doc.HoverText = markup;
                doc.HoverDocument = parsed;
                doc.HoverInlayKey = null;
                doc.HoverInlayTarget = null;
                doc.HoverInlayText = string.Empty;
                doc.HoverShowDefinition = true;
                doc.HoverShowReferences = true;
                doc.HoverAnchorOffset = offset;
                doc.HoverAnchorStart = start;
                doc.HoverAnchorEnd = end;
                doc.HoverStartLine = line;
                CancelCodeHoverClose(doc);
                Invalidate();
            });
        }
        catch (OperationCanceledException) when (doc.Cts.Token.IsCancellationRequested)
        {
            Forge.Logging.ForgeLog.Debug("lsp", $"hover cancelled for '{doc.FullPath}'");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            doc.HoverPendingOffset = -1;
            Forge.Logging.ForgeLog.Warn("lsp", $"hover failed for '{doc.FullPath}': {ex.Message}");
        }
    }

    private static bool BlockHoverLineMapChanged(CodeLspDocument doc, int offset) =>
        doc.State.LinePointer.Inside && doc.LinePointerBlock >= 0 &&
        doc.LinePointerBlock != doc.State.Editor.BlockOf(Math.Clamp(offset, 0, doc.State.Editor.Length));

    private static void CloseCodeHover(CodeLspDocument doc)
    {
        if (!doc.HoverOpen)
        {
            return;
        }

        doc.HoverOpen = false;
        doc.HoverText = string.Empty;
        doc.HoverDocument = null;
        doc.HoverInlayKey = null;
        doc.HoverInlayTarget = null;
        doc.HoverInlayText = string.Empty;
        doc.HoverAnchorOffset = -1;
        doc.HoverAnchorStart = -1;
        doc.HoverAnchorEnd = -1;
        doc.HoverStartLine = -1;
        doc.HoverCloseScheduled = false;
        doc.HoverRequestGeneration++;
        doc.HoverPendingOffset = -1;
        doc.HoverOpacity = 1f;
        doc.HoverFadeActive = false;
        doc.HoverFadeClosing = false;
        doc.HoverFadeFrom = 1f;
        doc.HoverFadeTo = 1f;
    }

    private void NavigateToLspTarget(CodeLspDocument source, ForgeLspTarget target)
    {
        var workspace = source.WorkspacePath;
        var line = Math.Max(1, target.Line + 1);
        if (string.Equals(Path.GetFullPath(target.Path), Path.GetFullPath(source.FullPath), StringComparison.OrdinalIgnoreCase))
        {
            var revealed = RevealCodeLines(source.State, line, line);
            if (revealed > 0)
            {
                ScrollToCodeLine(source.State, revealed - 1);
            }

            Invalidate();
            return;
        }

        var relative = ComputeRelativePreviewPath(workspace, target.Path);
        OpenPreviewFileTab(target.Path, relative, workspaceRootOverride: workspace, newTab: true, revealStartLine: line, revealEndLine: line);
    }

    private bool PointerIsInCodeEditorBody(CodeTabState state)
    {
        var floating = FindFloatingPreviewAppForState(state);
        if (floating is not null)
        {
            return floating.PointerIsIn("code_editor_body") ||
                   floating.PointerIsIn("code_editor_body_center") ||
                   floating.PointerIsIn(ForgeCodeDiffView.CodeEditorFieldId);
        }

        return PointerIsIn("code_editor_body") ||
               PointerIsIn("code_editor_body_center") ||
               PointerIsIn(ForgeCodeDiffView.CodeEditorFieldId);
    }

    private float CodeEditorScrollY(CodeTabState state)
    {
        var floating = FindFloatingPreviewAppForState(state);
        return (floating is not null
            ? floating.ScrollOffsetOf(ForgeCodeDiffView.CodeEditorFieldId)
            : ScrollOffsetOf(ForgeCodeDiffView.CodeEditorFieldId)).Y;
    }

    private void ScrollCodeEditorFieldTo(CodeTabState state, float y)
    {
        var floating = FindFloatingPreviewAppForState(state);
        if (floating is not null)
        {
            floating.ScrollTo(ForgeCodeDiffView.CodeEditorFieldId, y);
            floating.Invalidate();
            return;
        }

        ScrollTo(ForgeCodeDiffView.CodeEditorFieldId, y);
    }

    private void ScrollToCodeLine(CodeTabState state, int line)
    {
        if (line < 0 || line >= state.Editor.BlockCount)
        {
            return;
        }

        var floating = FindFloatingPreviewAppForState(state);
        var editorBounds = floating is not null
            ? floating.BoundsOf(ForgeCodeDiffView.CodeEditorFieldId)
            : BoundsOf(ForgeCodeDiffView.CodeEditorFieldId);
        var scroll = floating is not null
            ? floating.ScrollOffsetOf(ForgeCodeDiffView.CodeEditorFieldId)
            : ScrollOffsetOf(ForgeCodeDiffView.CodeEditorFieldId);
        var gutter = ForgeCodeDiffView.MeasureCodeGutter(
            state.Editor.BlockCount,
            ForgeMetrics.FontSizeCode,
            state.ShowLineNumbers,
            _editorAutoFolding);
        var paragraphId = ForgeCodeDiffView.CodeRowKey(line) + 3;
        var paragraph = floating is not null
            ? floating.BoundsOf(paragraphId)
            : BoundsOf(paragraphId);
        var y = paragraph.Height > 0f && editorBounds.Height > 0f
            ? MathF.Max(0f, paragraph.Y - editorBounds.Y - ForgeCodeDiffView.CodeEditorPadTop + scroll.Y)
            : MeasureCodeLineTop(state, line, editorBounds, gutter);
        ScrollCodeEditorFieldTo(state, y);
    }

    private float MeasureCodeLineTop(CodeTabState state, int line, RectF editorBounds, ForgeCodeDiffView.ForgeCodeGutter gutter)
    {
        var scale = Context.TextScale > 0f ? Context.TextScale : 1f;
        var lineHeight = gutter.LineHeight * scale;
        var contentWidth = editorBounds.Width > 0f
            ? MathF.Max(1f, editorBounds.Width - ForgeCodeDiffView.CodeEditorPadLeft - ForgeCodeDiffView.CodeEditorPadRight - gutter.TextLeft)
            : state.EditorMetrics.LastContentWidth > 0f ? state.EditorMetrics.LastContentWidth : 640f;
        var effectiveSize = ForgeMetrics.FontSizeCode * scale;
        var lineHeightMultiple = gutter.LineHeight / ForgeMetrics.FontSizeCode;
        var metrics = state.EditorMetrics;
        metrics.Shaper = Context.Shaper;
        metrics.FallbackCellWidth = gutter.CellWidth;
        var runs = state.UseDisplayRuns ? state.DisplayRuns : state.SyntaxRuns;
        var hints = _editorShowInlayHints ? InlayHintsForCodeState(state) : null;
        var y = 0f;
        var text = state.Editor.Text;
        for (var block = 0; block < line; block++)
        {
            if (state.Editor.IsLineHidden(block))
            {
                continue;
            }

            var lineStart = state.Editor.BlockStart(block);
            var lineEnd = state.Editor.BlockEnd(block);
            var rowHeight = lineHeight;
            if (state.WordWrap || HasNonAscii(text.Slice(lineStart, lineEnd - lineStart)))
            {
                var measured = metrics.UpdateLine(
                    state.Editor,
                    runs,
                    hints,
                    block,
                    contentWidth,
                    effectiveSize,
                    lineHeightMultiple,
                    state.WordWrap,
                    _editorHyperlinks);
                if (measured.HasLayout)
                {
                    rowHeight = MathF.Max(rowHeight, measured.Layout.Height);
                }
            }

            y += rowHeight;
        }

        return y;
    }

    private static bool HasNonAscii(ReadOnlySpan<char> text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] > 0x7F)
            {
                return true;
            }
        }

        return false;
    }
}
