using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using EditorDocument = AvaloniaEdit.Document.TextDocument;
using Forge.Editor.Lsp;

namespace Forge.App.Editing;

/// <summary>
/// The editor's inline (in-column) adornment: one severity-coloured dot after the last character of every line that has
/// diagnostics. It is a <see cref="VisualLineElement"/> with visual length one and document length zero, so it never
/// changes the text, the caret offsets or the clipboard, only what is drawn.
/// <para>Lines are tracked through <see cref="TextAnchor"/> instances so edits above a diagnostic never shift its dot into
/// the middle of code before the next diagnostic publish arrives.</para>
/// </summary>
internal sealed class EditorDiagnosticAdornments : VisualLineElementGenerator, IDisposable
{
    /// <summary>Lines the adornment marks at most; a pathological diagnostic set must not stall the view.</summary>
    public const int MaxMarkedLines = 4_000;

    private const string Glyph = "●";

    private readonly TextEditor editor;
    private readonly EditorDocument document;
    private readonly List<(TextAnchor Anchor, int Severity)> anchors = [];
    private readonly Dictionary<int, int> lineSeverities = [];
    private readonly IBrush?[] cachedBrushes = new IBrush?[4];
    private Avalonia.Styling.ThemeVariant? brushVariant;
    private ITextSourceVersion? cachedVersion;
    private bool disposed;

    public EditorDiagnosticAdornments(TextEditor editor, EditorDocument document)
    {
        this.editor = editor;
        this.document = document;
    }

    /// <summary>Replaces the marked lines; the view redraws so a removed diagnostic loses its dot immediately.</summary>
    public void SetDiagnostics(IReadOnlyList<EditorLspDiagnostic> items)
    {
        if (disposed)
        {
            return;
        }

        anchors.Clear();
        lineSeverities.Clear();
        cachedVersion = null;

        foreach (var item in items)
        {
            if (item.Start < 0 || item.Start > document.TextLength || lineSeverities.Count >= MaxMarkedLines)
            {
                continue;
            }

            var start = document.GetLineByOffset(Math.Min(item.Start, document.TextLength)).LineNumber;
            var end = document.GetLineByOffset(Math.Min(Math.Max(item.End, item.Start), document.TextLength)).LineNumber;
            var severity = item.Severity switch
            {
                DiagnosticSeverity.Error => 1,
                DiagnosticSeverity.Warning => 2,
                DiagnosticSeverity.Information => 3,
                _ => 4,
            };
            for (var line = start; line <= end && line <= document.LineCount; line++)
            {
                if (lineSeverities.TryGetValue(line, out var existing))
                {
                    if (severity < existing)
                    {
                        lineSeverities[line] = severity;
                    }
                }
                else
                {
                    if (lineSeverities.Count >= MaxMarkedLines)
                    {
                        break;
                    }

                    lineSeverities[line] = severity;
                }
            }
        }

        foreach (var (lineNumber, severity) in lineSeverities)
        {
            var docLine = document.GetLineByNumber(lineNumber);
            var anchor = document.CreateAnchor(docLine.EndOffset);
            anchor.MovementType = AnchorMovementType.BeforeInsertion;
            anchor.SurviveDeletion = false;
            anchors.Add((anchor, severity));
        }

        cachedVersion = document.Version;
        editor.TextArea.TextView.Redraw();
    }

    /// <summary>Whether the line at <paramref name="offset"/> (its end included) carries a marked dot.</summary>
    public bool LineHasDiagnostics(int offset)
    {
        if (disposed || anchors.Count == 0 || offset < 0 || offset > document.TextLength)
        {
            return false;
        }

        EnsureCurrentLines();
        var line = document.GetLineByOffset(offset).LineNumber;
        return lineSeverities.ContainsKey(line);
    }

    public override int GetFirstInterestedOffset(int startOffset)
    {
        if (disposed || anchors.Count == 0 || startOffset < 0 || startOffset > document.TextLength)
        {
            return -1;
        }

        EnsureCurrentLines();
        var line = document.GetLineByOffset(Math.Min(startOffset, document.TextLength));
        return startOffset <= line.EndOffset && lineSeverities.ContainsKey(line.LineNumber) ? line.EndOffset : -1;
    }

    public override VisualLineElement? ConstructElement(int offset)
    {
        if (disposed || anchors.Count == 0 || offset < 0 || offset > document.TextLength)
        {
            return null;
        }

        EnsureCurrentLines();
        var line = document.GetLineByOffset(Math.Min(offset, document.TextLength));
        if (offset != line.EndOffset || !lineSeverities.TryGetValue(line.LineNumber, out var severity))
        {
            return null;
        }

        return new BadgeElement(SeverityBrush(severity));
    }

    private IBrush SeverityBrush(int severity)
    {
        var variant = editor.ActualThemeVariant;
        if (!Equals(brushVariant, variant))
        {
            brushVariant = variant;
            Array.Clear(cachedBrushes);
        }

        var slot = Math.Clamp(severity - 1, 0, cachedBrushes.Length - 1);
        return cachedBrushes[slot] ??= EditorOptionsApplier.SeverityBrush(editor, severity);
    }

    public void Dispose()
    {
        disposed = true;
        anchors.Clear();
        lineSeverities.Clear();
        cachedVersion = null;
    }

    private void EnsureCurrentLines()
    {
        if (cachedVersion is not null && document.Version.CompareAge(cachedVersion) == 0)
        {
            return;
        }

        lineSeverities.Clear();
        foreach (var (anchor, severity) in anchors)
        {
            if (anchor.IsDeleted)
            {
                continue;
            }

            var line = anchor.Line;
            if (line < 1 || line > document.LineCount)
            {
                continue;
            }

            if (!lineSeverities.TryGetValue(line, out var existing) || severity < existing)
            {
                lineSeverities[line] = severity;
            }
        }

        cachedVersion = document.Version;
    }

    /// <summary>A single fixed glyph drawn in the severity colour; it occupies one visual column and no document text.</summary>
    private sealed class BadgeElement(IBrush brush) : VisualLineElement(1, 0)
    {
        public override TextRun CreateTextRun(int startVisualColumn, ITextRunConstructionContext context)
        {
            TextRunProperties?.SetForegroundBrush(brush);
            return new TextCharacters(Glyph.AsMemory(), TextRunProperties!);
        }
    }
}
