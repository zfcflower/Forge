using System.Text.Json;
using System.Text.Json.Nodes;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// OpenCode's compaction settings arithmetic: the buffer keeps a share or token count of the window free below the
/// ceiling, an unknown window never triggers automatic compaction, and summary output limits fit the room the prompt
/// leaves.
/// </summary>
public class CompactionBudgetTests
{
    [Fact]
    public void The_ceiling_leaves_a_fifteen_percent_reserve_or_sixteen_thousand_free()
    {
        Assert.Equal(170_000, CompactionPolicy.Ceiling(200_000, buffer: null));
        Assert.Equal(84_000, CompactionPolicy.Ceiling(100_000, buffer: null));
        Assert.Equal(16_000, CompactionPolicy.Ceiling(32_000, buffer: null));
        Assert.True(double.IsPositiveInfinity(CompactionPolicy.Ceiling(null, buffer: null)));
    }

    [Fact]
    public void A_buffer_is_a_share_of_the_window_or_a_token_count_and_an_oversized_one_falls_back()
    {
        Assert.Equal(75_000, CompactionPolicy.Ceiling(100_000, new CompactionBuffer { Percent = 25 }));
        Assert.Equal(75_000, CompactionPolicy.Ceiling(100_000, new CompactionBuffer { Tokens = 25_000 }));
        Assert.Equal(84_000, CompactionPolicy.Ceiling(100_000, new CompactionBuffer { Tokens = 100_000 }));
        Assert.Equal(100_000, CompactionPolicy.Ceiling(100_000, new CompactionBuffer { Tokens = 0 }));
    }

