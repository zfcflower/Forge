using Forge.App.Localization;
using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The two one-line surfaces that can carry another session's words - the queued chip's preview and the delivered
/// interjection's notice - are capped, not the message's archive. A receipt a sub-agent or another session hands
/// back can run to thousands of characters; uncapped it stretched the composer strip and the turn card without
/// limit. The message itself is never touched: the queue sends it whole, and the whole words stay reachable - on
/// the chip's tooltip while it waits, on the notice's own hover once delivered.
/// </summary>
/// <remarks>
/// The notice is resolved through <see cref="Loc"/>, whose language the test process pins once
/// (<see cref="TestUiLanguage"/>); this class joins the non-parallel UI collection so a text test that switches the
/// language cannot race it.
/// </remarks>
[Collection("forge-app-ui")]
public sealed class QueueDisplayCapTests
{
    [Fact]
    public void A_queued_chip_previews_a_capped_single_line()
    {
        var text = new string('x', 5000) + "\n\nsecond line";
        var message = new QueuedMessageViewModel(text, isInterjection: false, withdraw: _ => { });

        // Exactly the cap and the ellipsis, and the queue's own copy is untouched.
        Assert.Equal(new string('x', 120) + "…", message.Preview);
        Assert.Equal(text, message.Text);
    }

    [Fact]
    public void A_delivered_interjection_notice_caps_a_receipt_sized_text()
    {
        // The pinned language is zh-Hans, where the notice reads "插话：{0}".
        var notice = SessionStrings.SessionComposerInterjectedNoticeText(new string('y', 5000), []).Resolve();

        Assert.Equal("插话：" + new string('y', 160) + "…", notice);
    }

    [Fact]
    public void A_cap_counts_a_pending_space_before_the_next_word()
    {
        // The space owed before "b" is part of the cap: without counting it, the line ended on a dangling space one
        // character past the cap.
        Assert.Equal(new string('a', 119) + "…", ToolRowViewModel.Compact(new string('a', 119) + " b", 120));
    }

    [Fact]
    public void A_cap_never_cuts_a_surrogate_pair_in_half()
    {
        // Sixty-one emojis are 122 UTF-16 units: with the cap at 121 the cut lands inside the last pair, and the
        // orphan half is dropped rather than left to render as a broken glyph in front of the ellipsis.
        var emoji = "\U0001F389";
        var capped = ToolRowViewModel.Compact(string.Concat(Enumerable.Repeat(emoji, 61)), 121);

        Assert.Equal(string.Concat(Enumerable.Repeat(emoji, 60)) + "…", capped);
    }
}
