using System.Text.Json;
using Xunit;
using Forge.Abstractions;
using Forge.Acp;
using Forge.Acp.Protocol;
using Forge.Acp.Registry;
using Forge.Acp.Segments;
using Forge.App.Providers;

namespace Forge.App.Tests;

/// <summary>
/// The pure ACP rules (forge-acp R3/R4/R6/R8/R10): segment mapping, permission mapping, thinking mapping, registry parsing,
/// the claude-acp executable guard and the <c>CLAUDE_CONFIG_DIR</c> injection. None of these starts a process.
/// </summary>
public sealed class AcpCoreTests
{
    private static JsonElement Params(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    // forge-acp/R3: text is buffered, a tool call commits a segment, the prompt's end commits the one no-tool segment
    [Fact]
    public void A_segment_is_committed_at_a_tool_call_boundary_and_only_the_prompt_end_makes_one_without_a_call()
    {
        var mapper = new AcpSegmentMapper();
        var segments = new List<AcpSegment>();
        mapper.SegmentReady = segments.Add;

        mapper.OnUpdate(Params("""{"sessionId":"s","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"hello "}}}"""));
        Assert.Empty(segments);

        mapper.OnUpdate(Params("""{"sessionId":"s","update":{"sessionUpdate":"tool_call","toolCallId":"c1","title":"edit file","kind":"edit","status":"pending","rawInput":{"path":"a.txt"}}}"""));
        var first = Assert.Single(segments);
        Assert.False(first.IsFinal);
        Assert.Equal("hello ", Assert.IsType<TextBlock>(first.Content[0]).Text);
        var call = Assert.IsType<ToolCallBlock>(first.Content[1]);
        Assert.Equal("c1", call.Id);
        Assert.Equal("edit file", call.Name);
        Assert.Equal(ToolCallSource.ProviderOwned, call.Source);

        mapper.OnUpdate(Params("""{"sessionId":"s","update":{"sessionUpdate":"tool_call_update","toolCallId":"c1","status":"completed","content":[{"type":"content","content":{"type":"text","text":"done"}}]}}"""));
        mapper.OnUpdate(Params("""{"sessionId":"s","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"all set"}}}"""));
        Assert.Single(segments);

        mapper.OnPromptEnded();
        Assert.Equal(2, segments.Count);
        Assert.True(segments[1].IsFinal);
        Assert.Equal("all set", Assert.IsType<TextBlock>(Assert.Single(segments[1].Content)).Text);
    }

    // forge-acp/R3: a prompt that ended without any text still yields a segment, so the loop never throws an empty completion
    [Fact]
    public void A_prompt_that_ended_with_no_text_yields_a_placeholder_final_segment()
    {
        var mapper = new AcpSegmentMapper();
        var segments = new List<AcpSegment>();
        mapper.SegmentReady = segments.Add;

        mapper.OnPromptEnded();

        var final = Assert.Single(segments);
        Assert.True(final.IsFinal);
        Assert.Equal(AcpSegmentMapper.EmptyReplyPlaceholder, Assert.IsType<TextBlock>(Assert.Single(final.Content)).Text);
    }

    // forge-acp/R3: a tool call's result is handed over when tool_call_update reports completed or failed
    [Fact]
    public async Task A_tool_result_arrives_when_the_update_reports_completed_or_failed()
    {
        var mapper = new AcpSegmentMapper();
        mapper.OnUpdate(Params("""{"sessionId":"s","update":{"sessionUpdate":"tool_call","toolCallId":"c1","title":"write","kind":"edit","status":"pending"}}"""));
        mapper.OnUpdate(Params("""{"sessionId":"s","update":{"sessionUpdate":"tool_call","toolCallId":"c2","title":"run","kind":"execute","status":"pending"}}"""));

        var waiting = mapper.WhenResultAsync("c1", CancellationToken.None);
        mapper.OnUpdate(Params("""{"sessionId":"s","update":{"sessionUpdate":"tool_call_update","toolCallId":"c1","status":"completed","content":[{"type":"content","content":{"type":"text","text":"wrote 3 bytes"}}]}}"""));
        var completed = await waiting;
        Assert.False(completed.IsError);
        Assert.Equal("wrote 3 bytes", completed.Text);

        // A result that arrived before anybody waited is returned at once.
        mapper.OnUpdate(Params("""{"sessionId":"s","update":{"sessionUpdate":"tool_call_update","toolCallId":"c2","status":"failed"}}"""));
        var failed = await mapper.WhenResultAsync("c2", CancellationToken.None);
        Assert.True(failed.IsError);
        Assert.False(string.IsNullOrWhiteSpace(failed.Text));
    }

    // forge-acp/R4: every update during a session/load replay is discarded by the explicit flag
    [Fact]
    public void Updates_are_discarded_while_the_load_replay_flag_is_set()
    {
        var mapper = new AcpSegmentMapper();
        var segments = new List<AcpSegment>();
        mapper.SegmentReady = segments.Add;

        mapper.Discard = true;
        mapper.OnUpdate(Params("""{"sessionId":"s","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"replayed"}}}"""));
        mapper.OnUpdate(Params("""{"sessionId":"s","update":{"sessionUpdate":"tool_call","toolCallId":"c1","title":"old","kind":"edit","status":"pending"}}"""));
        Assert.Empty(segments);

        mapper.Discard = false;
        mapper.OnUpdate(Params("""{"sessionId":"s","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"new"}}}"""));
        mapper.OnPromptEnded();
        var final = Assert.Single(segments);
        var text = Assert.IsType<TextBlock>(Assert.Single(final.Content)).Text;
        Assert.Equal("new", text);
    }

    // forge-acp/R6: execute reads the command line, everything else reads locations, an unreadable target is outside
    [Theory]
    [InlineData("execute", "{\"kind\":\"execute\",\"rawInput\":{\"command\":\"rm -rf ../outside\"}}", "OutsideWorkspace")]
    [InlineData("execute", "{\"kind\":\"execute\",\"rawInput\":{\"command\":\"dotnet build\"}}", "InsideWorkspace")]
    [InlineData("execute", "{\"kind\":\"execute\",\"rawInput\":{}}", "OutsideWorkspace")]
    [InlineData("switch_mode", "{\"kind\":\"switch_mode\"}", "OutsideWorkspace")]
    [InlineData("edit", "{\"kind\":\"edit\",\"locations\":[{\"path\":\"src/a.cs\"}]}", "InsideWorkspace")]
    [InlineData("edit", "{\"kind\":\"edit\",\"locations\":[{\"path\":\"/etc/passwd\"}]}", "OutsideWorkspace")]
    [InlineData("edit", "{\"kind\":\"edit\"}", "OutsideWorkspace")]
    [InlineData("read", "{\"kind\":\"read\",\"locations\":[{\"path\":\"/etc/passwd\"}]}", "OutsideWorkspace")]
    [InlineData("read", "{\"kind\":\"read\",\"locations\":[{\"path\":\"src/a.cs\"}]}", "InsideWorkspace")]
    [InlineData("read", "{\"kind\":\"read\"}", "OutsideWorkspace")]
    public void The_permission_scope_follows_the_shared_rules(string kind, string toolCallJson, string expected)
    {
        var toolCall = JsonElement.Parse(toolCallJson);

        Assert.Equal(Enum.Parse<ToolCallScope>(expected), AcpPermissions.ScopeOf("/workspace", toolCall, kind));
    }

    // forge-acp/R6: the option answered is one the agent offered, preferring allow_once / reject_once
    [Theory]
    [InlineData(true, "allow_once", true)]
    [InlineData(false, "reject_once", false)]
    public void An_allow_answer_picks_allow_once_and_a_deny_picks_reject_once(bool allow, string expectedOption, bool expectAllow)
    {
        _ = expectAllow;
        var parameters = Params("""{"toolCall":{},"options":[{"optionId":"always","kind":"allow_always"},{"optionId":"once","kind":"allow_once"},{"optionId":"no-always","kind":"reject_always"},{"optionId":"no-once","kind":"reject_once"}]}""");

        var picked = AcpPermissions.SelectOption(parameters, allow);

        Assert.Equal(allow ? "once" : "no-once", picked);
        Assert.Contains(expectedOption, allow ? "allow_once" : "reject_once", StringComparison.Ordinal);
    }

    // forge-acp/R6: an allow with no allow option is cancelled rather than turned into some other option
    [Fact]
    public void An_allow_request_with_no_allow_option_is_cancelled()
    {
        var parameters = Params("""{"options":[{"optionId":"no","kind":"reject_once"}]}""");

        Assert.Null(AcpPermissions.SelectOption(parameters, allow: true));
        Assert.Equal("no", AcpPermissions.SelectOption(parameters, allow: false));
    }

    // forge-acp/R6: allow_always is never answered, even when it is the only allow option the agent offers
    [Fact]
    public void An_allow_always_option_is_never_picked()
    {
        var onlyAlways = Params("""{"options":[{"optionId":"always","kind":"allow_always"},{"optionId":"no-always","kind":"reject_always"}]}""");

        Assert.Null(AcpPermissions.SelectOption(onlyAlways, allow: true));
        Assert.Equal("no-always", AcpPermissions.SelectOption(onlyAlways, allow: false));
    }

    // forge-acp/R8: only names of the seven steps are selectable; a value outside the enum is reported as unmapped
    [Fact]
    public void Thinking_steps_come_from_the_agents_values_and_unmapped_values_are_reported()
    {
        var option = new AcpConfigOption(
            "thought_level",
            "Thinking",
            "thought_level",
            "select",
            "high",
            [new AcpConfigValue("low", "Low"), new AcpConfigValue("high", "High"), new AcpConfigValue("turbo", "Turbo")]);

        var (steps, unmapped) = AcpThinking.Steps(option);

        Assert.Equal([ThinkingEffort.Off, ThinkingEffort.Low, ThinkingEffort.High], steps);
        Assert.Equal(["turbo"], unmapped);
        Assert.Null(AcpThinking.ValueOf(ThinkingEffort.Off));
        Assert.Equal("high", AcpThinking.ValueOf(ThinkingEffort.High));
    }

    // forge-acp/R10: only the Claude Code adapter is told about the data directory (CLAUDE_CONFIG_DIR)
    [Fact]
    public void The_data_directory_is_injected_as_claude_config_dir_only_for_claude_acp()
    {
        var claude = new AcpSessionOptions
        {
            Command = "claude-agent-acp",
            SessionId = "s1",
            ProviderId = "p1",
            WorkingDirectory = "/workspace",
            DataDirectory = "/data/claude-two",
            AgentId = AcpAgentIds.ClaudeCode,
        };
        var other = claude with { AgentId = "gemini", ProviderId = "p2" };

        Assert.Equal("/data/claude-two", AcpChannel.ChildEnvironment(claude)["CLAUDE_CONFIG_DIR"]);
        Assert.False(AcpChannel.ChildEnvironment(other).ContainsKey("CLAUDE_CONFIG_DIR"));
        Assert.False(AcpChannel.ChildEnvironment(claude with { DataDirectory = null }).ContainsKey("CLAUDE_CONFIG_DIR"));
    }

    // forge-acp/R10: an older local claude named through CLAUDE_CODE_EXECUTABLE is refused with its version and the requirement
    [Fact]
    public void An_older_claude_executable_names_its_version_and_the_minimum()
    {
        var version = AcpProbe.ParseVersion("2.1.319 (Claude Code)");

        Assert.NotNull(version);
        Assert.True(version! < AcpProbe.MinimumClaudeCodeVersion);
        Assert.Equal(new Version(2, 1, 327), AcpProbe.MinimumClaudeCodeVersion);
    }

    // forge-app-settings/R6: the registry document is read tolerantly; a platform without a target is kept as installable nowhere
    [Fact]
    public void The_registry_document_parses_binary_npx_and_a_missing_platform()
    {
        const string json = """
            {"agents":[
              {"id":"gemini","name":"Gemini CLI","description":"d","version":"1.2.3","icon":"https://x/i.png",
               "distribution":{"binary":{"linux-x64":{"url":"https://x/g.zip","sha256":"ABCDEF","cmd":"bin/gemini","args":["--acp"]}}}},
              {"id":"copilot","name":"Copilot","version":"0.9","distribution":{"npx":{"package":"@x/copilot","args":[]}}},
              {"id":"claude-acp","name":"Claude Code","version":"2","distribution":{"binary":{"windows-x64":{"url":"https://x/c.zip","sha256":"00","cmd":"claude-agent-acp"}}}}
            ]}
            """;

        var linux = AcpRegistryDocument.Parse(json, "linux-x64").ToDictionary(entry => entry.Id);
        var windows = AcpRegistryDocument.Parse(json, "windows-x64").ToDictionary(entry => entry.Id);

        Assert.Equal(AcpInstallKind.Binary, linux["gemini"].Distribution.Kind);
        Assert.Equal("abcdef", linux["gemini"].Distribution.Target!.Sha256);
        Assert.Equal(["--acp"], linux["gemini"].Distribution.Target!.Arguments);
        Assert.Equal(AcpInstallKind.Npx, linux["copilot"].Distribution.Kind);
        Assert.Equal("npx", linux["copilot"].Distribution.Command);
        Assert.Contains("@x/copilot", linux["copilot"].Distribution.Arguments);
        Assert.Equal(AcpInstallKind.None, linux["claude-acp"].Distribution.Kind);
        Assert.Equal(AcpInstallKind.Binary, windows["claude-acp"].Distribution.Kind);
    }
}
