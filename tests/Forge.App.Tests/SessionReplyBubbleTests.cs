using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A receipt is a message to the session that sent the delivery, and it arrives long after the call returned: so it has to
/// say whose answer it is and which sent message it answers. The header carries the sender, the dispatch number the sender's
/// own <c>message_session</c> returned and the first line of the message it answers; the bubble lifts those into a caption
/// and a quote, which is how the reader (the model next turn, or the user) ties the answer to that one message.
/// </summary>
[Collection("forge-app-ui")]
public sealed class SessionReplyBubbleTests
{
    private static string Receipt(string? label = "看一下 build 日志里那个 CS1061，改完回我") =>
        SessionReplies.Build(
            dispatchId: "7",
            fromSession: "Agent会话",
            status: SessionReplyStatus.Completed,
            reason: null,
            taskLabel: label!,
            changedFiles: 2,
            addedLines: 18,
            removedLines: 4,
            report: "CS1061 是少了一个 using。已补上，构建通过。");

    [Fact]
    public void The_receipt_names_its_sender_the_dispatch_and_the_message_it_answers()
    {
        var receipt = new SessionReplyViewModel(Receipt(), DateTimeOffset.UnixEpoch);

        Assert.Equal("Agent会话", receipt.From);
        Assert.Equal("7", receipt.Dispatch);
        Assert.Equal("看一下 build 日志里那个 CS1061，改完回我", receipt.Quote);
        Assert.Equal("Agent会话 · 回复 #7 · 完成", receipt.Caption);
        Assert.True(receipt.HasQuote);
        Assert.Equal("CS1061 是少了一个 using。已补上，构建通过。", receipt.Report);
        Assert.Contains("改动: 2 个文件", receipt.Changes, StringComparison.Ordinal);
    }

    [Fact]
    public void A_receipt_without_the_sent_message_falls_back_to_its_header()
    {
        const string older = "[会话回复 #3 · 来自 Worker · 状态:已停止]\n改动: 0 个文件 (+0/−0)\n报告: 停下了";
        var receipt = new SessionReplyViewModel(older, DateTimeOffset.UnixEpoch);

        Assert.Null(receipt.Quote);
        Assert.False(receipt.HasQuote);
        Assert.Equal("会话回复 #3 · 来自 Worker · 状态:已停止", receipt.Caption);
        Assert.Equal("停下了", receipt.Report);
    }

    /// <summary>The bubble, not a system card: the caption, the quote and the report all render, in that reading order.</summary>
    [Fact]
    public Task The_receipt_renders_as_a_bubble_with_the_quote_above_the_report() => SharedUi.RunAsync(() =>
    {
        var receipt = new SessionReplyViewModel(Receipt(), DateTimeOffset.UnixEpoch);
        var content = new ContentControl { Content = receipt };
        // The receipt's template lives in SessionView's own data templates, so it renders where a receipt renders: inside one.
        var view = new SessionView { Content = content };
        var window = new Window { Width = 720, Height = 360, Content = view };
        window.Show();
        SharedUi.Settle(window);

        string TextOf(string id) => Assert.Single(
            content.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>(),
            block => AutomationProperties.GetAutomationId(block) == id && block.IsVisible).Text ?? string.Empty;

        Assert.Equal("Agent会话 · 回复 #7 · 完成", TextOf("session-reply-header"));
        Assert.Equal("看一下 build 日志里那个 CS1061，改完回我", TextOf("session-reply-quote"));
        Assert.Equal("CS1061 是少了一个 using。已补上，构建通过。", TextOf("session-reply-report"));
        window.Close();
        return Task.CompletedTask;
    });
}
