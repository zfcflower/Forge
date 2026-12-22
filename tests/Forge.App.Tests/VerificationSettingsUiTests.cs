using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.Settings;
using Forge.App.Verification;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The verification settings page and the title-row badge against the real policy service: mode and guardrail edits
/// persist to the chosen scope, the workspace scope creates and clears <c>.forge/verification.json</c>, malformed files
/// show their problem without being overwritten, and the badge hot-tracks global, workspace and active-workspace changes.
/// </summary>
[Collection("forge-app-ui")]
public sealed class VerificationSettingsUiTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-verification-ui-");
    private readonly string workspace;
    private readonly string otherWorkspace;

    public VerificationSettingsUiTests()
    {
        workspace = Path.Combine(directory, "workspace");
        otherWorkspace = Path.Combine(directory, "other");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(otherWorkspace);
    }

    private string SettingsPath => Path.Combine(directory, "settings.json");

    public void Dispose() => TempDirectories.Delete(directory);

    [Fact]
    public Task Settings_page_edits_persist_to_the_selected_scope_and_bind_back_to_the_view() => SharedUi.RunAsync(() =>
    {
        var service = new VerificationPolicyService(SettingsPath);
        using var model = new VerificationSettingsSectionViewModel(service, () => workspace, workspace);
        var view = new VerificationSettingsView { DataContext = model };
        var window = Pane(view);
        try
        {
            Assert.True(Radio(window, "verification-mode-hybrid").IsChecked);
            Assert.True(Check(window, "verification-traceability").IsChecked);
            Assert.True(Check(window, "verification-vacuous").IsChecked);
            Assert.True(Check(window, "verification-legacy-exemption").IsChecked);

            model.IsFormalE2E = true;
            SharedUi.Settle(window);

            Assert.True(Radio(window, "verification-mode-formal-e2e").IsChecked);
            Assert.False(Radio(window, "verification-mode-hybrid").IsChecked);
            Assert.Equal(VerificationMode.FormalE2E, service.Global.Mode);

            model.IsWorkspaceScope = true;
            SharedUi.Settle(window);
            Assert.True(Radio(window, "verification-scope-workspace").IsChecked);
            Assert.True(model.UsesInheritedPolicy);
            Assert.False(model.HasWorkspaceOverride);

            model.RequireFullTraceability = false;
            SharedUi.Settle(window);

            var overridePath = VerificationPolicyService.WorkspaceFilePath(workspace);
            Assert.True(File.Exists(overridePath));
            Assert.True(model.HasWorkspaceOverride);
            Assert.False(model.UsesInheritedPolicy);
            Assert.Equal(
                new VerificationPolicy(
                    VerificationMode.FormalE2E,
                    RequireFullTraceability: false,
                    RejectVacuousProofs: true,
                    ExemptLegacyUnitTests: true),
                service.EffectiveFor(workspace));
            Assert.False(Check(window, "verification-traceability").IsChecked);

            model.ClearWorkspaceOverrideCommand.Execute(null);
            SharedUi.Settle(window);

            Assert.False(File.Exists(overridePath));
            Assert.False(model.HasWorkspaceOverride);
            Assert.True(model.UsesInheritedPolicy);
            Assert.True(model.RequireFullTraceability);
            SharedUi.Settle(window);
            Assert.True(Check(window, "verification-traceability").IsChecked);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task Malformed_workspace_file_shows_its_problem_and_an_edit_does_not_overwrite_it() => SharedUi.RunAsync(() =>
    {
        var service = new VerificationPolicyService(SettingsPath);
        service.SaveGlobal(VerificationPolicy.Default with { Mode = VerificationMode.FormalE2E });
        var overridePath = VerificationPolicyService.WorkspaceFilePath(workspace);
        Directory.CreateDirectory(Path.GetDirectoryName(overridePath)!);
        const string broken = "{not json";
        File.WriteAllText(overridePath, broken);

        using var model = new VerificationSettingsSectionViewModel(service, () => workspace, workspace);
        var view = new VerificationSettingsView { DataContext = model };
        var window = Pane(view);
        try
        {
            model.IsWorkspaceScope = true;
            SharedUi.Settle(window);

            var problem = window.GetVisualDescendants()
                .OfType<Avalonia.Controls.TextBlock>()
                .Single(block => AutomationProperties.GetAutomationId(block) == "verification-problem");
            Assert.True(problem.IsVisible);
            Assert.Equal(model.Problem, problem.Text);
            Assert.False(model.HasWorkspaceOverride);
            Assert.True(model.IsFormalE2E);
            Assert.True(model.HasProblem);

            model.IsHybrid = true;
            SharedUi.Settle(window);

            Assert.Equal(broken, File.ReadAllText(overridePath));
            Assert.True(model.HasProblem);
            Assert.True(model.IsFormalE2E);
            Assert.Equal(VerificationMode.FormalE2E, service.EffectiveFor(workspace).Mode);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task Badge_tracks_global_and_workspace_overrides_and_the_active_workspace() => SharedUi.RunAsync(() =>
    {
        var service = new VerificationPolicyService(SettingsPath);
        string? active = null;
        using var badge = new VerificationBadgeViewModel(service, () => active, workspace);

        Assert.Equal(VerificationStrings.VerificationBadgeHybrid, badge.Text);
        Assert.Equal(
            VerificationStrings.VerificationBadgeTooltip(VerificationStrings.VerificationBadgeSourceGlobal, workspace),
            badge.Tooltip);

        service.SaveGlobal(VerificationPolicy.Default with { Mode = VerificationMode.FormalE2E });
        Assert.Equal(VerificationStrings.VerificationBadgeFormalE2e, badge.Text);
        Assert.Equal(
            VerificationStrings.VerificationBadgeTooltip(VerificationStrings.VerificationBadgeSourceGlobal, workspace),
            badge.Tooltip);

        service.SaveWorkspace(otherWorkspace, VerificationPolicy.Default with { Mode = VerificationMode.Hybrid, RejectVacuousProofs = false });
        Assert.Equal(VerificationStrings.VerificationBadgeFormalE2e, badge.Text);

        active = otherWorkspace;
        badge.Refresh();
        Assert.Equal(VerificationStrings.VerificationBadgeHybrid, badge.Text);
        Assert.Equal(
            VerificationStrings.VerificationBadgeTooltip(VerificationStrings.VerificationBadgeSourceWorkspace, otherWorkspace),
            badge.Tooltip);

        service.SaveGlobal(VerificationPolicy.Default with { Mode = VerificationMode.FormalE2E, RejectVacuousProofs = false });
        Assert.Equal(VerificationStrings.VerificationBadgeHybrid, badge.Text);

        service.ClearWorkspace(otherWorkspace);
        Assert.Equal(VerificationStrings.VerificationBadgeFormalE2e, badge.Text);
        Assert.Equal(
            VerificationStrings.VerificationBadgeTooltip(VerificationStrings.VerificationBadgeSourceGlobal, otherWorkspace),
            badge.Tooltip);

        return Task.CompletedTask;
    });

    [Fact]
    public Task Review_settings_entry_binds_the_agent_review_switch_and_rounds() => SharedUi.RunAsync(() =>
    {
        var preferences = new AppPreferences();
        using var model = new VerificationSettingsSectionViewModel(service: new VerificationPolicyService(SettingsPath), () => workspace, workspace, preferences);
        var view = new VerificationSettingsView { DataContext = model };
        var window = Pane(view);
        try
        {
            var toggle = Check(window, "agents-review-tool");
            Assert.False(toggle.IsChecked);
            Assert.False(preferences.AgentReviewEnabled);

            model.AgentReviewEnabled = true;
            SharedUi.Settle(window);
            Assert.True(preferences.AgentReviewEnabled);
            Assert.True(Check(window, "agents-review-tool").IsChecked);

            Assert.Equal(3, model.ReviewAutoFixRounds);
            model.ReviewAutoFixRounds = 5;
            SharedUi.Settle(window);
            Assert.Equal(5, preferences.ReviewAutoFixRounds);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    private static Window Pane(Control content)
    {
        var window = new Window { Width = 900, Height = 900, Content = content };
        window.Styles.Add(new StyleInclude(new Uri("avares://Forge.App/"))
        {
            Source = new Uri("avares://Forge.App/Resources/ChromeStyles.axaml"),
        });
        window.Show();
        SharedUi.Settle(window);
        return window;
    }

    private static RadioButton Radio(Visual view, string id) =>
        Control<RadioButton>(view, id);

    private static ToggleSwitch Check(Visual view, string id) =>
        Control<ToggleSwitch>(view, id);

    private static T Control<T>(Visual view, string id)
        where T : Control =>
        view.GetVisualDescendants().OfType<T>().Single(control => AutomationProperties.GetAutomationId(control) == id);
}
