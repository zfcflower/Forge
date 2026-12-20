using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Verification;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The verification policy source: global <c>settings.json</c> values, optional <c>.forge/verification.json</c> overrides,
/// field-level fallback for malformed input, and hand-edit refresh. The settings page and the title-row badge read the same
/// snapshot, so one answer here is what both show.
/// </summary>
public sealed class VerificationPolicyTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-verification-");
    private readonly string workspace;

    public VerificationPolicyTests()
    {
        workspace = Path.Combine(directory, "workspace");
        Directory.CreateDirectory(workspace);
    }

    private string SettingsPath => Path.Combine(directory, "settings.json");

    public void Dispose() => TempDirectories.Delete(directory);

    [Fact]
    public void Global_policy_defaults_to_hybrid_with_guardrails_and_saves_without_losing_other_sections()
    {
        File.WriteAllText(SettingsPath, """{"custom":{"keep":1},"preferences":{"theme":"dark"}}""");
        var service = new VerificationPolicyService(SettingsPath);

        Assert.Equal(VerificationPolicy.Default, service.Global);
        Assert.Equal(VerificationPolicy.Default, service.EffectiveFor(workspace));
        Assert.Null(service.GlobalProblem);

        var changed = new VerificationPolicy(
            VerificationMode.FormalE2E,
            FreezeSpecsAndInvariants: false,
            RequireFullTraceability: true,
            RejectVacuousProofs: false,
            ExemptLegacyUnitTests: true);
        service.SaveGlobal(changed);

        Assert.Equal(changed, service.Global);
        Assert.Equal(changed, service.EffectiveFor(workspace));
        using (var document = JsonDocument.Parse(File.ReadAllText(SettingsPath)))
        {
            var root = document.RootElement;
            Assert.Equal(1, root.GetProperty("custom").GetProperty("keep").GetInt32());
            Assert.Equal("dark", root.GetProperty("preferences").GetProperty("theme").GetString());
            var verification = root.GetProperty("verification");
            Assert.Equal("formal-e2e", verification.GetProperty("mode").GetString());
            Assert.False(verification.GetProperty("freezeSpecsAndInvariants").GetBoolean());
            Assert.True(verification.GetProperty("requireFullTraceability").GetBoolean());
            Assert.False(verification.GetProperty("rejectVacuousProofs").GetBoolean());
            Assert.True(verification.GetProperty("exemptLegacyUnitTests").GetBoolean());
        }

        var reloaded = new VerificationPolicyService(SettingsPath);
        Assert.Equal(changed, reloaded.Global);
        Assert.Null(reloaded.GlobalProblem);
    }

    [Fact]
    public void Workspace_override_replaces_only_its_fields_and_clearing_restores_global_with_a_change_event()
    {
        var service = new VerificationPolicyService(SettingsPath);
        var global = new VerificationPolicy(
            VerificationMode.FormalE2E,
            FreezeSpecsAndInvariants: false,
            RequireFullTraceability: true,
            RejectVacuousProofs: false,
            ExemptLegacyUnitTests: true);
        service.SaveGlobal(global);
        var overridePath = VerificationPolicyService.WorkspaceFilePath(workspace);
        Directory.CreateDirectory(Path.GetDirectoryName(overridePath)!);
        File.WriteAllText(overridePath, """{"mode":"hybrid","freezeSpecsAndInvariants":true}""");

        var state = service.WorkspaceState(workspace);
        Assert.True(state.HasOverride);
        Assert.Null(state.Problem);
        Assert.Equal(
            new VerificationPolicy(
                VerificationMode.Hybrid,
                FreezeSpecsAndInvariants: true,
                RequireFullTraceability: true,
                RejectVacuousProofs: false,
                ExemptLegacyUnitTests: true),
            state.Policy);

        var events = new List<VerificationChangedEventArgs>();
        service.Changed += (_, e) => events.Add(e);
        service.ClearWorkspace(workspace);

        Assert.False(File.Exists(overridePath));
        Assert.Equal(global, service.EffectiveFor(workspace));
        Assert.False(service.WorkspaceState(workspace).HasOverride);
        var changed = Assert.Single(events);
        Assert.Equal(workspace, changed.WorkspaceDirectory);
    }

    [Fact]
    public void Malformed_workspace_file_falls_back_to_global_and_refuses_to_be_overwritten()
    {
        var service = new VerificationPolicyService(SettingsPath);
        var global = new VerificationPolicy(
            VerificationMode.FormalE2E,
            FreezeSpecsAndInvariants: false,
            RequireFullTraceability: true,
            RejectVacuousProofs: true,
            ExemptLegacyUnitTests: true);
        service.SaveGlobal(global);
        var overridePath = VerificationPolicyService.WorkspaceFilePath(workspace);
        Directory.CreateDirectory(Path.GetDirectoryName(overridePath)!);
        const string broken = "{not json";
        File.WriteAllText(overridePath, broken);

        var state = service.WorkspaceState(workspace);

        Assert.False(state.HasOverride);
        Assert.NotNull(state.Problem);
        Assert.Contains(".forge/verification.json", state.Problem, StringComparison.Ordinal);
        Assert.Equal(global, state.Policy);
        Assert.Throws<InvalidOperationException>(() => service.SaveWorkspace(workspace, VerificationPolicy.Default));
        Assert.Equal(broken, File.ReadAllText(overridePath));
    }

    [Fact]
    public void Invalid_fields_fall_back_individually_and_report_the_problem()
    {
        File.WriteAllText(
            SettingsPath,
            """{"verification":{"mode":"bogus","freezeSpecsAndInvariants":false,"rejectVacuousProofs":"no"}}""");
        var service = new VerificationPolicyService(SettingsPath);

        Assert.Equal(
            new VerificationPolicy(
                VerificationMode.Hybrid,
                FreezeSpecsAndInvariants: false,
                RequireFullTraceability: true,
                RejectVacuousProofs: true,
                ExemptLegacyUnitTests: true),
            service.Global);
        Assert.NotNull(service.GlobalProblem);
        Assert.Contains("verification.mode", service.GlobalProblem, StringComparison.Ordinal);
        Assert.Contains("verification.rejectVacuousProofs", service.GlobalProblem, StringComparison.Ordinal);

        var workspace = Path.Combine(directory, "partial-workspace");
        Directory.CreateDirectory(workspace);
        var overridePath = VerificationPolicyService.WorkspaceFilePath(workspace);
        Directory.CreateDirectory(Path.GetDirectoryName(overridePath)!);
        File.WriteAllText(
            overridePath,
            """{"mode":"formal-e2e","freezeSpecsAndInvariants":"no","exemptLegacyUnitTests":false}""");
        var serviceWithValidGlobal = NewServiceWithGlobalMode(VerificationMode.Hybrid);

        var state = serviceWithValidGlobal.WorkspaceState(workspace);

        Assert.True(state.HasOverride);
        Assert.NotNull(state.Problem);
        Assert.Contains("freezeSpecsAndInvariants", state.Problem, StringComparison.Ordinal);
        Assert.Equal(VerificationMode.FormalE2E, state.Policy.Mode);
        Assert.True(state.Policy.FreezeSpecsAndInvariants);
        Assert.False(state.Policy.ExemptLegacyUnitTests);
    }

    [Fact]
    public void Refresh_picks_up_workspace_hand_edits_and_raises_a_workspace_change()
    {
        var service = new VerificationPolicyService(SettingsPath);
        Assert.Equal(VerificationPolicy.Default, service.EffectiveFor(workspace));
        var overridePath = VerificationPolicyService.WorkspaceFilePath(workspace);
        Directory.CreateDirectory(Path.GetDirectoryName(overridePath)!);
        File.WriteAllText(overridePath, """{"mode":"formal-e2e"}""");

        var events = new List<VerificationChangedEventArgs>();
        service.Changed += (_, e) => events.Add(e);
        service.Refresh();

        var formal = service.EffectiveFor(workspace);
        Assert.Equal(VerificationMode.FormalE2E, formal.Mode);
        Assert.True(formal.FreezeSpecsAndInvariants);
        Assert.Equal(workspace, Assert.Single(events).WorkspaceDirectory);

        File.WriteAllText(overridePath, """{"mode":"hybrid","freezeSpecsAndInvariants":false}""");
        service.Refresh();

        var changed = service.EffectiveFor(workspace);
        Assert.Equal(VerificationMode.Hybrid, changed.Mode);
        Assert.False(changed.FreezeSpecsAndInvariants);
        Assert.Equal(workspace, events[^1].WorkspaceDirectory);
    }

    [Fact]
    public void EffectiveFor_picks_up_hand_edited_files_without_an_explicit_refresh()
    {
        var service = new VerificationPolicyService(SettingsPath);
        Assert.Equal(VerificationMode.Hybrid, service.EffectiveFor(workspace).Mode);
        var overridePath = VerificationPolicyService.WorkspaceFilePath(workspace);
        Directory.CreateDirectory(Path.GetDirectoryName(overridePath)!);
        File.WriteAllText(overridePath, """{"mode":"formal-e2e"}""");

        Assert.Equal(VerificationMode.FormalE2E, service.EffectiveFor(workspace).Mode);

        File.WriteAllText(overridePath, """{"mode":"hybrid","freezeSpecsAndInvariants":false}""");
        var state = service.WorkspaceState(workspace);
        Assert.Equal(VerificationMode.Hybrid, state.Policy.Mode);
        Assert.False(state.Policy.FreezeSpecsAndInvariants);
    }

    private VerificationPolicyService NewServiceWithGlobalMode(VerificationMode mode)
    {
        var path = Path.Combine(directory, "other-settings.json");
        var service = new VerificationPolicyService(path);
        service.SaveGlobal(VerificationPolicy.Default with { Mode = mode });
        return service;
    }
}
