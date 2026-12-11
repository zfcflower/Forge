using Forge.Abstractions;
using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The resource window's account block prints what this session's last answer reported about the account's windows — the
/// server's own share, its reset and its status — and draws nothing for a window the answer did not mention
/// (forge-app-sessions「资源窗口」). The numbers are never estimated here: a share past full is clamped the way the strip
/// clamps it, and no reading at all means no block.
/// </summary>
public sealed class ProviderUsageChipTests
{
    [Fact]
    public void ChipsCarryTheServersNumbersAndItsStatus()
    {
        var now = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        var reading = new ProviderRateLimit(
            FiveHourUtilization: 0.6204,
            FiveHourResetAt: now.AddHours(2).AddMinutes(41),
            FiveHour: RateLimitStatus.Allowed,
            WeeklyUtilization: 0.41,
            WeeklyResetAt: now.AddDays(3),
            Weekly: RateLimitStatus.AllowedWarning,
            Representative: RateLimitWindow.FiveHour,
            Overage: RateLimitStatus.Allowed);

        var chips = ProviderUsageChip.For(new ProviderUsageView("Anthropic", reading, now), now);

        Assert.Equal(2, chips.Count);

        // The shorter window first, and its bar is the share of the 64 px track.
        Assert.Equal("62%", chips[0].Percent);
        Assert.Equal(39.7, chips[0].BarWidth, 3);
        Assert.True(chips[0].HasReset);
        Assert.False(chips[0].IsWarning);

        Assert.Equal("41%", chips[1].Percent);
        Assert.Equal(26.2, chips[1].BarWidth, 3);
        Assert.True(chips[1].IsWarning, "allowed_warning is the server's own near-limit flag");
        Assert.True(chips[1].HasReset);
    }

    [Fact]
    public void ASharePastFullIsClampedAndAnUnreportedWindowIsDropped()
    {
        var now = DateTimeOffset.UtcNow;
        var reading = new ProviderRateLimit(
            FiveHourUtilization: 1.03,
            FiveHourResetAt: null,
            FiveHour: RateLimitStatus.Rejected,
            WeeklyUtilization: null,
            WeeklyResetAt: null,
            Weekly: RateLimitStatus.Unknown,
            Representative: null,
            Overage: RateLimitStatus.Unknown);

        var chips = ProviderUsageChip.For(new ProviderUsageView("Anthropic", reading, now), now);

        var only = Assert.Single(chips);
        Assert.Equal("100%", only.Percent);
        Assert.Equal(64, only.BarWidth, 3);
        Assert.True(only.IsRejected);
        Assert.False(only.HasReset, "a window with no reset has nothing to count down to");
    }

    [Fact]
    public void NoReadingDrawsNoBlock()
    {
        Assert.Empty(ProviderUsageChip.For(null, DateTimeOffset.UtcNow));

        // A reading whose windows are all unknown is the same as none: the block is hidden instead of drawn empty.
        var empty = new ProviderRateLimit(null, null, RateLimitStatus.Unknown, null, null, RateLimitStatus.Unknown, null, RateLimitStatus.Unknown);
        Assert.Empty(ProviderUsageChip.For(new ProviderUsageView("custom", empty, DateTimeOffset.UtcNow), DateTimeOffset.UtcNow));
    }
}
