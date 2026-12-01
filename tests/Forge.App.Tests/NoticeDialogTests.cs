using Avalonia.Controls;
using Forge.App.Views;
using Forge.App.Workbench.Controls;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The startup notices (storage self-heal, dedupe of archived roots) arrive through
/// <c>IDialogService.NotifyAsync</c>, whose contract is "an information message with a single OK button". The shell used to
/// answer it with the confirm dialog and the same label for both buttons, so every notice showed two identical “确定”
/// buttons - a notice is not a question.
/// </summary>
[Collection("forge-app-ui")]
public sealed class NoticeDialogTests
{
    [Fact]
    public Task A_notice_dialog_has_exactly_one_acknowledge_button() => SharedUi.RunAsync(() =>
    {
        var content = ShellDialogs.NoticeContent("1 个会话的工作区目录已不存在，已标为已移除。", out var ok);

        // The body is the message and nothing else: the one button lives in the footer band, so a notice can never grow a
        // second action beside the acknowledge.
        Assert.DoesNotContain(content.Children, static child => child is Button);
        var dialog = DialogFrame.Create("notice", 460, content, DialogFrame.Row(ok));
        var shell = Assert.IsType<WindowShell>(dialog.Content);
        Assert.Same(ok, Assert.Single(Assert.IsType<StackPanel>(shell.Footer).Children));
        Assert.True(ok.IsDefault);

        // Esc must answer it too: with no cancel button, the acknowledge button is the dialog's cancel.
        Assert.True(ok.IsCancel);
        return Task.CompletedTask;
    });
}
