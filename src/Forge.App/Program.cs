using System.Security.Cryptography;
using System.Text;
using CushtyUI.Hosting;
using CushtyUI.Platform;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Backend.Updates;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.App.UI.Prototype;
using Forge.App.Localization;
using Forge.Logging;

namespace Forge.App;

internal static partial class Program
{
    public static async Task<int> Main(string[] args)
    {
#if FORGE_VERIFY_HARNESS
        if (TryRunFakeCli(args, out var fakeCliExitCode))
        {
            return fakeCliExitCode;
        }

        if (IsFakeAcpAgent(args))
        {
            return await RunFakeAcpAgentAsync().ConfigureAwait(false);
        }
#endif

        var updatePaths = ForgeAppPaths.Create();
        Loc.Instance.Apply(ForgeSettingsStore.LoadPreferencesSnapshot(updatePaths.SettingsPath).Language);
        // Logging is configured before the update branches and the window start, and disposed when Main returns, which
        // flushes the file buffers. A crash never reaches that dispose, so the crash handler logs and flushes on its own.
        using var logging = ForgeLogStart.Start("app", updatePaths.UserDataDirectory, updatePaths.WorkspaceDirectory);
        ForgeLogStart.CaptureCrashes(logging);

        if (UpdateApplyRequest.IsApplyCommand(args))
        {
            return await UpdateApplyCommand.RunAsync(args, updatePaths.UserDataDirectory).ConfigureAwait(false);
        }

        if (UpdateApplyStartup.RepairInterruptedSwap(updatePaths.UserDataDirectory, args) is { } repairExitCode)
        {
            return repairExitCode;
        }

#if FORGE_VERIFY_HARNESS
        var verifyWorkbenchIdx = Array.FindIndex(args, a => string.Equals(a, "--verify-workbench", StringComparison.OrdinalIgnoreCase));
        if (verifyWorkbenchIdx >= 0)
        {
            var reportPath = verifyWorkbenchIdx + 1 < args.Length ? args[verifyWorkbenchIdx + 1] : null;
            return await RunHeadlessWorkbenchVerification(reportPath).ConfigureAwait(false);
        }

        var verifyPaletteIdx = Array.FindIndex(args, a => string.Equals(a, "--verify-palette", StringComparison.OrdinalIgnoreCase));
        if (verifyPaletteIdx >= 0)
        {
            var reportPath = verifyPaletteIdx + 1 < args.Length ? args[verifyPaletteIdx + 1] : null;
            return await RunHeadlessPaletteVerification(reportPath).ConfigureAwait(false);
        }

        var verifyComposerIdx = Array.FindIndex(args, a => string.Equals(a, "--verify-composer-suggestions", StringComparison.OrdinalIgnoreCase));
        if (verifyComposerIdx >= 0)
        {
            var reportPath = verifyComposerIdx + 1 < args.Length ? args[verifyComposerIdx + 1] : null;
            return await RunHeadlessComposerSuggestionsVerification(reportPath).ConfigureAwait(false);
        }

        var verifyTranscriptIdx = Array.FindIndex(args, a => string.Equals(a, "--verify-transcript-interactions", StringComparison.OrdinalIgnoreCase));
        if (verifyTranscriptIdx >= 0)
        {
            var reportPath = verifyTranscriptIdx + 1 < args.Length ? args[verifyTranscriptIdx + 1] : null;
            return await RunHeadlessTranscriptInteractionsVerification(reportPath).ConfigureAwait(false);
        }

        var verifyBackendIdx = Array.FindIndex(args, a => string.Equals(a, "--verify-backend", StringComparison.OrdinalIgnoreCase));
        if (verifyBackendIdx >= 0)
        {
            var reportPath = verifyBackendIdx + 1 < args.Length ? args[verifyBackendIdx + 1] : null;
            return await RunHeadlessBackendVerificationAsync(reportPath).ConfigureAwait(false);
        }

        var verifyHostIdx = Array.FindIndex(args, a => string.Equals(a, "--verify-host", StringComparison.OrdinalIgnoreCase));
        if (verifyHostIdx >= 0)
        {
            var reportPath = verifyHostIdx + 1 < args.Length ? args[verifyHostIdx + 1] : null;
            return await RunHeadlessHostVerificationAsync(reportPath).ConfigureAwait(false);
        }

        var verifyRestartIdx = Array.FindIndex(args, a => string.Equals(a, "--verify-restart-resume", StringComparison.OrdinalIgnoreCase));
        if (verifyRestartIdx >= 0)
        {
            var reportPath = verifyRestartIdx + 1 < args.Length ? args[verifyRestartIdx + 1] : null;
            return await RunRestartResumeVerificationAsync(reportPath).ConfigureAwait(false);
        }

        var resumeWorkerIdx = Array.FindIndex(args, a => string.Equals(a, "--verify-restart-resume-worker", StringComparison.OrdinalIgnoreCase));
        if (resumeWorkerIdx >= 0)
        {
            return await RunRestartResumeWorkerAsync().ConfigureAwait(false);
        }

        var verifySettingsIdx = Array.FindIndex(args, a => string.Equals(a, "--verify-settings-proto", StringComparison.OrdinalIgnoreCase));
        if (verifySettingsIdx >= 0)
        {
            var reportPath = verifySettingsIdx + 1 < args.Length ? args[verifySettingsIdx + 1] : null;
            return await RunHeadlessSettingsProtoVerification(reportPath).ConfigureAwait(false);
        }

        var isSettingsProto = args.Any(a => string.Equals(a, "--settings-proto", StringComparison.OrdinalIgnoreCase));
#endif
        var logoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "forge.png");
        byte[]? iconBytes = File.Exists(logoPath) ? File.ReadAllBytes(logoPath) : null;

        var window = new WindowOptions
        {
            Title = "Forge",
            Width = 1440,
            Height = 900,
            MinWidth = 900,
            MinHeight = 560,
            Frame = WindowFrame.Custom,
        };

        var desktop = new DesktopOptions
        {
            AppId = "dev.forge.app",
            Language = "zh-CN",
            Icon = iconBytes,
            Fonts = ForgeFonts.CreateUiFontFiles(),
            AddFonts = ForgeFonts.RegisterCodeFonts,
        };

#if FORGE_VERIFY_HARNESS
        if (isSettingsProto)
        {
            var settingsWin = new WindowOptions
            {
                Title = "FORGE 设置 (1:1 原型)",
                Width = 1040,
                Height = 760,
                MinWidth = 720,
                MinHeight = 480,
                Frame = WindowFrame.Custom,
            };
            using var settingsApp = new ForgeSettingsWindowApp();
            return DesktopHost.Run(settingsApp, settingsWin, desktop);
        }
#endif

        await using var app = new ForgeWorkbenchPrototypeApp();
        return DesktopHost.Run(app, window, desktop);
    }

