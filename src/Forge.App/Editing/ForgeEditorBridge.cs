using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Folding;
using AvaloniaEdit.Indentation;
using AvaloniaEdit.Indentation.CSharp;
using AvaloniaEdit.TextMate;
using Forge.App.Changes;
using Forge.App.Localization;
using Forge.App.ViewModels;
using TextMateSharp.Grammars;
using TextMateSharp.Model;
using EditorDocument = AvaloniaEdit.Document.TextDocument;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Editing;

internal sealed class ForgeEditorBridge : IDisposable
{
    /// <summary>Characters past which the lexical highlighter stays off; the semantic overlay uses the same ceiling.</summary>
    internal const int HighlightLimit = 1 << 20;

    private readonly TextEditor editor;
    private readonly FileDocumentViewModel model;
    private readonly EditorDocument document;
    private readonly EditorSettings settings;
    private readonly EditorFoldingController folding;
    private readonly EditorDiagnosticAdornments adornments;
    private readonly EditorWhitespaceAdornments whitespace;
    private readonly EditorLinkRouter links;
    private DiffSyntaxColorizer.ThemeContext? themeContext;
    private TextEditorModel? editorModel;
    private TMModel? tmModel;
    private TextMateColoringTransformer? transformer;
    private bool ownsTransformer;
    private string? grammarScope;
    private bool noticeShown;
    private bool recheckPosted;
    private bool installPosted;
    private bool disposed;

    public ForgeEditorBridge(TextEditor editor, FileDocumentViewModel model, ForgeEditorMirror mirror, string path, EditorSettings settings, bool deferFolding = false)
    {
        this.editor = editor;
        this.model = model;
        this.settings = settings;
        document = mirror.Document;
        EditorDocumentSwap.Assign(editor, document);
        EditorOptionsApplier.ApplyOptions(editor, settings);
        EditorOptionsApplier.ApplyColors(editor);
        editor.TextArea.IndentationStrategy = FoldingSyntaxTable.IsCSharp(path)
            ? new CSharpIndentationStrategy(editor.Options)
            : new DefaultIndentationStrategy();

        var shape = FoldingSyntaxTable.ForPath(path);
        folding = new EditorFoldingController(
            editor,
            document,
            () => mirror.Snapshot,
            shape.Syntax,
            shape.Xml,
            model.RequestFoldingRangesAsync,
            model.ReportFoldingNotice);
        if (settings.AutoFolding)
        {
            folding.Enable(deferCompute: deferFolding);
        }

        // The diagnostic dots go after the folding placeholder generator the manager inserts at index 0.
        adornments = new EditorDiagnosticAdornments(editor, document);
        editor.TextArea.TextView.ElementGenerators.Add(adornments);

        // AvaloniaEdit 12 leaves its tab and end-of-line generators unwired, so Forge draws those two glyphs itself.
        whitespace = new EditorWhitespaceAdornments(editor, document);
        whitespace.Configure(settings.ShowTabs, settings.ShowEndOfLine);
        editor.TextArea.TextView.ElementGenerators.Add(whitespace);
        links = new EditorLinkRouter(editor, model.ReportEditorActionNotice);

        settings.PropertyChanged += OnSettingsChanged;
        InstallHighlighting(path);
        document.TextChanged += OnDocumentTextChanged;
    }

    /// <summary>
    /// Raised after a TextMate installation was created — after its own line transformer was appended: a transformer that has
    /// to paint over the lexical colours re-appends itself here.
    /// </summary>
    public event EventHandler? HighlightingInstalled;

    /// <summary>The inline diagnostic dots of this document; the view feeds the latest diagnostic set in.</summary>
    public EditorDiagnosticAdornments Diagnostics => adornments;

    /// <summary>The end-of-line and tab glyphs of this document, drawn by Forge because 12.0.0 does not wire them.</summary>
    public EditorWhitespaceAdornments Whitespace => whitespace;

    /// <summary>Folding for this document; the view model drives the menu commands through it.</summary>
    public EditorFoldingController Folding => folding;

