using Forge.App.Localization;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The one duration reading every surface shares: the unit is the largest one the value fills, so a round that took minutes
/// never prints 7,200 seconds and a step that took milliseconds never prints 0.0s. The boundaries are the part the eye
/// catches: a millisecond reading that would round to 1000 and a seconds reading that would round to 60.0 have to move to the
/// next unit instead of printing a number nobody should ever see.
/// </summary>
public sealed class DurationFormatTests
{
    [Theory]
    [InlineData(0, "0ms")]
    [InlineData(320, "320ms")]
    [InlineData(999.4, "999ms")]
    [InlineData(4200, "4.2s")]
    [InlineData(59_900, "59.9s")]
    [InlineData(60_000, "1m 00s")]
    [InlineData(185_000, "3m 05s")]
    [InlineData(3_600_000, "1h 00m")]
    [InlineData(9_660_000, "2h 41m")]
    [InlineData(86_400_000, "1d 00h")]
    [InlineData(277_560_000, "3d 05h")]
    public void A_duration_is_printed_in_the_largest_unit_it_fills(double milliseconds, string expected) =>
        Assert.Equal(expected, TextFormat.Duration(TimeSpan.FromMilliseconds(milliseconds)));

    /// <summary>Both rollovers: 999.6 ms is a second as displayed, 59.96 s is a minute as displayed.</summary>
    // forge-app-sessions/R22
    [Theory]
    [InlineData(999.6, "1.0s")]
    [InlineData(59_960, "1m 00s")]
    public void A_reading_that_would_show_a_full_next_unit_moves_up_instead(double milliseconds, string expected) =>
        Assert.Equal(expected, TextFormat.Duration(TimeSpan.FromMilliseconds(milliseconds)));

    // forge-app-sessions/R22
    [Fact]
    public void A_negative_duration_reads_as_zero_rather_than_a_negative_clock()
    {
        Assert.Equal("0ms", TextFormat.Duration(TimeSpan.FromSeconds(-3)));
        Assert.Equal("0ms", TextFormat.Duration(TimeSpan.Zero));
    }
}
