using System.Text;
using System.Text.Json;
using Forge.App.ViewModels;
using Forge.IO.Antigravity;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The Antigravity protocol pieces that decide what a delegation may run: the CLI's model list, the session's configuration
/// options, and the account's quota reading. All three are pure parsers, so none of these tests needs a process.
/// </summary>
public sealed class AntigravityProtocolTests : IDisposable
{
    private readonly string dir = TempDirectories.Create("forge-antigravity-protocol-");

    public void Dispose() => TempDirectories.Delete(dir);

    // forge-io-antigravity/R6

    [Fact]
    public void The_model_picker_reads_the_cli_lines_and_ignores_its_status_line()
    {
        var models = AntigravityInstallation.ParseModels(
            "Fetching available models...\n"
            + "gemini-4-neon-high\tGemini 4 Neon (High)\n"
            + "claude-opus-5-5-high\tClaude Opus 5.5 (High)\n");

        Assert.Equal(2, models.Count);
        Assert.Equal("gemini-4-neon-high", models[0].Id);
        Assert.Equal("Gemini 4 Neon (High)", models[0].Name);
        Assert.Equal("claude-opus-5-5-high", models[1].Id);
    }

    // forge-io-antigravity/R6

    [Fact]
    public void A_combined_model_id_is_split_into_the_model_and_the_thinking_level_it_carries()
    {
        Assert.True(AcpSessionConfig.TryResolve(Config(), "gemini-4-carbon-high", null, out var choice, out var error), error);
        Assert.Equal("gemini-4-carbon", choice!.Model);
        Assert.Equal("high", choice.Thinking);
    }

    // forge-io-antigravity/R6

    [Fact]
    public void A_base_model_id_keeps_the_sessions_own_thinking_level()
    {
        Assert.True(AcpSessionConfig.TryResolve(Config(), "claude-opus-5-5", null, out var choice, out var error), error);
        Assert.Equal("claude-opus-5-5", choice!.Model);
        Assert.Null(choice.Thinking);
    }

    // forge-io-antigravity/R6

    [Fact]
    public void A_model_the_session_does_not_offer_is_refused_with_the_values_it_does_offer()
    {
        Assert.False(AcpSessionConfig.TryResolve(Config(), "gpt-9", null, out _, out var error));
        Assert.Contains("gemini-4-neon", error);
        Assert.Contains("claude-opus-5-5", error);
    }

    // forge-io-antigravity/R6

    [Fact]
    public void A_thinking_level_the_model_does_not_offer_is_refused_with_that_models_levels()
    {
        // Carbon stops at high in agy; the fixture reports the same shape.
        Assert.False(AcpSessionConfig.TryResolve(CarbonOnlyConfig(), "gemini-4-carbon", "xhigh", out _, out var error));
        Assert.Contains("low, medium, high", error);
    }

    // forge-io-antigravity/R6

    [Fact]
    public void A_model_without_a_thinking_option_refuses_a_level_rather_than_setting_one()
    {
        Assert.False(AcpSessionConfig.TryResolve(OrchestratorConfig(), "gemini-pro-orchestrator-neon", "high", out _, out var error));
        Assert.Contains("no thinking level", error);
    }

    // forge-io-antigravity/R9

    [Fact]
    public void The_quota_reading_reports_what_is_left_per_window_and_group()
    {
        var quota = AntigravityUsage.Parse(UsageJson, DateTimeOffset.UnixEpoch);
        Assert.NotNull(quota);
        Assert.Equal(2, quota!.Groups.Count);
        Assert.Equal("Gemini Models", quota.Groups[0].Name);
        Assert.Equal(0.14, quota.Groups[0].Buckets[0].Remaining!.Value, 3);
        Assert.Equal(DateTimeOffset.Parse("2026-12-20T09:23:50Z"), quota.Groups[0].Buckets[0].ResetAt);
        Assert.Equal("Claude and GPT models", quota.Groups[1].Name);
        Assert.True(quota.Groups[1].Buckets[1].Disabled);

        var summary = AntigravityUsage.Summarize(quota);
        Assert.Equal("Gemini Models: weekly 14% left, 5h 99% left · Claude and GPT models: weekly 0% left", summary);
    }

    // forge-io-antigravity/R9

    [Fact]
    public void A_failed_usage_answer_is_no_reading_rather_than_an_empty_account()
    {
        Assert.Null(AntigravityUsage.Parse("""{"status":"ERROR","response":"not signed in"}""", DateTimeOffset.UnixEpoch));
        Assert.Null(AntigravityUsage.Parse("not json", DateTimeOffset.UnixEpoch));
    }

    // forge-io-antigravity/R1

    [Fact]
    public void The_cli_is_found_on_the_path_and_in_the_installers_directory()
    {
        var onPath = Directory.CreateDirectory(Path.Combine(dir, "path")).FullName;
        var installed = Directory.CreateDirectory(Path.Combine(dir, "local", "agy", "bin")).FullName;
        var name = OperatingSystem.IsWindows() ? "agy.exe" : "agy";
        File.WriteAllText(Path.Combine(onPath, name), string.Empty);

        Assert.Equal(Path.Combine(onPath, name), AntigravityInstallation.Locate(path: onPath, localAppData: Path.Combine(dir, "local"), homeDirectory: dir));

        File.Delete(Path.Combine(onPath, name));
        File.WriteAllText(Path.Combine(installed, name), string.Empty);
        Assert.Equal(Path.Combine(installed, name), AntigravityInstallation.Locate(path: onPath, localAppData: Path.Combine(dir, "local"), homeDirectory: dir));
        Assert.Null(AntigravityInstallation.Locate(path: Path.Combine(dir, "missing"), localAppData: Path.Combine(dir, "none"), homeDirectory: dir));
    }

