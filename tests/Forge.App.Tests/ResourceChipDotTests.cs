using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The composer's resource chip carries exactly one dot, and which one it is follows pressure: an MCP server that failed
/// (red) beats automation agents that are running (green), which beats prompt files that changed after the snapshot the
/// session still runs on (amber). The amber dot is the only cue left now that the title bar has no reload button, so it has
/// to appear exactly when it says something the other two do not — and the raw stale flag stays readable for the menu row,
/// which marks the entry to the window that holds the reload.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ResourceChipDotTests
{
    private static readonly SessionInfo Session = new("dot-session", @"C:\nowhere", "Dot", DateTimeOffset.UnixEpoch);

    [Fact]
    public Task Stale_prompts_put_an_amber_dot_on_an_idle_strip() => SharedUi.RunAsync(() =>
    {
        using var strip = Strip();
        Assert.False(strip.ShowResourceDot);

        strip.NotePromptsStale(true);
        Assert.True(strip.ShowsStaleDot);
        Assert.True(strip.ShowResourceDot);
        Assert.False(strip.ShowsRunningDot);
        Assert.False(strip.ShowsProblemDot);
        Assert.Equal(ResourceInspectorStrings.ResourcesButtonStaleTooltip, strip.ResourcesTooltip);

        // The reload clears the flag, and the dot goes with it: one reading, one dot.
        strip.NotePromptsStale(false);
        Assert.False(strip.ShowResourceDot);
        Assert.Equal(ResourceInspectorStrings.ResourcesButtonTooltip, strip.ResourcesTooltip);
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_running_automation_agent_outranks_stale_prompts() => SharedUi.RunAsync(() =>
    {
        using var strip = Strip();
        strip.NotePromptsStale(true);
        strip.NoteRunningResources(2);

        Assert.True(strip.ShowsRunningDot);
        Assert.False(strip.ShowsStaleDot);
        Assert.Equal(2, strip.RunningResources);
        Assert.Equal(ResourceInspectorStrings.ButtonRunningTooltip(2), strip.ResourcesTooltip);

        // Still stale underneath, so the resource menu row keeps its dot while the chip shows the greener one.
        Assert.True(strip.PromptsStale);
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_failed_mcp_server_outranks_both() => SharedUi.RunAsync(() =>
    {
        using var strip = Strip(new FailedMcpSources());
        strip.NotePromptsStale(true);
        strip.NoteRunningResources(1);

        Assert.True(strip.ShowsProblemDot);
        Assert.False(strip.ShowsRunningDot);
        Assert.False(strip.ShowsStaleDot);
        // The count is a reading rather than a dot, so it stays beside the red one.
        Assert.True(strip.HasRunningResources);
        return Task.CompletedTask;
    });

    private static SessionInstrumentsViewModel Strip(ISessionInstrumentSources? sources = null) =>
        new(Session, sources ?? EmptySessionInstrumentSources.Instance, static () => "test-model");

    /// <summary>The strip's null-object sources with an MCP server reported as failed.</summary>
    private sealed class FailedMcpSources : ISessionInstrumentSources
    {
        private readonly EmptySessionInstrumentSources empty = EmptySessionInstrumentSources.Instance;

        public bool McpFailed() => true;

        public event Action? McpStateChanged
        {
            add { }
            remove { }
        }

        public ModelMetadata ModelMetadata(string modelId, string? providerId = null) => empty.ModelMetadata(modelId, providerId);

        public string? PromptCacheTtl(string? providerId) => empty.PromptCacheTtl(providerId);

        public Task<SessionTurnHistory> TurnHistoryAsync(string sessionId, CancellationToken ct, int? maxTurnExclusive = null) =>
            empty.TurnHistoryAsync(sessionId, ct, maxTurnExclusive);

        public TurnMetricsRecorder? TurnMetricsRecorder => empty.TurnMetricsRecorder;

        public ITurnMetricsStore? TurnMetrics => empty.TurnMetrics;

        public ITurnLedgerStore? TurnLedger => empty.TurnLedger;
    }
}
