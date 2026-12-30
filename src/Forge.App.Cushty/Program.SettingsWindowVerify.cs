using System.Text;
using CushtyUI;
using CushtyUI.Hosting;
using CushtyUI.Platform;
using Forge.App.Cushty.UI.Prototype;
using Forge.App.Localization;
using Forge.UI.Cushty;

namespace Forge.App.Cushty;

internal static partial class Program
{
    private static bool ClickSettingsButton(HeadlessHost host, string name, Role role = Role.Button)
    {
        var matches = host.FindAll(name, role);
        if (matches.Count == 0)
        {
            return false;
        }

        var node = matches[0];
        host.Click(node.Bounds.Center.X, node.Bounds.Center.Y, KeyModifiers.None, 1);
        host.Pump();
        host.Settle();
        return true;
    }

    private static bool ClickSettingsButtonAny(HeadlessHost host, Role role, string first, string second)
    {
        var matches = host.FindAll(first, role);
        if (matches.Count == 0)
        {
            matches = host.FindAll(second, role);
            if (matches.Count == 0)
            {
                return false;
            }
        }

        var node = matches[0];
        host.Click(node.Bounds.Center.X, node.Bounds.Center.Y, KeyModifiers.None, 1);
        host.Pump();
        host.Settle();
        return true;
    }

    private static bool HasSettingsNodeAny(HeadlessHost host, Role role, string first, string second) =>
        host.FindAll(first, role).Count > 0 || host.FindAll(second, role).Count > 0;

    private static async Task<int> VerifySettingsWindowFlowsAsync(StringBuilder sb)
    {
        var exitCode = 0;
        var tempRoot = Path.Combine(Path.GetTempPath(), "forge_cushty_settings_verify_" + Guid.NewGuid().ToString("N")[..8]);
        var dataDir = Path.Combine(tempRoot, "data");
        var workspaceDir = Path.Combine(tempRoot, "workspace");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(workspaceDir);
        try
        {
            Loc.Instance.Apply("zh-Hans");
            using var workbench = new ForgeWorkbenchPrototypeApp(dataDir, workspaceDir);
            using var settings = new ForgeSettingsWindowApp(workbench, "provider");
            using var host = new HeadlessHost(settings, new HeadlessOptions
            {
                Title = "Forge Settings Window Flow Verify",
                Width = 1040,
                Height = 760,
                MinWidth = 720,
                MinHeight = 480,
                Frame = WindowFrame.Custom,
                Language = "zh-CN",
            });
            host.Pump();
            host.Settle();

            var providerOpened = ClickSettingsButton(host, Loc.Instance["providers.section.addServer"]);
            var providerWindows = host.Windows.Count;
            var providerProblems = providerWindows > 1 ? host.Windows[^1].Check().Count : -1;
            var providerCancelled = providerWindows > 1
                && ClickSettingsButton(host.Windows[^1], Loc.Instance["automations.banner.cancel"]);
            host.Pump();
            host.Settle();
            var providerClosed = host.Windows.Count == 1;
            sb.AppendLine($"[SettingsProviderWindow] Opened={providerOpened}, Windows={providerWindows}, Problems={providerProblems}, Cancelled={providerCancelled}, Closed={providerClosed}");
            if (!providerOpened || providerWindows != 2 || providerProblems != 0 || !providerCancelled || !providerClosed)
            {
                sb.AppendLine("  - Expected the provider editor to open as its own window, render without problems, and close on cancel");
                exitCode = 1;
            }

            settings.NavigateToSection("automations");
            host.Pump();
            host.Settle();
            var automationOpened = ClickSettingsButton(host, Loc.Instance["automations.settings.list.new"]);
            var automationWindows = host.Windows.Count;
            var automationProblems = automationWindows > 1 ? host.Windows[^1].Check().Count : -1;
            var automationCancelled = automationWindows > 1
                && ClickSettingsButton(host.Windows[^1], Loc.Instance["automations.banner.cancel"]);
            host.Pump();
            host.Settle();
            var automationClosed = host.Windows.Count == 1;
            sb.AppendLine($"[SettingsAutomationWindow] Opened={automationOpened}, Windows={automationWindows}, Problems={automationProblems}, Cancelled={automationCancelled}, Closed={automationClosed}");
            if (!automationOpened || automationWindows != 2 || automationProblems != 0 || !automationCancelled || !automationClosed)
            {
                sb.AppendLine("  - Expected the automation editor to open as its own window, render without problems, and close on cancel");
                exitCode = 1;
            }

            settings.NavigateToSection("provider");
            host.Pump();
            host.Settle();
            var acpOpened = ClickSettingsButton(host, Loc.Instance["providers.section.acp"]);
            var acpWindows = host.Windows.Count;
            var acpProblems = acpWindows > 1 ? host.Windows[^1].Check().Count : -1;
            var acpClosedButton = acpWindows > 1
                && ClickSettingsButton(host.Windows[^1], Loc.Instance["providers.acp.close"]);
            host.Pump();
            host.Settle();
            var acpClosed = host.Windows.Count == 1;
            sb.AppendLine($"[SettingsAcpWindow] Opened={acpOpened}, Windows={acpWindows}, Problems={acpProblems}, ClosedButton={acpClosedButton}, Closed={acpClosed}");
            if (!acpOpened || acpWindows != 2 || acpProblems != 0 || !acpClosedButton || !acpClosed)
            {
                sb.AppendLine("  - Expected the ACP catalog to open as its own window, render without problems, and close cleanly");
                exitCode = 1;
            }

            await workbench.WaitForInitialBackendLoadAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            sb.AppendLine("[SettingsWindowFlows] Exception=" + ex.Message);
            exitCode = 1;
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
                sb.AppendLine("[SettingsWindowFlows] Cleanup=" + ex.Message);
                exitCode = 1;
            }
        }

