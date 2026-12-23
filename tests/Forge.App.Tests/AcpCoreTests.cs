using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using Xunit;
using Forge.Abstractions;
using Forge.Acp;
using Forge.Acp.Protocol;
using Forge.Acp.Registry;
using Forge.Acp.Segments;
using Forge.App.Providers;
using Forge.App.Views;
using Forge.Core.Storage;

namespace Forge.App.Tests;

/// <summary>
/// The pure ACP rules: segment mapping, permission mapping, thinking mapping, registry parsing,
/// the claude-acp executable guard and the <c>CLAUDE_CONFIG_DIR</c> injection. None of these starts a process.
/// </summary>
public sealed class AcpCoreTests
{
    private static JsonElement Params(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    // text is buffered, a tool call commits a segment, the prompt's end commits the one no-tool segment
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
        Assert.Equal("edit", call.ToolKind);
        Assert.Equal(ToolCallSource.ProviderOwned, call.Source);

        mapper.OnUpdate(Params("""{"sessionId":"s","update":{"sessionUpdate":"tool_call_update","toolCallId":"c1","status":"completed","content":[{"type":"content","content":{"type":"text","text":"done"}}]}}"""));
        mapper.OnUpdate(Params("""{"sessionId":"s","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"all set"}}}"""));
        Assert.Single(segments);

        mapper.OnPromptEnded();
        Assert.Equal(2, segments.Count);
        Assert.True(segments[1].IsFinal);
        Assert.Equal("all set", Assert.IsType<TextBlock>(Assert.Single(segments[1].Content)).Text);
    }

    // a prompt that ended without any text still yields a segment, so the loop never throws an empty completion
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

    // a tool call's result is handed over when tool_call_update reports completed or failed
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

    // every update during a session/load replay is discarded by the explicit flag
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

    // execute reads the command line, everything else reads locations, an unreadable target is outside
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

    // the option answered is one the agent offered, preferring allow_once / reject_once
    [Theory]
    [InlineData(true, "once")]
    [InlineData(false, "no-once")]
    public void An_allow_answer_picks_allow_once_and_a_deny_picks_reject_once(bool allow, string expectedOption)
    {
        var parameters = Params("""{"toolCall":{},"options":[{"optionId":"always","kind":"allow_always"},{"optionId":"once","kind":"allow_once"},{"optionId":"no-always","kind":"reject_always"},{"optionId":"no-once","kind":"reject_once"}]}""");

        var picked = AcpPermissions.SelectOption(parameters, allow);

        Assert.Equal(expectedOption, picked);
    }

    // an allow with no allow option is cancelled rather than turned into some other option
    [Fact]
    public void An_allow_request_with_no_allow_option_is_cancelled()
    {
        var parameters = Params("""{"options":[{"optionId":"no","kind":"reject_once"}]}""");

        Assert.Null(AcpPermissions.SelectOption(parameters, allow: true));
        Assert.Equal("no", AcpPermissions.SelectOption(parameters, allow: false));
    }

    // allow_always is never answered, even when it is the only allow option the agent offers
    [Fact]
    public void An_allow_always_option_is_never_picked()
    {
        var onlyAlways = Params("""{"options":[{"optionId":"always","kind":"allow_always"},{"optionId":"no-always","kind":"reject_always"}]}""");

        Assert.Null(AcpPermissions.SelectOption(onlyAlways, allow: true));
        Assert.Equal("no-always", AcpPermissions.SelectOption(onlyAlways, allow: false));
    }

    // only names of the seven steps are selectable; a value outside the enum is reported as unmapped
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

    [Theory]
    [InlineData("claude-acp", "CLAUDE_CONFIG_DIR")]
    [InlineData("CLAUDE-ACP", "CLAUDE_CONFIG_DIR")]
    [InlineData("codex-acp", "CODEX_HOME")]
    [InlineData("gemini", "GEMINI_CLI_HOME")]
    [InlineData("github-copilot-cli", "COPILOT_HOME")]
    [InlineData("cursor", "CURSOR_CONFIG_DIR")]
    public void A_known_agent_receives_its_config_directory_variable(string agentId, string variable)
    {
        var options = new AcpSessionOptions
        {
            Command = "unrelated-agent",
            SessionId = "s1",
            ProviderId = "p1",
            WorkingDirectory = "/workspace",
            DataDirectory = "/data/isolated",
            AgentId = agentId,
        };

        var environment = AcpChannel.ChildEnvironment(options);

        var pair = Assert.Single(environment);
        Assert.Equal(variable, pair.Key);
        Assert.Equal("/data/isolated", pair.Value);
    }

