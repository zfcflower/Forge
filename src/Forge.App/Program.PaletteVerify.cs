using System.Text;
using CushtyUI;
using CushtyUI.Hosting;
using CushtyUI.Platform;
using CushtyUI.Text.FreeType;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Localization;
using Forge.App.UI.Controls;
using Forge.App.UI.Prototype;

namespace Forge.App;

internal static partial class Program
{
    private static async Task<int> RunHeadlessPaletteVerification(string? reportPath)
    {
        var sb = new StringBuilder();
        var exitCode = 0;
        var tempRoot = Path.Combine(Path.GetTempPath(), "forge_palette_verify_" + Guid.NewGuid().ToString("N")[..8]);
        var dataDir = Path.Combine(tempRoot, "data");
        var workspaceDir = Path.Combine(tempRoot, "workspace");
        var generalDir = Path.Combine(tempRoot, "general");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(generalDir);
        var previousGeneralWorkspace = Environment.GetEnvironmentVariable("FORGE_GENERAL_WORKSPACE");
        Environment.SetEnvironmentVariable("FORGE_GENERAL_WORKSPACE", generalDir);

        void CheckState(HeadlessHost host, string label)
        {
            var issues = host.Check();
            sb.AppendLine($"[{label}] problems={issues.Count}");
            foreach (var issue in issues)
            {
                sb.AppendLine($"  - {issue}");
                exitCode = 1;
            }
        }

        void Expect(bool condition, string failure)
        {
            if (!condition)
            {
                sb.AppendLine("  - " + failure);
                exitCode = 1;
            }
        }

        try
        {
            var fixturePaths = ForgeAppPaths.Create(dataDir, workspaceDir);
            string sessionWorkspace;
            string searchSessionWorkspace;
            string searchSessionId;
            await using (var fixtureBackend = new ForgeBackendService(fixturePaths))
            {
                var session = await fixtureBackend.CreateGeneralSessionAsync("Verify Palette").ConfigureAwait(false);
                sessionWorkspace = session.WorkspacePath;
                var searchSession = await fixtureBackend.CreateGeneralSessionAsync("Palette Search Session").ConfigureAwait(false);
                searchSessionWorkspace = searchSession.WorkspacePath;
                searchSessionId = searchSession.Id;
                await fixtureBackend.AppendMessageAsync(
                    searchSession.Id,
                    ChatMessage.User("palettefulltexttoken in the session body")).ConfigureAwait(false);
            }

            const string longFile = "palette-verify-a-very-long-file-name-that-must-not-squeeze-the-preview-open-button.md";
            const string codeFile = "palette_code_long_line.cs";
            const string binaryFile = "palette_binary_data.dat";
            const string contentFile = "palette_content_target.cs";
            var codeText = "public static class PaletteLongLine { public static string Value = \"" + new string('x', 360) + "\"; }\n";
            var contentText =
                "public static class PaletteContentTarget\n" +
                "{\n" +
                "    public const string First = \"palettetargettoken\";\n" +
                "    public const int A = 1;\n" +
                "    public const int B = 2;\n" +
                "    public const int C = 3;\n" +
                "    public const int D = 4;\n" +
                "    public const string Second = \"palettetargettoken\";\n" +
                "}\n";
            foreach (var root in new[] { sessionWorkspace, searchSessionWorkspace, workspaceDir })
            {
                Directory.CreateDirectory(root);
                File.WriteAllText(Path.Combine(root, longFile), "line 1\nline 2\n");
                File.WriteAllText(Path.Combine(root, codeFile), codeText);
                File.WriteAllBytes(Path.Combine(root, binaryFile), [0x00, 0x01, 0x02, 0xFF]);
                File.WriteAllText(Path.Combine(root, contentFile), contentText);
            }

            using var app = new ForgeWorkbenchPrototypeApp(dataDir, workspaceDir);
            using var fonts = FontLibrary.CreateDefault();
            using var host = new HeadlessHost(app, new HeadlessOptions
            {
                Title = "Forge Palette Verify",
                Width = 1440,
                Height = 900,
                MinWidth = 900,
                MinHeight = 560,
                Frame = WindowFrame.Custom,
                Language = "zh-CN",
                Fonts = fonts,
            });

            async Task<bool> WaitUntil(Func<bool> condition, double timeoutSeconds = 5)
            {
                var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
                while (!condition() && DateTime.UtcNow < deadline)
                {
                    host.Advance(0.016);
                    host.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                host.Settle();
                return condition();
            }

            async Task OpenPaletteAsync()
            {
                if (!app.IsCommandPaletteOpenForTest)
                {
                    host.Click("命令面板", Role.Button);
                }

                await WaitUntil(() => app.IsCommandPaletteOpenForTest && app.PaletteResultCountForTest > 0).ConfigureAwait(true);
            }

            async Task SelectSourceAsync(string label)
            {
                host.Click(label, Role.Tab);
                host.Settle();
            }

            async Task TypeQueryAsync(string query)
            {
                host.Focus("搜索命令、文件或会话", Role.TextField);
                host.Key(Keys.A, KeyModifiers.Ctrl);
                host.Type(query);
                host.Settle();
            }

            RectF PaletteDialogBounds() =>
                host.Find(Loc.Instance["keymap.action.window.openCommandPalette"], Role.Dialog).Bounds;

            RectF[] ResizeEdges(string label, bool horizontal)
            {
                var nodes = host.FindAll(label, Role.Separator);
                var result = new RectF[nodes.Count];
                for (var i = 0; i < nodes.Count; i++)
                {
                    result[i] = nodes[i].Bounds;
                }

                Array.Sort(result, (a, b) => horizontal ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
                return result;
            }

            var backendDeadline = DateTime.UtcNow.AddSeconds(5);
            while ((!app.IsBackendLoadedForTest || app.HasPendingBackgroundLoadsForTest) && DateTime.UtcNow < backendDeadline)
            {
                host.Advance(0.016);
                host.Pump();
                await Task.Delay(10).ConfigureAwait(false);
            }

            host.Settle();
            app.ApplyLanguageForTest("zh-Hans");
            host.Settle();

            await OpenPaletteAsync().ConfigureAwait(true);
            CheckState(host, "Palette Preview Open");

            var dialogBefore = PaletteDialogBounds();
            var leftBefore = app.BoundsOf("palette_results_list");
            var previewBefore = app.BoundsOf("palette_preview_text");
            sb.AppendLine(
                $"[PaletteLayout] Dialog={dialogBefore.Width:F1}x{dialogBefore.Height:F1}, LeftW={leftBefore.Width:F1}, PreviewW={previewBefore.Width:F1}");
            Expect(Math.Abs(dialogBefore.Width - 920f) <= 1f && Math.Abs(dialogBefore.Height - 584f) <= 1f,
                $"Expected the palette to open at 920x584 [dialog={dialogBefore}]");
            Expect(Math.Abs(leftBefore.Width - previewBefore.Width) <= 1f,
                $"Expected the results and preview panes to split the palette evenly [left={leftBefore.Width:F1}, preview={previewBefore.Width:F1}]");

            var openButtons = host.FindAll("打开", Role.Button);
            var openButton = openButtons.Count == 1 ? openButtons[0].Bounds : default;
            sb.AppendLine(
                $"[PalettePreviewButton] Count={openButtons.Count}, W={openButton.Width:F1}, Right={openButton.Right:F1}, PreviewRight={previewBefore.Right:F1}");
            Expect(openButtons.Count == 1, "Expected the palette preview open button to be present");
            Expect(openButton.Width >= 40f,
                $"Expected the palette preview open button to keep room for its label [width={openButton.Width:F1}]");
            Expect(Math.Abs(openButton.Right - (dialogBefore.Right - 9f)) <= 1f,
                $"Expected the palette preview open button to stay inside the preview header [buttonRight={openButton.Right:F1}, expectedRight={dialogBefore.Right - 9f:F1}]");

            // Drag all four edges: the opposite edge stays fixed and the panes keep their split ratio.
            var widthEdges = ResizeEdges(Loc.Instance["layout.resizeWidth"], horizontal: true);
            var rightEdge = widthEdges.Length == 2 ? widthEdges[1] : default;
            Expect(widthEdges.Length == 2 && Math.Abs(rightEdge.Width - 6f) <= 0.1f && rightEdge.Height > 300f,
                $"Expected a 6px right resize edge [count={widthEdges.Length}, bounds={rightEdge}]");
            host.DragTo(rightEdge.X + 3f, rightEdge.Y + (rightEdge.Height * 0.5f), rightEdge.X + 103f, rightEdge.Y + (rightEdge.Height * 0.5f));
            host.Settle();
            var afterRight = PaletteDialogBounds();
            Expect(Math.Abs(afterRight.Width - (dialogBefore.Width + 100f)) <= 2f &&
                Math.Abs(afterRight.X - dialogBefore.X) <= 1f &&
                Math.Abs(afterRight.Height - dialogBefore.Height) <= 1f,
                $"Expected dragging the right edge 100px right to widen the palette while keeping its left edge [before={dialogBefore}, after={afterRight}]");

            var widthEdgesAfterRight = ResizeEdges(Loc.Instance["layout.resizeWidth"], horizontal: true);
            var leftEdge = widthEdgesAfterRight.Length == 2 ? widthEdgesAfterRight[0] : default;
            host.DragTo(leftEdge.X + 3f, leftEdge.Y + (leftEdge.Height * 0.5f), leftEdge.X - 57f, leftEdge.Y + (leftEdge.Height * 0.5f));
            host.Settle();
            var afterLeft = PaletteDialogBounds();
            Expect(Math.Abs(afterLeft.Width - (afterRight.Width + 60f)) <= 2f &&
                Math.Abs(afterLeft.Right - afterRight.Right) <= 1f,
                $"Expected dragging the left edge 60px left to widen the palette while keeping its right edge [before={afterRight}, after={afterLeft}]");

            var heightEdges = ResizeEdges(Loc.Instance["layout.resizeHeight"], horizontal: false);
            var bottomEdge = heightEdges.Length == 2 ? heightEdges[1] : default;
            Expect(heightEdges.Length == 2 && Math.Abs(bottomEdge.Height - 6f) <= 0.1f && bottomEdge.Width > 300f,
                $"Expected a 6px bottom resize edge [count={heightEdges.Length}, bounds={bottomEdge}]");
            host.DragTo(bottomEdge.X + (bottomEdge.Width * 0.5f), bottomEdge.Y + 3f, bottomEdge.X + (bottomEdge.Width * 0.5f), bottomEdge.Y + 83f);
            host.Settle();
            var afterBottom = PaletteDialogBounds();
            Expect(Math.Abs(afterBottom.Height - (afterLeft.Height + 80f)) <= 2f &&
                Math.Abs(afterBottom.Y - afterLeft.Y) <= 1f,
                $"Expected dragging the bottom edge 80px down to grow the palette while keeping its top edge [before={afterLeft}, after={afterBottom}]");

            var heightEdgesAfterBottom = ResizeEdges(Loc.Instance["layout.resizeHeight"], horizontal: false);
            var topEdge = heightEdgesAfterBottom.Length == 2 ? heightEdgesAfterBottom[0] : default;
            host.DragTo(topEdge.X + (topEdge.Width * 0.5f), topEdge.Y + 3f, topEdge.X + (topEdge.Width * 0.5f), topEdge.Y - 37f);
            host.Settle();
            var afterTop = PaletteDialogBounds();
            Expect(Math.Abs(afterTop.Height - (afterBottom.Height + 40f)) <= 2f &&
                Math.Abs(afterTop.Bottom - afterBottom.Bottom) <= 1f,
                $"Expected dragging the top edge 40px up to grow the palette while keeping its bottom edge [before={afterBottom}, after={afterTop}]");

            var leftResized = app.BoundsOf("palette_results_list");
            var previewResized = app.BoundsOf("palette_preview_text");
            sb.AppendLine(
                $"[PaletteResize] Dialog={afterTop.Width:F1}x{afterTop.Height:F1}, LeftW={leftResized.Width:F1}, PreviewW={previewResized.Width:F1}");
            Expect(Math.Abs(leftResized.Width - previewResized.Width) <= 1f,
                $"Expected the panes to stay evenly split after resizing [left={leftResized.Width:F1}, preview={previewResized.Width:F1}]");

            // Long preview title must not squeeze the action button.
            await TypeQueryAsync("palette-verify-a-very-long-file-name").ConfigureAwait(true);
            await WaitUntil(() => app.PaletteResultCountForTest == 1).ConfigureAwait(true);
            var longTitleButton = host.Find("打开", Role.Button).Bounds;
            var longTitleDialog = PaletteDialogBounds();
            Expect(longTitleButton.Width >= 40f &&
                Math.Abs(longTitleButton.Right - (longTitleDialog.Right - 9f)) <= 1f,
                $"Expected the open button to keep its label beside a long preview title [width={longTitleButton.Width:F1}, right={longTitleButton.Right:F1}, expectedRight={longTitleDialog.Right - 9f:F1}]");
            CheckState(host, "Palette Long Preview Title");

            // Code preview: syntax language plus horizontal scrolling for long lines.
            await TypeQueryAsync("palette_code_long_line").ConfigureAwait(true);
            await WaitUntil(() => app.PaletteResultCountForTest == 1 &&
                app.PalettePreviewTextForTest.Contains("PaletteLongLine", StringComparison.Ordinal)).ConfigureAwait(true);
            var previewCode = app.BoundsOf("palette_preview_text");
            var scrollRange = app.PalettePreviewScrollRangeForTest;
            var codeLanguage = app.PalettePreviewLanguageForTest;
            Expect(codeLanguage == ForgeCodeLanguage.CSharp,
                $"Expected the C# file preview to render as highlighted code [language={codeLanguage}]");
            Expect(scrollRange.X > 10f,
                $"Expected a horizontally overflowing code preview to have a horizontal scroll range [rangeX={scrollRange.X:F1}]");
            host.Wheel(previewCode.X + (previewCode.Width * 0.5f), previewCode.Y + (previewCode.Height * 0.5f), 120f, 0f);
            host.Settle();
            var scrollAfterWheel = app.PalettePreviewScrollForTest;
            sb.AppendLine(
                $"[PaletteCodePreview] Language={codeLanguage}, RangeX={scrollRange.X:F1}, ScrollX={scrollAfterWheel.X:F1}");
            Expect(scrollAfterWheel.X > 0f,
                $"Expected the code preview to scroll horizontally [scrollX={scrollAfterWheel.X:F1}]");

            // Binary preview shows the unsupported message instead of raw bytes.
            await TypeQueryAsync("palette_binary_data").ConfigureAwait(true);
            await WaitUntil(() => app.PaletteResultCountForTest == 1 &&
                string.Equals(app.PalettePreviewTextForTest, Loc.Instance["palette.preview.binary"], StringComparison.Ordinal)).ConfigureAwait(true);
            var binaryPreview = app.PalettePreviewTextForTest;
            sb.AppendLine($"[PaletteBinaryPreview] Text='{binaryPreview}'");
            Expect(string.Equals(binaryPreview, Loc.Instance["palette.preview.binary"], StringComparison.Ordinal),
                $"Expected a binary file preview to show the unsupported message [text='{binaryPreview}']");

            // Commands tab has no preview pane or splitter.
            await SelectSourceAsync(Loc.Instance["extensions.tool.mcpCommand"]).ConfigureAwait(true);
            await WaitUntil(() => app.PaletteResultCountForTest > 0).ConfigureAwait(true);
            var commandSplitters = host.FindAll(Loc.Instance["workbench.preview"], Role.Separator).Count;
            var commandOpenButtons = host.FindAll("打开", Role.Button).Count;
            var commandList = app.BoundsOf("palette_results_list");
            var commandDialog = PaletteDialogBounds();
            sb.AppendLine(
                $"[PaletteCommandsNoPreview] Splitters={commandSplitters}, OpenButtons={commandOpenButtons}, ListW={commandList.Width:F1}, DialogW={commandDialog.Width:F1}");
            Expect(commandSplitters == 0 && commandOpenButtons == 0,
                $"Expected the commands tab to hide the preview pane and its splitter [splitters={commandSplitters}, buttons={commandOpenButtons}]");
            Expect(Math.Abs(commandList.Width - (commandDialog.Width - 2f)) <= 2f,
                $"Expected the commands list to take the full palette width [list={commandList.Width:F1}, dialog={commandDialog.Width:F1}]");

            // Splitter drag still works and clamps at the preview minimum.
            await SelectSourceAsync(Loc.Instance["files.name"]).ConfigureAwait(true);
            await TypeQueryAsync("palette-verify-a-very-long-file-name").ConfigureAwait(true);
            await WaitUntil(() => app.PaletteResultCountForTest == 1).ConfigureAwait(true);
            var splitter = host.Find(Loc.Instance["workbench.preview"], Role.Separator);
            var splitterBefore = splitter.Bounds;
            Expect(Math.Abs(splitterBefore.Width - 6f) <= 0.1f && splitterBefore.Height > 300f,
                $"Expected a 6px vertical palette preview splitter hit band [bounds={splitterBefore}]");
            var midY = splitterBefore.Y + (splitterBefore.Height * 0.5f);
            var dragStartX = splitterBefore.X + 3f;
            host.DragTo(dragStartX, midY, dragStartX - 40f, midY);
            host.Settle();
            var splitterAfter = host.Find(Loc.Instance["workbench.preview"], Role.Separator).Bounds;
            var previewAfter = app.BoundsOf("palette_preview_text");
            var splitterDelta = splitterAfter.X - splitterBefore.X;
            Expect(Math.Abs(splitterDelta + 40f) <= 2f,
                $"Expected dragging the palette preview splitter left by 40px to move the seam left 40px [delta={splitterDelta:F1}]");
            Expect(Math.Abs((previewAfter.Width - previewResized.Width) - 40f) <= 2f,
                $"Expected the palette preview pane to grow by 40px while dragging left [delta={previewAfter.Width - previewResized.Width:F1}]");

            var clampStartX = splitterAfter.X + 3f;
            host.DragTo(clampStartX, midY, clampStartX + 400f, midY);
            host.Settle();
            var previewMin = app.BoundsOf("palette_preview_text");
            var buttonMin = host.Find("打开", Role.Button).Bounds;
            var minDialog = PaletteDialogBounds();
            sb.AppendLine(
                $"[PalettePreviewSplitterMin] PreviewWidth={previewMin.Width:F1}, ButtonWidth={buttonMin.Width:F1}, ButtonRight={buttonMin.Right:F1}, DialogRight={minDialog.Right:F1}");
            Expect(Math.Abs(previewMin.Width - 240f) <= 1f,
                $"Expected the palette preview pane to stop at its 240px minimum width [width={previewMin.Width:F1}]");
            Expect(buttonMin.Width >= 40f &&
                Math.Abs(buttonMin.Right - (minDialog.Right - 9f)) <= 1f,
                $"Expected the palette preview open button to keep its width at the minimum preview width [width={buttonMin.Width:F1}, right={buttonMin.Right:F1}, expectedRight={minDialog.Right - 9f:F1}]");

            // Content search: selecting a non-first match then clicking it opens the code editor at that line.
            await SelectSourceAsync(Loc.Instance["palette.source.content"]).ConfigureAwait(true);
            await TypeQueryAsync("palettetargettoken").ConfigureAwait(true);
            await WaitUntil(() => app.PaletteResultCountForTest >= 2).ConfigureAwait(true);
            var targetRow = "palette_content_target.cs:8";
            var contentRows = host.FindAll(targetRow, Role.ListItem);
            Expect(contentRows.Count == 1,
                $"Expected the content search to list the second matching line [count={contentRows.Count}]");
            if (contentRows.Count == 1)
            {
                host.Click(targetRow, Role.ListItem);
                host.Settle();
                Expect(app.IsCommandPaletteOpenForTest, "Expected the first click to select the content row without closing the palette");
                host.Click(targetRow, Role.ListItem);
                host.Settle();
                await WaitUntil(() => !app.IsCommandPaletteOpenForTest && app.ActiveCodeSelectionStartLineForTest == 8).ConfigureAwait(true);
            }

            var activeLine = app.ActiveCodeSelectionStartLineForTest;
            sb.AppendLine($"[PaletteContentLineReveal] PaletteOpen={app.IsCommandPaletteOpenForTest}, SelectedLine={activeLine}");
            Expect(!app.IsCommandPaletteOpenForTest && activeLine == 8,
                $"Expected double-clicking a content result to open the editor at line 8 [open={app.IsCommandPaletteOpenForTest}, line={activeLine}]");

            // Sessions tab searches session message content, and Enter opens the matched session.
            await OpenPaletteAsync().ConfigureAwait(true);
            await SelectSourceAsync(Loc.Instance["agentSession.mention.badge"]).ConfigureAwait(true);
            await TypeQueryAsync("palettefulltexttoken").ConfigureAwait(true);
            await WaitUntil(() => app.PaletteResultCountForTest == 1 &&
                string.Equals(app.PaletteResultTitleForTest(0), "Palette Search Session", StringComparison.Ordinal)).ConfigureAwait(true);
            var sessionResultTitle = app.PaletteResultTitleForTest(0);
            var sessionPreviewText = app.PalettePreviewTextForTest;
            Expect(app.PaletteResultCountForTest == 1 &&
                string.Equals(sessionResultTitle, "Palette Search Session", StringComparison.Ordinal) &&
                sessionPreviewText.Contains("palettefulltexttoken", StringComparison.Ordinal),
                $"Expected the sessions tab to full-text search session content [count={app.PaletteResultCountForTest}, title='{sessionResultTitle}', preview='{sessionPreviewText}']");
            host.Key(Keys.Enter);
            host.Settle();
            await WaitUntil(() => !app.IsCommandPaletteOpenForTest &&
                string.Equals(app.ActiveLiveSessionIdForTest, searchSessionId, StringComparison.Ordinal)).ConfigureAwait(true);
            sb.AppendLine(
                $"[PaletteSessionSearch] Title='{sessionResultTitle}', PaletteOpen={app.IsCommandPaletteOpenForTest}, ActiveSessionMatches={string.Equals(app.ActiveLiveSessionIdForTest, searchSessionId, StringComparison.Ordinal)}");
            Expect(!app.IsCommandPaletteOpenForTest &&
                string.Equals(app.ActiveLiveSessionIdForTest, searchSessionId, StringComparison.Ordinal),
                $"Expected opening a session search result to switch to the matched session [active={app.ActiveLiveSessionIdForTest}, expected={searchSessionId}]");

            sb.AppendLine($"[Result] ExitCode={exitCode}");
        }
        catch (Exception ex)
        {
            exitCode = 2;
            sb.AppendLine($"[Exception] {ex}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("FORGE_GENERAL_WORKSPACE", previousGeneralWorkspace);
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                sb.AppendLine("[Cleanup] " + ex.Message);
                exitCode = 2;
            }
        }

        var output = sb.ToString();
        if (!string.IsNullOrWhiteSpace(reportPath))
        {
            File.WriteAllText(reportPath, output, Encoding.UTF8);
        }
        else
        {
            Console.WriteLine(output);
        }

        return exitCode;
    }
}