    public void ApplyTheme()
    {
        if (disposed)
        {
            return;
        }

        // The theme variant reaches Forge's own brushes whether or not a TextMate installation exists (plain text files
        // have none), so the colours and the glyph brushes are refreshed first.
        EditorOptionsApplier.ApplyColors(editor);
        whitespace.Configure(settings.ShowTabs, settings.ShowEndOfLine);
        if (transformer is null || grammarScope is null)
        {
            // The install has not run yet: it reads the theme when it does, so there is nothing to swap here.
            ScheduleInstall();
            return;
        }

        try
        {
            var context = DiffSyntaxColorizer.SharedContext(CurrentThemeName());
            if (context is null || ReferenceEquals(context, themeContext))
            {
                return;
            }

            themeContext = context;
            transformer.SetTheme(context.Theme);
            transformer.SetGrammar(context.GrammarFor(grammarScope));
            tmModel?.InvalidateLine(0);
            editorModel?.InvalidateViewPortLines();
            editor.TextArea.TextView.Redraw();
            RestoreForgeBrushes();
        }
        catch (Exception exception) when (IsAssetFailure(exception))
        {
            ReportHighlightFailure(exception);
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        settings.PropertyChanged -= OnSettingsChanged;
        document.TextChanged -= OnDocumentTextChanged;
        links.Dispose();
        editor.TextArea.TextView.ElementGenerators.Remove(whitespace);
        whitespace.Dispose();
        editor.TextArea.TextView.ElementGenerators.Remove(adornments);
        adornments.Dispose();
        folding.Dispose();
        DisposeInstallation();
        EditorDocumentSwap.Assign(editor, new EditorDocument());
    }

    private void OnSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (disposed)
        {
            return;
        }

        EditorOptionsApplier.ApplyOptions(editor, settings);
        if (e.PropertyName is null or nameof(EditorSettings.ShowTabs) or nameof(EditorSettings.ShowEndOfLine))
        {
            whitespace.Configure(settings.ShowTabs, settings.ShowEndOfLine);
        }

        if (e.PropertyName is nameof(EditorSettings.AutoFolding))
        {
            if (settings.AutoFolding)
            {
                folding.Enable();
            }
            else
            {
                folding.Disable();
            }
        }
        else if (e.PropertyName is nameof(EditorSettings.ShowLineNumbers) or nameof(EditorSettings.IndentationSize) or nameof(EditorSettings.TabsToSpaces))
        {
            // The indentation strategy caches the options it was built with.
            RebindIndentation();
        }

        editor.TextArea.TextView.Redraw();
    }

    private void RebindIndentation()
    {
        if (editor.TextArea.IndentationStrategy is CSharpIndentationStrategy)
        {
            editor.TextArea.IndentationStrategy = new CSharpIndentationStrategy(editor.Options);
        }
    }

    private ThemeName CurrentThemeName() =>
        EditorOptionsApplier.IsDarkTheme(editor, settings) ? ThemeName.DarkPlus : ThemeName.LightPlus;

    private void InstallHighlighting(string path)
    {
        var extension = Path.GetExtension(path);
        if (extension.Length == 0)
        {
            return;
        }

        try
        {
            grammarScope = DiffSyntaxColorizer.SharedContext(CurrentThemeName())?.Options.GetScopeByExtension(extension);
            if (grammarScope is not null)
            {
                ScheduleInstall();
            }
        }
        catch (Exception exception) when (IsAssetFailure(exception))
        {
            DisposeInstallation();
            grammarScope = null;
            ReportHighlightFailure(exception);
        }
    }

    /// <summary>
    /// Installs the highlighter after the frame that showed the text, wiring <see cref="TextMateColoringTransformer"/> directly
    /// to the process-wide shared <see cref="DiffSyntaxColorizer.ThemeContext"/> instead of calling
    /// <c>InstallTextMate</c> (which allocates a private TextMate registry and duplicate compiled grammars per editor tab).
    /// </summary>
    private void ScheduleInstall()
    {
        if (installPosted || disposed)
        {
            return;
        }

        installPosted = true;
        Dispatcher.UIThread.Post(InstallOnIdle, DispatcherPriority.Background);
    }

    private void InstallOnIdle()
    {
        installPosted = false;
        Reevaluate();
    }