    [Theory]
    [InlineData("/opt/agents/claude-agent-acp", "CLAUDE_CONFIG_DIR")]
    [InlineData("/opt/agents/codex-acp.exe", "CODEX_HOME")]
    [InlineData("/opt/agents/gemini", "GEMINI_CLI_HOME")]
    [InlineData("/opt/agents/copilot.cmd", "COPILOT_HOME")]
    [InlineData("/opt/agents/cursor-agent", "CURSOR_CONFIG_DIR")]
    public void A_known_executable_basename_isolates_the_data_directory_when_the_agent_id_is_absent(string command, string variable)
    {
        var options = new AcpSessionOptions
        {
            Command = command,
            SessionId = "s1",
            ProviderId = "p1",
            WorkingDirectory = "/workspace",
            DataDirectory = "/data/isolated",
        };

        var environment = AcpChannel.ChildEnvironment(options);

        var pair = Assert.Single(environment);
        Assert.Equal(variable, pair.Key);
        Assert.Equal("/data/isolated", pair.Value);
    }

    [Fact]
    public void An_unknown_agent_gets_the_xdg_directories_under_its_data_directory()
    {
        var dataDirectory = Path.Combine("data", "isolated");
        var options = new AcpSessionOptions
        {
            Command = "/opt/agents/goose",
            SessionId = "s1",
            ProviderId = "p1",
            WorkingDirectory = "/workspace",
            DataDirectory = dataDirectory,
            AgentId = "goose",
        };

        var environment = AcpChannel.ChildEnvironment(options);

        Assert.Equal(4, environment.Count);
        Assert.Equal(Path.Combine(dataDirectory, "config"), environment["XDG_CONFIG_HOME"]);
        Assert.Equal(Path.Combine(dataDirectory, "data"), environment["XDG_DATA_HOME"]);
        Assert.Equal(Path.Combine(dataDirectory, "cache"), environment["XDG_CACHE_HOME"]);
        Assert.Equal(Path.Combine(dataDirectory, "state"), environment["XDG_STATE_HOME"]);
    }

    [Fact]
    public void An_explicit_agent_id_takes_precedence_over_the_executable_basename()
    {
        var options = new AcpSessionOptions
        {
            Command = "/opt/agents/claude-agent-acp",
            SessionId = "s1",
            ProviderId = "p1",
            WorkingDirectory = "/workspace",
            DataDirectory = Path.Combine("data", "isolated"),
            AgentId = "goose",
        };

        var environment = AcpChannel.ChildEnvironment(options);

        Assert.False(environment.ContainsKey("CLAUDE_CONFIG_DIR"));
        Assert.Equal(Path.Combine("data", "isolated", "config"), environment["XDG_CONFIG_HOME"]);
    }

    [Fact]
    public void An_explicit_environment_is_kept_and_the_data_directory_variable_wins_as_before()
    {
        var options = new AcpSessionOptions
        {
            Command = "claude-agent-acp",
            SessionId = "s1",
            ProviderId = "p1",
            WorkingDirectory = "/workspace",
            DataDirectory = "/data/isolated",
            AgentId = AcpAgentIds.ClaudeCode,
            Environment = new Dictionary<string, string?> { ["FOO"] = "bar", ["CLAUDE_CONFIG_DIR"] = "/explicit" },
        };

        var injected = AcpChannel.ChildEnvironment(options);
        Assert.Equal("bar", injected["FOO"]);
        Assert.Equal("/data/isolated", injected["CLAUDE_CONFIG_DIR"]);

        var absent = AcpChannel.ChildEnvironment(options with { DataDirectory = null });
        Assert.Equal(2, absent.Count);
        Assert.Equal("bar", absent["FOO"]);
        Assert.Equal("/explicit", absent["CLAUDE_CONFIG_DIR"]);
    }

