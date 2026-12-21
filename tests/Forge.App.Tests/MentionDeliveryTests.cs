using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A message that points at another session owes it a delivery, and the App's whole part of that is this: the mark a
/// successful <c>message_session</c> leaves on the bubble with the dispatch number the receipt repeats, and the targets
/// still owed one when the turn ends. The mention token stays in the user's message and the tool description carries the
/// rule, so no extra per-turn context is added.
/// </summary>
[Collection("forge-app-ui")]
public sealed class MentionDeliveryTests
{
    private const string Target = "Agent session";
    private const string Token = "@Agent session";

    private static SessionMention Mention(string id = "child-1", string name = Target, string token = Token) => new(id, name, token);

    private static UserMessageViewModel Row(string text) => new(text, DateTimeOffset.UnixEpoch);

    [Fact]
    public void Nothing_pointed_at_means_no_obligation()
    {
        const string text = "look at the build log";

        Assert.Null(MentionDelivery.Begin([], Row(text)));
        Assert.Null(MentionDelivery.Begin(null, Row(text)));
    }

    [Fact]
    public void A_successful_delivery_marks_the_bubble_with_the_dispatch_number()
    {
        const string text = "@Agent session look at the build log";
        var row = Row(text);
        var delivery = MentionDelivery.Begin([Mention()], row)!;

        delivery.Delivered(
            new ToolCall("call-1", "message_session", """{"target":"Agent session","message":"look at the build log"}"""),
            new ToolResult("已投递「Agent session」#7（未完成，你现在没有结果）"));

        Assert.Empty(delivery.Undelivered());
        Assert.Equal(SessionStrings.MentionDelivered(Target, 7), row.DeliveryMark);
        Assert.True(row.HasDeliveryMark);
    }

    [Fact]
    public void A_failed_delivery_owes_the_target_and_leaves_the_bubble_clean()
    {
        const string text = "@Agent session look at the build log";
        var row = Row(text);
        var delivery = MentionDelivery.Begin([Mention()], row)!;

        delivery.Delivered(
            new ToolCall("call-1", "message_session", """{"target":"Agent session","message":"look at the build log"}"""),
            new ToolResult("No authorization to deliver to 'Agent session'.", IsError: true));

        Assert.Equal([Target], delivery.Undelivered());
        Assert.Null(row.DeliveryMark);
    }

    [Fact]
    public void Two_targets_are_tracked_separately()
    {
        const string text = "@Agent session @Root session compare the two logs";
        var row = Row(text);
        var delivery = MentionDelivery.Begin(
            [Mention(), Mention("root-1", "Review agent", "@Root session")],
            row)!;

        delivery.Delivered(
            new ToolCall("call-1", "message_session", """{"target":"Agent session","message":"compare the two logs"}"""),
            new ToolResult("已投递「Agent session」#3（未完成，你现在没有结果）"));

        Assert.Equal(["Review agent"], delivery.Undelivered());
        Assert.Equal(SessionStrings.MentionDelivered(Target, 3), row.DeliveryMark);
    }

    [Fact]
    public void A_delivery_naming_the_target_by_session_id_with_whitespace_marks_the_bubble()
    {
        const string text = "@Agent session look at the build log";
        var row = Row(text);
        var delivery = MentionDelivery.Begin([Mention()], row)!;

        delivery.Delivered(
            new ToolCall("call-1", "message_session", """{"target":"  child-1  ","message":"look at the build log"}"""),
            new ToolResult("已投递 #11（未完成，你现在没有结果）"));

        Assert.Empty(delivery.Undelivered());
        Assert.Equal(SessionStrings.MentionDelivered(Target, 11), row.DeliveryMark);
        Assert.True(row.HasDeliveryMark);
    }

    [Fact]
    public void A_delivery_naming_the_target_by_trimmed_name_marks_the_bubble()
    {
        const string text = "@Agent session look at the build log";
        var row = Row(text);
        var untouched = MentionDelivery.Begin([Mention()], Row(text))!;
        var named = MentionDelivery.Begin([Mention()], row)!;

        named.Delivered(
            new ToolCall("call-1", "message_session", """{"target":"  Agent session  ","message":"look at the build log"}"""),
            new ToolResult("已投递「Agent session」#12（未完成，你现在没有结果）"));

        Assert.Empty(named.Undelivered());
        Assert.Equal(SessionStrings.MentionDelivered(Target, 12), row.DeliveryMark);
        Assert.Equal([Target], untouched.Undelivered());
    }

    /// <summary>
    /// The tool's answer names only the number; the row is where the user matches it to the session and the message, and it
    /// has to say whether the delivery started or waits in the target's queue.
    /// </summary>
    [Fact]
    public void The_delivery_row_names_the_target_the_number_and_what_was_sent()
    {
        const string arguments = """{"target":"Agent session","message":"look at the build log"}""";

        Assert.Equal(
            "已投递给「Agent session」#7 · look at the build log",
            MentionDelivery.ToolLine(arguments, "已投递 #7（未完成，你现在没有结果）"));
        // A queued delivery is a delivery: the row shows the number the receipt will carry, and the target's own thread says
        // when it started. The verb the tool used stays in the expanded body.
        Assert.Equal(
            "已投递给「Agent session」#9 · look at the build log",
            MentionDelivery.ToolLine(arguments, "已排队 #9（未完成，你现在没有结果）"));
        Assert.Null(MentionDelivery.ToolLine("""{"target":"","message":"x"}""", "已投递 #7（未完成）"));
        Assert.Null(MentionDelivery.ToolLine(arguments, "no dispatch number here"));
    }

    /// <summary>The mark is what the user reads, so the template has to show it: bound, visible only once set, on the bubble.</summary>
    [Fact]
    public Task The_bubble_renders_the_delivery_mark_once_a_delivery_happened() => SharedUi.RunAsync(() =>
    {
        const string text = "@Agent session look at the build log";
        var row = Row(text);
        var delivery = MentionDelivery.Begin([Mention()], row)!;
        var content = new ContentControl { Content = row };
        var window = new Window { Width = 640, Height = 320, Content = content };
        window.Show();
        SharedUi.Settle(window);

        Assert.DoesNotContain(
            content.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>(),
            block => AutomationProperties.GetAutomationId(block) == "message-delivered" && block.IsVisible);

        delivery.Delivered(
            new ToolCall("call-1", "message_session", """{"target":"Agent session","message":"look at the build log"}"""),
            new ToolResult("已投递「Agent session」#7（未完成，你现在没有结果）"));
        SharedUi.Settle(window);

        var mark = Assert.Single(
            content.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>(),
            block => AutomationProperties.GetAutomationId(block) == "message-delivered" && block.IsVisible);
        Assert.Equal(SessionStrings.MentionDelivered(Target, 7), mark.Text);
        window.Close();
        return Task.CompletedTask;
    });
}