    private void Reevaluate()
    {
        if (disposed || grammarScope is null)
        {
            return;
        }
        if (document.TextLength > HighlightLimit)
        {
            DisposeInstallation();
            if (!noticeShown)
            {
                noticeShown = true;
                model.ReportEditorNotice(InspectorStrings.FilesEditorHighlightLargeText());
            }
            return;
        }
        if (noticeShown)
        {
            noticeShown = false;
            if (model.EditorNotice == InspectorStrings.FilesEditorHighlightLargeText().Resolve())
            {
                model.ReportEditorNotice(default);
            }
        }
        if (transformer is not null)
        {
            return;
        }
        try
        {
            var context = DiffSyntaxColorizer.SharedContext(CurrentThemeName());
            if (context is null)
            {
                return;
            }

            var grammar = context.GrammarFor(grammarScope);
            if (grammar is null)
            {
                return;
            }

            themeContext = context;
            var existing = editor.TextArea.TextView.LineTransformers.OfType<TextMateColoringTransformer>().FirstOrDefault();
            if (existing is null)
            {
                transformer = new TextMateColoringTransformer(editor.TextArea.TextView, OnTextMateError);
                editor.TextArea.TextView.LineTransformers.Add(transformer);
                ownsTransformer = true;
            }
            else
            {
                transformer = existing;
                ownsTransformer = false;
            }

            transformer.SetTheme(context.Theme);
            AttachDocumentModel(grammar);
            editor.DocumentChanged += OnEditorDocumentChanged;
            editor.TextArea.TextView.Redraw();
            RestoreForgeBrushes();

            // The TextMate transformer was appended, which would paint over the semantic overlay of a view that attached
            // before it. A listener puts itself back at the end of the list.
            HighlightingInstalled?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception exception) when (IsAssetFailure(exception))
        {
            DisposeInstallation();
            grammarScope = null;
            ReportHighlightFailure(exception);
        }
    }

    private void AttachDocumentModel(IGrammar? grammar)
    {
        DisposeDocumentModel();
        if (transformer is null)
        {
            return;
        }

        editorModel = new TextEditorModel(editor.TextArea.TextView, editor.Document, OnTextMateError);
        tmModel = new TMModel(editorModel);
        transformer.SetModel(editor.Document, tmModel);
        tmModel.AddModelTokensChangedListener(transformer);
        transformer.SetGrammar(grammar);
    }

    private void OnEditorDocumentChanged(object? sender, EventArgs e)
    {
        if (disposed || transformer is null || themeContext is null || grammarScope is null)
        {
            return;
        }

        try
        {
            AttachDocumentModel(themeContext.GrammarFor(grammarScope));
        }
        catch (Exception exception) when (IsAssetFailure(exception))
        {
            OnTextMateError(exception);
        }
    }

    private void OnDocumentTextChanged(object? sender, EventArgs e)
    {
        if (disposed || grammarScope is null || recheckPosted)
        {
            return;
        }
        if ((document.TextLength > HighlightLimit) != (transformer is null))
        {
            recheckPosted = true;
            Dispatcher.UIThread.Post(RecheckHighlighting, DispatcherPriority.Background);
        }
    }

    private void RecheckHighlighting()
    {
        recheckPosted = false;
        Reevaluate();
    }

    private void DisposeDocumentModel()
    {
        if (editorModel is not null)
        {
            editorModel.Dispose();
            editorModel = null;
        }

        if (tmModel is not null)
        {
            if (transformer is not null)
            {
                tmModel.RemoveModelTokensChangedListener(transformer);
            }

            tmModel.Dispose();
            tmModel = null;
        }
    }

    private void DisposeInstallation()
    {
        editor.DocumentChanged -= OnEditorDocumentChanged;
        DisposeDocumentModel();
        if (transformer is not null)
        {
            if (ownsTransformer)
            {
                editor.TextArea.TextView.LineTransformers.Remove(transformer);
                transformer.Dispose();
            }
            else
            {
                transformer.SetModel(null, null);
            }

            transformer = null;
            ownsTransformer = false;
        }

        themeContext = null;
    }

    private static bool IsAssetFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or InvalidOperationException
            or KeyNotFoundException or NotSupportedException or FormatException
            or System.Text.Json.JsonException;

    // TextMate theme colors overwrite the editor's local brushes; keep Forge's own surface palette.
    private void RestoreForgeBrushes()
    {
        if (disposed)
        {
            return;
        }

        EditorOptionsApplier.ApplyColors(editor);
        EditorOptionsApplier.ApplyOptions(editor, settings);
    }

    private void OnTextMateError(Exception exception)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ReportHighlightFailure(exception);
        }
        else
        {
            Dispatcher.UIThread.Post(() => ReportHighlightFailure(exception));
        }
    }

    private void ReportHighlightFailure(Exception exception)
    {
        AppLogs.Editor.ZLogError(exception, $"highlighting failed");
        if (!disposed)
        {
            model.ReportEditorNotice(InspectorStrings.FilesEditorHighlightFailedText(LocText.Literal(exception.Message)));
        }
    }

}