    // an older local claude named through CLAUDE_CODE_EXECUTABLE is refused with its version and the requirement
    [Fact]
    public void An_older_claude_executable_names_its_version_and_the_minimum()
    {
        var version = AcpProbe.ParseVersion("2.1.319 (Claude Code)");

        Assert.NotNull(version);
        Assert.True(version! < AcpProbe.MinimumClaudeCodeVersion);
        Assert.Equal(new Version(2, 1, 327), AcpProbe.MinimumClaudeCodeVersion);
    }

    private const string ValidSha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static readonly string OfficialBinaryMap = """
        {"agents":[
          {"id":"claude-acp","name":"Claude Agent","description":"d","version":"0.118.1","icon":"https://x/claude.svg",
           "distribution":{
             "binary":{
               "windows-x86_64":{"archive":"https://x/claude-windows-x86_64.zip","sha256":"__SHA__","cmd":"./bin/claude.exe","args":["--acp"],"env":{"CLAUDE_X":"1"}},
               "windows-aarch64":{"archive":"https://x/claude-windows-aarch64.zip","sha256":"__SHA__","cmd":"./bin/claude.exe","args":["--acp"],"env":{"CLAUDE_X":"1"}},
               "linux-x86_64":{"archive":"https://x/claude-linux-x86_64.tar.gz","sha256":"__SHA__","cmd":"./bin/claude","args":["--acp"],"env":{"CLAUDE_X":"1"}},
               "linux-aarch64":{"archive":"https://x/claude-linux-aarch64.tar.gz","sha256":"__SHA__","cmd":"./bin/claude","args":["--acp"],"env":{"CLAUDE_X":"1"}},
               "linux-x86_64-musl":{"archive":"https://x/claude-linux-x86_64-musl.tar.gz","sha256":"__SHA__","cmd":"./bin/claude","args":["--acp"],"env":{"CLAUDE_X":"1"}},
               "linux-aarch64-musl":{"archive":"https://x/claude-linux-aarch64-musl.tar.gz","sha256":"__SHA__","cmd":"./bin/claude","args":["--acp"],"env":{"CLAUDE_X":"1"}},
               "darwin-x86_64":{"archive":"https://x/claude-darwin-x86_64.zip","sha256":"__SHA__","cmd":"./bin/claude","args":["--acp"],"env":{"CLAUDE_X":"1"}},
               "darwin-aarch64":{"archive":"https://x/claude-darwin-aarch64.zip","sha256":"__SHA__","cmd":"./bin/claude","args":["--acp"],"env":{"CLAUDE_X":"1"}}
             },
             "npx":{"package":"@agentclientprotocol/claude-agent-acp@0.118.1"}
           }},
          {"id":"only-linux","name":"Only Linux","description":"d","version":"1.0","icon":null,
           "distribution":{"binary":{"linux-x86_64":{"archive":"https://x/only-linux","sha256":"__SHA__","cmd":"./only-linux"}}}}
        ]}
        """.Replace("__SHA__", ValidSha, StringComparison.Ordinal);

    // the official binary map keys are the registry target ids and each target carries archive/cmd/args/env
    [Theory]
    [InlineData("windows-x86_64", "https://x/claude-windows-x86_64.zip", "./bin/claude.exe")]
    [InlineData("windows-aarch64", "https://x/claude-windows-aarch64.zip", "./bin/claude.exe")]
    [InlineData("linux-x86_64", "https://x/claude-linux-x86_64.tar.gz", "./bin/claude")]
    [InlineData("linux-aarch64", "https://x/claude-linux-aarch64.tar.gz", "./bin/claude")]
    [InlineData("linux-x86_64-musl", "https://x/claude-linux-x86_64-musl.tar.gz", "./bin/claude")]
    [InlineData("linux-aarch64-musl", "https://x/claude-linux-aarch64-musl.tar.gz", "./bin/claude")]
    [InlineData("darwin-x86_64", "https://x/claude-darwin-x86_64.zip", "./bin/claude")]
    [InlineData("darwin-aarch64", "https://x/claude-darwin-aarch64.zip", "./bin/claude")]
    public void The_official_binary_map_selects_the_target_for_the_platform(string platform, string archive, string command)
    {
        var entries = AcpRegistryDocument.Parse(OfficialBinaryMap, platform).ToDictionary(entry => entry.Id);
        var distribution = entries["claude-acp"].Distribution;
        var binary = Assert.IsType<AcpBinaryTarget>(distribution.Binary);

        Assert.Equal(AcpInstallKind.Binary, distribution.Kind);
        Assert.Equal(platform, binary.Platform);
        Assert.Equal(archive, binary.Url);
        Assert.Equal(command, binary.Command);
        Assert.Equal(ValidSha, binary.Sha256);
        Assert.True(binary.IsVerified);
        Assert.Equal(["--acp"], binary.Arguments);
        Assert.Equal("1", binary.Environment["CLAUDE_X"]);
    }

