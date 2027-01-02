using System.Text;
using CushtyUI;
using CushtyUI.Hosting;
using CushtyUI.Platform;
using CushtyUI.Text.FreeType;
using Forge.App.Backend;
using Forge.App.Localization;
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
            await using (var fixtureBackend = new ForgeBackendService(fixturePaths))
            {
                var session = await fixtureBackend.CreateGeneralSessionAsync("Verify Palette").ConfigureAwait(false);
                sessionWorkspace = session.WorkspacePath;
            }

            const string longFile = "palette-verify-a-very-long-file-name-that-must-not-squeeze-the-preview-open-button.md";
            Directory.CreateDirectory(sessionWorkspace);
            File.WriteAllText(Path.Combine(sessionWorkspace, longFile), "line 1\nline 2\n");
            File.WriteAllText(Path.Combine(workspaceDir, longFile), "line 1\nline 2\n");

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

            host.Click("命令面板", Role.Button);
            var paletteDeadline = DateTime.UtcNow.AddSeconds(5);
            while (host.FindAll("打开", Role.Button).Count == 0 && DateTime.UtcNow < paletteDeadline)
            {
                host.Advance(0.016);
                host.Pump();
                await Task.Delay(10).ConfigureAwait(false);
            }

            host.Settle();
            CheckState(host, "Palette Preview Open");

            var openButtons = host.FindAll("打开", Role.Button);
            var openButton = openButtons.Count == 1 ? openButtons[0].Bounds : default;
            var previewBefore = app.BoundsOf("palette_preview_text");
            sb.AppendLine(
                $"[PalettePreviewButton] Count={openButtons.Count}, W={openButton.Width:F1}, Right={openButton.Right:F1}, PreviewRight={previewBefore.Right:F1}");
            Expect(openButtons.Count == 1, "Expected the palette preview open button to be present");
            Expect(openButton.Width >= 40f,
                $"Expected the palette preview open button to keep room for its label [width={openButton.Width:F1}]");
            Expect(Math.Abs(openButton.Right - (previewBefore.Right - 8f)) <= 1f,
                $"Expected the palette preview open button to stay inside the preview header [buttonRight={openButton.Right:F1}, previewRight={previewBefore.Right:F1}]");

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
            var previewWidthDelta = previewAfter.Width - previewBefore.Width;
            sb.AppendLine(
                $"[PalettePreviewSplitterDrag] SplitterDelta={splitterDelta:F1}, PreviewWidthDelta={previewWidthDelta:F1}");
            Expect(Math.Abs(splitterDelta + 40f) <= 2f,
                $"Expected dragging the palette preview splitter left by 40px to move the seam left 40px [delta={splitterDelta:F1}]");
            Expect(Math.Abs(previewWidthDelta - 40f) <= 2f,
                $"Expected the palette preview pane to grow by 40px while dragging left [delta={previewWidthDelta:F1}]");

            var clampStartX = splitterAfter.X + 3f;
            host.DragTo(clampStartX, midY, clampStartX + 300f, midY);
            host.Settle();

            var previewMin = app.BoundsOf("palette_preview_text");
            var buttonMin = host.Find("打开", Role.Button).Bounds;
            sb.AppendLine(
                $"[PalettePreviewSplitterMin] PreviewWidth={previewMin.Width:F1}, ButtonWidth={buttonMin.Width:F1}, ButtonRight={buttonMin.Right:F1}, PreviewRight={previewMin.Right:F1}");
            Expect(Math.Abs(previewMin.Width - 240f) <= 1f,
                $"Expected the palette preview pane to stop at its 240px minimum width [width={previewMin.Width:F1}]");
            Expect(Math.Abs(buttonMin.Width - openButton.Width) <= 0.5f && buttonMin.Width >= 40f,
                $"Expected the palette preview open button to keep its width at the minimum preview width [before={openButton.Width:F1}, after={buttonMin.Width:F1}]");
            Expect(Math.Abs(buttonMin.Right - (previewMin.Right - 8f)) <= 1f,
                $"Expected the palette preview open button to stay inside the narrowed preview header [buttonRight={buttonMin.Right:F1}, previewRight={previewMin.Right:F1}]");

            CheckState(host, "Palette Preview After Splitter Drags");
            host.Click("关闭命令面板", Role.Button);
            host.Settle();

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
