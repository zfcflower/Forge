using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The account block of the resource window follows the session: it appears once this session's provider answered with its
/// windows, and it shows the same reading the strip counts down (forge-app-sessions「资源窗口」). It is not a cache — the
/// window reads through the session's own source, so a session that has not answered yet has nothing to show.
/// </summary>
public sealed class ResourceInspectorUsageTests
{
    [Fact]
    public void TheBlockAppearsWithTheReadingAndNamesItsProvider()
    {
        var now = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        var reading = new ProviderRateLimit(0.5, now.AddHours(1), RateLimitStatus.Allowed, 0.25, now.AddDays(2), RateLimitStatus.Allowed, null, RateLimitStatus.Allowed);
        var source = new StubSource { ProviderUsage = new ProviderUsageView("Anthropic", reading, now) };

        using var window = WindowOver(source);

        Assert.True(window.HasProviderUsage);
        Assert.Equal("Anthropic", window.ProviderUsageProvider);
        Assert.Equal(2, window.ProviderUsageChips.Count);
        Assert.NotEmpty(window.ProviderUsageObservedText);
    }

    [Fact]
    public void ASessionThatHasNotAnsweredDrawsNothingAndHidesItAgainWhenTheProviderMoves()
    {
        var now = DateTimeOffset.UtcNow;
        var reading = new ProviderRateLimit(0.5, now.AddHours(1), RateLimitStatus.Allowed, null, null, RateLimitStatus.Unknown, null, RateLimitStatus.Allowed);
        var source = new StubSource { ProviderUsage = new ProviderUsageView("Anthropic", reading, now) };

        using var window = WindowOver(source);
        Assert.True(window.HasProviderUsage);

        // The session's picker moved to another provider: the source stops offering a reading, and the block goes with it.
        source.ProviderUsage = null;
        source.Raise();
        Assert.False(window.HasProviderUsage);
        Assert.Empty(window.ProviderUsageChips);
        Assert.Equal(string.Empty, window.ProviderUsageObservedText);
    }

    /// <summary>The window is populated by <c>Start</c>, exactly as the shell opens it; nothing here needs a UI thread.</summary>
    private static ResourceInspectorViewModel WindowOver(StubSource source)
    {
        var window = new ResourceInspectorViewModel(source, mcp: null, close: null, reloadPrompts: null, openFile: null, post: static action => action());
        window.Start();
        return window;
    }

    private sealed class StubSource : IResourceInspectorSource
    {
        public ProviderUsageView? ProviderUsage { get; set; }

        public AntigravityUsageView? AntigravityUsage { get; set; }

        public bool PromptsStale => false;

        public PromptReloadState PromptReload => PromptReloadState.Ready;

        public event EventHandler? RunningResourcesChanged;

        public void CollectAutomationAgents(List<SubAgentViewModel> into)
        {
        }

        public ResourceUsage DescribeUsage() => ResourceUsage.Empty;

        public ProviderUsageView? DescribeProviderUsage() => ProviderUsage;

        public AntigravityUsageView? DescribeAntigravityUsage() => AntigravityUsage;

        public void RequestAntigravityQuotaRefresh()
        {
        }

        public void OpenAgent(SubAgentViewModel agent)
        {
        }

        public void Raise() => RunningResourcesChanged?.Invoke(this, EventArgs.Empty);
    }
}