    // npx and uvx keep the package before their extra arguments, and preserve declared env
    [Fact]
    public void The_registry_document_keeps_runner_packages_in_order_with_arguments_and_environment()
    {
        const string json = """
            {"agents":[
              {"id":"gemini","version":"1","distribution":{"npx":{"package":"@google/gemini-cli@1","args":["--acp"],"env":{"GEMINI_SANDBOX":"false"}}}},
              {"id":"fast-agent","version":"1","distribution":{"uvx":{"package":"fast-agent-acp==1","args":["-x"],"env":{"FAST_AGENT_MODEL":"codexplan"}}}},
              {"id":"codex-acp","version":"1","distribution":{"npx":{"package":"@agentclientprotocol/codex-acp@1"}}}
            ]}
            """;

        var entries = AcpRegistryDocument.Parse(json, "linux-x86_64").ToDictionary(entry => entry.Id);

        var gemini = entries["gemini"].Distribution;
        Assert.Equal(AcpInstallKind.Npx, gemini.Kind);
        Assert.Null(gemini.Binary);
        var npx = Assert.IsType<AcpRunnerTarget>(gemini.Runner);
        Assert.Equal(AcpInstallKind.Npx, npx.Kind);
        Assert.Equal("npx", npx.Command);
        Assert.Equal(["--yes", "@google/gemini-cli@1", "--acp"], npx.Arguments);
        var geminiEnv = Assert.Single(npx.Environment);
        Assert.Equal("GEMINI_SANDBOX", geminiEnv.Key);
        Assert.Equal("false", geminiEnv.Value);

        var fastAgent = entries["fast-agent"].Distribution;
        Assert.Equal(AcpInstallKind.Uvx, fastAgent.Kind);
        var uvx = Assert.IsType<AcpRunnerTarget>(fastAgent.Runner);
        Assert.Equal(AcpInstallKind.Uvx, uvx.Kind);
        Assert.Equal("uvx", uvx.Command);
        Assert.Equal(["fast-agent-acp==1", "-x"], uvx.Arguments);
        var uvxEnv = Assert.Single(uvx.Environment);
        Assert.Equal("FAST_AGENT_MODEL", uvxEnv.Key);
        Assert.Equal("codexplan", uvxEnv.Value);

        var codex = Assert.IsType<AcpRunnerTarget>(entries["codex-acp"].Distribution.Runner);
        Assert.Equal(["--yes", "@agentclientprotocol/codex-acp@1"], codex.Arguments);
        Assert.Empty(codex.Environment);
    }

    [Fact]
    public void An_entry_without_a_target_for_this_platform_is_kept_as_none()
    {
        var entries = AcpRegistryDocument.Parse(OfficialBinaryMap, "darwin-aarch64").ToDictionary(entry => entry.Id);
        var missing = entries["only-linux"].Distribution;

        Assert.Null(missing.Binary);
        Assert.Null(missing.Runner);
        Assert.Equal(AcpInstallKind.None, missing.Kind);

        var linux = AcpRegistryDocument.Parse(OfficialBinaryMap, "linux-x86_64").Single(entry => entry.Id == "only-linux");
        Assert.Equal("https://x/only-linux", Assert.IsType<AcpBinaryTarget>(linux.Distribution.Binary).Url);
    }

    // the legacy url/downloadUrl shape remains tolerated; a short SHA-256 is parsed but not verified
    [Fact]
    public void The_registry_document_tolerantly_parses_legacy_binary_and_runner_shapes()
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

        var gemini = Assert.IsType<AcpBinaryTarget>(linux["gemini"].Distribution.Binary);
        Assert.Equal(AcpInstallKind.Binary, linux["gemini"].Distribution.Kind);
        Assert.Equal("https://x/g.zip", gemini.Url);
        Assert.Equal("abcdef", gemini.Sha256);
        Assert.False(gemini.IsVerified);
        Assert.Equal(["--acp"], gemini.Arguments);