        try
        {
            using var settings = new ForgeSettingsWindowApp();
            using var host = new HeadlessHost(settings, new HeadlessOptions
            {
                Title = "Forge Settings Fallback Flow Verify",
                Width = 1040,
                Height = 760,
                MinWidth = 720,
                MinHeight = 480,
                Frame = WindowFrame.Custom,
                Language = "zh-CN",
            });
            host.Pump();
            host.Settle();

            settings.NavigateToSection("mcp");
            host.Pump();
            host.Settle();
            var mcpAddClicked = ClickSettingsButton(host, Loc.Instance["settings.mcp.page.add"]);
            var mcpEditorShown = host.FindAll(Loc.Instance["settings.mcp.editor.cancel"], Role.Button).Count > 0;
            var mcpEditorProblems = host.Check().Count;
            var mcpCancelClicked = ClickSettingsButton(host, Loc.Instance["settings.mcp.editor.cancel"]);
            var mcpEditorClosed = host.FindAll(Loc.Instance["settings.mcp.editor.cancel"], Role.Button).Count == 0;
            var mcpFinalProblems = host.Check().Count;

            var presetsClicked = ClickSettingsButton(host, Loc.Instance["settings.mcp.page.presets"]);
            var presetVisible = HasSettingsNodeAny(host, Role.MenuItem, Loc.Instance["settings.mcp.preset.filesystem"], "Filesystem");
            var presetIssues = host.Check();
            var presetProblems = presetIssues.Count;
            var presetApplied = ClickSettingsButtonAny(host, Role.MenuItem, Loc.Instance["settings.mcp.preset.filesystem"], "Filesystem");
            var presetEditorShown = host.FindAll(Loc.Instance["settings.mcp.editor.cancel"], Role.Button).Count > 0;
            var presetEditorProblems = host.Check().Count;
            var presetEditorCancelled = ClickSettingsButton(host, Loc.Instance["settings.mcp.editor.cancel"]);
            var presetEditorClosed = host.FindAll(Loc.Instance["settings.mcp.editor.cancel"], Role.Button).Count == 0;
            sb.AppendLine($"[SettingsMcpPage] Add={mcpAddClicked}/{mcpEditorShown}/{mcpEditorProblems}, Cancel={mcpCancelClicked}/{mcpEditorClosed}/{mcpFinalProblems}, Presets={presetsClicked}/{presetVisible}/{presetProblems}, PresetApply={presetApplied}/{presetEditorShown}/{presetEditorProblems}, PresetCancel={presetEditorCancelled}/{presetEditorClosed}");
            if (!mcpAddClicked || !mcpEditorShown || mcpEditorProblems != 0 || !mcpCancelClicked || !mcpEditorClosed || mcpFinalProblems != 0 ||
                !presetsClicked || !presetVisible || presetProblems != 0 || !presetApplied || !presetEditorShown || presetEditorProblems != 0 ||
                !presetEditorCancelled || !presetEditorClosed)
            {
                sb.AppendLine("  - Expected the MCP page to open and cancel the editor and presets flyout without layout problems");
                foreach (var issue in presetIssues)
                {
                    sb.AppendLine($"  - Preset issue: {issue}");
                }

                exitCode = 1;
            }

            settings.NavigateToSection("automations");
            host.Pump();
            host.Settle();
            var automationNewClicked = ClickSettingsButton(host, Loc.Instance["automations.settings.list.new"]);
            var automationDialogShown = host.FindAll(Loc.Instance["automations.banner.cancel"], Role.Button).Count > 0;
            var automationDialogProblems = host.Check().Count;
            var automationDialogCancelled = ClickSettingsButton(host, Loc.Instance["automations.banner.cancel"]);
            var automationDialogClosed = host.FindAll(Loc.Instance["automations.banner.cancel"], Role.Button).Count == 0;
            var automationFinalProblems = host.Check().Count;
            sb.AppendLine($"[SettingsAutomationDialog] New={automationNewClicked}/{automationDialogShown}/{automationDialogProblems}, Cancel={automationDialogCancelled}/{automationDialogClosed}/{automationFinalProblems}");
            if (!automationNewClicked || !automationDialogShown || automationDialogProblems != 0 || !automationDialogCancelled ||
                !automationDialogClosed || automationFinalProblems != 0)
            {
                sb.AppendLine("  - Expected the automation editor fallback dialog to open and cancel without layout problems");
                exitCode = 1;
            }

            settings.NavigateToSection("verification");
            host.Pump();
            host.Settle();
            var verificationInitialProblems = host.Check().Count;
            var formalClicked = ClickSettingsButton(host, Loc.Instance["verification.mode.formalE2e"], Role.RadioButton);
            var verificationAfterProblems = host.Check().Count;
            var traceabilityClicked = ClickSettingsButton(host, Loc.Instance["verification.traceability"], Role.Checkbox);
            var verificationFinalProblems = host.Check().Count;
            sb.AppendLine($"[SettingsVerificationPage] Initial={verificationInitialProblems}, FormalClicked={formalClicked}, After={verificationAfterProblems}, TraceabilityClicked={traceabilityClicked}, Final={verificationFinalProblems}");
            if (verificationInitialProblems != 0 || !formalClicked || verificationAfterProblems != 0 ||
                !traceabilityClicked || verificationFinalProblems != 0)
            {
                sb.AppendLine("  - Expected the verification page controls to toggle without layout problems");
                exitCode = 1;
            }

            // A live language switch updates the settings window's long-lived label arrays and cached text.
            Loc.Instance.Apply("en");
            settings.SyncLanguage("en");
            settings.NavigateToSection("appearance");
            host.Pump();
            host.Settle();
            var englishTheme = host.FindAll("Dark", Role.Tab).Count > 0 && host.Check().Count == 0;
            Loc.Instance.Apply("zh-Hans");
            settings.SyncLanguage("zh-Hans");
            host.Pump();
            host.Settle();
            var chineseTheme = host.FindAll("深色", Role.Tab).Count > 0 && host.Check().Count == 0;
            sb.AppendLine($"[SettingsLanguageSwitch] English={englishTheme}, Chinese={chineseTheme}");
            if (!englishTheme || !chineseTheme)
            {
                sb.AppendLine("  - Expected a live settings language switch to update the static dropdown and segment labels");
                exitCode = 1;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            sb.AppendLine("[SettingsFallbackPages] Exception=" + ex.Message);
            exitCode = 1;
        }

        return exitCode;
    }
}