#if FORGE_VERIFY_HARNESS
    private static async Task<int> RunHeadlessWorkbenchVerification(string? reportPath)
    {
        var sb = new StringBuilder();
        var exitCode = 0;
        var tempRoot = Path.Combine(Path.GetTempPath(), "forge_workbench_verify_" + Guid.NewGuid().ToString("N")[..8]);
        var dataDir = Path.Combine(tempRoot, "data");
        var workspaceDir = Path.Combine(tempRoot, "workspace");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(workspaceDir);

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

        try
        {
            var fixturePaths = Forge.App.Backend.ForgeAppPaths.Create(dataDir, workspaceDir);
            await using (var fixtureBackend = new Forge.App.Backend.ForgeBackendService(fixturePaths))
            {
                await fixtureBackend.CreateGeneralSessionAsync("Verify Workbench Session").ConfigureAwait(false);
            }

            using var app = new ForgeWorkbenchPrototypeApp(dataDir, workspaceDir);
            using var host = new HeadlessHost(app, new HeadlessOptions
            {
                Title = "Forge Phase 2 Workbench Verify",
                Width = 1440,
                Height = 900,
                MinWidth = 900,
                MinHeight = 560,
                Frame = WindowFrame.Custom,
                Language = "zh-CN",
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
            CheckState(host, "Light 1440x900 Initial");

            // In-app toasts sit in the window's bottom right corner, 16 px from both edges.
            var toastCenter = ForgeNotificationCenter.Current;
            var toastWasEnabled = toastCenter.IsEnabled;
            toastCenter.SetNotificationsEnabled(true);
            toastCenter.SetForegroundOverride(true);
            toastCenter.Notify(ForgeNotificationLevel.Info, LocText.Literal("Toast placement"), LocText.Literal("body"), "verify:toast-placement");
            host.Settle();
            var toastNodes = host.FindAll("Toast placement — body", Role.Notification);
            var toastBounds = toastNodes.Count == 1 ? toastNodes[0].Bounds : default;
            var toastBottomRight = toastNodes.Count == 1 &&
                                   toastBounds.Right >= 1440f - 24f && toastBounds.Right <= 1440f &&
                                   toastBounds.Bottom >= 900f - 24f && toastBounds.Bottom <= 900f &&
                                   toastBounds.X > 720f && toastBounds.Y > 450f;
            sb.AppendLine($"[ToastPlacement] Count={toastNodes.Count}, X={toastBounds.X:F1}, Y={toastBounds.Y:F1}, W={toastBounds.Width:F1}, H={toastBounds.Height:F1}, BottomRight={toastBottomRight}");
            if (!toastBottomRight)
            {
                sb.AppendLine("  - Expected one in-app toast card pinned to the window's bottom right corner");
                exitCode = 1;
            }

            toastCenter.Dismiss("verify:toast-placement");
            var toastGoneDeadline = DateTime.UtcNow.AddSeconds(2);
            var toastBuffer = new ForgeNotificationView[ForgeNotificationCenter.MaxItems];
            while (toastCenter.CopyUiItems(toastBuffer) > 0 && DateTime.UtcNow < toastGoneDeadline)
            {
                host.Advance(0.016);
                host.Pump();
                await Task.Delay(10).ConfigureAwait(false);
            }

            toastCenter.SetNotificationsEnabled(toastWasEnabled);
            toastCenter.SetForegroundOverride(null);
            host.Settle();

            // A live session starts without bottom tabs; open a terminal to exercise the bottom dock layout.
            host.Click("新建终端", Role.Button);
            host.Settle();
            if (!app.IsBottomDockVisibleForTest)
            {
                sb.AppendLine($"[BottomGroupInitial] Visible={app.IsBottomDockVisibleForTest}, Minimized={app.IsBottomDockMinimizedForTest}, BodyOpen={app.IsBottomBodyOpenForTest}");
                sb.AppendLine("  - Expected the bottom group to be visible after opening a terminal tab");
                exitCode = 1;
            }
            CheckState(host, "Bottom Group With Terminal");

            // Verify true 6px vertical & horizontal splitter hit areas, exact 0px border alignment, and 1:1 mouse-following resize
            var leftSplitter = host.Find("调整左侧面板宽度", Role.Separator);
            var rightSplitter = host.Find("调整右侧面板宽度", Role.Separator);
            var bottomSplitter = host.Find("调整底部面板高度", Role.Separator);
            var mainTabStrip = host.Find("工作区标签页", Role.TabList);
            var inspectorStrip = host.Find("右侧检查器标签", Role.TabList);
            var leftLineX = leftSplitter.Bounds.X + 2f;
            var rightLineX = rightSplitter.Bounds.X + 2f;
            sb.AppendLine($"[SplitterBounds] Left={leftSplitter.Bounds.Width:F1}x{leftSplitter.Bounds.Height:F1}@{leftSplitter.Bounds.X:F1} (line={leftLineX:F1}, mainX={mainTabStrip.Bounds.X:F1}), Right={rightSplitter.Bounds.Width:F1}x{rightSplitter.Bounds.Height:F1}@{rightSplitter.Bounds.X:F1} (line={rightLineX:F1}, inspX={inspectorStrip.Bounds.X:F1}), Bottom={bottomSplitter.Bounds.Width:F1}x{bottomSplitter.Bounds.Height:F1}@{bottomSplitter.Bounds.Y:F1}");
            if (Math.Abs(leftSplitter.Bounds.Width - 6f) > 0.1f || leftSplitter.Bounds.Height < 400f ||
                Math.Abs(rightSplitter.Bounds.Width - 6f) > 0.1f || rightSplitter.Bounds.Height < 400f ||
                Math.Abs(bottomSplitter.Bounds.Height - 6f) > 0.1f || bottomSplitter.Bounds.Width < 400f ||
                Math.Abs((leftLineX + 1f) - mainTabStrip.Bounds.X) > 0.5f ||
                Math.Abs((rightLineX + 1f) - inspectorStrip.Bounds.X) > 0.5f)
            {
                sb.AppendLine("  - Expected 6px splitter hit bands aligned cleanly to region borders");
                exitCode = 1;
            }

            var leftStartX = leftSplitter.Bounds.X;
            var leftMidY = leftSplitter.Bounds.Y + (leftSplitter.Bounds.Height * 0.5f);
            host.DragTo(leftStartX + 0.5f, leftMidY, leftStartX + 40.5f, leftMidY);
            host.Settle();
            var leftAfterRight = host.Find("调整左侧面板宽度", Role.Separator).Bounds.X;
            host.DragTo(leftAfterRight + 5.5f, leftMidY, leftAfterRight - 34.5f, leftMidY);
            host.Settle();
            var leftAfterBack = host.Find("调整左侧面板宽度", Role.Separator).Bounds.X;
            sb.AppendLine($"[SplitterDrag] LeftEdgeDelta={leftAfterRight - leftStartX:F1}, RightEdgeDelta={leftAfterBack - leftAfterRight:F1}");
            if (Math.Abs((leftAfterRight - leftStartX) - 40f) > 2f || Math.Abs((leftAfterBack - leftAfterRight) + 40f) > 2f)
            {
                sb.AppendLine("  - Expected 1:1 mouse-following drag across full 6px vertical splitter hit band");
                exitCode = 1;
            }

            var bottomStartY = bottomSplitter.Bounds.Y;
            var bottomMidX = bottomSplitter.Bounds.X + (bottomSplitter.Bounds.Width * 0.5f);
            host.DragTo(bottomMidX, bottomStartY + 0.5f, bottomMidX, bottomStartY - 30.5f);
            host.Settle();
            var bottomAfterUp = host.Find("调整底部面板高度", Role.Separator).Bounds.Y;
            host.DragTo(bottomMidX, bottomAfterUp + 5.5f, bottomMidX, bottomAfterUp + 35.5f);
            host.Settle();
            var bottomAfterBack = host.Find("调整底部面板高度", Role.Separator).Bounds.Y;
            sb.AppendLine($"[SplitterDrag] BottomTopEdgeDelta={bottomAfterUp - bottomStartY:F1}, BottomLowerEdgeDelta={bottomAfterBack - bottomAfterUp:F1}");
            if (Math.Abs((bottomAfterUp - bottomStartY) + 31f) > 2f || Math.Abs((bottomAfterBack - bottomAfterUp) - 30f) > 2f)
            {
                sb.AppendLine("  - Expected 1:1 mouse-following drag across full 6px horizontal splitter hit band");
                exitCode = 1;
            }

            // A tall docked question panel can squeeze the bottom group below its requested height; the splitter line
            // must stay on the group's top seam instead of the squeezed height.
            host.Resize(960, 600);
            host.Settle();
            if (!app.SeedDockedQuestionForTest())
            {
                sb.AppendLine("[BottomSplitterWithQuestion]  - Expected docked question seeding to succeed");
                exitCode = 1;
            }

            host.Settle();
            var requestedBottomHeight = app.BottomDockHeightForTest;
            var squeezedGroup = host.Find(Loc.Instance["workbench.bottom.groupName"], Role.Region).Bounds;
            var squeezedSplitter = host.Find(Loc.Instance["workbench.splitter.bottom"], Role.Separator).Bounds;
            var squeezedLine = squeezedSplitter.Y + 2f;
            var squeezed = squeezedGroup.Height < requestedBottomHeight - 1f;
            var squeezedAligned = Math.Abs(squeezedLine - (squeezedGroup.Y - 1f)) <= 0.5f;
            sb.AppendLine($"[BottomSplitterWithQuestion] GroupY={squeezedGroup.Y:F1}, GroupH={squeezedGroup.Height:F1}, RequestedH={requestedBottomHeight:F1}, LineY={squeezedLine:F1}, Squeezed={squeezed}, Aligned={squeezedAligned}");
            if (!squeezed || !squeezedAligned)
            {
                sb.AppendLine("  - Expected a tall docked question panel to squeeze the bottom group and the bottom splitter line to stay on its top seam");
                exitCode = 1;
            }

            host.Click(Loc.Instance["questions.dock.decline"], Role.Button);
            host.Settle();
            host.Resize(1440, 900);
            host.Settle();

            // The background tasks panel renders the session's jobs, moves its selection with a click, flips each row's own
            // status text when the job settles, keeps its selection and gives the tab back once the finished rows are cleared.
            var runningLabel = Forge.App.Localization.Loc.Instance["automations.settings.global.running"];
            var completedLabel = Forge.App.Localization.Loc.Instance["automations.settings.status.completed"];
            app.StartBackgroundJobForTest("shell-verify", "sleep 60");
            app.StartBackgroundJobForTest("shell-verify-b", "sleep 120");
            app.RevealBackgroundJobPanelForTest("shell-verify");
            host.Settle();
            var jobRowRendered = host.Find("sleep 60", Role.ListItem).Bounds is { Width: > 60f, Height: > 10f } &&
                app.RunningBackgroundJobCountForTest() == 2 && app.HasBottomJobsTabForTest;
            var runningBefore = host.FindAll(runningLabel, Role.Text).Count;
            var completedBefore = host.FindAll(completedLabel, Role.Text).Count;
            host.Click("sleep 120", Role.ListItem);
            host.Settle();
            var jobSelected = string.Equals(app.SelectedBackgroundJobIdForTest, "shell-verify-b", StringComparison.Ordinal);
            app.FinishBackgroundJobForTest("shell-verify", "sleep 60");
            app.FinishBackgroundJobForTest("shell-verify-b", "sleep 120");
            host.Settle();
            var runningAfter = host.FindAll(runningLabel, Role.Text).Count;
            var completedAfter = host.FindAll(completedLabel, Role.Text).Count;
            // The two rows and the selected job's detail line each draw the job's status text.
            var jobSettled = app.RunningBackgroundJobCountForTest() == 0 && app.BottomJobCountForTest == 2 &&
                string.Equals(app.SelectedBackgroundJobIdForTest, "shell-verify-b", StringComparison.Ordinal) &&
                runningBefore - runningAfter == 3 && completedAfter - completedBefore == 3;
            CheckState(host, "Bottom Background Jobs Panel");
            host.Click("清除已完成", Role.Button);
            host.Settle();
            var jobsCleared = app.BottomJobCountForTest == 0 && !app.HasBottomJobsTabForTest;
            sb.AppendLine($"[BottomJobsPanel] RowRendered={jobRowRendered}, Selected={jobSelected}, Settled={jobSettled}, Cleared={jobsCleared} (running={runningBefore}->{runningAfter}, completed={completedBefore}->{completedAfter})");
            if (!jobRowRendered || !jobSelected || !jobSettled || !jobsCleared)
            {
                sb.AppendLine("  - Expected the background jobs panel to render the job rows, move its selection on a click, flip the row's status text when a job settles and drop its tab after clearing the finished rows");
                exitCode = 1;
            }

            // Steady render allocation for every right-sidebar panel state with the bottom dock folded out of the way.
            app.SetBottomMinimizedForTest(true);
            (string Name, int Top, int FilesSub, int ArtifactsSub, int Bottom)[] rightPanelStates =
            [
                ("FilesAll", 0, 0, 0, 0),
                ("FilesChanged", 0, 1, 0, 0),
                ("ArtifactsSession", 1, 0, 0, 0),
                ("ArtifactsAll", 1, 0, 1, 0),
                ("Todo", 0, 0, 0, 0),
                ("Review", 0, 0, 0, 1),
                ("Specs", 0, 0, 0, 2),
            ];
            foreach (var panelState in rightPanelStates)
            {
                app.ShowRightPanelStateForTest(panelState.Top, panelState.FilesSub, panelState.ArtifactsSub, panelState.Bottom);
                host.Settle();
                var panelBefore = host.AppRenderAllocatedBytes;
                var panelRenders = app.RenderStats.RenderCount;
                for (var i = 0; i < 5; i++)
                {
                    app.InvalidateForTest();
                    host.Advance(0.016);
                    host.Pump();
                }

                var panelBytes = host.AppRenderAllocatedBytes - panelBefore;
                sb.AppendLine($"[RightPanel:{panelState.Name}] Renders={app.RenderStats.RenderCount - panelRenders}, Bytes={panelBytes}");
                if (panelBytes > 0)
                {
                    sb.AppendLine($"  - Expected zero steady render allocations for right panel {panelState.Name}, got {panelBytes}");
                    exitCode = 1;
                }
            }

            app.SetBottomMinimizedForTest(false);
            app.ShowRightPanelStateForTest(0, 0, 0, 0);
            host.Settle();

            // Command palette
            host.Click("命令面板", Role.Button);
            host.Settle();
            CheckState(host, "Command Palette Modal Open");
            host.Click("关闭命令面板", Role.Button);
            host.Settle();

            // Add Project Modal
            host.Click("添加一个 git 仓库作为项目", Role.Button);
            host.Settle();
            if (!app.IsAddProjectModalOpenForTest)
            {
                sb.AppendLine("  - Expected Add Project Modal to open");
                exitCode = 1;
            }
            CheckState(host, "Add Project Modal Open");
            host.Click("克隆仓库", Role.RadioButton);
            host.Settle();
            host.Click("继续", Role.Button);
            host.Settle();
            CheckState(host, "Add Project Modal Clone Mode");

            // Speech insertion: the input under the pointer receives the text at its caret; with no input under the
            // pointer the composer receives it at its caret.
            app.PrepareSpeechInsertionCheckForTest("url-ab", 4, "nm", 1, "composer", 4);
            host.Settle();
            var speechUrlBounds = app.SpeechInputBoundsForTest("project_create_url");
            host.PointerMove(
                speechUrlBounds.X + (speechUrlBounds.Width * 0.5f),
                speechUrlBounds.Y + (speechUrlBounds.Height * 0.5f));
            host.Pump();
            app.CompleteSpeechTranscriptionForTest("ZZ");
            host.Settle();
            var speechUrlAfter = app.SpeechProjectUrlForTest;
            var speechUrlCaret = app.SpeechProjectUrlCaretForTest;
            var speechNameAfterUrl = app.SpeechProjectNameForTest;
            app.PrepareSpeechInsertionCheckForTest("url-ab", 4, "nm", 1, "composer", 4);
            host.Settle();
            var speechNameBounds = app.SpeechInputBoundsForTest("project_create_name");
            host.PointerMove(
                speechNameBounds.X + (speechNameBounds.Width * 0.5f),
                speechNameBounds.Y + (speechNameBounds.Height * 0.5f));
            host.Pump();
            app.CompleteSpeechTranscriptionForTest("YY");
            host.Settle();
            var speechUrlAfterName = app.SpeechProjectUrlForTest;
            var speechNameAfter = app.SpeechProjectNameForTest;
            var speechNameCaret = app.SpeechProjectNameCaretForTest;
            app.PrepareSpeechInsertionCheckForTest("url-ab", 4, "nm", 1, "composer", 4);
            host.Settle();
            host.PointerMove(5f, 5f);
            host.Pump();
            app.CompleteSpeechTranscriptionForTest("Q");
            host.Settle();
            var speechComposerAfter = app.ComposerTextForTest;
            var speechComposerCaret = app.SpeechComposerCaretForTest;
            var speechOk = speechUrlAfter == "url-ZZab" && speechUrlCaret == 6 &&
                speechNameAfterUrl == "url-ZZab" &&
                speechUrlAfterName == "url-ab" && speechNameAfter == "nYYm" && speechNameCaret == 3 &&
                speechComposerAfter == "compQoser" && speechComposerCaret == 5;
            sb.AppendLine($"[SpeechInsertion] Url='{speechUrlAfter}'@{speechUrlCaret}, NameAfterUrl='{speechNameAfterUrl}', UrlAfterName='{speechUrlAfterName}', Name='{speechNameAfter}'@{speechNameCaret}, Composer='{speechComposerAfter}'@{speechComposerCaret}, Ok={speechOk}");
            if (!speechOk)
            {
                sb.AppendLine("  - Expected speech text at the caret of the input under the pointer, and the composer caret otherwise");
                exitCode = 1;
            }

            host.Click("取消", Role.Button);
            host.Settle();
            host.Click("添加一个 git 仓库作为项目", Role.Button);
            host.Settle();
            host.Click("新建项目", Role.RadioButton);
            host.Settle();
            host.Click("继续", Role.Button);
            host.Settle();
            CheckState(host, "Add Project Modal Create Mode");
            host.Click("取消", Role.Button);
            host.Settle();

            app.OpenMermaidViewerSampleForTest();
            host.Settle();
            CheckState(host, "Mermaid Viewer Open");
            host.Click("放大", Role.Button);
            host.Settle();
            CheckState(host, "Mermaid Viewer Zoomed");
            host.Click("显示源码", Role.Button);
            host.Settle();
            CheckState(host, "Mermaid Viewer Source Mode");
            host.Click("关闭窗口", Role.Button);
            host.Settle();

            // Left/Center/Right region swap
            app.SwapRegionsForTest(0, 2);
            host.Settle();
            CheckState(host, "Regions Swapped (Inspector Left, Sidebar Right)");
            app.SwapRegionsForTest(0, 2);
            host.Settle();

            var dragMainStrip = host.Find("工作区标签页", Role.TabList);
            var dragInspectorStrip = host.Find("右侧检查器标签", Role.TabList);
            host.DragTo(
                dragMainStrip.Bounds.X + (dragMainStrip.Bounds.Width * 0.5f),
                dragMainStrip.Bounds.Y + (dragMainStrip.Bounds.Height * 0.5f),
                dragInspectorStrip.Bounds.X + (dragInspectorStrip.Bounds.Width * 0.5f),
                dragInspectorStrip.Bounds.Y + (dragInspectorStrip.Bounds.Height * 0.5f));
            host.Settle();
            sb.AppendLine($"[RegionDragSwap] Slot0={app.RegionOrderSlotForTest(0)}, Slot1={app.RegionOrderSlotForTest(1)}, Slot2={app.RegionOrderSlotForTest(2)}");
            if (app.RegionOrderSlotForTest(1) != 2 || app.RegionOrderSlotForTest(2) != 1)
            {
                sb.AppendLine("  - Expected dragging the Main title bar onto Inspector to swap them");
                exitCode = 1;
            }
            CheckState(host, "Regions Swapped By Titlebar Drag");
            if (app.RegionOrderSlotForTest(1) == 2)
            {
                app.SwapRegionsForTest(1, 2);
                host.Settle();
            }

            // Empty transcript state
            app.ClearTranscriptForTest();
            host.Settle();
            CheckState(host, "Empty Transcript State");

            // Dark 960x600 and 100,000-row virtualized transcript stress + steady allocation
            app.SetThemeForTest(dark: true);
            host.Resize(960, 600);
            host.Settle();
            CheckState(host, "Dark 960x600");

            app.SetThemeForTest(dark: false);
            host.Resize(1440, 900);
            host.Settle();

            app.InjectStressForTest(100_000);
            host.Settle();
            sb.AppendLine($"[Stress] TranscriptCount={app.TranscriptCount}, AtEndAfterInject={app.IsTranscriptAtEnd}, ScrollY={app.TranscriptScrollYForTest:F1}/{app.TranscriptScrollRangeYForTest:F1}, TopRow={app.TranscriptTopRowForTest}");
            if (app.TranscriptCount < 100_000)
            {
                sb.AppendLine("  - Expected >= 100,000 transcript rows after stress injection");
                exitCode = 1;
            }
            CheckState(host, "Stress 100,000 Rows StickToEnd");

            var listNode = host.Find("对话转录区");
            var wx = listNode.Bounds.X + (listNode.Bounds.Width * 0.5f);
            var wy = listNode.Bounds.Y + (listNode.Bounds.Height * 0.5f);
            var yBeforeWheel = app.TranscriptScrollYForTest;
            var topBeforeWheel = app.TranscriptTopRowForTest;
            var swWheel = System.Diagnostics.Stopwatch.StartNew();
            for (var t = 0; t < 10; t++)
            {
                host.Wheel(wx, wy, 0f, -120f);
                host.Advance(0.016);
                host.Pump();
            }
            host.Settle();
            swWheel.Stop();
            sb.AppendLine($"[StressWheel] 10x(-120px) DeltaY={app.TranscriptScrollYForTest - yBeforeWheel:F1}, TopRowDelta={app.TranscriptTopRowForTest - topBeforeWheel}, ElapsedMs={swWheel.ElapsedMilliseconds}");

            app.ScrollToTopForTest();
            host.Settle();
            CheckState(host, "Stress 100,000 Rows Scrolled Top");

            app.JumpToLatestForTest();
            host.Settle();

            app.SetThemeForTest(dark: true);
            host.Resize(960, 600);
            host.Settle();
            CheckState(host, "Dark 960x600 Full Panes");

            app.ToggleLeftSidebarForTest();
            app.ToggleBottomDockForTest();
            app.ToggleRightInspectorForTest();
            host.Settle();
            CheckState(host, "Dark 960x600 Focus Mode (All Side Panes Hidden)");

            app.ToggleLeftSidebarForTest();
            app.ToggleBottomDockForTest();
            app.ToggleRightInspectorForTest();
            host.Resize(1440, 900);
            host.Settle();

            var beforeBytes = host.AppRenderAllocatedBytes;
            for (var i = 0; i < 5; i++)
            {
                host.Advance(0.016);
                host.Pump();
            }

            var deltaBytes = host.AppRenderAllocatedBytes - beforeBytes;
            var managedMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
            sb.AppendLine($"[Telemetry] FramesRendered={host.FramesRendered}, TranscriptCount={app.TranscriptCount}, Steady5PumpAppRenderBytes={deltaBytes}, ManagedMB={managedMb:F2}");
            if (deltaBytes > 0)
            {
                sb.AppendLine($"  - Expected 0 steady-state render bytes, got {deltaBytes}");
                exitCode = 1;
            }

            // Sidebar project tree: a main session that has a child session collapses and expands from its disclosure icon.
            app.SeedSidebarProjectSessionTreeForTest();
            host.Settle();
            var sidebarRowsExpanded = app.SidebarProjectRowCountForTest;
            var sidebarToggle = app.BoundsOf("session:verify-root_toggle");
            host.Click(sidebarToggle.X + (sidebarToggle.Width * 0.5f), sidebarToggle.Y + (sidebarToggle.Height * 0.5f));
            host.Settle();
            var sidebarRowsCollapsed = app.SidebarProjectRowCountForTest;
            var sidebarExpandedAfterCollapse = app.IsSidebarNodeExpandedForTest("session:verify-root");
            host.Click(sidebarToggle.X + (sidebarToggle.Width * 0.5f), sidebarToggle.Y + (sidebarToggle.Height * 0.5f));
            host.Settle();
            var sidebarRowsReexpanded = app.SidebarProjectRowCountForTest;
            var sidebarExpandedAfterExpand = app.IsSidebarNodeExpandedForTest("session:verify-root");
            sb.AppendLine($"[SidebarSessionToggle] Rows={sidebarRowsExpanded}->{sidebarRowsCollapsed}->{sidebarRowsReexpanded}, Expanded={sidebarExpandedAfterCollapse}->{sidebarExpandedAfterExpand}");
            if (sidebarRowsExpanded != 4 || sidebarRowsCollapsed != 3 || sidebarRowsReexpanded != 4 ||
                sidebarExpandedAfterCollapse || !sidebarExpandedAfterExpand)
            {
                sb.AppendLine("  - Expected the disclosure icon of a main session with a child session to collapse and re-expand its children");
                exitCode = 1;
            }
            CheckState(host, "Sidebar Session Disclosure Toggle");

            // A stored sub-agent session's row is named by the internal id Core issued for it, not by its task text.
            var sidebarSubAgentTitle = app.SidebarNodeTitleForTest("agent:verify-child");
            sb.AppendLine($"[SidebarSubAgentName] Title={sidebarSubAgentTitle}");
            if (!string.Equals(sidebarSubAgentTitle, "Worker-3", StringComparison.Ordinal))
            {
                sb.AppendLine("  - Expected a stored sub-agent session's row to be named by the internal id Core issued (Worker-3)");
                exitCode = 1;
            }

            // Clicking the branch name (worktree row) opens that project's home page and keeps the open tabs.
            var tabsBeforeBranchHome = app.MainTabCountForTest;
            var branchRow = app.BoundsOf("sidebar_row:worktree:verify-project|verify-project-root");
            host.Click(branchRow.X + (branchRow.Width * 0.5f), branchRow.Y + (branchRow.Height * 0.5f));
            host.Settle();
            var branchHomeActive = app.IsHomePageActiveForTest;
            var tabsAfterBranchHome = app.MainTabCountForTest;
            app.SelectTabForTest(0);
            host.Settle();
            var homeAfterTabSelect = app.IsHomePageActiveForTest;
            sb.AppendLine($"[SidebarBranchHome] Home={branchHomeActive}->{homeAfterTabSelect}, Tabs={tabsBeforeBranchHome}->{tabsAfterBranchHome}");
            if (!branchHomeActive || tabsBeforeBranchHome == 0 || tabsAfterBranchHome != tabsBeforeBranchHome || homeAfterTabSelect)
            {
                sb.AppendLine("  - Expected clicking a branch name to open the project home page, keep the open tabs, and selecting a tab to leave home");
                exitCode = 1;
            }
            CheckState(host, "Project Home From Branch Row");

            // Branch (worktree) rows carry two direct icon buttons on the right - parallel fork on the left, new session on
            // the right - and no dropdown: clicking new session runs it without a flyout, clicking fork runs the fork.
            app.SeedSidebarBranchActionsForTest();
            host.Settle();
            const string linkedBranch = "worktree:verify-branch-project|verify-branch-linked";
            const string detachedBranch = "worktree:verify-branch-project|verify-branch-detached";
            const string missingBranch = "worktree:verify-branch-project|verify-branch-missing";
            var forkButton = app.BoundsOf("sidebar_fork_" + linkedBranch);
            var newSessionButton = app.BoundsOf("sidebar_plus_" + linkedBranch);
            var forkButtons = host.FindAll("并行分叉", Role.Button).Count;
            var newButtons = host.FindAll("新建会话", Role.Button).Count;
            var projectButtons = host.FindAll("新建工作区…", Role.Button).Count;
            var disabledForkButton = app.BoundsOf("sidebar_fork_" + detachedBranch);
            var missingForkButton = app.BoundsOf("sidebar_fork_" + missingBranch);
            var missingNewButton = app.BoundsOf("sidebar_plus_" + missingBranch);
            var linked = app.SidebarBranchActionsForTest(linkedBranch);
            var detached = app.SidebarBranchActionsForTest(detachedBranch);
            var missing = app.SidebarBranchActionsForTest(missingBranch);
            var branchButtonsOk =
                forkButtons == 2 && newButtons == 3 && projectButtons == 1 &&
                forkButton.Width > 0f && newSessionButton.Width > 0f &&
                forkButton.X + forkButton.Width <= newSessionButton.X + 0.5f &&
                Math.Abs(forkButton.Y - newSessionButton.Y) < 1f &&
                disabledForkButton.Width > 0f && missingForkButton.Width > 0f && missingNewButton.Width > 0f &&
                linked is { ForkShown: true, ForkDisabled: false, ForkTooltip: "并行分叉", NewSessionDisabled: false, NewSessionTooltip: "新建会话" } &&
                detached is { ForkShown: true, ForkDisabled: true, NewSessionDisabled: false } &&
                detached.ForkTooltip.Contains("HEAD", StringComparison.Ordinal) &&
                missing is { ForkShown: true, ForkDisabled: true, NewSessionDisabled: true } &&
                missing.ForkTooltip.Length > 0 && missing.NewSessionTooltip.Length > 0;
            sb.AppendLine(
                $"[SidebarBranchActions] EnabledFork={forkButtons}, EnabledNew={newButtons}, ProjectButtons={projectButtons}, ForkX={forkButton.X:F1}, NewX={newSessionButton.X:F1}, DisabledForkW={disabledForkButton.Width:F1}, MissingW={missingForkButton.Width:F1}/{missingNewButton.Width:F1}, DetachedForkDisabled={detached.ForkDisabled}, Missing={missing.NewSessionDisabled}/{missing.ForkDisabled}");
            if (!branchButtonsOk)
            {
                sb.AppendLine("  - Expected branch rows to draw the fork button left of the new-session button, the project row to keep its single button, and detached or missing rows to disable the unavailable actions");
                exitCode = 1;
            }

            host.Click(forkButton.X + (forkButton.Width * 0.5f), forkButton.Y + (forkButton.Height * 0.5f));
            var forkDialogDeadline = DateTime.UtcNow.AddSeconds(3);
            while (app.SidebarDialogForTest == "None" && DateTime.UtcNow < forkDialogDeadline)
            {
                host.Advance(0.016);
                host.Pump();
                await Task.Delay(10).ConfigureAwait(false);
            }

            var forkDialog = app.SidebarDialogForTest;
            var forkDialogTitle = app.SidebarDialogTitleForTest;
            app.DismissSidebarDialogForTest();
            host.Settle();

            host.Click(newSessionButton.X + (newSessionButton.Width * 0.5f), newSessionButton.Y + (newSessionButton.Height * 0.5f));
            host.Settle();
            var plusMenuRows = host.FindAll("新建会话…", Role.MenuItem).Count;
            var dialogAfterNewSession = app.SidebarDialogForTest;
            sb.AppendLine(
                $"[SidebarBranchClicks] ForkDialog={forkDialog} '{forkDialogTitle}', PlusMenuRows={plusMenuRows}, NewSessionDialog={dialogAfterNewSession}");
            if ((forkDialog != "ForkWorkspace" && forkDialog != "Message") ||
                !string.Equals(forkDialogTitle, "并行分叉", StringComparison.Ordinal) ||
                plusMenuRows != 0 || dialogAfterNewSession != "None")
            {
                sb.AppendLine("  - Expected the fork button to open the parallel fork dialog and the new-session button to run without a dropdown menu");
                exitCode = 1;
            }
            CheckState(host, "Sidebar Branch Actions");

            // Regression: a receipt for a session the window still marks running - with no backend turn to take it - is
            // kept in the session's history and clears the stale mark, instead of being refused into the sender's durable
            // outbox where nothing would ever replay it.
            var receiptMarker = "receipt-while-marked-running-" + Guid.NewGuid().ToString("N")[..8];
            var receiptProbeTask = app.DeliverReceiptToMarkedRunningIdleSessionForTestAsync(receiptMarker);
            var receiptDeadline = DateTime.UtcNow.AddSeconds(20);
            while (!receiptProbeTask.IsCompleted && DateTime.UtcNow < receiptDeadline)
            {
                host.Advance(0.016);
                host.Pump();
                await Task.Delay(10).ConfigureAwait(false);
            }

            var receiptProbe = receiptProbeTask.IsCompletedSuccessfully
                ? receiptProbeTask.Result
                : "Kept=False";
            host.Settle();
            sb.AppendLine($"[ReceiptOnMarkedRunningSession] {receiptProbe}");
            const string receiptExpected =
                "Active=Kept=True InHistory=True SidebarRunning=False Background=False " +
                "Parked=Kept=True InHistory=True SidebarRunning=False Background=False ParkedRunning=False";
            if (!string.Equals(receiptProbe, receiptExpected, StringComparison.Ordinal))
            {
                sb.AppendLine("  - Expected a receipt for a session the window marks running but the backend has no turn for to be kept in the session history and every stale running mark cleared, on screen and parked alike");
                exitCode = 1;
            }

            sb.AppendLine($"[Result] ExitCode={exitCode}");
        }
        catch (Exception ex)
        {
            exitCode = 2;
            sb.AppendLine($"[Exception] {ex}");
        }
        finally
        {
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

    private static async Task<int> RunHeadlessBackendVerificationAsync(string? reportPath)
    {
        var sb = new StringBuilder();
        var exitCode = 0;
        var tempDir = Path.Combine(Path.GetTempPath(), "forge_backend_verify_" + Guid.NewGuid().ToString("N")[..8]);
        var repoDir = Path.Combine(tempDir, "gitrepo");
        Directory.CreateDirectory(tempDir);
        var fakeBinDir = PrepareFakeCliBin(tempDir);
        var fakeGh = Path.Combine(fakeBinDir, OperatingSystem.IsWindows() ? "gh.exe" : "gh");
        var fakeCliLog = Path.Combine(tempDir, "fake-cli.log");

        try
        {
            // Write AES-GCM encrypted provider-secrets.json + provider-secrets.key (matching Forge.App EncryptedSidecarFile)
            var keyBytes = new byte[32];
            RandomNumberGenerator.Fill(keyBytes);
            await File.WriteAllBytesAsync(Path.Combine(tempDir, "provider-secrets.key"), keyBytes).ConfigureAwait(false);
            var nonce = new byte[12];
            RandomNumberGenerator.Fill(nonce);
            var plainSecret = Encoding.UTF8.GetBytes("sk-forge-verify-synthetic-secret");
            var cipher = new byte[plainSecret.Length];
            var tag = new byte[16];
            using (var aes = new AesGcm(keyBytes, 16))
            {
                aes.Encrypt(nonce, plainSecret, cipher, tag);
            }

            var secretsJson = "{\"entries\":{\"sec-ds\":{\"nonce\":\"" + Convert.ToBase64String(nonce) + "\",\"tag\":\"" + Convert.ToBase64String(tag) + "\",\"data\":\"" + Convert.ToBase64String(cipher) + "\"}}}";
            await File.WriteAllTextAsync(Path.Combine(tempDir, "provider-secrets.json"), secretsJson, Encoding.UTF8).ConfigureAwait(false);

            var settingsPath = Path.Combine(tempDir, "settings.json");
            await File.WriteAllTextAsync(settingsPath, """
            {
              "providers": {
                "defaultId": "p-deepseek",
                "items": [
                  {
                    "id": "p-deepseek",
                    "name": "DeepSeek",
                    "protocol": "openai-compatible",
                    "baseUrl": "https://api.deepseek.com",
                    "model": "deepseek-chat",
                    "models": ["deepseek-reasoner"],
                    "thinking": "medium",
                    "auth": {
                      "kind": "api-key",
                      "secretRef": "sec-ds"
                    }
                  }
                ]
              },
              "preferences": {
                "language": "zh-Hans"
              }
            }
            """, Encoding.UTF8).ConfigureAwait(false);

            var workspaceDir = Directory.GetCurrentDirectory();
            var paths = Forge.App.Backend.ForgeAppPaths.Create(tempDir, workspaceDir);
            await using (var backend = new Forge.App.Backend.ForgeBackendService(paths))
            {
                var providers = backend.LoadProviders();
                var readyCount = providers.Models.Count(m => m.IsConfigured);
                sb.AppendLine($"[Providers] Count={providers.Models.Count}, Ready={readyCount}, DefaultIdx={providers.DefaultModelIndex}, Summary={providers.StatusSummary}");
                if (providers.Models.Count != 2 || readyCount != 2)
                {
                    sb.AppendLine("  - Expected 2 parsed & AES-GCM decrypted configured models from settings.json + provider-secrets.json");
                    exitCode = 1;
                }

                var snapshots = await backend.LoadProjectsAndSessionsAsync().ConfigureAwait(false);
                var project = snapshots[0].Project;
                _ = await backend.CreateSessionAsync(project, "Verify Secondary Session").ConfigureAwait(false);
                var session = await backend.CreateSessionAsync(project, "Phase 3 实库验证会话").ConfigureAwait(false);
                await backend.AppendMessageAsync(session.Id, Forge.Abstractions.ChatMessage.User("你好 FORGE，检查当前工作区")).ConfigureAwait(false);
                await backend.AppendMessageAsync(session.Id, Forge.Abstractions.ChatMessage.Assistant("已连接真实 `forge.db` 持久化层。"), "deepseek-chat").ConfigureAwait(false);
                var todo = await backend.AddTodoAsync(session.Id, "验证 SQLite Todo 持久化").ConfigureAwait(false);
                await backend.ToggleTodoStatusAsync(session.Id, todo).ConfigureAwait(false);

                var msgs = await backend.LoadSessionMessagesAsync(session.Id).ConfigureAwait(false);
                var todos = await backend.LoadTodosAsync(session.Id).ConfigureAwait(false);
                var git = await backend.LoadGitChangesAsync(workspaceDir).ConfigureAwait(false);
                sb.AppendLine($"[SQLite] Projects={snapshots.Count}, Messages={msgs.Count}, Todos={todos.Count} (Done={todos[0].Status == Forge.Abstractions.TodoStatus.Done})");
                sb.AppendLine($"[Git] Branch={git.Branch ?? "(none)"}, ChangedEntries={git.Entries.Count}, Error={git.Error ?? "none"}");
                if (msgs.Count != 2 || todos.Count != 1 || todos[0].Status != Forge.Abstractions.TodoStatus.Done)
                {
                    sb.AppendLine("  - Expected persisted 2 messages and 1 completed todo in forge.db");
                    exitCode = 1;
                }

                // Phase 3.3: Verify SettingsStore AES-GCM round-trip, Theme persistence, and Project/Session CRUD
                var saveRes = Forge.App.Backend.ForgeSettingsStore.SaveProvider(
                    settingsPath,
                    tempDir,
                    new Forge.App.Backend.ForgeEditableProvider(
                        Id: "p-phase33-test",
                        Name: "Phase33 Test",
                        Protocol: "openai-completions",
                        BaseUrl: "https://api.example.com/v1",
                        DefaultModel: "test-model-33",
                        Thinking: "high",
                        SecretRef: null,
                        HasStoredSecret: false,
                        ApiKeyEnv: null,
                        IsDefault: false),
                    newApiKey: "sk-phase33-roundtrip-secret",
                    setAsDefault: false);
                var afterSave = backend.LoadProviders();
                var themeSave = Forge.App.Backend.ForgeSettingsStore.SaveThemePreference(settingsPath, isDark: true);
                var loadedPrefs = Forge.App.Backend.ForgeSettingsStore.LoadPreferences(settingsPath);
                var delRes = Forge.App.Backend.ForgeSettingsStore.DeleteProvider(settingsPath, tempDir, "p-phase33-test");
                var afterDel = backend.LoadProviders();
                var renameRes = await backend.RenameSessionAsync(session.Id, "Phase 3.3 重命名验证会话").ConfigureAwait(false);
                var addProjRes = await backend.AddProjectAsync(tempDir, "TempVerifyProj").ConfigureAwait(false);
                var remProjOk = addProjRes.Project is not null && (await backend.RemoveProjectAsync(addProjRes.Project.Id).ConfigureAwait(false)).Ok;
                sb.AppendLine($"[Phase3.3Store] SaveOk={saveRes.Ok}, AfterSaveReady={afterSave.Models.Count(m => m.IsConfigured)}, ThemeMode={loadedPrefs.ThemeMode}, DelOk={delRes.Ok}, AfterDelReady={afterDel.Models.Count(m => m.IsConfigured)}, RenameOk={renameRes.Ok}, ProjCrudOk={addProjRes.Ok && remProjOk}");
                if (!saveRes.Ok || afterSave.Models.Count(m => m.IsConfigured) != 3 || !themeSave.Ok || loadedPrefs.ThemeMode != 1 || !delRes.Ok || afterDel.Models.Count(m => m.IsConfigured) != 2 || !renameRes.Ok || !addProjRes.Ok || !remProjOk)
                {
                    sb.AppendLine("  - Expected Phase 3.3 SettingsStore AES-GCM round-trip, Theme persistence, and Project/Session CRUD to succeed");
                    exitCode = 1;
                }

                // Changes document, review surface backend and review routing against an isolated temporary git repository.
                Directory.CreateDirectory(repoDir);
                var gitCli = new Forge.Workspace.GitCli();
                await gitCli.RunAsync(repoDir, ["init", "-b", "main"]).ConfigureAwait(false);
                await gitCli.RunAsync(repoDir, ["config", "user.email", "verify@example.com"]).ConfigureAwait(false);
                await gitCli.RunAsync(repoDir, ["config", "user.name", "Verify"]).ConfigureAwait(false);
                var notePath = Path.Combine(repoDir, "note.md");
                var noteOriginal = "# Title\n\nline1\nline2\nline3\nline4\nline5\nline6\nline7\nline8\nline9\nline10\n";
                var noteChanged = "# Title\n\nline1\nline2\nline3\nline4\nline5\nline6\nline7\nline8\nline9\nline10 changed\nline11\n";
                var guidePath = Path.Combine(repoDir, "guide.md");
                var guideOriginal = "# Guide\n\nintro paragraph\n\nfirst block\n\nsecond block\n\nthird block\n\ntarget old\n\nfourth block\n\nfifth block\n\nsixth block\n\ntail paragraph\n";
                var guideChanged = "# Guide\n\nintro paragraph\n\nfirst block\n\nsecond block\n\nthird block\n\ntarget new\n\nfourth block\n\nfifth block\n\nsixth block\n\ntail paragraph\n";
                var pngBefore = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
                var pngAfter = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
                static string FoldFixtureText(bool changed)
                {
                    var builder = new StringBuilder();
                    for (var line = 1; line <= 40; line++)
                    {
                        if (line > 1)
                        {
                            builder.Append('\n');
                        }

                        builder.Append("row ").Append(line.ToString("00", System.Globalization.CultureInfo.InvariantCulture));
                        if (changed && (line == 13 || line == 25))
                        {
                            builder.Append(" changed");
                        }
                    }

                    builder.Append('\n');
                    return builder.ToString();
                }

                var foldPath = Path.Combine(repoDir, "foldtest.txt");
                await File.WriteAllTextAsync(notePath, noteOriginal, Encoding.UTF8).ConfigureAwait(false);
                await File.WriteAllTextAsync(guidePath, guideOriginal, Encoding.UTF8).ConfigureAwait(false);
                await File.WriteAllTextAsync(foldPath, FoldFixtureText(changed: false), Encoding.UTF8).ConfigureAwait(false);
                await File.WriteAllBytesAsync(Path.Combine(repoDir, "dot.png"), pngBefore).ConfigureAwait(false);
                await gitCli.RunAsync(repoDir, ["add", "."]).ConfigureAwait(false);
                await gitCli.RunAsync(repoDir, ["commit", "-m", "initial"]).ConfigureAwait(false);
                await gitCli.RunAsync(repoDir, ["branch", "feature/one"]).ConfigureAwait(false);
                await gitCli.RunAsync(repoDir, ["commit", "--allow-empty", "-m", "second"]).ConfigureAwait(false);
                var headSha = await gitCli.RevParseAsync(repoDir, "HEAD").ConfigureAwait(false);
                await File.WriteAllTextAsync(notePath, noteChanged, Encoding.UTF8).ConfigureAwait(false);
                await File.WriteAllTextAsync(guidePath, guideChanged, Encoding.UTF8).ConfigureAwait(false);
                await File.WriteAllTextAsync(foldPath, FoldFixtureText(changed: true), Encoding.UTF8).ConfigureAwait(false);
                await File.WriteAllBytesAsync(Path.Combine(repoDir, "dot.png"), pngAfter).ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.Combine(repoDir, "new.txt"), "new file line\n", Encoding.UTF8).ConfigureAwait(false);

                var docSnapshot = await backend
                    .LoadChangesDocumentFilesAsync(repoDir, headSha, null, includeUntracked: true, ignoreWhitespace: false)
                    .ConfigureAwait(false);
                var noteDoc = docSnapshot.Files.FirstOrDefault(f => string.Equals(f.Path, "note.md", StringComparison.Ordinal));
                var imageDoc = docSnapshot.Files.FirstOrDefault(f => string.Equals(f.Path, "dot.png", StringComparison.Ordinal));
                var newDoc = docSnapshot.Files.FirstOrDefault(f => string.Equals(f.Path, "new.txt", StringComparison.Ordinal));
                var fullNote = await backend.LoadFullScopedDiffAsync(repoDir, "note.md", headSha, null, includeUntracked: true, ignoreWhitespace: false).ConfigureAwait(false);
                var imageSides = await backend.LoadImageSidesAsync(repoDir, "dot.png", null, "M", headSha, null).ConfigureAwait(false);
                var imageRead = await backend.ReadWorkspaceImageAsync(repoDir, Path.Combine(repoDir, "dot.png")).ConfigureAwait(false);
                var outsidePath = Path.Combine(tempDir, "outside.png");
                await File.WriteAllBytesAsync(outsidePath, pngBefore).ConfigureAwait(false);
                var outsideRead = await backend.ReadWorkspaceImageAsync(repoDir, outsidePath).ConfigureAwait(false);
                var fullLineCount = fullNote is { Hunks.Count: > 0 } ? fullNote.Hunks[0].Lines.Count : -1;
                sb.AppendLine($"[ChangesDocBackend] Files={docSnapshot.Files.Count}, NoteBlocks={noteDoc?.Blocks.Count ?? -1}, NewBlocks={newDoc?.Blocks.Count ?? -1}, FullLines={fullLineCount}, ImageSides={(imageSides.Before is not null && imageSides.After is not null)}, ImageBytes={imageRead.Bytes?.Length ?? 0}, OutsideRejected={outsideRead.Bytes is null && outsideRead.Error is not null}");
                if (docSnapshot.Error is not null
                    || docSnapshot.Files.Count < 3
                    || noteDoc is null || noteDoc.Blocks.Count < 1 || noteDoc.Fingerprint.Length == 0
                    || newDoc is null || newDoc.Blocks.Count < 1
                    || imageDoc is null || !imageDoc.IsBinary
                    || fullNote is null || fullNote.Hunks.Count != 1 || fullNote.Hunks[0].Lines.Count < 12
                    || imageSides.Before is null || imageSides.After is null || imageSides.Before.AsSpan().SequenceEqual(imageSides.After)
                    || imageRead.Bytes is null || imageRead.Bytes.Length != pngAfter.Length
                    || outsideRead.Bytes is not null || outsideRead.Error is null)
                {
                    sb.AppendLine("  - Expected changes document snapshot, full context, image sides and bounded image read to work");
                    exitCode = 1;
                }

                var blockRevert = await backend
                    .RevertChangeBlockAsync(repoDir, "note.md", 0, headSha, null, includeUntracked: true, ignoreWhitespace: false)
                    .ConfigureAwait(false);
                var afterBlockRevert = await File.ReadAllTextAsync(notePath, Encoding.UTF8).ConfigureAwait(false);
                var blockUndo = blockRevert.Receipt is { } receipt
                    ? await Forge.App.Backend.ForgeBackendService.UndoRevertFileAsync(receipt).ConfigureAwait(false)
                    : Forge.Workspace.UndoOutcome.FileChanged;
                var afterBlockUndo = await File.ReadAllTextAsync(notePath, Encoding.UTF8).ConfigureAwait(false);
                sb.AppendLine($"[ChangesDocRevert] BlockOk={blockRevert.Succeeded}, Restored={string.Equals(afterBlockRevert, noteOriginal, StringComparison.Ordinal)}, Undo={blockUndo}, UndoRestored={string.Equals(afterBlockUndo, noteChanged, StringComparison.Ordinal)}");
                if (!blockRevert.Succeeded
                    || !string.Equals(afterBlockRevert, noteOriginal, StringComparison.Ordinal)
                    || blockUndo != Forge.Workspace.UndoOutcome.Restored
                    || !string.Equals(afterBlockUndo, noteChanged, StringComparison.Ordinal))
                {
                    sb.AppendLine("  - Expected block revert to restore the original line and undo to bring the change back");
                    exitCode = 1;
                }

                var reviewRootA = await backend.CreateSessionAsync(project, "Verify Review Root A").ConfigureAwait(false);
                var reviewRootB = await backend.CreateSessionAsync(project, "Verify Review Root B").ConfigureAwait(false);
                var resolvedActive = await backend.ResolveReviewTargetSessionAsync(reviewRootB.Id).ConfigureAwait(false);
                await backend.ArchiveSessionAsync(reviewRootA.Id).ConfigureAwait(false);
                var resolvedArchived = await backend.ResolveReviewTargetSessionAsync(reviewRootA.Id).ConfigureAwait(false);
                var workDraft = await backend
                    .AddReviewDraftOnSideAsync(repoDir, reviewRootB.Id, "note.md", 11, 11, "verify draft", Forge.Workspace.ReviewCommentSide.Worktree, null, clampToWorktree: true)
                    .ConfigureAwait(false);
                var updatedDraft = await backend.UpdateReviewDraftBodyAsync(workDraft.Id, "verify draft updated").ConfigureAwait(false);
                var baseDraft = await backend
                    .AddReviewDraftOnSideAsync(repoDir, reviewRootB.Id, "note.md", 1, 1, "verify base note", Forge.Workspace.ReviewCommentSide.Base, headSha, clampToWorktree: true)
                    .ConfigureAwait(false);
                var baseRejected = false;
                try
                {
                    await backend
                        .AddReviewDraftOnSideAsync(repoDir, reviewRootB.Id, "note.md", 1, 1, "bad base", Forge.Workspace.ReviewCommentSide.Base, null, clampToWorktree: true)
                        .ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    baseRejected = true;
                }

                var loadedDrafts = await backend.LoadReviewsAsync(repoDir, reviewRootB.Id).ConfigureAwait(false);
                var updatedFound = loadedDrafts.FirstOrDefault(c => c.Id == workDraft.Id);
                var baseFound = loadedDrafts.FirstOrDefault(c => c.Id == baseDraft.Id);
                var reassigned = await backend.ReassignReviewSessionAsync([workDraft.Id], reviewRootA.Id).ConfigureAwait(false);
                var movedDrafts = await backend.LoadReviewsAsync(repoDir, reviewRootA.Id).ConfigureAwait(false);
                var movedFound = movedDrafts.FirstOrDefault(c => c.Id == workDraft.Id);
                var guide = await backend.LoadLatestReviewGuideAsync(repoDir, reviewRootB.Id).ConfigureAwait(false);
                sb.AppendLine($"[ReviewBackend] ActiveTarget={resolvedActive?.Id == reviewRootB.Id}, ArchivedFallback={resolvedArchived is { Status: Forge.Abstractions.SessionStatus.Active } && resolvedArchived.Id != reviewRootA.Id}, DraftAnchor={(workDraft.Anchor is not null)}, DraftUpdated={updatedDraft && updatedFound?.Body == "verify draft updated"}, BaseSide={baseDraft.Side == Forge.Workspace.ReviewCommentSide.Base && baseDraft.BaseCommit == headSha && baseDraft.Anchor is null}, BaseRejected={baseRejected}, Reassigned={reassigned == 1 && movedFound is not null}, GuideNull={guide is null}");
                if (resolvedActive?.Id != reviewRootB.Id
                    || resolvedArchived is not { Status: Forge.Abstractions.SessionStatus.Active }
                    || resolvedArchived.Id == reviewRootA.Id
                    || workDraft.Anchor is null
                    || !updatedDraft
                    || updatedFound?.Body != "verify draft updated"
                    || baseDraft.Side != Forge.Workspace.ReviewCommentSide.Base
                    || baseDraft.BaseCommit != headSha
                    || baseDraft.Anchor is not null
                    || !baseRejected
                    || reassigned != 1
                    || movedFound is null
                    || guide is not null)
                {
                    sb.AppendLine("  - Expected review routing, draft anchoring/update, base-side requirement and session reassignment to work");
                    exitCode = 1;
                }

                var cleanA = await backend.DeleteSessionAsync(reviewRootA.Id).ConfigureAwait(false);
                await backend.ArchiveSessionAsync(reviewRootB.Id).ConfigureAwait(false);
                var cleanB = await backend.DeleteSessionAsync(reviewRootB.Id).ConfigureAwait(false);
                if (!cleanA.Ok || !cleanB.Ok)
                {
                    sb.AppendLine($"[VerifyCleanup] RootA={cleanA.Ok}, RootB={cleanB.Ok}");
                    exitCode = 1;
                }

                // Read-only gh/glab CLI smoke: reads the branch's PR (null when none), probes glab, and validates bad input
                // without opening or mutating any remote pull request.
                var cliPr = await backend.ReadPullRequestAsync(workspaceDir).ConfigureAwait(false);
                var cliGlab = await backend.IsGlabAvailableAsync(workspaceDir).ConfigureAwait(false);
                var badTitle = await backend.CreatePullRequestAsync(workspaceDir, " ", "body", "main", "feature", false).ConfigureAwait(false);
                var badBase = await backend.CreatePullRequestAsync(workspaceDir, "title", "body", "-bad", "feature", false).ConfigureAwait(false);
                var badMr = await backend.CreateMergeRequestAsync(workspaceDir, " ", "body", "main", "feature", false).ConfigureAwait(false);
                sb.AppendLine($"[PullRequestCli] Read={(cliPr is null ? "null" : "#" + cliPr.Number.ToString(System.Globalization.CultureInfo.InvariantCulture))}, Glab={cliGlab}, EmptyTitleRejected={!badTitle.Ok}, InvalidBaseRejected={!badBase.Ok}, EmptyMrRejected={!badMr.Ok}");
                if (badTitle.Ok || badBase.Ok || badMr.Ok)
                {
                    sb.AppendLine("  - Expected invalid PR/MR input to be rejected before invoking gh/glab");
                    exitCode = 1;
                }

                // Offline PR/MR flows: run the real backend against fake gh/glab executables built from this assembly.
                var savedPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                var savedCliLog = Environment.GetEnvironmentVariable("FORGE_FAKE_CLI_LOG");
                var cliPrefs = ForgeSettingsStore.LoadPreferencesSnapshot(settingsPath);
                try
                {
                    Loc.Instance.Apply("zh-Hans");
                    var cliPrefsSaved = ForgeSettingsStore.SavePreferencesSnapshot(
                        settingsPath,
                        cliPrefs with { GitGhPath = fakeGh });
                    Environment.SetEnvironmentVariable("PATH", fakeBinDir + Path.PathSeparator + savedPath);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_CLI_LOG", fakeCliLog);
                    if (!cliPrefsSaved.Ok)
                    {
                        sb.AppendLine("  - Could not save the fake gh path preference: " + cliPrefsSaved.Message);
                        exitCode = 1;
                    }

                    Environment.SetEnvironmentVariable(
                        "FORGE_FAKE_PR_VIEW_JSON",
                        "{\"number\":42,\"url\":\"https://github.com/verify/repo/pull/42\",\"state\":\"OPEN\","
                        + "\"title\":\"Verify PR\",\"body\":\"Verify body\",\"headRefName\":\"feature/one\","
                        + "\"baseRefName\":\"main\",\"headRefOid\":\"abc123\",\"isDraft\":true,\"isCrossRepository\":false}");
                    var fakePr = await backend.ReadPullRequestAsync(workspaceDir).ConfigureAwait(false);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_VIEW_JSON", null);
                    var fakeGlabAvailable = await backend.IsGlabAvailableAsync(workspaceDir).ConfigureAwait(false);
                    var fakePrReadOk = fakePr is
                    {
                        Number: 42,
                        State: Forge.Workspace.GhPullRequestState.Open,
                        IsDraft: true,
                        HeadRefName: "feature/one",
                        BaseRefName: "main",
                    }
                        && string.Equals(fakePr.Url, "https://github.com/verify/repo/pull/42", StringComparison.Ordinal);

                    var prTitle = " Verified PR title ";
                    var prBody = "Verified PR body\nsecond line";
                    var prCreate = await backend
                        .CreatePullRequestAsync(workspaceDir, prTitle, prBody, "main", "feature/one", draft: true)
                        .ConfigureAwait(false);
                    var prCalls = ReadFakeCliLog(fakeCliLog);
                    var prCreateCall = prCalls.LastOrDefault(static call =>
                        call.Args.Length >= 2 && call.Args[0] == "pr" && call.Args[1] == "create");
                    var prCreateBodyFile = prCreateCall is null ? null : ReadFakeOptionValue(prCreateCall.Args, "--body-file");
                    var prCreateOk = prCreate.Ok
                        && string.Equals(prCreate.Message, "已打开 PR #42。", StringComparison.Ordinal)
                        && prCreateCall is not null
                        && string.Equals(ReadFakeOptionValue(prCreateCall.Args, "--title"), "Verified PR title", StringComparison.Ordinal)
                        && string.Equals(ReadFakeOptionValue(prCreateCall.Args, "--base"), "main", StringComparison.Ordinal)
                        && string.Equals(ReadFakeOptionValue(prCreateCall.Args, "--head"), "feature/one", StringComparison.Ordinal)
                        && string.Equals(prCreateCall.Body, prBody, StringComparison.Ordinal)
                        && Array.IndexOf(prCreateCall.Args, "--draft") >= 0
                        && prCreateBodyFile is not null
                        && !File.Exists(prCreateBodyFile);

                    var prCreatePlain = await backend
                        .CreatePullRequestAsync(workspaceDir, "Plain PR title", "Plain body", "main", "feature/one", draft: false)
                        .ConfigureAwait(false);
                    var plainCall = ReadFakeCliLog(fakeCliLog).LastOrDefault(static call =>
                        call.Args.Length >= 2 && call.Args[0] == "pr" && call.Args[1] == "create"
                        && ReadFakeOptionValue(call.Args, "--title") == "Plain PR title");
                    var prPlainOk = prCreatePlain.Ok
                        && plainCall is not null
                        && string.Equals(plainCall.Body, "Plain body", StringComparison.Ordinal)
                        && Array.IndexOf(plainCall.Args, "--draft") < 0;

                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_CREATE_OUTPUT", "https://github.com/verify/repo/pull/");
                    var prNoNumber = await backend
                        .CreatePullRequestAsync(workspaceDir, "No number PR", "Body", "main", "feature/one", draft: false)
                        .ConfigureAwait(false);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_CREATE_OUTPUT", null);

                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_CREATE_FAIL", "simulated gh pr create failure");
                    var prFail = await backend
                        .CreatePullRequestAsync(workspaceDir, "Failing PR", "Body", "main", "feature/one", draft: false)
                        .ConfigureAwait(false);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_CREATE_FAIL", null);
                    var failCall = ReadFakeCliLog(fakeCliLog).LastOrDefault(static call =>
                        call.Args.Length >= 2 && call.Args[0] == "pr" && call.Args[1] == "create"
                        && ReadFakeOptionValue(call.Args, "--title") == "Failing PR");
                    var failBodyFile = failCall is null ? null : ReadFakeOptionValue(failCall.Args, "--body-file");
                    var prFailureOk = !prFail.Ok
                        && string.Equals(prFail.Message, "创建 PR 失败：simulated gh pr create failure", StringComparison.Ordinal)
                        && failBodyFile is not null
                        && !File.Exists(failBodyFile);
                    var prNoNumberOk = !prNoNumber.Ok
                        && string.Equals(prNoNumber.Message, "PR 已创建，但 gh 没有输出编号，请在浏览器中确认。", StringComparison.Ordinal);

                    var mrBody = "Verified MR body";
                    var mrCreate = await backend
                        .CreateMergeRequestAsync(workspaceDir, " Verified MR title ", mrBody, "main", "feature/one", draft: true)
                        .ConfigureAwait(false);
                    var mrCall = ReadFakeCliLog(fakeCliLog).LastOrDefault(static call =>
                        call.Args.Length >= 2 && call.Args[0] == "mr" && call.Args[1] == "create");
                    var mrCreateOk = mrCreate.Ok
                        && string.Equals(mrCreate.Message, "合并请求已创建。", StringComparison.Ordinal)
                        && mrCall is not null
                        && string.Equals(ReadFakeOptionValue(mrCall.Args, "--title"), "Verified MR title", StringComparison.Ordinal)
                        && string.Equals(ReadFakeOptionValue(mrCall.Args, "--target-branch"), "main", StringComparison.Ordinal)
                        && string.Equals(ReadFakeOptionValue(mrCall.Args, "--source-branch"), "feature/one", StringComparison.Ordinal)
                        && string.Equals(mrCall.Body, mrBody, StringComparison.Ordinal)
                        && Array.IndexOf(mrCall.Args, "--yes") >= 0
                        && Array.IndexOf(mrCall.Args, "--draft") >= 0;

                    Environment.SetEnvironmentVariable("FORGE_FAKE_MR_CREATE_FAIL", "simulated glab failure");
                    var mrFail = await backend
                        .CreateMergeRequestAsync(workspaceDir, "Failing MR", "Body", "main", "feature/one", draft: false)
                        .ConfigureAwait(false);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_MR_CREATE_FAIL", null);
                    var mrFailureOk = !mrFail.Ok
                        && string.Equals(mrFail.Message, "创建合并请求失败：simulated glab failure", StringComparison.Ordinal);

                    var readyOk = await backend.MarkPullRequestReadyAsync(workspaceDir, 42).ConfigureAwait(false);
                    var readyCall = ReadFakeCliLog(fakeCliLog).LastOrDefault(static call =>
                        call.Args.Length >= 2 && call.Args[0] == "pr" && call.Args[1] == "ready");
                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_STATE_FAIL", "pull request is already ready");
                    var readyAlready = await backend.MarkPullRequestReadyAsync(workspaceDir, 42).ConfigureAwait(false);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_STATE_FAIL", "simulated gh ready failure");
                    var readyFail = await backend.MarkPullRequestReadyAsync(workspaceDir, 42).ConfigureAwait(false);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_STATE_FAIL", null);
                    var reopenOk = await backend.ReopenPullRequestAsync(workspaceDir, 42).ConfigureAwait(false);
                    var reopenCall = ReadFakeCliLog(fakeCliLog).LastOrDefault(static call =>
                        call.Args.Length >= 2 && call.Args[0] == "pr" && call.Args[1] == "reopen");
                    var prStateOk = readyOk.Ok
                        && string.Equals(readyOk.Message, "PR #42 已可评审。", StringComparison.Ordinal)
                        && readyCall is not null
                        && readyCall.Args.Length == 3
                        && readyCall.Args[2] == "42"
                        && readyAlready.Ok
                        && string.Equals(readyAlready.Message, "PR #42 已可评审。", StringComparison.Ordinal)
                        && !readyFail.Ok
                        && string.Equals(readyFail.Message, "标记为可评审失败：simulated gh ready failure", StringComparison.Ordinal)
                        && reopenOk.Ok
                        && string.Equals(reopenOk.Message, "PR #42 已重新打开。", StringComparison.Ordinal)
                        && reopenCall is not null
                        && reopenCall.Args.Length == 3
                        && reopenCall.Args[2] == "42";

                    var zhNoTitle = await backend.CreatePullRequestAsync(workspaceDir, " ", "body", "main", "feature", false).ConfigureAwait(false);
                    var zhBadBase = await backend.CreatePullRequestAsync(workspaceDir, "title", "body", "-bad", "feature", false).ConfigureAwait(false);
                    var zhBadHead = await backend.CreatePullRequestAsync(workspaceDir, "title", "body", "main", "-bad", false).ConfigureAwait(false);
                    var zhMrNoTitle = await backend.CreateMergeRequestAsync(workspaceDir, " ", "body", "main", "feature", false).ConfigureAwait(false);
                    var zhMrBadBranches = await backend.CreateMergeRequestAsync(workspaceDir, "title", "body", "main", "-bad", false).ConfigureAwait(false);
                    var zhInvalidNumber = await backend.MarkPullRequestReadyAsync(workspaceDir, 0).ConfigureAwait(false);
                    var zhLocalizedOk = string.Equals(zhNoTitle.Message, "PR 需要标题。", StringComparison.Ordinal)
                        && string.Equals(zhBadBase.Message, "'-bad' 不是有效的目标分支。", StringComparison.Ordinal)
                        && string.Equals(zhBadHead.Message, "'-bad' 不是有效的源分支。", StringComparison.Ordinal)
                        && string.Equals(zhMrNoTitle.Message, "合并请求需要标题。", StringComparison.Ordinal)
                        && string.Equals(zhMrBadBranches.Message, "合并请求需要有效的目标分支和源分支。", StringComparison.Ordinal)
                        && string.Equals(zhInvalidNumber.Message, "PR 编号无效。", StringComparison.Ordinal);

                    Loc.Instance.Apply("en");
                    var enCreate = await backend.CreatePullRequestAsync(workspaceDir, "English PR", "Body", "main", "feature/one", false).ConfigureAwait(false);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_CREATE_OUTPUT", "not-a-url");
                    var enNoNumber = await backend.CreatePullRequestAsync(workspaceDir, "English no number", "Body", "main", "feature/one", false).ConfigureAwait(false);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_CREATE_OUTPUT", null);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_CREATE_FAIL", "simulated gh pr create failure");
                    var enPrFail = await backend.CreatePullRequestAsync(workspaceDir, "English failure", "Body", "main", "feature/one", false).ConfigureAwait(false);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_CREATE_FAIL", null);
                    var enNoTitle = await backend.CreatePullRequestAsync(workspaceDir, " ", "body", "main", "feature", false).ConfigureAwait(false);
                    var enBadBase = await backend.CreatePullRequestAsync(workspaceDir, "title", "body", "-bad", "feature", false).ConfigureAwait(false);
                    var enBadHead = await backend.CreatePullRequestAsync(workspaceDir, "title", "body", "main", "-bad", false).ConfigureAwait(false);
                    var enMr = await backend.CreateMergeRequestAsync(workspaceDir, "English MR", "Body", "main", "feature/one", true).ConfigureAwait(false);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_MR_CREATE_FAIL", "simulated glab failure");
                    var enMrFail = await backend.CreateMergeRequestAsync(workspaceDir, "English MR failure", "Body", "main", "feature/one", false).ConfigureAwait(false);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_MR_CREATE_FAIL", null);
                    var enMrNoTitle = await backend.CreateMergeRequestAsync(workspaceDir, " ", "body", "main", "feature", false).ConfigureAwait(false);
                    var enMrBadBranches = await backend.CreateMergeRequestAsync(workspaceDir, "title", "body", "main", "-bad", false).ConfigureAwait(false);
                    var enInvalidNumber = await backend.ReopenPullRequestAsync(workspaceDir, 0).ConfigureAwait(false);
                    var enReady = await backend.MarkPullRequestReadyAsync(workspaceDir, 42).ConfigureAwait(false);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_STATE_FAIL", "pull request is already ready");
                    var enReadyAlready = await backend.MarkPullRequestReadyAsync(workspaceDir, 42).ConfigureAwait(false);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_STATE_FAIL", "simulated gh ready failure");
                    var enReadyFail = await backend.MarkPullRequestReadyAsync(workspaceDir, 42).ConfigureAwait(false);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_STATE_FAIL", null);
                    var enReopen = await backend.ReopenPullRequestAsync(workspaceDir, 42).ConfigureAwait(false);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_STATE_FAIL", "simulated gh reopen failure");
                    var enReopenFail = await backend.ReopenPullRequestAsync(workspaceDir, 42).ConfigureAwait(false);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_STATE_FAIL", null);
                    var enLocalizedOk = enCreate.Ok
                        && string.Equals(enCreate.Message, "Opened pull request #42.", StringComparison.Ordinal)
                        && !enNoNumber.Ok
                        && string.Equals(enNoNumber.Message, "The pull request was created, but gh printed no address for it. Open it in the browser to check.", StringComparison.Ordinal)
                        && !enPrFail.Ok
                        && string.Equals(enPrFail.Message, "Could not create the pull request: simulated gh pr create failure", StringComparison.Ordinal)
                        && !enNoTitle.Ok
                        && string.Equals(enNoTitle.Message, "A pull request needs a title.", StringComparison.Ordinal)
                        && !enBadBase.Ok
                        && string.Equals(enBadBase.Message, "'-bad' is not a valid base branch.", StringComparison.Ordinal)
                        && !enBadHead.Ok
                        && string.Equals(enBadHead.Message, "'-bad' is not a valid head branch.", StringComparison.Ordinal)
                        && enMr.Ok
                        && string.Equals(enMr.Message, "The merge request is open.", StringComparison.Ordinal)
                        && !enMrFail.Ok
                        && string.Equals(enMrFail.Message, "Could not create the merge request: simulated glab failure", StringComparison.Ordinal)
                        && !enMrNoTitle.Ok
                        && string.Equals(enMrNoTitle.Message, "A merge request needs a title.", StringComparison.Ordinal)
                        && !enMrBadBranches.Ok
                        && string.Equals(enMrBadBranches.Message, "A merge request needs a valid base branch and head branch.", StringComparison.Ordinal)
                        && !enInvalidNumber.Ok
                        && string.Equals(enInvalidNumber.Message, "That is not a pull request number.", StringComparison.Ordinal)
                        && enReady.Ok
                        && string.Equals(enReady.Message, "PR #42 is ready for review.", StringComparison.Ordinal)
                        && enReadyAlready.Ok
                        && string.Equals(enReadyAlready.Message, "PR #42 is ready for review.", StringComparison.Ordinal)
                        && !enReadyFail.Ok
                        && string.Equals(enReadyFail.Message, "Could not mark it ready: simulated gh ready failure", StringComparison.Ordinal)
                        && enReopen.Ok
                        && string.Equals(enReopen.Message, "PR #42 is open again.", StringComparison.Ordinal)
                        && !enReopenFail.Ok
                        && string.Equals(enReopenFail.Message, "Could not reopen the pull request: simulated gh reopen failure", StringComparison.Ordinal);

                    sb.AppendLine($"[PullRequestFakeCli] Read={fakePrReadOk}, Glab={fakeGlabAvailable}, Create={prCreateOk}, Plain={prPlainOk}, MissingNumber={prNoNumberOk}, CreateFailure={prFailureOk}, MergeRequest={mrCreateOk}, MergeFailure={mrFailureOk}, State={prStateOk}");
                    sb.AppendLine($"[PullRequestLocalization] Zh={zhLocalizedOk}, En={enLocalizedOk}");
                    if (!fakePrReadOk
                        || !fakeGlabAvailable
                        || !prCreateOk
                        || !prPlainOk
                        || !prNoNumberOk
                        || !prFailureOk
                        || !mrCreateOk
                        || !mrFailureOk
                        || !prStateOk
                        || !zhLocalizedOk
                        || !enLocalizedOk)
                    {
                        sb.AppendLine("  - Expected offline fake gh/glab PR/MR create, draft, failure, number parsing, temp cleanup, state transitions and zh-Hans/en result messages");
                        exitCode = 1;
                    }
                }
                finally
                {
                    Loc.Instance.Apply("zh-Hans");
                    Environment.SetEnvironmentVariable("PATH", savedPath);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_CLI_LOG", savedCliLog);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_VIEW_JSON", null);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_CREATE_FAIL", null);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_CREATE_OUTPUT", null);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_PR_STATE_FAIL", null);
                    Environment.SetEnvironmentVariable("FORGE_FAKE_MR_CREATE_FAIL", null);
                    _ = ForgeSettingsStore.SavePreferencesSnapshot(settingsPath, cliPrefs);
                }
            }

            using var app = new ForgeWorkbenchPrototypeApp(tempDir, workspaceDir);
            using var host = new HeadlessHost(app, new HeadlessOptions
            {
                Title = "Forge Phase 3 Live Backend Verify",
                Width = 1440,
                Height = 900,
                MinWidth = 900,
                MinHeight = 560,
                Frame = WindowFrame.Custom,
                Language = "zh-CN",
            });

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!app.IsBackendLoadedForTest && DateTime.UtcNow < deadline)
            {
                host.Advance(0.016);
                host.Pump();
                await Task.Delay(15).ConfigureAwait(false);
            }

            var backgroundDeadline = DateTime.UtcNow.AddSeconds(5);
            while (app.HasPendingBackgroundLoadsForTest && DateTime.UtcNow < backgroundDeadline)
            {
                host.Advance(0.016);
                host.Pump();
                await Task.Delay(5).ConfigureAwait(false);
            }

            host.Settle();
            var problems = host.Check();
            sb.AppendLine($"[LiveUI] Loaded={app.IsBackendLoadedForTest}, Projects={app.ProjectGroupCountForTest}, FileTreeRows={app.FileTreeRowCountForTest}, Sessions={app.LiveSessionCountForTest}, TranscriptRows={app.TranscriptCount}, ChangedFiles={app.ActiveChangedFileCountForTest}, Problems={problems.Count}");
            if (!app.IsBackendLoadedForTest || app.ProjectGroupCountForTest < 1 || app.FileTreeRowCountForTest < 1 || app.LiveSessionCountForTest < 1 || app.TranscriptCount < 2 || problems.Count > 0)
            {
                sb.AppendLine("  - Live workbench UI failed to load persisted session or had layout problems");
                foreach (var prob in problems)
                {
                    sb.AppendLine("    * " + prob);
                }

                exitCode = 1;
            }

            // Post-load tree/artifact/spec reads complete on background threads and enqueue their UI updates;
            // let them land and confirm rendering is quiescent before measuring the steady five-pump window.
            var quietRun = 0;
            for (var warm = 0; warm < 600 && (app.HasPendingBackgroundLoadsForTest || quietRun < 5); warm++)
            {
                var warmBefore = host.AppRenderAllocatedBytes;
                app.InvalidateForTest();
                host.Advance(0.016);
                host.Pump();
                quietRun = host.AppRenderAllocatedBytes == warmBefore ? quietRun + 1 : 0;
                await Task.Delay(10).ConfigureAwait(false);
            }

            app.InvalidateForTest();
            host.Settle();
            var beforeBytes = host.AppRenderAllocatedBytes;
            var liveBeforeFrames = host.FramesRendered;
            for (var i = 0; i < 5; i++)
            {
                app.InvalidateForTest();
                host.Advance(0.016);
                host.Pump();
            }

            var deltaBytes = host.AppRenderAllocatedBytes - beforeBytes;
            var managedMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
            sb.AppendLine($"[LiveTelemetry] FramesRendered={host.FramesRendered}, DeltaFrames={host.FramesRendered - liveBeforeFrames}, Steady5PumpAppRenderBytes={deltaBytes}, ManagedMB={managedMb:F2}");
            if (deltaBytes > 0)
            {
                sb.AppendLine($"  - Expected 0 steady-state render bytes in Live mode, got {deltaBytes}");
                exitCode = 1;
            }

            // Steady render allocation for every right-sidebar panel state with live backend data.
            (string Name, int Top, int FilesSub, int ArtifactsSub, int Bottom)[] liveRightPanelStates =
            [
                ("FilesAll", 0, 0, 0, 0),
                ("FilesChanged", 0, 1, 0, 0),
                ("ArtifactsSession", 1, 0, 0, 0),
                ("ArtifactsAll", 1, 0, 1, 0),
                ("Todo", 0, 0, 0, 0),
                ("Review", 0, 0, 0, 1),
                ("Specs", 0, 0, 0, 2),
            ];
            var liveBottomWasMinimized = app.IsBottomDockMinimizedForTest;
            app.SetBottomMinimizedForTest(true);
            foreach (var panelState in liveRightPanelStates)
            {
                app.ShowRightPanelStateForTest(panelState.Top, panelState.FilesSub, panelState.ArtifactsSub, panelState.Bottom);
                host.Settle();
                var panelBefore = host.AppRenderAllocatedBytes;
                var panelRenders = app.RenderStats.RenderCount;
                for (var i = 0; i < 5; i++)
                {
                    app.InvalidateForTest();
                    host.Advance(0.016);
                    host.Pump();
                }

                var panelBytes = host.AppRenderAllocatedBytes - panelBefore;
                sb.AppendLine($"[LiveRightPanel:{panelState.Name}] Renders={app.RenderStats.RenderCount - panelRenders}, Bytes={panelBytes}");
                if (panelBytes > 0)
                {
                    sb.AppendLine($"  - Expected zero steady render allocations for live right panel {panelState.Name}, got {panelBytes}");
                    exitCode = 1;
                }
            }

            app.SetBottomMinimizedForTest(liveBottomWasMinimized);
            app.ShowRightPanelStateForTest(0, 0, 0, 0);
            host.Settle();

            // Live fixed changes document: load the real workspace scope and check the rendered tree.
            app.OpenChangesDocumentForTest();
            var changesDeadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < changesDeadline
                && (!app.IsChangesDocumentLoadedForTest || app.IsChangesDocumentLoadingForTest))
            {
                host.Advance(0.016);
                host.Pump();
                await Task.Delay(10).ConfigureAwait(false);
            }

            host.Settle();
            var liveChangesProblems = host.Check();
            var changesBeforeBytes = host.AppRenderAllocatedBytes;
            var changesBeforeFrames = host.FramesRendered;
            var changesBeforePumps = host.Pumps;
            var changesBeforeRenders = app.RenderStats.RenderCount;
            for (var i = 0; i < 5; i++)
            {
                app.InvalidateForTest();
                host.Advance(0.016);
                host.Pump();
            }

            var changesDeltaBytes = host.AppRenderAllocatedBytes - changesBeforeBytes;
            sb.AppendLine($"[LiveChangesDoc] Files={app.ChangesDocumentFileCountForTest}, Loading={app.IsChangesDocumentLoadingForTest}, Problems={liveChangesProblems.Count}, DeltaFrames={host.FramesRendered - changesBeforeFrames}, DeltaPumps={host.Pumps - changesBeforePumps}, DeltaRenders={app.RenderStats.RenderCount - changesBeforeRenders}, Steady5PumpAppRenderBytes={changesDeltaBytes}");
            if (changesDeltaBytes > 0)
            {
                sb.AppendLine($"  - Expected zero steady render allocations in the live changes document, got {changesDeltaBytes}");
                exitCode = 1;
            }
            if (app.ChangesDocumentFileCountForTest < 1 || app.IsChangesDocumentLoadingForTest || liveChangesProblems.Count > 0)
            {
                sb.AppendLine("  - Expected the live changes document to load and render the real change scope without layout problems");
                foreach (var prob in liveChangesProblems)
                {
                    sb.AppendLine("    * " + prob);
                }

                exitCode = 1;
            }

            // Return to the conversation tab so the pending-revert banner and transcript are visible.
            app.SelectTabForTest(0);
            host.Settle();

            // Live revert + undo: rewind from the persisted user message, verify the prompt replaces the
            // composer draft, the pending banner offers Undo, and Undo restores both transcript and draft.
            app.SelectConversationTabForTest();
            host.Settle();
            var beforeRevertRows = app.TranscriptCount;
            const string previousDraft = "previous draft before revert";
            app.SetComposerDraftForTest(previousDraft);
            var revertStarted = app.BeginRevertFirstPersistedUserMessageForTest();
            var revertDeadline = DateTime.UtcNow.AddSeconds(10);
            while (revertStarted && !app.HasPendingRevertForTest && DateTime.UtcNow < revertDeadline)
            {
                host.Advance(0.016);
                host.Pump();
                await Task.Delay(10).ConfigureAwait(false);
            }

            app.InvalidateForTest();
            host.Advance(0.016);
            host.Pump();
            host.Settle();
            var revertProblems = host.Check();
            var revertStaged = app.HasPendingRevertForTest;
            var revertedRows = app.TranscriptCount;
            var promptRestored = app.ComposerTextForTest.Contains("你好 FORGE", StringComparison.Ordinal);
            var undoClicked = false;
            var normalSendBlocked = false;
            var localCommandBlocked = false;
            var prototypeCommandBlocked = false;
            var transcriptKeptOnPrototypeCommand = false;
            if (revertStaged)
            {
                // A pending revert commits before an ordinary prompt is sent; only local and prototype commands stay blocked.
                app.SetComposerDraftForTest("edited prompt after revert");
                normalSendBlocked = app.ComposerLocalCommandBlockedForTest("edited prompt after revert");
                app.SetComposerDraftForTest("/shell echo revert");
                localCommandBlocked = app.ComposerLocalCommandBlockedForTest("/shell echo revert");
                app.SetComposerDraftForTest("/clear");
                prototypeCommandBlocked = app.ComposerPrototypeCommandBlockedForTest("/clear");
                transcriptKeptOnPrototypeCommand = app.TranscriptCount == revertedRows;
                host.Click("撤销", Role.Button);
                undoClicked = true;
                host.Settle();
                var undoDeadline = DateTime.UtcNow.AddSeconds(10);
                while (app.HasPendingRevertForTest && DateTime.UtcNow < undoDeadline)
                {
                    host.Advance(0.016);
                    host.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                host.Settle();
            }

            var undoProblems = host.Check();
            var draftRestored = string.Equals(app.ComposerTextForTest, previousDraft, StringComparison.Ordinal);
            var rowsRestored = app.TranscriptCount == beforeRevertRows;
            sb.AppendLine($"[LiveRevertUndo] Started={revertStarted}, Staged={revertStaged}, RevertedRows={revertedRows}, PromptRestored={promptRestored}, UndoButtonClicked={undoClicked}, RowsRestored={rowsRestored}, DraftRestored={draftRestored}, SendBlocked={normalSendBlocked}, LocalCommandBlocked={localCommandBlocked}, PrototypeCommandBlocked={prototypeCommandBlocked}, TranscriptKept={transcriptKeptOnPrototypeCommand}, Problems={revertProblems.Count + undoProblems.Count}");
            if (!revertStarted || !revertStaged || revertedRows >= beforeRevertRows || !promptRestored ||
                !undoClicked || app.HasPendingRevertForTest || !rowsRestored || !draftRestored ||
                normalSendBlocked || !localCommandBlocked || !prototypeCommandBlocked || !transcriptKeptOnPrototypeCommand ||
                revertProblems.Count > 0 || undoProblems.Count > 0)
            {
                sb.AppendLine("  - Expected live revert to stage, show Undo, and restore transcript + personal draft on undo");
                foreach (var prob in revertProblems) sb.AppendLine("    * " + prob);
                foreach (var prob in undoProblems) sb.AppendLine("    * " + prob);
                exitCode = 1;
            }

            // Cross-session isolation and restore: each session keeps its transcript, unsent draft, attachment and queue.
            var sessionAId = app.ActiveLiveSessionIdForTest ?? string.Empty;
            var sessionBId = app.LiveSessionIdsForTest.FirstOrDefault(id => !string.Equals(id, sessionAId, StringComparison.Ordinal)) ?? string.Empty;
            var sessionAPrompt = app.FirstUserPromptForTest;
            app.SetComposerDraftForTest("draft-session-A @note-a");
            app.AddComposerMentionForTest("@note-a", "src/note.cs", "note.cs");
            app.AddComposerTextAttachmentForTest("note-a.txt", "hello-a");
            app.EnqueueComposerQueueDraftForTest("queued-session-A");
            var syntheticTurnStarted = app.BeginSyntheticLiveTurnForTest("background task prompt");
            host.Settle();
            var sessionARunningRows = app.TranscriptCount;
            var sessionARunning = app.IsRunningForTest && app.IsLiveTurnActiveForTest;
            var openedB = sessionBId.Length > 0 && app.OpenLiveSidebarSessionByIdForTest(sessionBId);
            var loadBDeadline = DateTime.UtcNow.AddSeconds(10);
            while (openedB &&
                   (app.IsLiveSessionLoadingForTest || !string.Equals(app.ActiveLiveSessionIdForTest, sessionBId, StringComparison.Ordinal)) &&
                   DateTime.UtcNow < loadBDeadline)
            {
                host.Advance(0.016);
                host.Pump();
                await Task.Delay(10).ConfigureAwait(false);
            }

            host.Settle();
            var sessionBFresh = openedB &&
                string.Equals(app.ActiveLiveSessionIdForTest, sessionBId, StringComparison.Ordinal) &&
                !app.IsLiveSessionLoadingForTest && app.TranscriptCount == 0 &&
                !app.IsRunningForTest && !app.IsLiveTurnActiveForTest &&
                !app.TranscriptContainsTextForTest("BUFFERED_BG_TEXT") &&
                app.ComposerTextForTest.Length == 0 && app.ComposerAttachmentCountForTest == 0 && app.ComposerQueueCountForTest == 0;
            app.SetComposerDraftForTest("draft-session-B");
            app.AddComposerTextAttachmentForTest("note-b.txt", "hello-b");
            app.EnqueueComposerQueueDraftForTest("queued-session-B");
            app.EmitBackgroundTextDeltaForTest(sessionAId, "BUFFERED_BG_TEXT");
            for (var i = 0; i < 3; i++)
            {
                host.Advance(0.016);
                host.Pump();
            }

            host.Settle();
            var backgroundDeltaBuffered = app.TranscriptCount == 0 && !app.TranscriptContainsTextForTest("BUFFERED_BG_TEXT");
            var reopenedA = app.OpenLiveSidebarSessionByIdForTest(sessionAId);
            host.Settle();
            var sessionARestored = reopenedA &&
                string.Equals(app.ActiveLiveSessionIdForTest, sessionAId, StringComparison.Ordinal) &&
                app.TranscriptCount > sessionARunningRows &&
                app.TranscriptContainsTextForTest("BUFFERED_BG_TEXT") &&
                app.IsRunningForTest && app.IsLiveTurnActiveForTest &&
                string.Equals(app.FirstUserPromptForTest, sessionAPrompt, StringComparison.Ordinal) &&
                string.Equals(app.ComposerTextForTest, "draft-session-A @note-a", StringComparison.Ordinal) &&
                app.HasComposerMentionForTest("@note-a") &&
                string.Equals(app.FirstComposerAttachmentNameForTest, "note-a.txt", StringComparison.Ordinal) &&
                app.ComposerQueueCountForTest == 1;
            var reopenedB = app.OpenLiveSidebarSessionByIdForTest(sessionBId);
            host.Settle();
            var sessionBRestored = reopenedB &&
                string.Equals(app.ActiveLiveSessionIdForTest, sessionBId, StringComparison.Ordinal) &&
                app.TranscriptCount == 0 && !app.IsRunningForTest && !app.IsLiveTurnActiveForTest &&
                string.Equals(app.ComposerTextForTest, "draft-session-B", StringComparison.Ordinal) &&
                string.Equals(app.FirstComposerAttachmentNameForTest, "note-b.txt", StringComparison.Ordinal) &&
                app.ComposerQueueCountForTest == 1;
            var movedBackToA = app.OpenLiveSidebarSessionByIdForTest(sessionAId);
            host.Settle();
            var preparedBackgroundQueue = movedBackToA && app.PrepareBackgroundQueuedTurnForTest(sessionBId);
            var reopenedBAfterQueue = app.OpenLiveSidebarSessionByIdForTest(sessionBId);
            host.Settle();
            var backgroundQueueReplayed = preparedBackgroundQueue && reopenedBAfterQueue &&
                string.Equals(app.ActiveLiveSessionIdForTest, sessionBId, StringComparison.Ordinal) &&
                app.TranscriptCount > 0 && app.TranscriptContainsTextForTest("queued-session-B") &&
                app.IsRunningForTest && app.IsLiveTurnActiveForTest &&
                app.ComposerQueueCountForTest == 0 &&
                string.Equals(app.ComposerTextForTest, "draft-session-B", StringComparison.Ordinal) &&
                string.Equals(app.FirstComposerAttachmentNameForTest, "note-b.txt", StringComparison.Ordinal);
            var sessionSwitchProblems = host.Check();
            sb.AppendLine($"[LiveSessionSwitch] SessionA={sessionAId.Length > 0}, SessionB={sessionBId.Length > 0}, OpenedB={openedB}, BFresh={sessionBFresh}, BackgroundBuffered={backgroundDeltaBuffered}, Synthetic={syntheticTurnStarted}/{sessionARunning}, RestoredA={sessionARestored}, RestoredB={sessionBRestored}, BackgroundQueue={preparedBackgroundQueue}/{backgroundQueueReplayed}, Problems={sessionSwitchProblems.Count}");
            if (sessionAId.Length == 0 || sessionBId.Length == 0 || !openedB || !syntheticTurnStarted || !sessionARunning ||
                !sessionBFresh || !backgroundDeltaBuffered || !sessionARestored || !sessionBRestored ||
                !preparedBackgroundQueue || !backgroundQueueReplayed || sessionSwitchProblems.Count > 0)
            {
                sb.AppendLine("  - Expected per-session transcript, draft, mention, attachment, queue, background turn state and background queue continuation to work");
                foreach (var prob in sessionSwitchProblems) sb.AppendLine("    * " + prob);
                exitCode = 1;
            }

            // Closing the last tab of a running session: the window goes back to the project's home page, the session keeps
            // running in the background (its sidebar row still reads running) and opening it again restores the running
            // transcript. Then the same session with no view at all: the store and the backend's live picture are the only
            // sources, and they must still draw the running header, the answer streaming now and the tool call in flight.
            var closeTargetId = app.ActiveLiveSessionIdForTest ?? string.Empty;
            var otherSessionId = app.LiveSessionIdsForTest.FirstOrDefault(id => !string.Equals(id, closeTargetId, StringComparison.Ordinal)) ?? string.Empty;
            var runningBeforeClose = app.IsRunningForTest && app.IsLiveTurnActiveForTest;
            var rowsBeforeClose = app.TranscriptCount;
            var sidebarRunningBefore = app.IsSidebarSessionRunningForTest(closeTargetId);
            var closedOtherTab = otherSessionId.Length > 0 && app.CloseSessionTabForTest(otherSessionId);
            var closedLastTab = closeTargetId.Length > 0 && app.CloseSessionTabForTest(closeTargetId);
            host.Settle();
            var homeAfterClose = app.IsHomePageActiveForTest;
            var sidebarRunningAfterClose = app.IsSidebarSessionRunningForTest(closeTargetId);
            var reopenedParked = closeTargetId.Length > 0 && app.OpenLiveSidebarSessionByIdForTest(closeTargetId);
            host.Settle();
            var parkedRestored = reopenedParked &&
                string.Equals(app.ActiveLiveSessionIdForTest, closeTargetId, StringComparison.Ordinal) &&
                app.TranscriptCount >= rowsBeforeClose &&
                app.IsRunningForTest && app.IsLiveTurnActiveForTest &&
                !app.IsHomePageActiveForTest;
            var parkedReset = otherSessionId.Length > 0 && app.OpenLiveSidebarSessionByIdForTest(otherSessionId);
            host.Settle();
            app.ForgetParkedSessionViewForTest(closeTargetId);
            var coldRunning = false;
            var coldAnswer = false;
            var coldThinking = false;
            var coldTool = false;
            var coldSidebar = false;
            var coldBar = false;
            var coldOpened = false;
            using (app.BeginBackendLiveTurnForTest(
                       closeTargetId,
                       userSeq: 7,
                       turnNumber: 5,
                       partialText: "续写的半段回复",
                       partialThinking: "后台推理",
                       activeTool: new ToolCall("call_backend_live", "run_code", "{}")))
            {
                coldOpened = app.OpenLiveSidebarSessionByIdForTest(closeTargetId);
                var coldDeadline = DateTime.UtcNow.AddSeconds(10);
                while (coldOpened && app.IsLiveSessionLoadingForTest && DateTime.UtcNow < coldDeadline)
                {
                    host.Advance(0.016);
                    host.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                host.Settle();
                coldRunning = string.Equals(app.ActiveLiveSessionIdForTest, closeTargetId, StringComparison.Ordinal) &&
                    app.IsRunningForTest && app.IsLiveTurnActiveForTest;
                coldAnswer = app.TranscriptContainsTextForTest("续写的半段回复");
                coldThinking = string.Equals(app.LiveTurnThinkingTextForTest, "后台推理", StringComparison.Ordinal);
                coldTool = app.LiveTurnStepTitlesForTest.Contains("run_code");
                coldBar = app.LiveTurnBarSegmentCountForTest > 0;
                coldSidebar = app.IsSidebarSessionRunningForTest(closeTargetId);
            }

            var closeTabProblems = host.Check();
            sb.AppendLine($"[LiveCloseTab] Running={runningBeforeClose}, SidebarBefore={sidebarRunningBefore}, ClosedOther={closedOtherTab}, ClosedLast={closedLastTab}, Home={homeAfterClose}, SidebarAfter={sidebarRunningAfterClose}, ParkedRestored={parkedRestored}, ColdSwitched={parkedReset}, ColdOpened={coldOpened}, ColdRunning={coldRunning}, ColdAnswer={coldAnswer}, ColdThinking={coldThinking}, ColdTool={coldTool}, ColdBar={coldBar}, ColdSidebar={coldSidebar}, Problems={closeTabProblems.Count}");
            if (!runningBeforeClose || !sidebarRunningBefore || !closedOtherTab || !closedLastTab || !homeAfterClose ||
                !sidebarRunningAfterClose || !parkedRestored || !parkedReset || !coldOpened || !coldRunning ||
                !coldAnswer || !coldThinking || !coldTool || !coldBar || !coldSidebar || closeTabProblems.Count > 0)
            {
                sb.AppendLine("  - Expected closing the last tab of a running session to show the home page while the session keeps running, and a cold reopen to draw the round from the backend's live picture");
                foreach (var prob in closeTabProblems) sb.AppendLine("    * " + prob);
                exitCode = 1;
            }

            // A round this window never saw start, whose steps the backend already finished and nothing in flight now (a turn
            // resumed after a restart, a receipt turn): the stage card and its timing bar must come from the backend's own
            // step records, not from a live event the window missed.
            _ = otherSessionId.Length > 0 && app.OpenLiveSidebarSessionByIdForTest(otherSessionId);
            host.Settle();
            app.ForgetParkedSessionViewForTest(closeTargetId);
            var recordedOpened = false;
            var recordedStage = 0;
            var recordedSegments = 0;
            var recordedSteps = 0;
            using (app.BeginBackendLiveTurnForTest(
                       closeTargetId,
                       userSeq: 8,
                       turnNumber: 6,
                       partialText: string.Empty,
                       partialThinking: null,
                       activeTool: null,
                       recordedTools: [("skill", 145), ("git_status", 145)]))
            {
                recordedOpened = app.OpenLiveSidebarSessionByIdForTest(closeTargetId);
                var recordedDeadline = DateTime.UtcNow.AddSeconds(10);
                while (recordedOpened && app.IsLiveSessionLoadingForTest && DateTime.UtcNow < recordedDeadline)
                {
                    host.Advance(0.016);
                    host.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                host.Settle();
                recordedStage = app.LiveTurnStageCardCountForTest;
                recordedSegments = app.LiveTurnBarSegmentCountForTest;
                recordedSteps = app.LiveTurnStepTitlesForTest.Count;
            }
            sb.AppendLine($"[LiveAttachRecordedSteps] Opened={recordedOpened}, Stages={recordedStage}, Segments={recordedSegments}, Steps={recordedSteps}");
            if (!recordedOpened || recordedStage != 1 || recordedSegments != 2 || recordedSteps != 2)
            {
                sb.AppendLine("  - Expected a window attaching to a running round to draw the stage card and timing bar of the steps the backend already recorded");
                exitCode = 1;
            }

            // Preferences-driven language switch: ApplyWorkbenchUiPreferences applies Loc and refreshes the workbench.
            var defaultPreferences = Forge.App.Backend.ForgeSettingsStore.CreateDefaultPreferencesSnapshot();
            app.ApplyWorkbenchUiPreferences(defaultPreferences with { Language = "en" });
            host.Settle();
            var languageEnglish = string.Equals(app.ComposerPlaceholderForTest, "Describe the task…", StringComparison.Ordinal);
            app.ApplyWorkbenchUiPreferences(defaultPreferences with { Language = "zh-Hans" });
            host.Settle();
            var languageChinese = string.Equals(app.ComposerPlaceholderForTest, "描述要完成的任务…", StringComparison.Ordinal);
            var languageProblems = host.Check();
            sb.AppendLine($"[LiveLanguageSwitch] English={languageEnglish}, Chinese={languageChinese}, Problems={languageProblems.Count}");
            if (!languageEnglish || !languageChinese || languageProblems.Count > 0)
            {
                sb.AppendLine("  - Expected workbench UI preferences to switch Loc language and refresh rendered labels");
                foreach (var prob in languageProblems) sb.AppendLine("    * " + prob);
                exitCode = 1;
            }

            // Isolated live UI against the temporary git repo: Markdown diff preview and image diff side-by-side.
            var markdownUiDir = Path.Combine(tempDir, "markdown_ui");
            Directory.CreateDirectory(markdownUiDir);
            File.Copy(Path.Combine(tempDir, "settings.json"), Path.Combine(markdownUiDir, "settings.json"));
            File.Copy(Path.Combine(tempDir, "provider-secrets.json"), Path.Combine(markdownUiDir, "provider-secrets.json"));
            File.Copy(Path.Combine(tempDir, "provider-secrets.key"), Path.Combine(markdownUiDir, "provider-secrets.key"));
            string reviewActiveSessionId;
            string reviewOwnerSessionId;
            string receiptTargetSessionId;
            {
                await using var seedBackend = new ForgeBackendService(ForgeAppPaths.Create(markdownUiDir, repoDir));
                var seededProject = await seedBackend.AddProjectAsync(repoDir, "Right Panel Verify").ConfigureAwait(false);
                if (!seededProject.Ok || seededProject.Project is null)
                {
                    throw new InvalidOperationException("Could not seed the right-panel review project: " + seededProject.Message);
                }

                var active = await seedBackend.CreateSessionAsync(seededProject.Project, "Review Active Root").ConfigureAwait(false);
                var owner = await seedBackend.CreateSessionAsync(seededProject.Project, "Review Archived Owner").ConfigureAwait(false);
                var receiptTarget = await seedBackend.CreateSessionAsync(seededProject.Project, "Receipt Target Root").ConfigureAwait(false);
                await seedBackend.ArchiveSessionAsync(owner.Id).ConfigureAwait(false);
                await seedBackend.AddTodoAsync(active.Id, "Plan steady step").ConfigureAwait(false);
                await seedBackend.AddTodoAsync(owner.Id, "Plan owner step").ConfigureAwait(false);
                reviewActiveSessionId = active.Id;
                reviewOwnerSessionId = owner.Id;
                receiptTargetSessionId = receiptTarget.Id;
            }

            // Give the temp repo a local bare remote and an upstream-tracked branch so compose/PR/MR flows are enabled.
            var setupGit = new Forge.Workspace.GitCli();
            var remoteRepoDir = Path.Combine(tempDir, "remote.git");
            await setupGit.RunAsync(tempDir, ["init", "--bare", remoteRepoDir]).ConfigureAwait(false);
            await setupGit.RunAsync(repoDir, ["remote", "add", "origin", remoteRepoDir]).ConfigureAwait(false);
            await setupGit.RunAsync(repoDir, ["push", "-u", "origin", "main"]).ConfigureAwait(false);
            await setupGit.RunAsync(repoDir, ["checkout", "-b", "pr-branch"]).ConfigureAwait(false);
            await setupGit.RunAsync(repoDir, ["push", "-u", "origin", "pr-branch"]).ConfigureAwait(false);

            // Local fake OpenAI-compatible provider + fake gh/glab for real UI delivery and PR/MR flows without network.
            using var fakeOpenAiServer = new FakeOpenAiServer();
            var markdownSettingsPath = Path.Combine(markdownUiDir, "settings.json");
            await File.WriteAllTextAsync(
                markdownSettingsPath,
                "{\"providers\":{\"defaultId\":\"p-fake\",\"items\":[{\"id\":\"p-fake\",\"name\":\"Fake Local\","
                + "\"protocol\":\"openai-compatible\",\"baseUrl\":\"" + fakeOpenAiServer.BaseUrl + "\","
                + "\"model\":\"fake-model\",\"models\":[\"fake-model\"],\"thinking\":\"off\"}]},"
                + "\"preferences\":{\"language\":\"zh-Hans\"}}",
                Encoding.UTF8).ConfigureAwait(false);
            var markdownPrefsSaved = ForgeSettingsStore.SavePreferencesSnapshot(
                markdownSettingsPath,
                ForgeSettingsStore.LoadPreferencesSnapshot(markdownSettingsPath) with
                {
                    Language = "zh-Hans",
                    GitGhPath = fakeGh,
                });
            if (!markdownPrefsSaved.Ok)
            {
                throw new InvalidOperationException("Could not seed the fake provider settings: " + markdownPrefsSaved.Message);
            }

            var mdSavedPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            var mdSavedCliLog = Environment.GetEnvironmentVariable("FORGE_FAKE_CLI_LOG");
            Environment.SetEnvironmentVariable("PATH", fakeBinDir + Path.PathSeparator + mdSavedPath);
            Environment.SetEnvironmentVariable("FORGE_FAKE_CLI_LOG", fakeCliLog);
            if (File.Exists(fakeCliLog))
            {
                File.Delete(fakeCliLog);
            }

            using (var mdApp = new ForgeWorkbenchPrototypeApp(markdownUiDir, repoDir))
            using (var mdHost = new HeadlessHost(mdApp, new HeadlessOptions
            {
                Title = "Forge Markdown Preview Verify",
                Width = 1440,
                Height = 900,
                MinWidth = 900,
                MinHeight = 560,
                Frame = WindowFrame.Custom,
                Language = "zh-CN",
            }))
            {
                var mdLoadDeadline = DateTime.UtcNow.AddSeconds(10);
                while (!mdApp.IsBackendLoadedForTest && DateTime.UtcNow < mdLoadDeadline)
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(15).ConfigureAwait(false);
                }

                var mdBackgroundDeadline = DateTime.UtcNow.AddSeconds(10);
                while (mdApp.HasPendingBackgroundLoadsForTest && DateTime.UtcNow < mdBackgroundDeadline)
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(5).ConfigureAwait(false);
                }

                mdHost.Settle();
                mdApp.OpenChangesDocumentForTest();
                var mdChangesDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < mdChangesDeadline
                    && (!mdApp.IsChangesDocumentLoadedForTest || mdApp.IsChangesDocumentLoadingForTest))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                mdApp.SelectChangesDocumentPathForTest("guide.md");
                mdHost.Settle();
                var guideIndex = mdApp.ChangesDocumentSelectedFileIndexForTest;
                var mdPlanDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < mdPlanDeadline
                    && (mdApp.ChangesDocumentMarkdownLoadingForTest(guideIndex)
                        || mdApp.ChangesDocumentMarkdownItemCountForTest(guideIndex) == 0))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var mdItems = mdApp.ChangesDocumentMarkdownItemCountForTest(guideIndex);
                var mdBars = mdApp.ChangesDocumentMarkdownBarCountForTest(guideIndex);
                var mdDeleted = mdApp.ChangesDocumentMarkdownDeletedCountForTest(guideIndex);
                var mdBlocks = mdApp.ChangesDocumentMarkdownBlockCountForTest(guideIndex);
                var mdFoldLabels = mdApp.ChangesDocumentMarkdownFoldLabelsForTest(guideIndex);
                var mdProblems = mdHost.Check();
                sb.AppendLine($"[LiveMarkdownPreview] FileIndex={guideIndex}, Items={mdItems}, Bars={mdBars}, Deleted={mdDeleted}, Blocks={mdBlocks}, Folds={mdFoldLabels.Count}, Problems={mdProblems.Count}");
                if (mdItems < 8 || mdBars != 1 || mdDeleted < 1 || mdBlocks < 8 || mdFoldLabels.Count < 2 || mdProblems.Count > 0)
                {
                    sb.AppendLine("  - Expected Markdown diff preview to lay out changed, deleted, unchanged blocks and folds from full context");
                    foreach (var prob in mdProblems)
                    {
                        sb.AppendLine("    * " + prob);
                    }

                    exitCode = 1;
                }

                var mdFoldClicked = false;
                if (mdFoldLabels.Count > 0)
                {
                    var foldButtons = mdHost.FindAll(mdFoldLabels[0], Role.Button);
                    if (foldButtons.Count > 0)
                    {
                        var foldButton = foldButtons[0];
                        mdHost.Click(foldButton.Bounds.X + 12f, foldButton.Bounds.Y + (foldButton.Bounds.Height * 0.5f));
                        mdFoldClicked = true;
                        mdHost.Settle();
                    }
                }

                var mdExpanded = mdApp.ChangesDocumentMarkdownExpandedFoldCountForTest(guideIndex);
                var mdFoldProblems = mdHost.Check();
                sb.AppendLine($"[LiveMarkdownFold] Clicked={mdFoldClicked}, Expanded={mdExpanded}, Problems={mdFoldProblems.Count}");
                if (!mdFoldClicked || mdExpanded != 1 || mdFoldProblems.Count > 0)
                {
                    sb.AppendLine("  - Expected clicking the unchanged-block fold to expand it without layout problems");
                    exitCode = 1;
                }

                mdApp.InvalidateForTest();
                mdHost.Advance(0.016);
                mdHost.Pump();
                var mdSteadyBefore = mdHost.AppRenderAllocatedBytes;
                for (var i = 0; i < 5; i++)
                {
                    mdApp.InvalidateForTest();
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                }

                var mdSteadyBytes = mdHost.AppRenderAllocatedBytes - mdSteadyBefore;
                sb.AppendLine($"[LiveMarkdownSteady] Bytes={mdSteadyBytes}");
                if (mdSteadyBytes > 0)
                {
                    sb.AppendLine($"  - Expected zero steady render allocations with Markdown diff preview visible, got {mdSteadyBytes}");
                    exitCode = 1;
                }

                mdApp.SelectChangesDocumentPathForTest("dot.png");
                mdHost.Settle();
                var imageIndex = mdApp.ChangesDocumentSelectedFileIndexForTest;
                var imageDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < imageDeadline && !mdApp.ChangesDocumentImageReadyForTest(imageIndex))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var imageReady = mdApp.ChangesDocumentImageReadyForTest(imageIndex);
                var imageBothSides = mdApp.ChangesDocumentImageHasBothSidesForTest(imageIndex);
                var imageProblems = mdHost.Check();
                sb.AppendLine($"[LiveImageDiff] FileIndex={imageIndex}, Ready={imageReady}, BothSides={imageBothSides}, Problems={imageProblems.Count}");
                if (!imageReady || !imageBothSides || imageProblems.Count > 0)
                {
                    sb.AppendLine("  - Expected image diff preview to decode both sides and render without layout problems");
                    exitCode = 1;
                }

                mdApp.InvalidateForTest();
                mdHost.Advance(0.016);
                mdHost.Pump();
                var imageSteadyBefore = mdHost.AppRenderAllocatedBytes;
                for (var i = 0; i < 5; i++)
                {
                    mdApp.InvalidateForTest();
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                }

                var imageSteadyBytes = mdHost.AppRenderAllocatedBytes - imageSteadyBefore;
                sb.AppendLine($"[LiveImageSteady] Bytes={imageSteadyBytes}");
                if (imageSteadyBytes > 0)
                {
                    sb.AppendLine($"  - Expected zero steady render allocations with image diff preview visible, got {imageSteadyBytes}");
                    exitCode = 1;
                }

                // Right-panel review parity: folded comments, lost anchors, marker reveal, flyout/plan steady allocations
                // and cross-session review delivery (uncached direct and cached background queue).
                var reviewSwitchDeadline = DateTime.UtcNow.AddSeconds(10);
                mdApp.OpenLiveSidebarSessionByIdForTest(reviewActiveSessionId);
                while (DateTime.UtcNow < reviewSwitchDeadline
                    && (mdApp.IsLiveSessionLoadingForTest
                        || !string.Equals(mdApp.ActiveLiveSessionIdForTest, reviewActiveSessionId, StringComparison.Ordinal)))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                mdApp.OpenChangesDocumentForTest();
                var reviewChangesDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < reviewChangesDeadline
                    && (!mdApp.IsChangesDocumentLoadedForTest || mdApp.IsChangesDocumentLoadingForTest))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdApp.SelectChangesDocumentPathForTest("foldtest.txt");
                mdHost.Settle();
                var firstFoldLabel = mdApp.ChangesDocumentFirstFoldLabelForTest("foldtest.txt");
                var firstFoldToggled = mdApp.ToggleChangesDocumentFirstFoldForTest("foldtest.txt");
                var fullContextDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < fullContextDeadline && !mdApp.ChangesDocumentFileHasFullContextForTest("foldtest.txt"))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var fullContextReady = mdApp.ChangesDocumentFileHasFullContextForTest("foldtest.txt");
                var foldedId = await mdApp
                    .SeedChangesDocumentReviewDraftForTestAsync("foldtest.txt", 18, 18, "folded review note", anchorFromCurrentDiff: true, clampToWorktree: false)
                    .ConfigureAwait(false);
                mdHost.Settle();
                var foldedSlot = mdApp.ChangesDocumentCommentSlotForTest("foldtest.txt", foldedId);
                var lostId = await mdApp
                    .SeedChangesDocumentReviewDraftForTestAsync("foldtest.txt", 13, 13, "lost review note", anchorFromCurrentDiff: false, clampToWorktree: false)
                    .ConfigureAwait(false);
                mdHost.Settle();
                var lostSlot = mdApp.ChangesDocumentCommentSlotForTest("foldtest.txt", lostId);
                var lostFlag = mdApp.IsReviewCommentLostForTest(lostId);
                var draftCountBeforeLostSend = mdApp.ReviewCommentCountForTest;
                mdApp.TrySendReviewCommentForTest(lostId);
                mdHost.Settle();
                var lostSendBlocked = mdApp.HasReviewCommentForTest(lostId)
                    && mdApp.ReviewCommentCountForTest == draftCountBeforeLostSend;
                var anchorProblems = mdHost.Check();
                sb.AppendLine($"[LiveReviewAnchors] FoldLabel={firstFoldLabel}, FoldLoaded={firstFoldToggled}/{fullContextReady}, FoldedSlot={foldedSlot}, LostSlot={lostSlot}, LostFlag={lostFlag}, LostSendBlocked={lostSendBlocked}, Problems={anchorProblems.Count}");
                if (!firstFoldToggled
                    || !fullContextReady
                    || foldedId <= 0
                    || foldedSlot != "Fold"
                    || lostId <= 0
                    || lostSlot != "Header"
                    || !lostFlag
                    || !lostSendBlocked
                    || anchorProblems.Count > 0)
                {
                    sb.AppendLine("  - Expected folded comments on fold rows, lost anchors on the header, and lost drafts to stay unsendable");
                    foreach (var prob in anchorProblems)
                    {
                        sb.AppendLine("    * " + prob);
                    }

                    exitCode = 1;
                }

                var markerId = await mdApp
                    .SeedReviewDraftForActiveContextAsync("note.md", 12, 12, "marker reveal note", clampToWorktree: true)
                    .ConfigureAwait(false);
                mdHost.Settle();
                mdApp.OpenCodeFileForReviewTest("note.md");
                var codeTabDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < codeTabDeadline && !mdApp.HasActiveCodeTabForTest("note.md"))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var editButtons = mdHost.FindAll(Loc.Instance["review.panel.edit"], Role.Button);
                var editClicked = false;
                if (editButtons.Count > 0)
                {
                    var editButton = editButtons[0];
                    mdHost.Click(
                        editButton.Bounds.X + (editButton.Bounds.Width * 0.5f),
                        editButton.Bounds.Y + (editButton.Bounds.Height * 0.5f));
                    editClicked = true;
                    mdHost.Settle();
                }

                var editComposerOpen = mdApp.ActiveReviewComposerOpenForTest;
                var editProblems = mdHost.Check();
                sb.AppendLine($"[LiveReviewCardEdit] Id={markerId}, Clicked={editClicked}, Composer={editComposerOpen}, Problems={editProblems.Count}");
                if (markerId <= 0
                    || !editClicked
                    || !editComposerOpen
                    || editProblems.Count > 0)
                {
                    sb.AppendLine("  - Expected clicking the code-editor review card edit icon to open the comment composer");
                    foreach (var prob in editProblems)
                    {
                        sb.AppendLine("    * " + prob);
                    }

                    exitCode = 1;
                }

                // A stored comment reveals in place: clicking its review-panel row opens the file at the comment's lines,
                // marks that inline card active and never pops a composer over the code - only a draft has one.
                mdApp.CloseReviewComposerForTest();
                var storedId = await mdApp
                    .SeedReviewSentCommentForActiveContextAsync("note.md", 5, 5, "stored reveal note", clampToWorktree: true)
                    .ConfigureAwait(false);
                mdHost.Settle();
                mdApp.OpenReviewRowForTest(storedId);
                var storedDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < storedDeadline
                    && (!mdApp.HasActiveCodeTabForTest("note.md")
                        || mdApp.ActiveCodeEditorSelectionStartLineForTest() != 5
                        || mdApp.ActiveReviewCommentIdForTest != storedId))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var storedComposer = mdApp.ActiveReviewComposerOpenForTest;
                var storedLine = mdApp.ActiveCodeEditorSelectionStartLineForTest();
                var storedActive = mdApp.ActiveReviewCommentIdForTest;
                var storedProblems = mdHost.Check();
                sb.AppendLine($"[LiveReviewStoredReveal] Id={storedId}, Composer={storedComposer}, Line={storedLine}, Active={storedActive == storedId}, Problems={storedProblems.Count}");
                if (storedId <= 0
                    || storedComposer
                    || storedLine != 5
                    || storedActive != storedId
                    || storedProblems.Count > 0)
                {
                    sb.AppendLine("  - Expected a stored comment opened from the review panel to reveal at its line, mark its inline card active and never open a composer");
                    foreach (var prob in storedProblems)
                    {
                        sb.AppendLine("    * " + prob);
                    }

                    exitCode = 1;
                }

                // The inline card's resolve icon runs the review panel's resolve command: the open comment turns
                // resolved and its card drops the resolve/dismiss icons.
                var resolveIcons = mdHost.FindAll(Loc.Instance["review.panel.resolve"], Role.Button);
                var resolveClicked = false;
                if (resolveIcons.Count > 0)
                {
                    var resolveIcon = resolveIcons[0];
                    mdHost.Click(
                        resolveIcon.Bounds.X + (resolveIcon.Bounds.Width * 0.5f),
                        resolveIcon.Bounds.Y + (resolveIcon.Bounds.Height * 0.5f));
                    resolveClicked = true;
                }

                var resolvedDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < resolvedDeadline && !mdApp.IsReviewCommentResolvedForTest(storedId))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var storedResolved = mdApp.IsReviewCommentResolvedForTest(storedId);
                var resolveIconsAfter = mdHost.FindAll(Loc.Instance["review.panel.resolve"], Role.Button).Count;
                var resolveComposer = mdApp.ActiveReviewComposerOpenForTest;
                var resolveProblems = mdHost.Check();
                sb.AppendLine($"[LiveReviewCardResolve] Icons={resolveIcons.Count}, Clicked={resolveClicked}, Resolved={storedResolved}, IconsAfter={resolveIconsAfter}, Composer={resolveComposer}, Problems={resolveProblems.Count}");
                if (resolveIcons.Count == 0
                    || !resolveClicked
                    || !storedResolved
                    || resolveIconsAfter != 0
                    || resolveComposer
                    || resolveProblems.Count > 0)
                {
                    sb.AppendLine("  - Expected the inline card's resolve icon to resolve the comment and drop the open-comment icons from the card");
                    foreach (var prob in resolveProblems)
                    {
                        sb.AppendLine("    * " + prob);
                    }

                    exitCode = 1;
                }

                mdApp.CloseReviewComposerForTest();
                mdApp.OpenChangesDocumentForTest();
                mdHost.Settle();

                // The changes-document card is the plain click path (no code-editor inline control): its resolve icon
                // resolves the comment straight from the diff, and the card then drops the open-comment icons.
                var diffDocDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < diffDocDeadline
                    && (!mdApp.IsChangesDocumentLoadedForTest || mdApp.IsChangesDocumentLoadingForTest))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdApp.SelectChangesDocumentPathForTest("note.md");
                mdHost.Settle();
                var diffCommentId = await mdApp
                    .SeedReviewSentCommentForActiveContextAsync("note.md", 13, 13, "diff resolve note", clampToWorktree: true)
                    .ConfigureAwait(false);
                mdHost.Settle();
                var diffResolveIcons = mdHost.FindAll(Loc.Instance["review.panel.resolve"], Role.Button);
                var diffResolveClicked = false;
                if (diffResolveIcons.Count > 0)
                {
                    var diffResolveIcon = diffResolveIcons[0];
                    mdHost.Click(
                        diffResolveIcon.Bounds.X + (diffResolveIcon.Bounds.Width * 0.5f),
                        diffResolveIcon.Bounds.Y + (diffResolveIcon.Bounds.Height * 0.5f));
                    diffResolveClicked = true;
                }

                var diffResolvedDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < diffResolvedDeadline && !mdApp.IsReviewCommentResolvedForTest(diffCommentId))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var diffResolved = mdApp.IsReviewCommentResolvedForTest(diffCommentId);
                var diffIconsAfter = mdHost.FindAll(Loc.Instance["review.panel.resolve"], Role.Button).Count;
                var diffProblems = mdHost.Check();
                sb.AppendLine($"[LiveReviewDiffCardResolve] Id={diffCommentId}, Icons={diffResolveIcons.Count}, Clicked={diffResolveClicked}, Resolved={diffResolved}, IconsAfter={diffIconsAfter}, Problems={diffProblems.Count}");
                if (diffCommentId <= 0
                    || diffResolveIcons.Count == 0
                    || !diffResolveClicked
                    || !diffResolved
                    || diffIconsAfter != 0
                    || diffProblems.Count > 0)
                {
                    sb.AppendLine("  - Expected the changes-document card's resolve icon to resolve the comment and drop the open-comment icons from the diff card");
                    foreach (var prob in diffProblems)
                    {
                        sb.AppendLine("    * " + prob);
                    }

                    exitCode = 1;
                }

                mdApp.SetPlanOverlayOpenForTest(true);
                var planDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < planDeadline && !mdApp.PlanOverlayReadyForTest)
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var planProblems = mdHost.Check();
                var planBefore = mdHost.AppRenderAllocatedBytes;
                for (var i = 0; i < 5; i++)
                {
                    mdApp.InvalidateForTest();
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                }

                var planBytes = mdHost.AppRenderAllocatedBytes - planBefore;
                mdApp.SetPlanOverlayOpenForTest(false);
                mdHost.Settle();
                sb.AppendLine($"[PlanOverlaySteady] Bytes={planBytes}, Problems={planProblems.Count}");
                if (planBytes > 0 || planProblems.Count > 0)
                {
                    sb.AppendLine($"  - Expected zero steady render allocations and no layout problems with the plan overlay open, got {planBytes}");
                    exitCode = 1;
                }

                mdApp.ShowRightPanelStateForTest(0, 1, 0, 0);
                mdHost.Settle();
                var branchesDeadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < branchesDeadline && mdApp.GitBranchCountForTest == 0)
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                var branchCount = mdApp.GitBranchCountForTest;
                mdApp.SetCompareBranchMenuOpenForTest(true);
                mdHost.Settle();
                var branchProblems = mdHost.Check();
                var branchBefore = mdHost.AppRenderAllocatedBytes;
                for (var i = 0; i < 5; i++)
                {
                    mdApp.InvalidateForTest();
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                }

                var branchBytes = mdHost.AppRenderAllocatedBytes - branchBefore;
                var branchRows = mdHost.FindAll("feature/one", Role.MenuItem);
                if (branchRows.Count > 0)
                {
                    var row = branchRows[0];
                    mdHost.Click(row.Bounds.X + 20f, row.Bounds.Y + (row.Bounds.Height * 0.5f));
                    mdHost.Settle();
                }

                mdApp.SetCompareBranchMenuOpenForTest(false);
                mdHost.Settle();
                mdApp.SetChangedScopeMenuOpenForTest(true);
                var commitsDeadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < commitsDeadline && mdApp.GitCommitOptionCountForTest == 0)
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                var commitCount = mdApp.GitCommitOptionCountForTest;
                mdHost.Settle();
                var scopeProblems = mdHost.Check();
                var scopeBefore = mdHost.AppRenderAllocatedBytes;
                for (var i = 0; i < 5; i++)
                {
                    mdApp.InvalidateForTest();
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                }

                var scopeBytes = mdHost.AppRenderAllocatedBytes - scopeBefore;
                mdApp.SetChangedScopeMenuOpenForTest(false);
                mdHost.Settle();
                sb.AppendLine($"[LiveRightPanelFlyoutSteady] Branches={branchCount}, Commits={commitCount}, ScopeBytes={scopeBytes}/{scopeProblems.Count}, BranchBytes={branchBytes}/{branchProblems.Count}");
                if (branchCount == 0
                    || commitCount == 0
                    || scopeBytes > 0
                    || branchBytes > 0
                    || scopeProblems.Count > 0
                    || branchProblems.Count > 0)
                {
                    sb.AppendLine("  - Expected branches and commits loaded, and zero steady render allocations for open scope/branch flyouts");
                    foreach (var prob in branchProblems)
                    {
                        sb.AppendLine("    * [branch] " + prob);
                    }

                    foreach (var prob in scopeProblems)
                    {
                        sb.AppendLine("    * [scope] " + prob);
                    }

                    exitCode = 1;
                }

                var ownerSwitchDeadline = DateTime.UtcNow.AddSeconds(10);
                mdApp.OpenLiveSidebarSessionByIdForTest(reviewOwnerSessionId);
                while (DateTime.UtcNow < ownerSwitchDeadline
                    && (mdApp.IsLiveSessionLoadingForTest
                        || !string.Equals(mdApp.ActiveLiveSessionIdForTest, reviewOwnerSessionId, StringComparison.Ordinal)))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                mdApp.ForgetCachedReviewSessionForTest(reviewActiveSessionId);
                mdApp.SuppressReviewBackendLaunchForTest = false;
                mdApp.ResetUncachedReviewPromptForTest();
                var uncachedDraftId = await mdApp
                    .SeedReviewDraftForActiveContextAsync("note.md", 12, 12, "uncached routing note", clampToWorktree: false)
                    .ConfigureAwait(false);
                mdHost.Settle();
                mdApp.ShowRightPanelStateForTest(0, 0, 0, 1);
                mdHost.Settle();
                var uncachedSendButtons = mdHost.FindAll("发送全部 1", Role.Button);
                if (uncachedSendButtons.Count > 0)
                {
                    var uncachedSend = uncachedSendButtons[0];
                    mdHost.Click(
                        uncachedSend.Bounds.X + (uncachedSend.Bounds.Width * 0.5f),
                        uncachedSend.Bounds.Y + (uncachedSend.Bounds.Height * 0.5f));
                }

                var uncachedSendDeadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < uncachedSendDeadline
                    && (mdApp.ReviewSendBusyForTest || mdApp.ReviewCommentCountForTest > 0))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                IReadOnlyList<Forge.Abstractions.StoredMessage> targetMessages = [];
                var realDeliveryDeadline = DateTime.UtcNow.AddSeconds(15);
                while (DateTime.UtcNow < realDeliveryDeadline)
                {
                    targetMessages = await mdApp.LoadSessionMessagesForTestAsync(reviewActiveSessionId).ConfigureAwait(false);
                    var replyStored = targetMessages.Any(static message => message.Message.Content.Any(
                        static block => block is Forge.Abstractions.TextBlock text
                            && text.Text.Contains("fake assistant reply marker", StringComparison.Ordinal)));
                    if (fakeOpenAiServer.RequestCount > 0
                        && replyStored
                        && !mdApp.HasActiveTurnForTest(reviewActiveSessionId)
                        && mdApp.IsSessionMarkedUnreadForTest(reviewActiveSessionId))
                    {
                        break;
                    }

                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var uncachedPrompt = mdApp.LastUncachedReviewPromptForTest;
                var uncachedStayedOnOwner = string.Equals(mdApp.ActiveLiveSessionIdForTest, reviewOwnerSessionId, StringComparison.Ordinal);
                var uncachedQueueCount = mdApp.QueuedReviewPromptsForSessionForTest(reviewActiveSessionId);
                var uncachedRequestBodies = fakeOpenAiServer.RequestBodies;
                var uncachedRequestOk = uncachedRequestBodies.Count == 1
                    && uncachedRequestBodies[0].Contains("uncached routing note", StringComparison.Ordinal)
                    && uncachedRequestBodies[0].Contains("fake-model", StringComparison.Ordinal)
                    && uncachedRequestBodies[0].Contains("\"prompt_cache_key\":\"", StringComparison.Ordinal)
                    && !uncachedRequestBodies[0].Contains("authoring-extensions", StringComparison.Ordinal);
                var uncachedUserStored = targetMessages.Any(static message => message.Message.Content.Any(
                    static block => block is Forge.Abstractions.TextBlock text
                        && text.Text.Contains("uncached routing note", StringComparison.Ordinal)));
                var uncachedReplyStored = targetMessages.Any(static message => message.Message.Content.Any(
                    static block => block is Forge.Abstractions.TextBlock text
                        && text.Text.Contains("fake assistant reply marker", StringComparison.Ordinal)));
                var uncachedMarkedUnread = mdApp.IsSessionMarkedUnreadForTest(reviewActiveSessionId);
                var uncachedOk = uncachedDraftId > 0
                    && string.IsNullOrEmpty(uncachedPrompt)
                    && uncachedStayedOnOwner
                    && uncachedQueueCount == 0
                    && uncachedRequestOk
                    && uncachedUserStored
                    && uncachedReplyStored
                    && uncachedMarkedUnread
                    && fakeOpenAiServer.Errors.Count == 0
                    && !mdApp.HasActiveTurnForTest(reviewActiveSessionId);

                mdApp.ResetUncachedReviewPromptForTest();
                var cachedSwitchDeadline = DateTime.UtcNow.AddSeconds(10);
                mdApp.OpenLiveSidebarSessionByIdForTest(reviewActiveSessionId);
                while (DateTime.UtcNow < cachedSwitchDeadline
                    && (mdApp.IsLiveSessionLoadingForTest
                        || !string.Equals(mdApp.ActiveLiveSessionIdForTest, reviewActiveSessionId, StringComparison.Ordinal)))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var backToOwnerDeadline = DateTime.UtcNow.AddSeconds(10);
                mdApp.OpenLiveSidebarSessionByIdForTest(reviewOwnerSessionId);
                while (DateTime.UtcNow < backToOwnerDeadline
                    && (mdApp.IsLiveSessionLoadingForTest
                        || !string.Equals(mdApp.ActiveLiveSessionIdForTest, reviewOwnerSessionId, StringComparison.Ordinal)))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                mdApp.SuppressReviewBackendLaunchForTest = true;
                var cachedDraftId = await mdApp
                    .SeedReviewDraftForActiveContextAsync("note.md", 12, 12, "cached routing note", clampToWorktree: false)
                    .ConfigureAwait(false);
                mdHost.Settle();
                mdApp.ShowRightPanelStateForTest(0, 0, 0, 1);
                mdHost.Settle();
                var cachedSendButtons = mdHost.FindAll("发送全部 1", Role.Button);
                if (cachedSendButtons.Count > 0)
                {
                    var cachedSend = cachedSendButtons[0];
                    mdHost.Click(
                        cachedSend.Bounds.X + (cachedSend.Bounds.Width * 0.5f),
                        cachedSend.Bounds.Y + (cachedSend.Bounds.Height * 0.5f));
                }

                var cachedSendDeadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < cachedSendDeadline
                    && (mdApp.ReviewSendBusyForTest || mdApp.ReviewCommentCountForTest > 0))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var cachedQueueCount = mdApp.QueuedReviewPromptsForSessionForTest(reviewActiveSessionId);
                var cachedPrompt = mdApp.LastQueuedReviewPromptForSessionForTest(reviewActiveSessionId);
                var cachedStayedOnOwner = string.Equals(mdApp.ActiveLiveSessionIdForTest, reviewOwnerSessionId, StringComparison.Ordinal);
                var cachedNoDirect = string.IsNullOrEmpty(mdApp.LastUncachedReviewPromptForTest);
                var restoreDeadline = DateTime.UtcNow.AddSeconds(10);
                mdApp.OpenLiveSidebarSessionByIdForTest(reviewActiveSessionId);
                while (DateTime.UtcNow < restoreDeadline
                    && (mdApp.IsLiveSessionLoadingForTest
                        || !string.Equals(mdApp.ActiveLiveSessionIdForTest, reviewActiveSessionId, StringComparison.Ordinal)))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var restoredPrompt = mdApp.ActiveComposerLastQueuedPromptForTest;
                mdApp.SuppressReviewBackendLaunchForTest = false;
                var cachedOk = cachedDraftId > 0
                    && cachedQueueCount == 1
                    && cachedPrompt.Contains("cached routing note", StringComparison.Ordinal)
                    && cachedStayedOnOwner
                    && cachedNoDirect
                    && restoredPrompt.Contains("cached routing note", StringComparison.Ordinal);
                sb.AppendLine($"[LiveReviewRouting] UncachedDirect={uncachedOk}, UncachedRequests={fakeOpenAiServer.RequestCount}, UncachedReplyStored={uncachedReplyStored}, UncachedUnread={uncachedMarkedUnread}, UncachedQueue={uncachedQueueCount}, CachedBackground={cachedOk}, CachedQueue={cachedQueueCount}, Restored={restoredPrompt.Length > 0}");
                if (!uncachedOk || !cachedOk)
                {
                    sb.AppendLine("  - Expected cross-session review send to stay on the owner session, deliver through the real backend with the fake provider, and queue into the cached target");
                    exitCode = 1;
                }

                // Live PR/MR compose + Git ship actions against fake gh/glab executables.
                var prComposeDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < prComposeDeadline && !mdApp.CanComposePullRequestForTest)
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                var canCompose = mdApp.CanComposePullRequestForTest;
                var glabDeadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < glabDeadline && !mdApp.GitLabAvailableForTest)
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                var glabAvailable = mdApp.GitLabAvailableForTest;
                mdApp.SetPlanOverlayOpenForTest(true);
                var planPrDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < planPrDeadline && !mdApp.PlanOverlayReadyForTest)
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var planPrButtons = mdHost.FindAll("从计划开 PR…", Role.Button);
                var planPrClicked = false;
                if (planPrButtons.Count > 0)
                {
                    var planPrButton = planPrButtons[0];
                    mdHost.Click(
                        planPrButton.Bounds.X + (planPrButton.Bounds.Width * 0.5f),
                        planPrButton.Bounds.Y + (planPrButton.Bounds.Height * 0.5f));
                    planPrClicked = true;
                }

                var prefillDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < prefillDeadline && !mdApp.IsPullRequestComposeOpenForTest)
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var prefillOpen = mdApp.IsPullRequestComposeOpenForTest;
                var prefillFromPlan = mdApp.PullRequestComposeFromPlanForTest;
                var prefillTitle = mdApp.PullRequestComposeTitleForTest;
                var prefillBody = mdApp.PullRequestComposeBodyForTest;
                var prefillBranch = mdApp.PullRequestComposeBranchForTest;
                var prefillBase = mdApp.PullRequestComposeBaseBranchForTest;
                var prefillOk = canCompose
                    && planPrClicked
                    && prefillOpen
                    && prefillFromPlan
                    && string.Equals(prefillTitle, "pr-branch", StringComparison.Ordinal)
                    && string.Equals(prefillBranch, "pr-branch", StringComparison.Ordinal)
                    && string.Equals(prefillBase, "main", StringComparison.Ordinal)
                    && prefillBody.Contains("Plan steady step", StringComparison.Ordinal)
                    && prefillBody.Contains("## Plan", StringComparison.Ordinal);

                if (File.Exists(fakeCliLog))
                {
                    File.Delete(fakeCliLog);
                }

                const string uiPrStatus = "已打开 PR #42。";
                Environment.SetEnvironmentVariable(
                    "FORGE_FAKE_PR_VIEW_JSON",
                    "{\"number\":42,\"url\":\"https://github.com/verify/repo/pull/42\",\"state\":\"OPEN\","
                    + "\"title\":\"Verified UI PR title\",\"body\":\"UI PR body\",\"headRefName\":\"pr-branch\","
                    + "\"baseRefName\":\"main\",\"headRefOid\":\"abc123\",\"isDraft\":false,\"isCrossRepository\":false}");
                mdApp.SetPullRequestComposeFieldsForTest(
                    " Verified UI PR title ",
                    "UI PR body\n- item",
                    draft: true);
                var createButtons = mdHost.FindAll("创建", Role.Button);
                var createClicked = false;
                if (createButtons.Count > 0)
                {
                    var createButton = createButtons[0];
                    mdHost.Click(
                        createButton.Bounds.X + (createButton.Bounds.Width * 0.5f),
                        createButton.Bounds.Y + (createButton.Bounds.Height * 0.5f));
                    createClicked = true;
                }

                var prDoneDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < prDoneDeadline
                    && (mdApp.IsPullRequestComposeOpenForTest
                        || mdApp.GitDockRunningForTest
                        || mdApp.GitPullRequestNumberForTest != 42
                        || !string.Equals(mdApp.StatusMessageForTest, uiPrStatus, StringComparison.Ordinal)))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var uiPrCalls = ReadFakeCliLog(fakeCliLog);
                var uiPrCall = uiPrCalls.LastOrDefault(static call =>
                    call.Args.Length >= 2 && call.Args[0] == "pr" && call.Args[1] == "create");
                var uiPrBodyFile = uiPrCall is null ? null : ReadFakeOptionValue(uiPrCall.Args, "--body-file");
                var uiPrCallOk = uiPrCall is not null
                    && string.Equals(ReadFakeOptionValue(uiPrCall.Args, "--title"), "Verified UI PR title", StringComparison.Ordinal)
                    && string.Equals(ReadFakeOptionValue(uiPrCall.Args, "--base"), "main", StringComparison.Ordinal)
                    && string.Equals(ReadFakeOptionValue(uiPrCall.Args, "--head"), "pr-branch", StringComparison.Ordinal)
                    && string.Equals(uiPrCall.Body, "UI PR body\n- item", StringComparison.Ordinal)
                    && Array.IndexOf(uiPrCall.Args, "--draft") >= 0
                    && uiPrBodyFile is not null
                    && !File.Exists(uiPrBodyFile);
                var uiPrStatusOk = createClicked
                    && string.Equals(mdApp.StatusMessageForTest, uiPrStatus, StringComparison.Ordinal)
                    && mdApp.GitPullRequestNumberForTest == 42
                    && !mdApp.IsPullRequestComposeOpenForTest
                    && !mdApp.GitDockRunningForTest;
                var uiPlanStatusOk = string.Equals(mdApp.PlanStatusTextForTest, uiPrStatus, StringComparison.Ordinal)
                    && !mdApp.PlanStatusFailureForTest;
                mdApp.SetPlanOverlayOpenForTest(false);
                mdHost.Settle();

                // MR compose through the real compose path with gitLab=true.
                if (File.Exists(fakeCliLog))
                {
                    File.Delete(fakeCliLog);
                }

                Environment.SetEnvironmentVariable("FORGE_FAKE_PR_VIEW_JSON", null);
                mdApp.RequestPullRequestComposeForTest(gitLab: true);
                var mrPrefillDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < mrPrefillDeadline && !mdApp.IsPullRequestComposeOpenForTest)
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var mrPrefillOpen = mdApp.IsPullRequestComposeOpenForTest
                    && mdApp.PullRequestComposeGitLabForTest
                    && !mdApp.PullRequestComposeFromPlanForTest
                    && string.Equals(mdApp.PullRequestComposeBranchForTest, "pr-branch", StringComparison.Ordinal)
                    && string.Equals(mdApp.PullRequestComposeBaseBranchForTest, "main", StringComparison.Ordinal);
                mdApp.SetPullRequestComposeFieldsForTest(" Verified UI MR title ", "UI MR body", draft: true);
                var mrCreateButtons = mdHost.FindAll("创建", Role.Button);
                var mrCreateClicked = false;
                if (mrCreateButtons.Count > 0)
                {
                    var mrCreateButton = mrCreateButtons[0];
                    mdHost.Click(
                        mrCreateButton.Bounds.X + (mrCreateButton.Bounds.Width * 0.5f),
                        mrCreateButton.Bounds.Y + (mrCreateButton.Bounds.Height * 0.5f));
                    mrCreateClicked = true;
                }

                var mrDoneDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < mrDoneDeadline
                    && (mdApp.IsPullRequestComposeOpenForTest
                        || mdApp.GitDockRunningForTest
                        || !string.Equals(mdApp.StatusMessageForTest, "合并请求已创建。", StringComparison.Ordinal)))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var uiMrCalls = ReadFakeCliLog(fakeCliLog);
                var uiMrCall = uiMrCalls.LastOrDefault(static call =>
                    call.Args.Length >= 2 && call.Args[0] == "mr" && call.Args[1] == "create");
                var uiMrCallOk = uiMrCall is not null
                    && string.Equals(ReadFakeOptionValue(uiMrCall.Args, "--title"), "Verified UI MR title", StringComparison.Ordinal)
                    && string.Equals(ReadFakeOptionValue(uiMrCall.Args, "--target-branch"), "main", StringComparison.Ordinal)
                    && string.Equals(ReadFakeOptionValue(uiMrCall.Args, "--source-branch"), "pr-branch", StringComparison.Ordinal)
                    && string.Equals(uiMrCall.Body, "UI MR body", StringComparison.Ordinal)
                    && Array.IndexOf(uiMrCall.Args, "--yes") >= 0
                    && Array.IndexOf(uiMrCall.Args, "--draft") >= 0;
                var uiMrOk = glabAvailable
                    && mrPrefillOpen
                    && mrCreateClicked
                    && uiMrCallOk
                    && string.Equals(mdApp.StatusMessageForTest, "合并请求已创建。", StringComparison.Ordinal)
                    && !mdApp.IsPullRequestComposeOpenForTest
                    && !mdApp.GitDockRunningForTest;

                // Git ship menu ready/reopen actions call the backend and report their status.
                if (File.Exists(fakeCliLog))
                {
                    File.Delete(fakeCliLog);
                }

                Environment.SetEnvironmentVariable(
                    "FORGE_FAKE_PR_VIEW_JSON",
                    "{\"number\":42,\"url\":\"https://github.com/verify/repo/pull/42\",\"state\":\"OPEN\","
                    + "\"title\":\"Verify UI PR\",\"body\":\"Body\",\"headRefName\":\"pr-branch\","
                    + "\"baseRefName\":\"main\",\"headRefOid\":\"abc123\",\"isDraft\":true,\"isCrossRepository\":false}");
                var readyShipIdleDeadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < readyShipIdleDeadline && mdApp.IsGitShipStateReadInFlightForTest)
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                mdApp.ShowRightPanelStateForTest(0, 1, 0, 0);
                mdApp.ShowGitShipMenuForTest(
                    new Forge.Workspace.GhPullRequest(
                        42,
                        "https://github.com/verify/repo/pull/42",
                        Forge.Workspace.GhPullRequestState.Open,
                        "Verify UI PR",
                        "Body",
                        "pr-branch",
                        "main",
                        "abc123",
                        IsDraft: true,
                        IsCrossRepository: false),
                    glabAvailable: true);
                mdHost.Settle();
                var readyMenuItems = mdHost.FindAll("标记为可评审", Role.MenuItem);
                var readyClicked = false;
                if (readyMenuItems.Count > 0)
                {
                    var readyItem = readyMenuItems[0];
                    mdHost.Click(
                        readyItem.Bounds.X + 20f,
                        readyItem.Bounds.Y + (readyItem.Bounds.Height * 0.5f));
                    readyClicked = true;
                }

                var readyDoneDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < readyDoneDeadline
                    && (mdApp.GitDockRunningForTest
                        || !string.Equals(mdApp.StatusMessageForTest, "PR #42 已可评审。", StringComparison.Ordinal)))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var readyLog = ReadFakeCliLog(fakeCliLog);
                var readyActionOk = readyClicked
                    && string.Equals(mdApp.StatusMessageForTest, "PR #42 已可评审。", StringComparison.Ordinal)
                    && readyLog.Any(static call =>
                        call.Args.Length == 3 && call.Args[0] == "pr" && call.Args[1] == "ready" && call.Args[2] == "42");
                var reopenShipIdleDeadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < reopenShipIdleDeadline && mdApp.IsGitShipStateReadInFlightForTest)
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                Environment.SetEnvironmentVariable(
                    "FORGE_FAKE_PR_VIEW_JSON",
                    "{\"number\":43,\"url\":\"https://github.com/verify/repo/pull/43\",\"state\":\"CLOSED\","
                    + "\"title\":\"Verify Closed UI PR\",\"body\":\"Body\",\"headRefName\":\"pr-branch\","
                    + "\"baseRefName\":\"main\",\"headRefOid\":\"def456\",\"isDraft\":false,\"isCrossRepository\":false}");
                mdApp.ShowGitShipMenuForTest(
                    new Forge.Workspace.GhPullRequest(
                        43,
                        "https://github.com/verify/repo/pull/43",
                        Forge.Workspace.GhPullRequestState.Closed,
                        "Verify Closed UI PR",
                        "Body",
                        "pr-branch",
                        "main",
                        "def456",
                        IsDraft: false,
                        IsCrossRepository: false),
                    glabAvailable: true);
                mdHost.Settle();
                var reopenMenuItems = mdHost.FindAll("重新打开 PR", Role.MenuItem);
                var reopenClicked = false;
                if (reopenMenuItems.Count > 0)
                {
                    var reopenItem = reopenMenuItems[0];
                    mdHost.Click(
                        reopenItem.Bounds.X + 20f,
                        reopenItem.Bounds.Y + (reopenItem.Bounds.Height * 0.5f));
                    reopenClicked = true;
                }

                var reopenDoneDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < reopenDoneDeadline
                    && (mdApp.GitDockRunningForTest
                        || !string.Equals(mdApp.StatusMessageForTest, "PR #43 已重新打开。", StringComparison.Ordinal)))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var reopenLog = ReadFakeCliLog(fakeCliLog);
                var reopenActionOk = reopenClicked
                    && string.Equals(mdApp.StatusMessageForTest, "PR #43 已重新打开。", StringComparison.Ordinal)
                    && reopenLog.Any(static call =>
                        call.Args.Length == 3 && call.Args[0] == "pr" && call.Args[1] == "reopen" && call.Args[2] == "43");
                mdApp.CloseGitDockMenuForTest();
                mdHost.Settle();

                sb.AppendLine($"[LivePullRequestCompose] CanCompose={canCompose}, Prefill={prefillOk}, Create={uiPrStatusOk && uiPrCallOk}, PlanStatus={uiPlanStatusOk}, MergeRequest={uiMrOk}, Ready={readyActionOk}, Reopen={reopenActionOk}");
                if (!prefillOk || !uiPrStatusOk || !uiPrCallOk || !uiPlanStatusOk || !uiMrOk || !readyActionOk || !reopenActionOk)
                {
                    sb.AppendLine("  - Expected live PR/MR compose prefill, create success, plan status update and Git menu ready/reopen actions against fake CLI tools");
                    foreach (var call in ReadFakeCliLog(fakeCliLog))
                    {
                        sb.AppendLine("    * fake call: " + string.Join(' ', call.Args));
                    }

                    exitCode = 1;
                }

                // Same PR/MR flows in English: status bar and plan status follow the active UI language.
                var enShipIdleDeadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < enShipIdleDeadline && mdApp.IsGitShipStateReadInFlightForTest)
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                mdApp.ApplyLanguageForTest("en");
                mdHost.Settle();
                if (File.Exists(fakeCliLog))
                {
                    File.Delete(fakeCliLog);
                }

                Environment.SetEnvironmentVariable(
                    "FORGE_FAKE_PR_VIEW_JSON",
                    "{\"number\":77,\"url\":\"https://github.com/verify/repo/pull/77\",\"state\":\"OPEN\","
                    + "\"title\":\"English UI PR title\",\"body\":\"English UI PR body\",\"headRefName\":\"pr-branch\","
                    + "\"baseRefName\":\"main\",\"headRefOid\":\"abc123\",\"isDraft\":false,\"isCrossRepository\":false}");
                Environment.SetEnvironmentVariable("FORGE_FAKE_PR_CREATE_OUTPUT", "https://github.com/verify/repo/pull/77");
                mdApp.SetPlanOverlayOpenForTest(true);
                var enPlanDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < enPlanDeadline && !mdApp.PlanOverlayReadyForTest)
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var enPlanButtons = mdHost.FindAll("Open a pull request from this plan…", Role.Button);
                var enPlanClicked = false;
                if (enPlanButtons.Count > 0)
                {
                    var enPlanButton = enPlanButtons[0];
                    mdHost.Click(
                        enPlanButton.Bounds.X + (enPlanButton.Bounds.Width * 0.5f),
                        enPlanButton.Bounds.Y + (enPlanButton.Bounds.Height * 0.5f));
                    enPlanClicked = true;
                }

                var enPrOpenDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < enPrOpenDeadline && !mdApp.IsPullRequestComposeOpenForTest)
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var enPrPrefill = mdApp.IsPullRequestComposeOpenForTest
                    && mdApp.PullRequestComposeFromPlanForTest;
                mdApp.SetPullRequestComposeFieldsForTest("English UI PR title", "English UI PR body", draft: false);
                var enPrCreateButtons = mdHost.FindAll("Create", Role.Button);
                var enPrCreateClicked = false;
                if (enPrCreateButtons.Count > 0)
                {
                    var enPrCreateButton = enPrCreateButtons[0];
                    mdHost.Click(
                        enPrCreateButton.Bounds.X + (enPrCreateButton.Bounds.Width * 0.5f),
                        enPrCreateButton.Bounds.Y + (enPrCreateButton.Bounds.Height * 0.5f));
                    enPrCreateClicked = true;
                }

                const string enPrStatus = "Opened pull request #77.";
                var enPrDoneDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < enPrDoneDeadline
                    && (mdApp.IsPullRequestComposeOpenForTest
                        || mdApp.GitDockRunningForTest
                        || mdApp.GitPullRequestNumberForTest != 77
                        || !string.Equals(mdApp.StatusMessageForTest, enPrStatus, StringComparison.Ordinal)))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var enPrLog = ReadFakeCliLog(fakeCliLog);
                var enPrCall = enPrLog.LastOrDefault(static call =>
                    call.Args.Length >= 2 && call.Args[0] == "pr" && call.Args[1] == "create");
                var enPlanPrOk = enPlanClicked
                    && enPrPrefill
                    && enPrCreateClicked
                    && enPrCall is not null
                    && string.Equals(ReadFakeOptionValue(enPrCall.Args, "--title"), "English UI PR title", StringComparison.Ordinal)
                    && string.Equals(enPrCall.Body, "English UI PR body", StringComparison.Ordinal)
                    && Array.IndexOf(enPrCall.Args, "--draft") < 0
                    && string.Equals(mdApp.StatusMessageForTest, enPrStatus, StringComparison.Ordinal)
                    && mdApp.GitPullRequestNumberForTest == 77
                    && !mdApp.IsPullRequestComposeOpenForTest
                    && !mdApp.GitDockRunningForTest
                    && string.Equals(mdApp.PlanStatusTextForTest, enPrStatus, StringComparison.Ordinal)
                    && !mdApp.PlanStatusFailureForTest;
                mdApp.SetPlanOverlayOpenForTest(false);
                Environment.SetEnvironmentVariable("FORGE_FAKE_PR_CREATE_OUTPUT", null);
                var enMrShipIdleDeadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < enMrShipIdleDeadline && mdApp.IsGitShipStateReadInFlightForTest)
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                if (File.Exists(fakeCliLog))
                {
                    File.Delete(fakeCliLog);
                }

                Environment.SetEnvironmentVariable("FORGE_FAKE_PR_VIEW_JSON", null);
                mdApp.RequestPullRequestComposeForTest(gitLab: true);
                var enMrOpenDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < enMrOpenDeadline && !mdApp.IsPullRequestComposeOpenForTest)
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var enMrPrefill = mdApp.IsPullRequestComposeOpenForTest
                    && mdApp.PullRequestComposeGitLabForTest
                    && !mdApp.PullRequestComposeFromPlanForTest;
                mdApp.SetPullRequestComposeFieldsForTest("English UI MR title", "English UI MR body", draft: false);
                var enMrCreateButtons = mdHost.FindAll("Create", Role.Button);
                var enMrCreateClicked = false;
                if (enMrCreateButtons.Count > 0)
                {
                    var enMrCreateButton = enMrCreateButtons[0];
                    mdHost.Click(
                        enMrCreateButton.Bounds.X + (enMrCreateButton.Bounds.Width * 0.5f),
                        enMrCreateButton.Bounds.Y + (enMrCreateButton.Bounds.Height * 0.5f));
                    enMrCreateClicked = true;
                }

                var enMrDoneDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < enMrDoneDeadline
                    && (mdApp.IsPullRequestComposeOpenForTest
                        || mdApp.GitDockRunningForTest
                        || !string.Equals(mdApp.StatusMessageForTest, "The merge request is open.", StringComparison.Ordinal)))
                {
                    mdHost.Advance(0.016);
                    mdHost.Pump();
                    await Task.Delay(10).ConfigureAwait(false);
                }

                mdHost.Settle();
                var enMrLog = ReadFakeCliLog(fakeCliLog);
                var enMrCall = enMrLog.LastOrDefault(static call =>
                    call.Args.Length >= 2 && call.Args[0] == "mr" && call.Args[1] == "create");
                var enMrOk = enMrPrefill
                    && enMrCreateClicked
                    && enMrCall is not null
                    && string.Equals(ReadFakeOptionValue(enMrCall.Args, "--title"), "English UI MR title", StringComparison.Ordinal)
                    && string.Equals(enMrCall.Body, "English UI MR body", StringComparison.Ordinal)
                    && Array.IndexOf(enMrCall.Args, "--draft") < 0
                    && string.Equals(mdApp.StatusMessageForTest, "The merge request is open.", StringComparison.Ordinal)
                    && !mdApp.IsPullRequestComposeOpenForTest
                    && !mdApp.GitDockRunningForTest;
                sb.AppendLine($"[LivePullRequestLocalization] EnPlanPr={enPlanPrOk}, EnMr={enMrOk}, Problems={mdHost.Check().Count}");
                if (!enPlanPrOk || !enMrOk)
                {
                    sb.AppendLine("  - Expected English UI PR/MR status bar and plan status messages to follow the active language");
                    exitCode = 1;
                }

                // Persistent inbox: a queued prompt is stored in session_inbox, removed from the cache with the
                // session state and comes back as a paused queue item when the session is reopened.
                var inboxSessionId = mdApp.ActiveLiveSessionIdForTest ?? string.Empty;
                var inboxOtherId = mdApp.LiveSessionIdsForTest.FirstOrDefault(
                    id => !string.Equals(id, inboxSessionId, StringComparison.Ordinal)) ?? string.Empty;
                var inboxPersisted = false;
                if (inboxSessionId.Length > 0 && inboxOtherId.Length > 0)
                {
                    mdApp.ClearComposerQueueForTest();
                    await mdApp.FlushComposerInboxWritesForTestAsync().ConfigureAwait(false);
                    mdApp.EnqueueComposerQueueDraftForTest("persisted-inbox-note");
                    await mdApp.FlushComposerInboxWritesForTestAsync().ConfigureAwait(false);
                    mdApp.OpenLiveSidebarSessionByIdForTest(inboxOtherId);
                    var inboxSwitchDeadline = DateTime.UtcNow.AddSeconds(10);
                    while (DateTime.UtcNow < inboxSwitchDeadline
                        && (mdApp.IsLiveSessionLoadingForTest
                            || !string.Equals(mdApp.ActiveLiveSessionIdForTest, inboxOtherId, StringComparison.Ordinal)))
                    {
                        mdHost.Advance(0.016);
                        mdHost.Pump();
                        await Task.Delay(10).ConfigureAwait(false);
                    }

                    mdHost.Settle();
                    mdApp.ForgetComposerSessionStateForTest(inboxSessionId);
                    mdApp.OpenLiveSidebarSessionByIdForTest(inboxSessionId);
                    var inboxRestoreDeadline = DateTime.UtcNow.AddSeconds(10);
                    while (DateTime.UtcNow < inboxRestoreDeadline
                        && (mdApp.IsLiveSessionLoadingForTest
                            || !string.Equals(mdApp.ActiveLiveSessionIdForTest, inboxSessionId, StringComparison.Ordinal)
                            || mdApp.ComposerQueueCountForTest != 1))
                    {
                        mdHost.Advance(0.016);
                        mdHost.Pump();
                        await Task.Delay(10).ConfigureAwait(false);
                    }

                    mdHost.Settle();
                    inboxPersisted = mdApp.ComposerQueueCountForTest == 1
                        && mdApp.ComposerQueuePausedForTest
                        && string.Equals(mdApp.ComposerFirstQueuedTextForTest, "persisted-inbox-note", StringComparison.Ordinal);
                    mdApp.ClearComposerQueueForTest();
                    await mdApp.FlushComposerInboxWritesForTestAsync().ConfigureAwait(false);

                    var syntheticId = "verify-synthetic-" + Guid.NewGuid().ToString("N")[..8];
                    await mdApp.SeedInboxItemForTestAsync(new SessionInboxItem(
                        syntheticId,
                        inboxSessionId,
                        SessionInboxKind.Synthetic,
                        SessionInboxDelivery.Queue,
                        "synthetic background notice",
                        SyntheticSource: Forge.Abstractions.SyntheticSources.Background,
                        SyntheticDescription: "background notice",
                        EnqueuedAt: DateTimeOffset.UtcNow)).ConfigureAwait(false);
                    mdApp.OpenLiveSidebarSessionByIdForTest(inboxOtherId);
                    var syntheticSwitchDeadline = DateTime.UtcNow.AddSeconds(10);
                    while (DateTime.UtcNow < syntheticSwitchDeadline
                        && (mdApp.IsLiveSessionLoadingForTest
                            || !string.Equals(mdApp.ActiveLiveSessionIdForTest, inboxOtherId, StringComparison.Ordinal)))
                    {
                        mdHost.Advance(0.016);
                        mdHost.Pump();
                        await Task.Delay(10).ConfigureAwait(false);
                    }

                    mdHost.Settle();
                    mdApp.ForgetComposerSessionStateForTest(inboxSessionId);
                    mdApp.OpenLiveSidebarSessionByIdForTest(inboxSessionId);
                    var syntheticRestoreDeadline = DateTime.UtcNow.AddSeconds(10);
                    while (DateTime.UtcNow < syntheticRestoreDeadline
                        && (mdApp.IsLiveSessionLoadingForTest
                            || !string.Equals(mdApp.ActiveLiveSessionIdForTest, inboxSessionId, StringComparison.Ordinal)
                            || mdApp.ComposerQueueCountForTest != 1))
                    {
                        mdHost.Advance(0.016);
                        mdHost.Pump();
                        await Task.Delay(10).ConfigureAwait(false);
                    }

                    mdHost.Settle();
                    inboxPersisted = inboxPersisted
                        && mdApp.ComposerQueueCountForTest == 1
                        && mdApp.ComposerQueuePausedForTest
                        && string.Equals(mdApp.ComposerFirstQueuedTextForTest, "synthetic background notice", StringComparison.Ordinal)
                        && string.Equals(mdApp.ComposerFirstQueuedSyntheticSourceForTest, Forge.Abstractions.SyntheticSources.Background, StringComparison.Ordinal);
                    mdApp.ClearComposerQueueForTest();
                    await mdApp.FlushComposerInboxWritesForTestAsync().ConfigureAwait(false);
                }

                sb.AppendLine($"[LiveInboxPersistence] Session={inboxSessionId.Length > 0}, Persisted={inboxPersisted}, Problems={mdHost.Check().Count}");
                if (!inboxPersisted)
                {
                    sb.AppendLine("  - Expected queued user and synthetic prompts to persist in session_inbox and hydrate paused after reopening the session");
                    exitCode = 1;
                }

                // Automation turn through the window's live runner: active session gets the origin notice and a
                // streaming transcript like a typed turn while approvals stay unattended.
                var automationUiOk = false;
                var automationUiReply = false;
                if (inboxSessionId.Length > 0)
                {
                    var automationBefore = fakeOpenAiServer.RequestCount;
                    var automationTask = mdApp.RunAutomationTurnForTestAsync(
                        inboxSessionId,
                        "automation ui verify prompt",
                        "verify-automation",
                        CancellationToken.None);
                    var automationDeadline = DateTime.UtcNow.AddSeconds(15);
                    while (DateTime.UtcNow < automationDeadline
                        && (!automationTask.IsCompleted
                            || mdApp.HasActiveTurnForTest(inboxSessionId)
                            || !mdApp.TranscriptContainsTextForTest("fake assistant reply marker")))
                    {
                        mdHost.Advance(0.016);
                        mdHost.Pump();
                        await Task.Delay(10).ConfigureAwait(false);
                    }

                    mdHost.Settle();
                    MailboxResult? automationResult = null;
                    if (automationTask.IsCompletedSuccessfully)
                    {
                        automationResult = await automationTask.ConfigureAwait(false);
                    }

                    automationUiReply = mdApp.TranscriptContainsTextForTest("fake assistant reply marker");
                    var originNotice = Loc.Instance.Format("automations.session.origin", "verify-automation");
                    automationUiOk = automationResult?.Status == MailboxStatus.Completed
                        && fakeOpenAiServer.RequestCount > automationBefore
                        && mdApp.TranscriptContainsTextForTest(originNotice)
                        && automationUiReply
                        && !mdApp.HasActiveTurnForTest(inboxSessionId);
                    sb.AppendLine($"[LiveAutomationTurn] Status={automationResult?.Status}, Requests={fakeOpenAiServer.RequestCount - automationBefore}, OriginNotice={mdApp.TranscriptContainsTextForTest(originNotice)}, Reply={automationUiReply}, Problems={mdHost.Check().Count}");
                    if (!automationUiOk)
                    {
                        sb.AppendLine("  - Expected an automation turn to stream through the window transcript with its origin notice and complete");
                        exitCode = 1;
                    }
                }

                // Regression: a receipt that becomes a session's next round while that session is off screen opens the
                // round in the session's parked view. Letting the view attach mid-round instead lost the receipt's notice
                // - the line naming the background Reviewer or job that started the round - and fed the round's first
                // call to the previous round's usage and streaming baselines: the round-end row then showed less usage
                // than the round spent and no tok/s rate.
                if (receiptTargetSessionId.Length > 0 && inboxSessionId.Length > 0)
                {
                    mdApp.OpenLiveSidebarSessionByIdForTest(receiptTargetSessionId);
                    var receiptTargetOpenDeadline = DateTime.UtcNow.AddSeconds(10);
                    while (DateTime.UtcNow < receiptTargetOpenDeadline
                        && (mdApp.IsLiveSessionLoadingForTest
                            || !string.Equals(mdApp.ActiveLiveSessionIdForTest, receiptTargetSessionId, StringComparison.Ordinal)))
                    {
                        mdHost.Advance(0.016);
                        mdHost.Pump();
                        await Task.Delay(10).ConfigureAwait(false);
                    }

                    mdHost.Settle();
                    // Off screen: both receipts land while another session is on screen, so they become turns of the parked view.
                    mdApp.OpenLiveSidebarSessionByIdForTest(inboxSessionId);
                    var receiptParkedDeadline = DateTime.UtcNow.AddSeconds(10);
                    while (DateTime.UtcNow < receiptParkedDeadline
                        && (mdApp.IsLiveSessionLoadingForTest
                            || !string.Equals(mdApp.ActiveLiveSessionIdForTest, inboxSessionId, StringComparison.Ordinal)))
                    {
                        mdHost.Advance(0.016);
                        mdHost.Pump();
                        await Task.Delay(10).ConfigureAwait(false);
                    }

                    mdHost.Settle();
                    var receiptDelivered = true;
                    for (var round = 1; round <= 2; round++)
                    {
                        var receiptText = "<background-result kind=\"subagent\" sessionID=\"verify-reviewer-" + round
                            + "\" agent=\"Reviewer-2\" state=\"completed\" description=\"Reviewer\">\nverdict: approve\nreviewed: verify\n\nno findings\n</background-result>";
                        var deliverTask = mdApp.DeliverReceiptForTestAsync(
                            receiptTargetSessionId,
                            ChatMessage.Synthetic(receiptText, description: "Reviewer", source: SyntheticSources.Subagent));
                        var receiptDeliverDeadline = DateTime.UtcNow.AddSeconds(10);
                        while (!deliverTask.IsCompleted && DateTime.UtcNow < receiptDeliverDeadline)
                        {
                            mdHost.Advance(0.016);
                            mdHost.Pump();
                            await Task.Delay(10).ConfigureAwait(false);
                        }

                        receiptDelivered &= deliverTask.IsCompletedSuccessfully && deliverTask.Result;
                        var receiptRoundDeadline = DateTime.UtcNow.AddSeconds(20);
                        while (DateTime.UtcNow < receiptRoundDeadline)
                        {
                            mdHost.Advance(0.016);
                            mdHost.Pump();
                            var stored = await mdApp.LoadSessionMessagesForTestAsync(receiptTargetSessionId).ConfigureAwait(false);
                            var probe = mdApp.ParkedRoundProbeForTest(receiptTargetSessionId);
                            if (!mdApp.HasActiveTurnForTest(receiptTargetSessionId)
                                && stored.Count >= 2 * round
                                && !probe.EndsWith('|'))
                            {
                                break;
                            }

                            await Task.Delay(10).ConfigureAwait(false);
                        }

                        mdHost.Settle();
                    }

                    var receiptRoundProbe = mdApp.ParkedRoundProbeForTest(receiptTargetSessionId);
                    var receiptMessages = await mdApp.LoadSessionMessagesForTestAsync(receiptTargetSessionId).ConfigureAwait(false);
                    var lastReply = receiptMessages.LastOrDefault(static message =>
                        message.Message.Role == MessageRole.Assistant && message.Usage is not null);
                    var receiptSpend = lastReply?.Usage is { } spent
                        ? "↑" + TextFormat.Number(spent.InputTokens) + " ↓" + TextFormat.Number(spent.OutputTokens) + " · "
                        : string.Empty;
                    var receiptRoundOk = receiptDelivered
                        && receiptRoundProbe.StartsWith("SyntheticNotice|", StringComparison.Ordinal)
                        && receiptRoundProbe.Contains("Reviewer-2", StringComparison.Ordinal)
                        && receiptSpend.Length > 0
                        && receiptRoundProbe.Contains(receiptSpend, StringComparison.Ordinal)
                        && receiptRoundProbe.EndsWith("tok/s", StringComparison.Ordinal);
                    sb.AppendLine($"[ReceiptRoundInParkedSession] Delivered={receiptDelivered}, Spend={receiptSpend}, Probe={receiptRoundProbe}");
                    if (!receiptRoundOk)
                    {
                        sb.AppendLine("  - Expected a receipt that opens a parked session's next round to keep its notice line (naming the background Reviewer) above the round header, and the round's own usage and tok/s rate in the round-end row");
                        exitCode = 1;
                    }

                    mdApp.ForgetParkedSessionViewForTest(receiptTargetSessionId);
                }

                Environment.SetEnvironmentVariable("PATH", mdSavedPath);
                Environment.SetEnvironmentVariable("FORGE_FAKE_CLI_LOG", mdSavedCliLog);
                Environment.SetEnvironmentVariable("FORGE_FAKE_PR_VIEW_JSON", null);
                Environment.SetEnvironmentVariable("FORGE_FAKE_PR_CREATE_OUTPUT", null);
            }

            sb.AppendLine($"[Result] ExitCode={exitCode}");
        }
        catch (Exception ex)
        {
            exitCode = 2;
            sb.AppendLine($"[Exception] {ex}");
        }
        finally
        {
            try
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                if (Directory.Exists(tempDir))
                {
                    DeleteDirectoryRobust(tempDir);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                sb.AppendLine("[Cleanup] " + ex.Message);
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

    private static async Task<int> RunHeadlessSettingsProtoVerification(string? reportPath)
    {
        var sb = new StringBuilder();
        var exitCode = 0;

        try
        {
            using var app = new ForgeSettingsWindowApp();
            using var host = new HeadlessHost(app, new HeadlessOptions
            {
                Title = "Forge Settings 1:1 Prototype Verify",
                Width = 1040,
                Height = 760,
                MinWidth = 720,
                MinHeight = 480,
                Frame = WindowFrame.Custom,
                Language = "zh-CN",
            });

            host.Pump();
            host.Settle();

            string[] sectionKeys =
            [
                "appearance", "editor", "terminal", "keymap", "speech",
                "provider", "agents", "prompts", "verification",
                "tools", "skills", "mcp", "extensions",
                "automations", "git", "projects",
                "network", "notifications", "updates", "environment",
            ];

            foreach (var key in sectionKeys)
            {
                app.NavigateToSection(key);
                host.Settle();
                var issues = host.Check();
                sb.AppendLine($"[Light 1040x760] Section '{key}': problems={issues.Count}");
                foreach (var issue in issues)
                {
                    sb.AppendLine($"  - {issue}");
                    exitCode = 1;
                }
            }

            // Dark mode at MinWidth 720x480
            app.SyncThemeFromHost(isDark: true);
            host.Resize(720, 480);
            host.Settle();
            foreach (var key in new[] { "appearance", "provider", "verification", "automations", "environment" })
            {
                app.NavigateToSection(key);
                host.Settle();
                var issues = host.Check();
                sb.AppendLine($"[Dark 720x480] Section '{key}': problems={issues.Count}");
                foreach (var issue in issues)
                {
                    sb.AppendLine($"  - {issue}");
                    exitCode = 1;
                }
            }

            // Steady-state 0-byte render allocation check
            host.Resize(1040, 760);
            host.Settle();
            var beforeBytes = host.AppRenderAllocatedBytes;
            for (var i = 0; i < 5; i++)
            {
                host.Advance(0.016);
                host.Pump();
            }

            var deltaBytes = host.AppRenderAllocatedBytes - beforeBytes;
            var managedMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
            sb.AppendLine($"[SettingsTelemetry] FramesRendered={host.FramesRendered}, SectionsVerified={sectionKeys.Length}, Steady5PumpAppRenderBytes={deltaBytes}, ManagedMB={managedMb:F2}");
            if (deltaBytes > 0)
            {
                sb.AppendLine($"  - Expected 0 steady-state render bytes, got {deltaBytes}");
                exitCode = 1;
            }
        }
        catch (Exception ex)
        {
            exitCode = 2;
            sb.AppendLine($"[Exception] {ex}");
        }

        if (await VerifySettingsWindowFlowsAsync(sb).ConfigureAwait(false) != 0)
        {
            exitCode = 1;
        }

        sb.AppendLine($"[Result] ExitCode={exitCode}");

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
#endif
}