        var copilot = Assert.IsType<AcpRunnerTarget>(linux["copilot"].Distribution.Runner);
        Assert.Equal(AcpInstallKind.Npx, copilot.Kind);
        Assert.Equal("npx", copilot.Command);
        Assert.Equal(["--yes", "@x/copilot"], copilot.Arguments);

        Assert.Null(linux["claude-acp"].Distribution.Binary);
        Assert.Equal(AcpInstallKind.None, linux["claude-acp"].Distribution.Kind);
        Assert.Equal(AcpInstallKind.Binary, windows["claude-acp"].Distribution.Kind);
        Assert.Equal("claude-agent-acp", Assert.IsType<AcpBinaryTarget>(windows["claude-acp"].Distribution.Binary).Command);
    }

    [Theory]
    [InlineData(true, false, Architecture.X64, "win-x64", "windows-x86_64")]
    [InlineData(true, false, Architecture.Arm64, "win-arm64", "windows-aarch64")]
    [InlineData(false, true, Architecture.X64, "osx-x64", "darwin-x86_64")]
    [InlineData(false, true, Architecture.Arm64, "osx-arm64", "darwin-aarch64")]
    [InlineData(false, false, Architecture.X64, "linux-x64", "linux-x86_64")]
    [InlineData(false, false, Architecture.Arm64, "linux-arm64", "linux-aarch64")]
    [InlineData(false, false, Architecture.X64, "linux-musl-x64", "linux-x86_64-musl")]
    [InlineData(false, false, Architecture.Arm64, "linux-musl-arm64", "linux-aarch64-musl")]
    public void Platform_keys_match_the_official_registry_target_ids(
        bool isWindows,
        bool isMacOS,
        Architecture architecture,
        string runtimeIdentifier,
        string expected)
    {
        Assert.Equal(expected, AcpRegistryDocument.PlatformOf(isWindows, isMacOS, architecture, runtimeIdentifier));
    }

    [Theory]
    [InlineData("1.2.4", "1.2.3", true)]
    [InlineData("1.2.10", "1.2.9", true)]
    [InlineData("2.0.0", "1.9.9", true)]
    [InlineData("1.2.3", "1.2.3", false)]
    [InlineData("v1.2.3", "1.2.3", false)]
    [InlineData("1.2.3", "1.3.0", false)]
    [InlineData("1.2.3-beta.2", "1.2.3-beta.1", true)]
    [InlineData("1.2.3-beta.1", "1.2.3-beta.2", false)]
    [InlineData("2.0.0-beta.1", "2.0.0", false)]
    [InlineData("2.0.0", "2.0.0-beta.1", true)]
    [InlineData("1.2", "1.2.0", false)]
    [InlineData("1.2.0", "1.2", false)]
    [InlineData("build-2", "build-1", true)]
    [InlineData("build-1", "build-2", false)]
    [InlineData("", "1.2.3", false)]
    [InlineData("1.2.3", null, true)]
    [InlineData(null, "1.2.3", false)]
    public void Version_comparison_orders_numeric_cores_prereleases_and_fallback_text_antisymmetrically(
        string? candidate,
        string? installed,
        bool expected)
    {
        Assert.Equal(expected, AcpRegistryDocument.IsNewerVersion(candidate, installed));
    }

    [Fact]
    public void Windows_command_lookup_prefers_executables_over_the_extensionless_npm_shim()
    {
        var root = Path.Combine("tools", "bin");
        string[] extensions = [".exe", ".cmd", ".bat", ".com", string.Empty];
        var cmd = Path.Combine(root, "npx.cmd");
        var shim = Path.Combine(root, "npx");
        var exe = Path.Combine(root, "npx.exe");

        Assert.Equal(cmd, AcpExecutable.LocateOnPath("npx", root, extensions, candidate => candidate == cmd || candidate == shim));
        Assert.Equal(exe, AcpExecutable.LocateOnPath("npx", root, extensions, candidate => candidate == exe || candidate == cmd || candidate == shim));
        Assert.Equal(shim, AcpExecutable.LocateOnPath("npx", root, extensions, candidate => candidate == shim));
    }

    [Fact]
    public async Task Registry_client_keeps_the_cached_copy_when_an_http_200_body_is_not_a_registry()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = TempDirectories.Create("forge-acp-registry-");
        try
        {
            var cache = Path.Combine(root, "registry.json");
            const string valid = """{"agents":[{"id":"gemini","name":"Gemini","version":"1.0","distribution":{"npx":{"package":"@google/gemini-cli"}}}]}""";
            await File.WriteAllTextAsync(cache, valid, ct);
            File.SetLastWriteTimeUtc(cache, DateTime.UtcNow.AddHours(-7));
            using var http = new HttpClient(new StubRegistryHttp("<html>captive portal</html>"));
            var client = new AcpRegistryClient(http, cache);

            var index = await client.ReadAsync(null, ct);

            Assert.True(index.Stale);
            var entry = Assert.Single(index.Entries);
            Assert.Equal("gemini", entry.Id);
            Assert.Equal(valid, await File.ReadAllTextAsync(cache, ct));
        }
        finally
        {
            TempDirectories.Delete(root);
        }
    }

    [Fact]
    public async Task Registry_client_propagates_caller_cancellation_instead_of_returning_an_empty_index()
    {
        var root = TempDirectories.Create("forge-acp-registry-cancel-");
        try
        {
            using var http = new HttpClient(new StubRegistryHttp("""{"agents":[]}"""));
            var client = new AcpRegistryClient(http, Path.Combine(root, "registry.json"));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReadAsync(null, cancelled.Token));
            Assert.False(File.Exists(Path.Combine(root, "registry.json")));
        }
        finally
        {
            TempDirectories.Delete(root);
        }
    }

    [Fact]
    public void Occupancy_tracks_each_owner_per_session_until_the_last_owner_releases()
    {
        var providerId = "acp-occ-" + Guid.NewGuid().ToString("N");
        var owner1 = new object();
        var owner2 = new object();
        var otherOwner = new object();

        try
        {
            Assert.True(AcpOccupancy.TryClaim(providerId, "s1", owner1));
            Assert.True(AcpOccupancy.TryClaim(providerId, "s1", owner2));
            Assert.Equal("s1", AcpOccupancy.HolderOf(providerId));
            Assert.False(AcpOccupancy.TryClaim(providerId, "s2", otherOwner));

            AcpOccupancy.Release(providerId, owner1);

            Assert.Equal("s1", AcpOccupancy.HolderOf(providerId));
            Assert.False(AcpOccupancy.TryClaim(providerId, "s2", otherOwner));

            AcpOccupancy.Release(providerId, owner2);

            Assert.Null(AcpOccupancy.HolderOf(providerId));
            Assert.True(AcpOccupancy.TryClaim(providerId, "s2", otherOwner));
            Assert.Equal("s2", AcpOccupancy.HolderOf(providerId));
        }
        finally
        {
            AcpOccupancy.Release(providerId, owner1);
            AcpOccupancy.Release(providerId, owner2);
            AcpOccupancy.Release(providerId, otherOwner);
        }
    }

    [Fact]
    public async Task Already_settled_tool_call_resolves_immediately_with_zero_elapsed()
    {
        var mapper = new AcpSegmentMapper();
        var segments = new List<AcpSegment>();
        mapper.SegmentReady = segments.Add;

        mapper.OnUpdate(Params("""{"sessionId":"s","update":{"sessionUpdate":"tool_call","toolCallId":"c1","title":"read","kind":"read","status":"completed","content":[{"type":"content","content":{"type":"text","text":"file contents"}}]}}"""));

        var segment = Assert.Single(segments);
        var settledCall = Assert.IsType<ToolCallBlock>(Assert.Single(segment.Content));
        Assert.Equal("read", settledCall.ToolKind);

        var task = mapper.WhenResultAsync("c1", CancellationToken.None);
        Assert.True(task.IsCompletedSuccessfully);
        var result = await task;
        Assert.False(result.IsError);
        Assert.Equal(TimeSpan.Zero, result.Elapsed);
        Assert.Equal("file contents", result.Text);
    }

    [Fact]
    public void Batch_command_line_escapes_special_characters_and_spaces()
    {
        const string script = @"C:\Program Files\nodejs\npx.cmd";
        string[] arguments = ["plain", "two words", "a&b", "a^b", "100%PATH%", "say \"hi\""];

        var commandLine = AcpProcess.BuildBatchCommandLine(script, arguments);

        Assert.Equal(
            "/e:ON /v:OFF /d /s /c \"\"C:\\Program Files\\nodejs\\npx.cmd\" plain \"two words\" \"a&b\" \"a^b\" \"100%%cd:~,%PATH%%cd:~,%\" \"say \"\"hi\"\"\"\"",
            commandLine);
    }

    [Theory]
    [InlineData(@"C:\bad""dir\npx.cmd", "plain")]
    [InlineData(@"C:\bad^dir\npx.cmd", "plain")]
    [InlineData(@"C:\bad%dir\npx.cmd", "plain")]
    [InlineData(@"C:\trailing\", "plain")]
    [InlineData(@"C:\Tools\npx.cmd", "line1\nline2")]
    [InlineData(@"C:\Tools\npx.cmd", "line1\rline2")]
    public void Batch_command_line_rejects_unsafe_script_paths_and_line_break_arguments(string script, string argument)
    {
        Assert.Throws<InvalidOperationException>(() => AcpProcess.BuildBatchCommandLine(script, [argument]));
    }

    [Theory]
    [InlineData(@"Read D:\FORGE\forge\src\Forge.Acp\AcpChannel.cs", "Read AcpChannel.cs")]
    [InlineData("Edit /workspace/src/app.ts", "Edit app.ts")]
    [InlineData("bash", "bash")]
    [InlineData("Run unit tests", "Run unit tests")]
    public void Turn_duration_bar_compacts_path_titles_and_keeps_short_or_multi_word_labels(string title, string expected)
    {
        Assert.Equal(expected, TurnDurationBar.CompactSegmentLabel(title));
    }

    [Fact]
    public void Tool_kind_round_trips_through_message_and_step_json_and_defaults_when_absent()
    {
        var mapper = new AcpSegmentMapper();
        var segments = new List<AcpSegment>();
        mapper.SegmentReady = segments.Add;
        mapper.OnUpdate(Params("""{"sessionId":"s","update":{"sessionUpdate":"tool_call","toolCallId":"c1","title":"Edit app.ts","kind":"edit","status":"pending","rawInput":{"path":"app.ts"}}}"""));
        var mapped = Assert.IsType<ToolCallBlock>(Assert.Single(Assert.Single(segments).Content));
        Assert.Equal("Edit app.ts", mapped.Name);
        Assert.Equal("edit", mapped.ToolKind);

        var messageJson = MessageJson.Serialize(new ChatMessage(MessageRole.Assistant, [mapped]));
        Assert.Contains("\"kind\":\"edit\"", messageJson, StringComparison.Ordinal);
        var restored = Assert.IsType<ToolCallBlock>(Assert.Single(MessageJson.Deserialize(messageJson).Content));
        Assert.Equal("edit", restored.ToolKind);

        var emptyKindJson = MessageJson.Serialize(new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c2", "read", "{}") { ToolKind = "" }]));
        Assert.DoesNotContain("\"kind\"", emptyKindJson, StringComparison.Ordinal);
        Assert.Null(Assert.IsType<ToolCallBlock>(Assert.Single(MessageJson.Deserialize(emptyKindJson).Content)).ToolKind);

        var legacyMessage = MessageJson.Deserialize("""{"role":"assistant","content":[{"type":"tool_call","id":"c0","name":"read","arguments":"{}"}]}""");
        Assert.Null(Assert.IsType<ToolCallBlock>(Assert.Single(legacyMessage.Content)).ToolKind);

        var stepJson = TurnStepsJson.Encode([new TurnStepRecord(TurnStepKind.Tool, "Edit app.ts", "c1", 10, 50, TurnStepStatus.Ok, Stage: 1, ToolKind: "edit")]);
        Assert.Contains("\"tk\":\"edit\"", stepJson, StringComparison.Ordinal);
        var decoded = Assert.Single(TurnStepsJson.Decode(stepJson));
        Assert.Equal("edit", decoded.ToolKind);

        var legacyStep = Assert.Single(TurnStepsJson.Decode("""[{"k":"t","n":"read","c":"c0","s":0,"e":20,"r":"ok"}]"""));
        Assert.Equal(string.Empty, legacyStep.ToolKind);
    }

    private sealed class StubRegistryHttp(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }
}
