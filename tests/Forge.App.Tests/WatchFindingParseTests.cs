using Forge.App.Automations;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A session-watch run's stored detail is read back by the kind's name alone: a detail an older build wrote - a removed
/// kind, or a number - must name no finding instead of landing on whichever kind took that slot, and every kind this build
/// writes must still come back as the same finding.
/// </summary>
public sealed class WatchFindingParseTests
{
    [Fact]
    public void A_stored_detail_that_names_no_kind_of_this_build_finds_nothing()
    {
        // The removed kind, the numbers the old enum carried, a truncated detail and an empty one.
        Assert.Null(WatchFinding.Parse("Finished\nroot\n0\nroot session"));
        Assert.Null(WatchFinding.Parse("2\nroot\n0\nroot session"));
        Assert.Null(WatchFinding.Parse("1\nroot\n0\nroot session"));
        Assert.Null(WatchFinding.Parse("Stalled\nroot"));
        Assert.Null(WatchFinding.Parse(string.Empty));
        Assert.Null(WatchFinding.Parse(null));
    }

    [Fact]
    public void Every_kind_this_build_writes_round_trips_with_its_finding()
    {
        var kinds = Enum.GetValues<WatchKind>();
        Assert.NotEmpty(kinds);
        foreach (var kind in kinds)
        {
            var finding = new WatchFinding(kind, "session-1", 15, "root session");

            Assert.Equal(finding, WatchFinding.Parse(finding.Serialize()));
        }
    }
}