    [Theory]
    [InlineData("1%", 1)]
    [InlineData("20%", 20)]
    [InlineData("12.5%", 12.5)]
    [InlineData("99%", 99)]
    public void Percentage_buffers_parse_from_one_to_ninety_nine_percent(string text, double percent)
    {
        Assert.True(CompactionBuffer.TryParse(text, out var buffer));
        Assert.True(buffer.IsValid);
        Assert.Equal(percent, buffer.Percent);
        Assert.Equal((int)Math.Round(10_000_000 * percent / 100d, MidpointRounding.AwayFromZero), buffer.Resolve(10_000_000));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0%")]
    [InlineData("0.5%")]
    [InlineData("0.01%")]
    [InlineData("100%")]
    [InlineData("200%")]
    [InlineData("20")]
    [InlineData("-5%")]
    [InlineData("%")]
    public void Bad_percentage_buffers_are_rejected(string text) =>
        Assert.False(CompactionBuffer.TryParse(text, out _));

    [Fact]
    public void The_summary_room_is_the_window_minus_sixteen_thousand_or_its_output_limit()
    {
        Assert.Equal(184_000, CompactionPolicy.SummaryRoom(200_000, 30_000));
        Assert.Equal(184_000, CompactionPolicy.SummaryRoom(200_000, 16_000));
        Assert.Equal(184_000, CompactionPolicy.SummaryRoom(200_000, 50_000));
        Assert.Equal(90_000, CompactionPolicy.SummaryRoom(100_000, 10_000));
        Assert.Equal(0, CompactionPolicy.SummaryRoom(null, 32_000));
    }

    [Fact]
    public void The_output_limit_fits_the_room_left_in_the_window_and_keeps_a_minimum()
    {
        Assert.Equal(30_000, CompactionPolicy.FitOutputLimit(200_000, 32_000, 170_000, 0));
        Assert.Equal(32_000, CompactionPolicy.FitOutputLimit(null, 32_000, 170_000, 0));
        Assert.Equal(1_024, CompactionPolicy.FitOutputLimit(100_000, 32_000, 200_000, 0));
        Assert.Equal(1_024, CompactionPolicy.FitOutputLimit(100_000, null, 200_000, 0));
        Assert.Equal(256_000, CompactionPolicy.FitOutputLimit(null, 1_000_000, 0, 0));
        // Estimated input carries the 15% error margin.
        Assert.Equal(29_999, CompactionPolicy.FitOutputLimit(200_000, 32_000, 100_000, 60_870));
    }

    [Fact]
    public void Settings_round_trip_the_opencode_shape_and_ignore_retired_percentage_knobs()
    {
        var directory = TempDirectories.Create("forge-compaction-settings-");
        try
        {
            var path = Path.Combine(directory, "settings.json");
            File.WriteAllText(
                path,
                """
                {
                  "compaction": {
                    "enabled": true,
                    "triggerPercent": 85,
                    "targetPercent": 50,
                    "keepRecentTokens": 20000,
                    "emergencyPercent": 95,
                    "auto": false,
                    "background": false,
                    "idle_compaction": true,
                    "compaction_jobs": true,
                    "keep": { "tokens": 1234 },
                    "buffer": "20%"
                  },
                  "experimental": {
                    "idle_compaction": true,
                    "compaction_jobs": false
                  }
                }
                """);
            var store = new Forge.App.Agents.CompactionSettingsStore(path);
            Assert.Equal(
                new Forge.App.Agents.CompactionSettings(
                    false,
                    false,
                    1234,
                    new CompactionBuffer { Percent = 20 },
                    IdleCompaction: true,
                    CompactionJobs: false),
                store.Current);
            var policy = store.Current.ToPolicy(null, null);
            Assert.True(policy.IdleCompaction);
            Assert.False(policy.CompactionJobs);

            var saved = new Forge.App.Agents.CompactionSettings(true, true, 15_000, new CompactionBuffer { Tokens = 24_000 });
            File.WriteAllText(
                path,
                """{"compaction":{"auto":true,"background":true,"keep":{"tokens":15000},"buffer":24000}}""");
            store.Refresh();
            Assert.Equal(saved, store.Current);
            Assert.Equal(saved, new Forge.App.Agents.CompactionSettingsStore(path).Current);
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public void Invalid_fields_fall_back_individually_and_file_edits_refresh()
    {
        var directory = TempDirectories.Create("forge-compaction-settings-bad-");
        try
        {
            var path = Path.Combine(directory, "settings.json");
            File.WriteAllText(
                path,
                """{"compaction":{"auto":false,"idle_compaction":"yes","compaction_jobs":1,"keep":{"tokens":-1},"buffer":"100%"}}""");
            var store = new Forge.App.Agents.CompactionSettingsStore(path);
            Assert.Equal(
                new Forge.App.Agents.CompactionSettings(false, true, Forge.App.Agents.CompactionSettings.DefaultKeepTokens, null),
                store.Current);

            File.WriteAllText(
                path,
                """{"compaction":{"background":false,"idle_compaction":true,"keep":{"tokens":4096},"buffer":"2.5%"},"experimental":{"idle_compaction":true}}""");
            store.Refresh();
            Assert.Equal(
                new Forge.App.Agents.CompactionSettings(
                    true,
                    false,
                    4096,
                    new CompactionBuffer { Percent = 2.5 },
                    IdleCompaction: true),
                store.Current);

            File.WriteAllText(path, """{"compaction":{"buffer":"0.5%"}}""");
            store.Refresh();
            Assert.Null(store.Current.Buffer);
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public void Experimental_flags_env_and_all_flags_follow_opencode_precedence()
    {
        static Forge.App.Agents.CompactionSettings Parse(string json, string flags = "") =>
            Forge.App.Agents.CompactionSettingsStore.Parse((JsonObject)JsonNode.Parse(json)!, flags);

        Assert.Equal(Forge.App.Agents.CompactionSettings.Default, Parse("{}"));
        var configured = Parse("""{"experimental":{"idle_compaction":true,"compaction_jobs":true,"full_codemode":true}}""");
        Assert.True(configured.IdleCompaction);
        Assert.True(configured.CompactionJobs);
        Assert.True(configured.FullCodeMode);

        // all_flags turns on regular flags only: idle_compaction is opt-in on every build.
        Assert.True(Parse("""{"experimental":{"all_flags":true}}""").CompactionJobs);
        Assert.True(Parse("""{"experimental":{"all_flags":true}}""").FullCodeMode);
        Assert.False(Parse("""{"experimental":{"all_flags":true}}""").IdleCompaction);
        Assert.Equal(Forge.App.Agents.CompactionSettings.DefaultFullCodeMode, Parse("""{}""").FullCodeMode);
        Assert.False(Parse("""{"experimental":{"full_codemode":false}}""").FullCodeMode);

        // Per-flag config wins over all_flags; false leaves the build default rather than disabling.
        var explicitFlags = Parse("""{"experimental":{"all_flags":true,"compaction_jobs":false,"idle_compaction":true}}""");
        Assert.False(explicitFlags.CompactionJobs);
        Assert.True(explicitFlags.IdleCompaction);
        Assert.Equal(
            Forge.App.Agents.CompactionSettings.DefaultCompactionJobs,
            Parse("""{"experimental":{"all_flags":false}}""").CompactionJobs);

        // FORGE_FLAGS outranks config and all_flags, and its own -key turns a configured flag off.
        Assert.False(Parse("""{"experimental":{"compaction_jobs":true}}""", "-compaction_jobs").CompactionJobs);
        Assert.True(Parse("""{"experimental":{"compaction_jobs":false}}""", "compaction_jobs").CompactionJobs);
        Assert.False(Parse("""{"experimental":{"all_flags":true}}""", "-compaction_jobs").CompactionJobs);
        Assert.False(Parse("""{"experimental":{"idle_compaction":true}}""", "-idle_compaction").IdleCompaction);
        Assert.True(Parse("""{}""", "idle_compaction").IdleCompaction);
        Assert.True(Parse("""{}""", "all").CompactionJobs);
        Assert.False(Parse("""{}""", "all,-compaction_jobs").CompactionJobs);
        Assert.False(Parse("""{}""", "all").IdleCompaction);
        Assert.True(Parse("""{}""", "full_codemode").FullCodeMode);
        Assert.True(Parse("""{}""", "all").FullCodeMode);
        Assert.False(Parse("""{"experimental":{"full_codemode":true}}""", "-full_codemode").FullCodeMode);
        Assert.False(Parse("""{"experimental":{"all_flags":true}}""", "-full_codemode").FullCodeMode);
    }

    [Fact]
    public void Legacy_compaction_keys_alias_to_their_new_fields_with_native_values_winning()
    {
        static Forge.App.Agents.CompactionSettings Parse(string json) =>
            Forge.App.Agents.CompactionSettingsStore.Parse((JsonObject)JsonNode.Parse(json)!, string.Empty);

        var legacy = Parse("""{"compaction":{"preserve_recent_tokens":20000,"reserved":1234}}""");
        Assert.Equal(20_000, legacy.KeepTokens);
        Assert.Equal(new CompactionBuffer { Tokens = 1234 }, legacy.Buffer);

        var nativeWins = Parse("""{"compaction":{"preserve_recent_tokens":20000,"reserved":1234,"keep":{"tokens":100},"buffer":"20%"}}""");
        Assert.Equal(100, nativeWins.KeepTokens);
        Assert.Equal(new CompactionBuffer { Percent = 20 }, nativeWins.Buffer);

        // Malformed native values fall back to the valid legacy value, as OpenCode's decoder does.
        var fallback = Parse("""{"compaction":{"preserve_recent_tokens":20000,"reserved":1234,"keep":{"tokens":-1},"buffer":"0.5%"}}""");
        Assert.Equal(20_000, fallback.KeepTokens);
        Assert.Equal(new CompactionBuffer { Tokens = 1234 }, fallback.Buffer);

        // tail_turns and prune are unsupported and omitted, not mapped onto another setting.
        var retired = Parse("""{"compaction":{"tail_turns":3,"prune":true,"buffer":"20%"}}""");
        Assert.Equal(Forge.App.Agents.CompactionSettings.DefaultKeepTokens, retired.KeepTokens);
        Assert.Equal(new CompactionBuffer { Percent = 20 }, retired.Buffer);
    }
    [Fact]
    public void Malformed_settings_fall_back_and_reload_after_the_file_recovers()
    {
        var directory = TempDirectories.Create("forge-compaction-settings-retry-");
        try
        {
            var path = Path.Combine(directory, "settings.json");
            const string valid = """{"compaction":{"auto":false}}""";
            var earlier = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.WriteAllText(path, valid);
            File.SetLastWriteTimeUtc(path, earlier);
            var store = new Forge.App.Agents.CompactionSettingsStore(path);
            Assert.False(store.Current.Auto);

            // Same length and timestamp as the valid content it is restored to below: a failed read must not record
            // them as the last-seen snapshot, or the recovery would be skipped as unchanged.
            var broken = "{" + new string(' ', valid.Length - 1);
            var brokenAt = earlier.AddMinutes(5);
            File.WriteAllText(path, broken);
            File.SetLastWriteTimeUtc(path, brokenAt);
            store.Refresh();
            Assert.Equal(Forge.App.Agents.CompactionSettings.Default, store.Current);

            File.WriteAllText(path, valid);
            File.SetLastWriteTimeUtc(path, brokenAt);
            store.Refresh();
            Assert.False(store.Current.Auto);
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public void Context_limit_is_separate_from_the_input_window_used_by_the_ceiling()
    {
        var model = new ModelSettings("model");
        var policy = new CompactionPolicy
        {
            ContextWindow = _ => 180_000,
            ContextLimit = _ => 200_000,
        };
        Assert.Equal(180_000, policy.InputWindow(model));
        Assert.Equal(200_000, policy.ContextLimitFor(model));
        Assert.Equal(30_000, CompactionPolicy.FitOutputLimit(policy.ContextLimitFor(model), 32_000, 170_000, 0));
        Assert.Equal(10_000, CompactionPolicy.FitOutputLimit(policy.InputWindow(model), 32_000, 170_000, 0));

        // Without a separate raw context resolver the input window remains the fallback.
        var fallback = new CompactionPolicy { ContextWindow = _ => 180_000 };
        Assert.Equal(180_000, fallback.ContextLimitFor(model));
    }

    [Fact]
    public void To_policy_carries_the_summary_model_resolver()
    {
        Func<ModelSettings, ModelSettings?> resolver = static _ => new ModelSettings("summary");
        var policy = Forge.App.Agents.CompactionSettings.Default.ToPolicy(null, null, summaryModel: resolver);

        Assert.Same(resolver, policy.SummaryModel);
        Assert.Equal(new ModelSettings("summary"), policy.SummaryModelFor(new ModelSettings("session")));
    }

    [Fact]
    public void Cached_input_is_not_counted_twice_in_prompt_estimates()
    {
        var usage = new TokenUsage(60_000, 1_000, CacheReadTokens: 50_000, CacheWriteTokens: 2_000);

        Assert.Equal(60_000, CompactionTokens.PromptTokens(usage));
        Assert.Equal(61_000, CompactionTokens.MeasuredTokens(usage));
    }

    [Fact]
    public void Character_token_and_media_estimates_match_opencode()
    {
        Assert.Equal(0, CompactionTokens.Count(""));
        Assert.Equal(1, CompactionTokens.Count("1234"));
        Assert.Equal(1, CompactionTokens.Count("12345"));
        Assert.Equal(2, CompactionTokens.Count("123456"));
        Assert.Equal(1, CompactionTokens.Count("中文文本"));
        Assert.Equal(1_500, CompactionTokens.EstimateBlock(new ImageBlock("image/png", "AAAA")));
        Assert.Equal(2_000, CompactionTokens.EstimateBlock(new FileBlock("application/pdf", new string('a', 100_000))));
        Assert.Equal(1_500, CompactionTokens.EstimateBlock(new FileBlock("video/mp4", new string('a', 100_000))));
        Assert.Equal(6_000, CompactionTokens.EstimateBlock(new FileBlock("video/mp4", new string('a', 3_000_000))));
        Assert.Equal(1_000, CompactionTokens.EstimateBlock(new FileBlock("audio/mpeg", new string('a', 650_000))));
        Assert.Equal(0, CompactionTokens.EstimateBlock(new FileBlock("application/octet-stream", "AAAA")));
        Assert.Equal(
            2 + 1_500 + 2_000,
            CompactionTokens.EstimateBlock(new NativeCompactionBlock(
                "openai-responses",
                """[{"type":"message","role":"user","content":[{"type":"input_text","text":"12345678"},{"type":"input_image","image_url":"data:image/png;base64,AAAA"},{"type":"input_file","file_data":"data:application/pdf;base64,AAAA"}]},{"type":"compaction","encrypted_content":"opaque"}]""")));
    }

    [Fact]
    public void Recent_user_messages_keep_only_task_inputs_within_budget_and_shape_unsupported_media()
    {
        var messages = new[]
        {
            ChatMessage.User("older"),
            ChatMessage.Assistant("ignored answer"),
            ChatMessage.Skill("review", "skill body"),
            ChatMessage.Synthetic("automation task", source: SyntheticSources.Automation),
            ChatMessage.User("newest"),
        };

        var kept = SessionRecentText.RecentUserMessages(messages, keepTokens: 5, ModelInputs.Text, wireCarries: null);

        // The newest input fits (2 tokens); adding the automation task (4) exceeds 5, so only the newest task input stays.
        Assert.Equal("newest", Assert.IsType<TextBlock>(Assert.Single(Assert.Single(kept).Content)).Text);

        var media = new ChatMessage(MessageRole.User, [new TextBlock("newest"), new ImageBlock("image/png", "AAAA")]);
        var shaped = SessionRecentText.RecentUserMessages([media], keepTokens: 100, ModelInputs.Text, wireCarries: null);
        var content = Assert.Single(shaped).Content;
        Assert.Equal("newest", Assert.IsType<TextBlock>(content[0]).Text);
        Assert.Contains(
            "ERROR: Cannot read image (this model does not support image input). Inform the user.",
            Assert.IsType<TextBlock>(content[1]).Text,
            StringComparison.Ordinal);

        // A single newest input larger than the whole budget is dropped with everything older, as oldestToDrop does.
        Assert.Empty(SessionRecentText.RecentUserMessages(messages, keepTokens: 1, ModelInputs.Text, wireCarries: null));
    }

    [Fact]
    public void Cache_ttl_durations_follow_opencode_and_fall_back_to_five_minutes()
    {
        Assert.True(CompactionPolicy.IsCacheTtl("500ms"));
        Assert.True(CompactionPolicy.IsCacheTtl("30m"));
        Assert.True(CompactionPolicy.IsCacheTtl("12h"));
        Assert.True(CompactionPolicy.IsCacheTtl("1d"));
        Assert.False(CompactionPolicy.IsCacheTtl("auto"));
        Assert.False(CompactionPolicy.IsCacheTtl("5"));
        Assert.False(CompactionPolicy.IsCacheTtl("5M"));
        Assert.False(CompactionPolicy.IsCacheTtl("-5m"));
        Assert.Equal(500L, CompactionPolicy.CacheLifetimeMs("500ms"));
        Assert.Equal(30L * 60_000, CompactionPolicy.CacheLifetimeMs("30m"));
        Assert.Equal(12L * 3_600_000, CompactionPolicy.CacheLifetimeMs("12h"));
        Assert.Equal(86_400_000L, CompactionPolicy.CacheLifetimeMs("1d"));
        Assert.Equal(30L * 86_400_000, CompactionPolicy.CacheLifetimeMs("30d"));
        Assert.Equal(300_000L, CompactionPolicy.CacheLifetimeMs(null));
        Assert.Equal(300_000L, CompactionPolicy.CacheLifetimeMs("auto"));
        Assert.Equal(long.MaxValue, CompactionPolicy.CacheLifetimeMs("999999999999d"));
    }

    [Fact]
    public void Recent_text_matches_opencode_and_keeps_tool_outputs_compact()
    {
        var image = new ChatMessage(
            MessageRole.User,
            [new TextBlock("Look"), new ImageBlock("image/png", "AAAA") { Name = "photo.png" }, new FileBlock("application/pdf", "AAAA", "spec.pdf")]);
        Assert.Equal(
            "[User]: Look\n[Attached image/png: photo.png]\n[Attached application/pdf: spec.pdf]",
            SessionRecentText.MessageToText(image));

        var unnamed = new ChatMessage(
            MessageRole.User,
            [new ImageBlock("image/png", "AAAA"), new FileBlock("application/pdf", "AAAA")]);
        Assert.Equal(
            "[User]: \n[Attached image/png: inline attachment]\n[Attached application/pdf: inline attachment]",
            SessionRecentText.MessageToText(unnamed));

        var call = new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "read", "{\"path\":\"a\"}")]);
        Assert.Equal("[Assistant tool call]: read({\"path\":\"a\"})", SessionRecentText.MessageToText(call));

        var result = new ChatMessage(
            MessageRole.Tool,
            [new ToolResultBlock("c1", [new TextBlock("ok"), new ImageBlock("image/png", "AAAA") { Name = "shot.png" }])]);
        Assert.Equal(
            "[Tool result]: ok\n[Attached image/png: shot.png]",
            SessionRecentText.MessageToText(result));
        Assert.Equal(
            "[Tool result]: ok\n[Attached image/png]",
            SessionRecentText.MessageToText(new ChatMessage(
                MessageRole.Tool,
                [new ToolResultBlock("c1", [new TextBlock("ok"), new ImageBlock("image/png", "AAAA")])])));

        var longText = new string('x', 1_250);
        Assert.Equal(
            $"[Tool result]: {longText}\n[truncated]",
            SessionRecentText.MessageToText(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", longText + "end")])));
        Assert.Equal(
            "[Tool error]: " + new string('e', 2_000),
            SessionRecentText.MessageToText(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", new string('e', 2_000), IsError: true)])));
    }

    [Fact]
    public void Flattening_shortens_old_tool_outputs_and_keeps_user_text_clipped()
    {
        var call = new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "read", "{\"path\":\"a\"}")]);
        Assert.Equal("[Assistant tool call]: read({\"path\":\"a\"})", CompactionTokens.FlattenMessage(call, CompactionTokens.Transcript.Whole));
        Assert.Equal(
            "[Assistant tool call]: read({\"path\":\"a\"})",
            CompactionTokens.FlattenMessage(call, CompactionTokens.Transcript.OutputsRemoved));

        var output = new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", new string('x', 2_500))]);
        Assert.StartsWith("[Tool result]: x", CompactionTokens.FlattenMessage(output, CompactionTokens.Transcript.OutputsClipped), StringComparison.Ordinal);
        Assert.Contains("characters omitted", CompactionTokens.FlattenMessage(output, CompactionTokens.Transcript.OutputsClipped), StringComparison.Ordinal);
        Assert.Equal("[Tool result omitted]", CompactionTokens.FlattenMessage(output, CompactionTokens.Transcript.OutputsRemoved));
        Assert.Equal(string.Empty, CompactionTokens.FlattenMessage(output, CompactionTokens.Transcript.UserOnly));

        var user = new ChatMessage(MessageRole.User, [new TextBlock(new string('u', 2_500))]);
        Assert.Equal(string.Empty, CompactionTokens.FlattenMessage(user, CompactionTokens.Transcript.Omitted));
        Assert.Contains("characters omitted", CompactionTokens.FlattenMessage(user, CompactionTokens.Transcript.UserOnly), StringComparison.Ordinal);
        Assert.Contains("500 characters omitted", CompactionTokens.FlattenMessage(user, CompactionTokens.Transcript.UserOnly), StringComparison.Ordinal);
    }

    [Fact]
    public void Save_round_trips_and_preserves_other_sections_and_experimental_flags()
    {
        var directory = TempDirectories.Create("forge-compaction-save-");
        try
        {
            var path = Path.Combine(directory, "settings.json");
            File.WriteAllText(
                path,
                """
                {
                  "preferences": { "theme": "dark" },
                  "providers": { "version": 1 },
                  "agents": { "main": { "model": "probe-model" } },
                  "custom": { "note": "keep" },
                  "experimental": { "all_flags": false, "future_flag": "keep" },
                  "compaction": { "auto": false, "legacy": "drop" }
                }
                """);
            var store = new Forge.App.Agents.CompactionSettingsStore(path);
            var changes = 0;
            store.Changed += (_, _) => changes++;
            var saved = new Forge.App.Agents.CompactionSettings(
                Auto: true,
                Background: false,
                KeepTokens: 4096,
                Buffer: new CompactionBuffer { Percent = 12.5 },
                IdleCompaction: true,
                CompactionJobs: true,
                FullCodeMode: true);

            store.Save(saved);

            Assert.Equal(1, changes);
            Assert.Equal(saved, store.Current);
            Assert.Equal(saved, new Forge.App.Agents.CompactionSettingsStore(path).Current);
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            Assert.Equal("dark", root.GetProperty("preferences").GetProperty("theme").GetString());
            Assert.Equal(1, root.GetProperty("providers").GetProperty("version").GetInt32());
            Assert.Equal("probe-model", root.GetProperty("agents").GetProperty("main").GetProperty("model").GetString());
            Assert.Equal("keep", root.GetProperty("custom").GetProperty("note").GetString());
            var experimental = root.GetProperty("experimental");
            Assert.False(experimental.GetProperty("all_flags").GetBoolean());
            Assert.Equal("keep", experimental.GetProperty("future_flag").GetString());
            Assert.True(experimental.GetProperty("idle_compaction").GetBoolean());
            Assert.True(experimental.GetProperty("compaction_jobs").GetBoolean());
            Assert.True(experimental.GetProperty("full_codemode").GetBoolean());
            var compaction = root.GetProperty("compaction");
            Assert.True(compaction.GetProperty("auto").GetBoolean());
            Assert.False(compaction.GetProperty("background").GetBoolean());
            Assert.Equal(4096, compaction.GetProperty("keep").GetProperty("tokens").GetInt32());
            Assert.Equal("12.5%", compaction.GetProperty("buffer").GetString());
            Assert.False(compaction.TryGetProperty("legacy", out _));
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public void Save_writes_token_buffers_and_rejects_invalid_settings_without_touching_the_file()
    {
        var directory = TempDirectories.Create("forge-compaction-save-invalid-");
        try
        {
            var path = Path.Combine(directory, "settings.json");
            File.WriteAllText(path, """{"custom":{"keep":true}}""");
            var store = new Forge.App.Agents.CompactionSettingsStore(path);
            var tokens = new Forge.App.Agents.CompactionSettings(
                Auto: true,
                Background: true,
                KeepTokens: 2048,
                Buffer: new CompactionBuffer { Tokens = 24000 },
                IdleCompaction: false,
                CompactionJobs: false);
            store.Save(tokens);
            Assert.Equal(tokens, store.Current);
            using (var document = JsonDocument.Parse(File.ReadAllText(path)))
            {
                Assert.Equal(24000, document.RootElement.GetProperty("compaction").GetProperty("buffer").GetInt32());
                Assert.True(document.RootElement.GetProperty("custom").GetProperty("keep").GetBoolean());
            }

            var defaults = tokens with { Buffer = null };
            store.Save(defaults);
            Assert.Null(store.Current.Buffer);
            using (var document = JsonDocument.Parse(File.ReadAllText(path)))
            {
                Assert.False(document.RootElement.GetProperty("compaction").TryGetProperty("buffer", out _));
            }

            var before = File.ReadAllText(path);
            Assert.Throws<ArgumentException>(() => store.Save(tokens with { KeepTokens = -1 }));
            Assert.Throws<ArgumentException>(() => store.Save(tokens with { Buffer = new CompactionBuffer { Percent = 100 } }));
            Assert.Equal(before, File.ReadAllText(path));
            Assert.Equal(defaults, store.Current);

            File.WriteAllText(path, "{broken");
            Assert.Throws<InvalidOperationException>(() => store.Save(tokens));
            Assert.Equal("{broken", File.ReadAllText(path));
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public void Failed_compaction_rows_keep_usage_and_streaming_appends_in_order()
    {
        var content = new CompactionViewModel();
        var changed = new List<string?>();
        content.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        var chunks = Enumerable.Range(0, 100).Select(static index => $"line-{index};").ToArray();
        foreach (var chunk in chunks)
        {
            content.Append(chunk);
        }

        var combined = string.Concat(chunks);
        Assert.Equal(combined, content.Summary);
        Assert.True(content.HasSummary);
        Assert.DoesNotContain(nameof(CompactionViewModel.Summary), changed);
        content.Flush();
        Assert.Equal(1, changed.Count(static property => property == nameof(CompactionViewModel.Summary)));
        Assert.Contains(nameof(CompactionViewModel.HasSummary), changed);
        content.Flush();
        Assert.Equal(1, changed.Count(static property => property == nameof(CompactionViewModel.Summary)));
        Assert.False(content.HasUsage);
        Assert.Equal(string.Empty, content.UsageText);

        content.Fail("Compaction failed", new TokenUsage(10, 2));

        Assert.True(content.IsError);
        Assert.Equal("Compaction failed", content.Summary);
        Assert.True(content.HasUsage);
        Assert.Equal(CompactionStrings.RowUsage("10", "2"), content.UsageText);
        Assert.Equal(CompactionStrings.RowTitle(provider: false), content.Title);

        content.Fail("Interrupted");

        Assert.False(content.HasUsage);
        Assert.Equal(string.Empty, content.UsageText);
        Assert.Equal("Interrupted", content.Summary);
    }

    [Fact]
    public void Complete_replaces_pending_streamed_text_and_clears_the_dirty_flush()
    {
        var content = new CompactionViewModel();
        var changed = new List<string?>();
        content.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        content.Append("partial ");
        content.Append("stream");
        content.Complete("final summary", new TokenUsage(12, 3), provider: false);

        Assert.Equal("final summary", content.Summary);
        Assert.True(content.HasSummary);
        Assert.Contains(nameof(CompactionViewModel.Summary), changed);
        var notifications = changed.Count;
        content.Flush();
        Assert.Equal(notifications, changed.Count);
    }
}
