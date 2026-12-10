using Forge.App.Agents;
using Forge.App.Composition;
using Forge.App.Preferences;
using Forge.HostClient;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// 会话的内联输出上限与脚本内层结果上限的关系（forge-app-settings「`run_code` 的三个旋钮」）：后者只往上抬。脚本里的
/// <c>read</c>/<c>grep</c> 本来就按会话的内联预算给自己分页，内层再砍到它以下就是把同一段文本砍两次——而脚本没有
/// artifact 可以把剩下那段读回来，所以更小的旋钮值不生效，更大的照旧有效。
/// </summary>
public sealed class CodeModeSettingsTests
{
    private static AppPreferences Preferences(int inlineLimit, int innerResultChars) => new()
    {
        ChatArtifactSpillChars = inlineLimit,
        CodeScriptInnerResultChars = innerResultChars,
    };

    // forge-app-settings/R3
    [Theory]
    [InlineData(4_000, 500)]
    [InlineData(32_000, 500)]
    [InlineData(64_000, 8_000)]
    [InlineData(256_000, 500)]
    public void A_dial_below_the_inline_limit_is_raised_to_it(int inlineLimit, int innerResultChars)
    {
        var preferences = Preferences(inlineLimit, innerResultChars);

        var effective = CodeModeSettings.From(preferences).ToExecution().MaxInnerResultChars;

        Assert.Equal(inlineLimit, effective);
        // The floor is exactly the number the tools themselves page at, not a second opinion about it.
        Assert.Equal(ToolPreferences.From(preferences).ReadMaxChars, effective);
    }

    // forge-app-settings/R3
    [Fact]
    public void A_dial_above_the_inline_limit_still_wins()
    {
        var preferences = Preferences(inlineLimit: 64_000, innerResultChars: 100_000);

        Assert.Equal(100_000, CodeModeSettings.From(preferences).ToExecution().MaxInnerResultChars);
    }

    // forge-app-settings/R3
    [Fact]
    public void The_runtime_without_a_settings_store_bounds_a_script_like_untouched_settings()
    {
        // The SDK defaults bound a run that has no session settings at all; that must be the same object an untouched
        // settings page produces, or the two paths drift apart silently.
        Assert.Equal(CodeModeSettings.From(new AppPreferences()).ToExecution(), CodeModeSettings.Default.ToExecution());
        Assert.Equal(ToolOptions.DefaultReadMaxChars, CodeModeSettings.Default.InnerResultChars);
    }

    // forge-app-settings/R3
    [Fact]
    public void The_settings_row_shows_the_same_bound_the_run_path_uses()
    {
        // The row reads these two helpers to decide what to print beside the field; the run path must be that same decision,
        // or the page would show one number while another runs.
        Assert.Equal(64_000, CodeModeSettings.RaisedInnerResultChars(dial: 8_000, inlineLimit: 64_000));
        Assert.True(CodeModeSettings.RaisesInnerResultChars(dial: 8_000, inlineLimit: 64_000));
        Assert.Equal(100_000, CodeModeSettings.RaisedInnerResultChars(dial: 100_000, inlineLimit: 64_000));
        Assert.False(CodeModeSettings.RaisesInnerResultChars(dial: 100_000, inlineLimit: 64_000));
        Assert.Equal(
            CodeModeSettings.RaisedInnerResultChars(dial: 8_000, inlineLimit: 64_000),
            CodeModeSettings.From(Preferences(inlineLimit: 64_000, innerResultChars: 8_000)).InnerResultChars);
    }

    // forge-app-settings/R3
    [Fact]
    public void The_description_prints_the_bound_that_runs()
    {
        var preferences = Preferences(inlineLimit: 64_000, innerResultChars: 8_000);

        var text = RunCodeDescription.Build(new RunCodeProxyOptions(), CodeModeSettings.From(preferences).ToExecution());

        // The raised value is what the model is told, so a dial that has no effect cannot look like it had one.
        Assert.Contains("inner results cut at 64000 chars", text, StringComparison.Ordinal);
    }
}
