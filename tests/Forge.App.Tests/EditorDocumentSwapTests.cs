using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Forge.App.Changes;
using Forge.App.Review;
using Forge.App.ViewModels;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// AvaloniaEdit 12.0.0 的 SelectionMouseHandler 在 ScrollOffsetChanged 里续算选区（_mode 为命中/拖选态时），而
/// TextView.OnDocumentChanged 先 ClearScrollData（把偏移归零、同步触发该事件）再 ClearVisualLines。文档在拖选中被替换
/// 会在这个中间态里重入：真实 diff 文档下反复滚动递归直至栈溢出（2026-12-26 02:13 的崩溃），headless 下是布局 NullReference。
/// 鼠标捕获异常丢失（无配对 PointerReleased）后 _mode 一直停在 Normal，之后的滚动也会把插入符拖回旧鼠标点。
/// </summary>
[Collection("forge-app-ui")]
public sealed class EditorDocumentSwapTests
{
    [Fact]
    public Task Rebuilding_the_diff_while_dragging_replaces_the_document_without_crashing() => SharedUi.RunAsync(() =>
    {
        var (window, diff) = MountDiff(new DiffFileStub(LargeDiff("first")));
        try
        {
            var editor = diff.ReviewEditor;
            var viewer = ViewerOf(editor);
            viewer.Offset = new Vector(0, 300);
            SharedUi.Settle(window);

            var point = TextPoint(window, editor);
            DragSelect(window, point, point + new Vector(0, 40));
            Assert.False(editor.TextArea.Selection.IsEmpty, "the drag did not arm AvaloniaEdit's mouse selection handler");

            // The files refresh lands while the pointer is still down: DiffEditorView.Rebuild swaps the editor's document.
            diff.Files = [new DiffFileStub(LargeDiff("second"))];
            SharedUi.Settle(window);
            Assert.Contains("second 1", editor.Text, StringComparison.Ordinal);

            window.MouseUp(point + new Vector(0, 40), MouseButton.Left);
            SharedUi.Settle(window);

            // The aborted drag must not leave the editor unable to select.
            var again = TextPoint(window, editor);
            DragSelect(window, again, again + new Vector(0, 40));
            Assert.False(editor.TextArea.Selection.IsEmpty, "the editor no longer selects after the document swap");
            window.MouseUp(again + new Vector(0, 40), MouseButton.Left);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task Losing_pointer_capture_without_release_stops_scrolling_from_moving_the_caret() => SharedUi.RunAsync(() =>
    {
        var (window, diff) = MountDiff(new DiffFileStub(LargeDiff("alpha")));
        try
        {
            var editor = diff.ReviewEditor;
            var viewer = ViewerOf(editor);
            viewer.Offset = new Vector(0, 300);
            SharedUi.Settle(window);

            IPointer? pointer = null;
            window.AddHandler(
                InputElement.PointerPressedEvent,
                (_, e) => pointer = e.Pointer,
                RoutingStrategies.Tunnel,
                handledEventsToo: true);

            var point = TextPoint(window, editor);
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Left);
            var caret = editor.TextArea.Caret.Offset;
            Assert.NotNull(pointer);

            // Capture is lost with no PointerReleased ever reaching the text area, as when focus is taken away mid-drag.
            pointer.Capture(null);

            viewer.Offset = new Vector(0, 500);
            SharedUi.Settle(window);
            Assert.Equal(caret, editor.TextArea.Caret.Offset);
            window.MouseUp(point, MouseButton.Left);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    private static (Window Window, DiffEditorView Diff) MountDiff(IDiffFileItem file)
    {
        var diff = new DiffEditorView { Files = [file] };
        var window = new Window { Width = 900, Height = 500, Content = diff };
        window.Show();
        SharedUi.Settle(window);
        return (window, diff);
    }

    private static ScrollViewer ViewerOf(TextEditor editor) =>
        editor.GetVisualDescendants().OfType<ScrollViewer>().First();

    private static Point TextPoint(Window window, TextEditor editor)
    {
        var point = editor.TextArea.TextView.TranslatePoint(new Point(60, 60), window);
        Assert.NotNull(point);
        return point.Value;
    }

    private static void DragSelect(Window window, Point from, Point to)
    {
        window.MouseMove(from);
        window.MouseDown(from, MouseButton.Left);
        window.MouseMove(to, RawInputModifiers.LeftMouseButton);
    }

    private static FileDiff LargeDiff(string marker)
    {
        var lines = new List<DiffLine>();
        for (var line = 1; line <= 160; line++)
        {
            lines.Add(new DiffLine(DiffLineKind.Added, 0, line, $"{marker} {line}"));
        }

        return new FileDiff(
            "src/Demo.cs",
            "src/Demo.cs",
            FileDiffStatus.Modified,
            IsBinary: false,
            [new DiffHunk(0, 0, 1, lines.Count, lines)]);
    }

    private sealed class DiffFileStub(FileDiff diff) : IDiffFileItem
    {
        private static readonly ICommand NoOp = new RelayCommand(static () => { });

        public event PropertyChangedEventHandler? PropertyChanged
        {
            add { }
            remove { }
        }

        public FileDiff Diff { get; } = diff;
        public string Path => Diff.Path;
        public string Badge => "M";
        public int Added => Diff.AddedLineCount;
        public int Removed => Diff.RemovedLineCount;
        public IReadOnlyList<IDiffBlockItem> Blocks { get; } = [];
        public int KeptCount => 0;
        public string KeptSummary => string.Empty;
        public bool IsViewed { get; set; }
        public bool IsCollapsed { get; set; }
        public bool IsMarkdown => false;
        public bool IsMarkdownPreview { get; set; }
        public bool IsImage => false;
        public Task<ImageDiffSides> ReadImageSidesAsync(CancellationToken ct = default) => Task.FromResult(ImageDiffSides.None);
        public bool HasFullContext => true;
        public bool CanLoadContext => false;
        public Task<bool> LoadFullContextAsync() => Task.FromResult(false);
        public bool CanRevert => false;
        public ICommand RevertFileCommand => NoOp;
        public ICommand OpenInEditorCommand => NoOp;
        public ICommand CopyPathCommand => NoOp;
        public ICommand ToggleCollapsedCommand => NoOp;
    }
}
