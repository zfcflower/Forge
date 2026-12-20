using System.Text.Json;
using Xunit;
using Forge.Abstractions;
using Forge.Acp;
using Forge.Acp.Protocol;
using Forge.App.Providers;

namespace Forge.App.Tests;

/// <summary>
/// ACP authentication: method parsing, initialize/authenticate wire behavior, probe classification, encrypted env_var
/// secrets, and terminal sign-in command construction.
/// </summary>
public sealed class AcpAuthTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-acp-auth-");

    public void Dispose() => TempDirectories.Delete(root);

    private static IReadOnlyList<AcpAuthMethod> Parse(string json) =>
        AcpAuth.ParseMethods(JsonElement.Parse(json));

    [Fact]
    public void Agent_and_terminal_methods_parse_with_explicit_forms_and_legacy_meta()
    {
        var methods = Parse(
            """
            {"authMethods":[
              {"id":"default-agent","name":"Default Agent","description":"agent method"},
              {"id":"explicit-agent","type":"agent","name":"Explicit Agent"},
              {"id":"terminal-method","type":"terminal","name":"Terminal Login","description":"run login","args":["--login","--web"],"env":{"TERM_AUTH":"1","TZ":"UTC"}},
              {"id":"legacy-terminal","type":"agent","description":"vendor","_meta":{"terminal-auth":{"label":"Legacy Login","command":"agent-cli","args":["auth","login"]}}},
              {"id":"named-legacy","name":"Named Legacy","_meta":{"terminal-auth":{"label":"Ignored Label","command":"/opt/agent","args":["login"]}}}
            ]}
            """).ToDictionary(method => method.Id);

        Assert.Equal(5, methods.Count);
        var defaultAgent = methods["default-agent"];
        Assert.Equal(("Default Agent", "agent method", AcpAuthMethodKind.Agent), (defaultAgent.Name, defaultAgent.Description, defaultAgent.Kind));
        Assert.Empty(defaultAgent.Variables);
        Assert.Null(defaultAgent.Link);
        Assert.Null(defaultAgent.Command);
        Assert.Empty(defaultAgent.Arguments);
        Assert.Empty(defaultAgent.Environment);

        Assert.Equal(AcpAuthMethodKind.Agent, methods["explicit-agent"].Kind);

        var terminal = methods["terminal-method"];
        Assert.Equal(("Terminal Login", "run login", AcpAuthMethodKind.Terminal), (terminal.Name, terminal.Description, terminal.Kind));
        Assert.Null(terminal.Command);
        Assert.Equal(["--login", "--web"], terminal.Arguments);
        Assert.Equal("1", terminal.Environment["TERM_AUTH"]);
        Assert.Equal("UTC", terminal.Environment["TZ"]);

        var legacy = methods["legacy-terminal"];
        Assert.Equal(("Legacy Login", "vendor", AcpAuthMethodKind.Terminal), (legacy.Name, legacy.Description, legacy.Kind));
        Assert.Equal("agent-cli", legacy.Command);
        Assert.Equal(["auth", "login"], legacy.Arguments);
        Assert.Equal(("Named Legacy", "/opt/agent"), (methods["named-legacy"].Name, methods["named-legacy"].Command));
    }

    [Fact]
    public void Environment_methods_parse_variables_links_and_legacy_var_name_and_invalid_entries_are_skipped()
    {
        var methods = Parse(
            """
            {"authMethods":[
              {"id":"env-keys","type":"env_var","name":"API Keys","description":"keys","link":"https://example.com/keys",
               "vars":[{"label":"no name"},{"name":"GEMINI_API_KEY","label":"API Key","secret":true},{"name":"GEMINI_REGION","optional":true}]},
              {"id":"env-legacy","type":"env_var","name":"Legacy Key","varName":"LEGACY_KEY","link":"http://example.com/insecure"},
              {"id":"unknown-type","type":"browser","name":"Browser"},
              {"type":"agent","name":"No id"},
              {"id":"empty-env","type":"env_var","name":"No Vars","vars":[{"label":"still no name"}]},
              {"id":"valid-agent","name":"Valid Agent"}
            ]}
            """).ToDictionary(method => method.Id);

        Assert.Equal(["env-keys", "env-legacy", "valid-agent"], methods.Keys.ToArray());

        var keys = methods["env-keys"];
        Assert.Equal(AcpAuthMethodKind.Environment, keys.Kind);
        Assert.Equal("https://example.com/keys", keys.Link);
        Assert.Equal(2, keys.Variables.Count);
        var apiKey = keys.Variables[0];
        Assert.Equal(("GEMINI_API_KEY", "API Key", true, false), (apiKey.Name, apiKey.Label, apiKey.Secret, apiKey.Optional));
        var region = keys.Variables[1];
        Assert.Equal(("GEMINI_REGION", (string?)null, true, true), (region.Name, region.Label, region.Secret, region.Optional));

        var legacy = Assert.Single(methods["env-legacy"].Variables);
        Assert.Equal(("LEGACY_KEY", (string?)null, true, false), (legacy.Name, legacy.Label, legacy.Secret, legacy.Optional));
        Assert.Null(methods["env-legacy"].Link);
        Assert.Equal(AcpAuthMethodKind.Agent, methods["valid-agent"].Kind);
    }

    [Fact]
    public async Task Initialize_advertises_terminal_auth_and_authenticate_sends_the_method_id()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new FakeAcpAgent
        {
            AuthMethods = [new Dictionary<string, object?> { ["id"] = "sso", ["name"] = "SSO", ["type"] = "agent" }],
            AuthenticateResult = new Dictionary<string, object?> { ["success"] = true },
        };
        await using var channel = Channel(agent, "auth-wire", "auth-wire-provider");

        var result = await channel.AuthenticateAsync("sso", ct);

        var received = agent.Received;
        var initialize = Assert.Single(received, static entry => entry.Method == "initialize");
        var capabilities = initialize.Params.GetProperty("clientCapabilities");
        Assert.True(capabilities.GetProperty("loadSession").GetBoolean());
        Assert.True(capabilities.GetProperty("auth").GetProperty("terminal").GetBoolean());
        Assert.False(capabilities.TryGetProperty("terminal", out _));
        var authenticate = Assert.Single(received, static entry => entry.Method == "authenticate");
        var parameter = Assert.Single(authenticate.Params.EnumerateObject());
        Assert.Equal(("methodId", "sso"), (parameter.Name, parameter.Value.GetString()));
        Assert.DoesNotContain(received, static entry => entry.Method == "session/new");
        Assert.True(result.GetProperty("success").GetBoolean());
        var method = Assert.Single(channel.AuthMethods);
        Assert.Equal(("sso", "SSO", AcpAuthMethodKind.Agent), (method.Id, method.Name, method.Kind));
    }

    [Fact]
    public async Task A_session_new_auth_required_error_maps_to_the_public_exception_and_keeps_methods()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new FakeAcpAgent
        {
            AuthMethods = [new Dictionary<string, object?> { ["id"] = "codex-login", ["name"] = "Codex Login" }],
            FailNextNewSession = true,
            NewSessionFailureCode = -32000,
            NewSessionFailureMessage = "Authentication required",
        };
        await using var channel = Channel(agent, "auth-required", "auth-required-provider");

        var failure = await Assert.ThrowsAsync<AcpAuthenticationRequiredException>(() => channel.ProbeAsync(ct));

        Assert.Equal("Authentication required", failure.Message);
        Assert.Equal("codex-login", Assert.Single(channel.AuthMethods).Id);
    }

    [Fact]
    public async Task A_probe_blocked_by_auth_required_reports_login_required_and_keeps_methods()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new FakeAcpAgent
        {
            AuthMethods = [new Dictionary<string, object?> { ["id"] = "terminal-login", ["name"] = "Terminal Login", ["type"] = "terminal", ["args"] = new[] { "--login" } }],
            FailNextNewSession = true,
            NewSessionFailureCode = -32000,
            NewSessionFailureMessage = "Sign-in is needed",
        };

        var result = await ProbeAsync(agent, "probe-auth-required", "codex-acp", ct);

        Assert.False(result.Ok);
        Assert.True(result.LoginRequired);
        Assert.Equal("Sign-in is needed", result.Error);
        Assert.Empty(result.Models);
        var method = Assert.Single(result.AuthMethods);
        Assert.Equal(("terminal-login", AcpAuthMethodKind.Terminal), (method.Id, method.Kind));
    }

    [Fact]
    public async Task A_probe_with_a_signed_out_message_reports_login_required_for_any_agent()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new FakeAcpAgent
        {
            AuthMethods = [new Dictionary<string, object?> { ["id"] = "web-login", ["name"] = "Web Login" }],
            FailNextNewSession = true,
            NewSessionFailureCode = -32603,
            NewSessionFailureMessage = "Please sign in to your account",
        };

        var result = await ProbeAsync(agent, "probe-signed-out", "gemini", ct);

        Assert.False(result.Ok);
        Assert.True(result.LoginRequired);
        Assert.Equal("Please sign in to your account", result.Error);
        Assert.Equal("web-login", Assert.Single(result.AuthMethods).Id);
    }

    [Fact]
    public async Task A_successful_probe_reports_models_and_auth_methods()
    {
        var ct = TestContext.Current.CancellationToken;
        const string providerId = "probe-success-auth";
        await using var agent = new FakeAcpAgent
        {
            AuthMethods = [new Dictionary<string, object?> { ["id"] = "sso", ["name"] = "SSO", ["description"] = "single sign-on" }],
        };
        try
        {
            var result = await ProbeAsync(agent, providerId, "gemini", ct);

            Assert.True(result.Ok);
            Assert.Null(result.Error);
            Assert.False(result.LoginRequired);
            Assert.Equal(
                ["gemini-4-neon", "gemini-4-carbon", "gemini-4-hydrogen", "gemini-pro-orchestrator-neon", "claude-opus-5-5"],
                result.Models);
            var method = Assert.Single(result.AuthMethods);
            Assert.Equal(("sso", "SSO", "single sign-on", AcpAuthMethodKind.Agent), (method.Id, method.Name, method.Description, method.Kind));
        }
        finally
        {
            AcpModelSurface.Shared.Forget(providerId);
        }
    }

    [Fact]
    public async Task Env_var_sign_in_values_are_stored_encrypted_and_resolved_from_references()
    {
        var ct = TestContext.Current.CancellationToken;
        using var http = new HttpClient();
        var (services, settingsPath, definition) = await SavedGeminiProviderAsync(http, "secret-data", "secret-settings.json", ct);

        await services.SaveAcpEnvironmentValuesAsync(
            definition.Id,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["GEMINI_API_KEY"] = "sk-secret-value" },
            ct);

        var settings = await File.ReadAllTextAsync(settingsPath, ct);
        Assert.Equal("gemini", definition.Id);
        Assert.DoesNotContain("sk-secret-value", settings, StringComparison.Ordinal);
        const string placeholder = "${secret:acp-env:gemini:GEMINI_API_KEY}";
        Assert.Contains(placeholder, settings, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-secret-value", await File.ReadAllTextAsync(services.Secrets.StoragePath, ct), StringComparison.Ordinal);
        var provider = services.Catalog.Find(definition.Id);
        Assert.NotNull(provider);
        Assert.Equal(placeholder, provider!.Definition.Acp!.Environment["GEMINI_API_KEY"]);
        var reference = AcpEnvironment.Reference(definition.Id, "GEMINI_API_KEY");
        Assert.Equal("sk-secret-value", services.Secrets.Get(reference));
        var resolved = AcpEnvironment.Resolve(provider.Definition.Acp.Environment, definition.Id, services.Secrets.Get);
        Assert.Equal("sk-secret-value", resolved["GEMINI_API_KEY"]);
    }

    [Fact]
    public void Secret_references_are_scoped_to_the_owning_provider()
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["OWN"] = AcpEnvironment.Placeholder("gemini", "GEMINI_API_KEY"),
            ["FOREIGN_PROVIDER"] = AcpEnvironment.Placeholder("other", "GEMINI_API_KEY"),
            ["PLATFORM_SECRET"] = "${secret:provider:anthropic}",
            ["MALFORMED"] = "${secret:acp-env:gemini:broken",
            ["PLAIN"] = "value",
            ["REMOVED"] = null,
        };
        var requested = new List<string>();
        var resolved = AcpEnvironment.Resolve(environment, "gemini", reference =>
        {
            requested.Add(reference);
            return reference == "acp-env:gemini:GEMINI_API_KEY" ? "own-secret" : "wrong-secret";
        });

        Assert.Equal("own-secret", resolved["OWN"]);
        Assert.Null(resolved["FOREIGN_PROVIDER"]);
        Assert.Null(resolved["PLATFORM_SECRET"]);
        Assert.Null(resolved["MALFORMED"]);
        Assert.Equal("value", resolved["PLAIN"]);
        Assert.Null(resolved["REMOVED"]);
        Assert.Equal(["acp-env:gemini:GEMINI_API_KEY"], requested);
    }

    [Fact]
    public void Missing_secret_references_resolve_to_null_and_never_leak_placeholders()
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["MISSING"] = AcpEnvironment.Placeholder("acp", "MISSING"),
            ["MALFORMED"] = "${secret:acp-env:broken",
            ["PLAIN"] = "value",
            ["REMOVED"] = null,
        };

        var resolved = AcpEnvironment.Resolve(environment, "acp", static reference => reference == "acp-env:acp:MISSING" ? null : "unexpected");

        Assert.Null(resolved["MISSING"]);
        Assert.Null(resolved["MALFORMED"]);
        Assert.Equal("value", resolved["PLAIN"]);
        Assert.Null(resolved["REMOVED"]);
    }

    [Fact]
    public async Task Saving_environment_values_rejects_invalid_names_and_empty_or_multiline_values()
    {
        var ct = TestContext.Current.CancellationToken;
        using var http = new HttpClient();
        var (services, settingsPath, definition) = await SavedGeminiProviderAsync(http, "invalid-data", "invalid-settings.json", ct);

        await Assert.ThrowsAsync<ArgumentException>(
            () => services.SaveAcpEnvironmentValuesAsync(definition.Id, new Dictionary<string, string> { ["BAD-NAME"] = "v" }, ct));
        await Assert.ThrowsAsync<ArgumentException>(
            () => services.SaveAcpEnvironmentValuesAsync(definition.Id, new Dictionary<string, string> { ["GOOD"] = string.Empty }, ct));
        await Assert.ThrowsAsync<ArgumentException>(
            () => services.SaveAcpEnvironmentValuesAsync(definition.Id, new Dictionary<string, string> { ["GOOD"] = "line1\nline2" }, ct));

        Assert.DoesNotContain("${secret:", await File.ReadAllTextAsync(settingsPath, ct), StringComparison.Ordinal);
        Assert.Null(services.Secrets.Get(AcpEnvironment.Reference(definition.Id, "GOOD")));
    }

    [Fact]
    public void Terminal_sign_in_command_keeps_the_runner_package_and_applies_isolation_and_overrides()
    {
        using var http = new HttpClient();
        var dataRoot = Path.Combine(root, "terminal-data");
        Directory.CreateDirectory(dataRoot);
        var services = new ProviderServices(Path.Combine(root, "terminal-settings.json"), dataRoot, http);
        var definition = AcpDefinitions.New([], "Gemini", "gemini") with
        {
            Acp = new AcpProviderConfig(
                "npx",
                ["--yes", "@google/gemini-cli@1", "--acp"],
                new Dictionary<string, string?>
                {
                    ["PLAIN"] = "1",
                    ["SECRET"] = AcpEnvironment.Placeholder("gemini", "SECRET"),
                    ["MISSING"] = AcpEnvironment.Placeholder("gemini", "MISSING"),
                },
                "/data/gemini",
                "gemini",
                "1.0"),
        };
        var provider = services.CreateTransient(definition);
        services.Secrets.Set(AcpEnvironment.Reference("gemini", "SECRET"), "s3cr3t");
        var method = new AcpAuthMethod(
            "login",
            "Login",
            "d",
            AcpAuthMethodKind.Terminal,
            [],
            null,
            null,
            ["auth", "login"],
            new Dictionary<string, string> { ["PLAIN"] = "method", ["METHOD_ONLY"] = "yes" });

        var command = services.AcpTerminalSignInCommand(provider, method);

        Assert.Equal(["npx", "--yes", "@google/gemini-cli@1", "auth", "login"], command.Program);
        Assert.Equal("method", command.Environment["PLAIN"]);
        Assert.Equal("s3cr3t", command.Environment["SECRET"]);
        Assert.Equal("/data/gemini", command.Environment["GEMINI_CLI_HOME"]);
        Assert.Equal("yes", command.Environment["METHOD_ONLY"]);
        Assert.False(command.Environment.ContainsKey("MISSING"));
        Assert.Equal("/data/gemini", command.DisplayEnvironment["GEMINI_CLI_HOME"]);
        Assert.Equal("method", command.DisplayEnvironment["PLAIN"]);
        Assert.Equal("yes", command.DisplayEnvironment["METHOD_ONLY"]);
        Assert.False(command.DisplayEnvironment.ContainsKey("SECRET"));
        Assert.False(command.DisplayEnvironment.ContainsKey("MISSING"));
    }

    [Fact]
    public void Terminal_sign_in_command_handles_uvx_direct_commands_and_explicit_meta_commands()
    {
        using var http = new HttpClient();
        var dataRoot = Path.Combine(root, "terminal-data-2");
        Directory.CreateDirectory(dataRoot);
        var services = new ProviderServices(Path.Combine(root, "terminal-settings-2.json"), dataRoot, http);
        var uvxProvider = services.CreateTransient(
            AcpDefinitions.New([], "Gemini UVX", "gemini-uvx") with
            {
                Acp = new AcpProviderConfig("uvx", ["fast-agent-acp==1", "-x"], new Dictionary<string, string?>(), "/data/uvx", "gemini", "1.0"),
            });
        var directProvider = services.CreateTransient(
            AcpDefinitions.New([], "Claude", "claude") with
            {
                Acp = new AcpProviderConfig("/opt/claude-agent-acp", ["--acp"], new Dictionary<string, string?>(), "/data/claude", "claude-acp", "1.0"),
            });

        var uvx = services.AcpTerminalSignInCommand(uvxProvider, TerminalMethod(null, ["login"]));
        var direct = services.AcpTerminalSignInCommand(directProvider, TerminalMethod(null, ["setup-token"], ("CLAUDE_AUTH", "x")));
        var explicitCommand = services.AcpTerminalSignInCommand(directProvider, TerminalMethod("/usr/bin/agent-auth", ["--browser"]));

        Assert.Equal(["uvx", "fast-agent-acp==1", "login"], uvx.Program);
        Assert.Equal("/data/uvx", uvx.Environment["GEMINI_CLI_HOME"]);
        Assert.Equal(["/opt/claude-agent-acp", "setup-token"], direct.Program);
        Assert.Equal("/data/claude", direct.Environment["CLAUDE_CONFIG_DIR"]);
        Assert.Equal("x", direct.Environment["CLAUDE_AUTH"]);
        Assert.Equal(["/usr/bin/agent-auth", "--browser"], explicitCommand.Program);
        Assert.Equal("/data/claude", explicitCommand.Environment["CLAUDE_CONFIG_DIR"]);
    }

    private static AcpAuthMethod TerminalMethod(
        string? command,
        IReadOnlyList<string> arguments,
        params (string Name, string Value)[] environment)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in environment)
        {
            values[name] = value;
        }

        return new AcpAuthMethod("login", "Login", "d", AcpAuthMethodKind.Terminal, [], null, command, arguments, values);
    }

    private async Task<(ProviderServices Services, string SettingsPath, ProviderDefinition Definition)> SavedGeminiProviderAsync(
        HttpClient http,
        string dataName,
        string settingsName,
        CancellationToken ct)
    {
        var dataRoot = Path.Combine(root, dataName);
        Directory.CreateDirectory(dataRoot);
        var settingsPath = Path.Combine(root, settingsName);
        var services = new ProviderServices(settingsPath, dataRoot, http);
        var definition = AcpDefinitions.New([], "Gemini", "gemini") with
        {
            Acp = new AcpProviderConfig("npx", ["--yes", "@google/gemini-cli@1", "--acp"], new Dictionary<string, string?>(), null, "gemini", "1.0"),
        };
        await services.SaveAsync([definition], null, services.Catalog.DefaultContextWindow, cancellationToken: ct);
        return (services, settingsPath, definition);
    }

    private AcpChannel Channel(FakeAcpAgent agent, string sessionId, string providerId) =>
        new(
            new AcpSessionOptions
            {
                Command = "fake-agent",
                ClientVersion = "test",
                SessionId = sessionId,
                ProviderId = providerId,
                WorkingDirectory = root,
            },
            store: null,
            transcriptSummary: null,
            connect: (onMessage, ct) => AcpClient.ConnectAsync(agent.ClientInput, agent.ClientOutput, "test", onMessage, ct));

    private Task<AcpProbeResult> ProbeAsync(FakeAcpAgent agent, string providerId, string agentId, CancellationToken ct) =>
        AcpProbe.RunAsync(
            providerId,
            new AcpProviderConfig("fake-agent", [], new Dictionary<string, string?>(), null, agentId, "1.0"),
            root,
            "test",
            options => new AcpChannel(
                options,
                null,
                null,
                (onMessage, token) => AcpClient.ConnectAsync(agent.ClientInput, agent.ClientOutput, "test", onMessage, token)),
            ct);
}