    [Fact]
    public void An_explicit_thinking_level_wins_over_the_one_a_combined_model_id_carries()
    {
        Assert.True(AcpSessionConfig.TryResolve(Config(), "gemini-4-carbon-high", "low", out var choice, out var error), error);
        Assert.Equal("gemini-4-carbon", choice!.Model);
        Assert.Equal("low", choice.Thinking);
    }

    [Fact]
    public void The_resource_block_maps_remaining_shares_and_leaves_out_a_disabled_window()
    {
        var quota = AntigravityUsage.Parse(UsageJson, DateTimeOffset.UnixEpoch);
        var view = AntigravityUsageView.For(quota, DateTimeOffset.Parse("2026-12-15T00:00:00Z"));

        Assert.NotNull(view);
        Assert.Equal(2, view!.Groups.Count);
        Assert.Equal(2, view.Groups[0].Chips.Count);
        Assert.Single(view.Groups[1].Chips);
        Assert.Equal(Math.Round(0.14 * 64, 1), view.Groups[0].Chips[0].BarWidth);
        Assert.False(view.Groups[0].Chips[0].IsWarning);
        Assert.True(view.Groups[0].Chips[0].HasReset);
        Assert.True(view.Groups[1].Chips[0].IsWarning);
        Assert.Null(AntigravityUsageView.For(null, DateTimeOffset.UnixEpoch));
    }

    // forge-io-antigravity/R8
    [Fact]
    public async Task The_line_pump_hands_over_complete_lines_and_drops_the_carriage_return()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("one\r\ntwo\nthree"));
        var lines = new List<string>();
        await AcpLinePump.ReadAsync(stream, line => lines.Add(Encoding.UTF8.GetString(line.Span)), TestContext.Current.CancellationToken);

        Assert.Equal(["one", "two", "three"], lines);
    }

    // forge-io-antigravity/R8
    [Fact]
    public async Task A_line_past_the_limit_fails_the_pump_instead_of_growing_the_heap()
    {
        var line = new byte[AcpLinePump.MaxLineBytes + 1];
        Array.Fill(line, (byte)'a');
        using var stream = new MemoryStream(line);

        await Assert.ThrowsAsync<AcpProtocolException>(() => AcpLinePump.ReadAsync(stream, _ => { }, TestContext.Current.CancellationToken));
    }

    private static IReadOnlyList<AcpConfigOption> Config() =>
        Parse(
            """
            [{"id":"model","name":"Model","category":"model","type":"select","currentValue":"gemini-4-neon","options":[
               {"value":"gemini-4-neon","name":"Gemini 4 Neon"},{"value":"gemini-4-carbon","name":"Gemini 4 Carbon"},
               {"value":"claude-opus-5-5","name":"Claude Opus 5.5"}]},
             {"id":"thought_level","name":"Thinking Level","category":"thought_level","type":"select","currentValue":"high","options":[
               {"value":"low","name":"Low"},{"value":"medium","name":"Medium"},{"value":"high","name":"High"},{"value":"xhigh","name":"Extra"}]}]
            """);

    private static IReadOnlyList<AcpConfigOption> CarbonOnlyConfig() =>
        Parse(
            """
            [{"id":"model","name":"Model","category":"model","type":"select","currentValue":"gemini-4-carbon","options":[
               {"value":"gemini-4-neon","name":"Gemini 4 Neon"},{"value":"gemini-4-carbon","name":"Gemini 4 Carbon"}]},
             {"id":"thought_level","name":"Thinking Level","category":"thought_level","type":"select","currentValue":"high","options":[
               {"value":"low","name":"Low"},{"value":"medium","name":"Medium"},{"value":"high","name":"High"}]}]
            """);

    private static IReadOnlyList<AcpConfigOption> OrchestratorConfig() =>
        Parse(
            """
            [{"id":"model","name":"Model","category":"model","type":"select","currentValue":"gemini-pro-orchestrator-neon","options":[
               {"value":"gemini-pro-orchestrator-neon","name":"Orchestrator (Neon)"},{"value":"gemini-4-neon","name":"Gemini 4 Neon"}]}]
            """);

    private static IReadOnlyList<AcpConfigOption> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return AcpSessionConfig.Parse(document.RootElement);
    }

    internal const string UsageJson =
        """
        {"conversation_id":"","status":"SUCCESS","response":"table","command":{"name":"usage","data":{"groups":[
          {"name":"Gemini Models","description":"Gemini","buckets":[
            {"id":"gemini-weekly","name":"Weekly Limit Remaining","window":"weekly","remaining_fraction":0.14,"reset_time":"2026-12-20T09:23:50Z"},
            {"id":"gemini-5h","name":"Five Hour Limit Remaining","window":"5h","remaining_fraction":0.99,"reset_time":"2026-12-15T07:21:29Z"}]},
          {"name":"Claude and GPT models","description":"Claude","buckets":[
            {"id":"3p-weekly","name":"Weekly Limit Remaining","window":"weekly","remaining_fraction":0.0,"reset_time":"2026-12-15T16:20:05Z"},
            {"id":"3p-5h","name":"Five Hour Limit Remaining","window":"5h","disabled":true,"remaining_fraction":1}]}]},
          "usage":{"input_tokens":0,"output_tokens":0,"total_tokens":0}}}
        """;
}
