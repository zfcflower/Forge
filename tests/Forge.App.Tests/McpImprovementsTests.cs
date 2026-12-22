using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.Mcp;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Regression tests for MCP OAuth (RFC 8414 discovery, RFC 8707 resource indicators, challenge scope), streamable HTTP
/// forced token refresh and POST SSE resumability, server manager lifecycle/instructions/resources, Windows PATHEXT
/// executable resolution, config variable expansion, preset option trimming, and CJK/short-token MCP tool exposure.
/// </summary>
public sealed class McpImprovementsTests
{
    private static readonly string[] WindowsExtensions = [".exe", ".cmd", ".bat", ".com", string.Empty];

    [Fact]
    public void Rfc8414_metadata_urls_cover_root_path_and_explicit_well_known_issuers()
    {
        Assert.Equal(
            [
                "https://auth.example.com/.well-known/oauth-authorization-server",
                "https://auth.example.com/.well-known/openid-configuration",
            ],
            McpOAuth.AuthorizationServerMetadataUrls("https://auth.example.com"));

        Assert.Equal(
            [
                "https://auth.example.com/.well-known/oauth-authorization-server",
                "https://auth.example.com/.well-known/openid-configuration",
            ],
            McpOAuth.AuthorizationServerMetadataUrls("https://auth.example.com/"));

        Assert.Equal(
            [
                "https://auth.example.com/.well-known/oauth-authorization-server/tenant/v1",
                "https://auth.example.com/.well-known/openid-configuration/tenant/v1",
                "https://auth.example.com/tenant/v1/.well-known/openid-configuration",
            ],
            McpOAuth.AuthorizationServerMetadataUrls("https://auth.example.com/tenant/v1/"));

        Assert.Equal(
            ["https://auth.example.com/.well-known/custom-oauth-server"],
            McpOAuth.AuthorizationServerMetadataUrls("https://auth.example.com/.well-known/custom-oauth-server"));
    }

    [Fact]
    public async Task DiscoverAsync_falls_back_from_rfc8414_to_oidc_metadata_for_a_path_issuer()
    {
        var requestedUrls = new List<string>();
        using var handler = new DelegateHttpHandler((request, _) =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            requestedUrls.Add(url);
            return url switch
            {
                "https://mcp.example.com/.well-known/oauth-protected-resource" => Task.FromResult(JsonResponse(
                    HttpStatusCode.OK,
                    """{"resource":"https://mcp.example.com/api","authorization_servers":["https://auth.example.com/realms/dev"]}""")),
                "https://auth.example.com/realms/dev/.well-known/openid-configuration" => Task.FromResult(JsonResponse(
                    HttpStatusCode.OK,
                    """
                    {
                      "authorization_endpoint": "https://auth.example.com/realms/dev/authorize",
                      "token_endpoint": "https://auth.example.com/realms/dev/token",
                      "registration_endpoint": "https://auth.example.com/realms/dev/register",
                      "scopes_supported": ["openid", "mcp:tools"]
                    }
                    """)),
                _ => Task.FromResult(JsonResponse(HttpStatusCode.NotFound, """{"error":"not_found"}""")),
            };
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        var oauth = new McpOAuth(http);

        var discovery = await oauth.DiscoverAsync(
            new McpOAuthChallenge("https://mcp.example.com/.well-known/oauth-protected-resource", Resource: null),
            TestContext.Current.CancellationToken);

        Assert.Equal(
            [
                "https://mcp.example.com/.well-known/oauth-protected-resource",
                "https://auth.example.com/.well-known/oauth-authorization-server/realms/dev",
                "https://auth.example.com/.well-known/openid-configuration/realms/dev",
                "https://auth.example.com/realms/dev/.well-known/openid-configuration",
            ],
            requestedUrls);
        Assert.Equal("https://auth.example.com/realms/dev/authorize", discovery.AuthorizationEndpoint);
        Assert.Equal("https://auth.example.com/realms/dev/token", discovery.TokenEndpoint);
        Assert.Equal("https://auth.example.com/realms/dev/register", discovery.RegistrationEndpoint);
        Assert.Equal("https://mcp.example.com/api", discovery.Resource);
        Assert.Equal(["openid", "mcp:tools"], discovery.ScopesSupported);
    }

    [Fact]
    public void ParseChallengeParameter_and_AuthorizeUri_preserve_scope_and_resource()
    {
        var parsed = McpOAuth.ParseChallengeParameter(
            """resource_metadata="https://mcp.example.com/.well-known/oauth-protected-resource", resource="https://mcp.example.com/v1", scope="mcp:tools mcp:resources" """);

        Assert.Equal(
            new McpOAuthChallenge(
                "https://mcp.example.com/.well-known/oauth-protected-resource",
                "https://mcp.example.com/v1",
                "mcp:tools mcp:resources"),
            parsed);

        var withScope = McpOAuth.AuthorizeUri(
            "https://auth.example.com/authorize",
            "client-42",
            "http://127.0.0.1:54321/callback",
            "pkce-challenge",
            "state-99",
            "https://mcp.example.com/v1",
            "mcp:tools mcp:resources");

        Assert.Equal(
            "https://auth.example.com/authorize?response_type=code&client_id=client-42&redirect_uri=http%3A%2F%2F127.0.0.1%3A54321%2Fcallback&code_challenge=pkce-challenge&code_challenge_method=S256&state=state-99&resource=https%3A%2F%2Fmcp.example.com%2Fv1&scope=mcp%3Atools%20mcp%3Aresources",
            withScope.AbsoluteUri);

        var withoutScope = McpOAuth.AuthorizeUri(
            "https://auth.example.com/authorize?prompt=consent",
            "client-42",
            "http://127.0.0.1:54321/callback",
            "pkce-challenge",
            "state-99",
            resource: null,
            scope: null);

        Assert.Equal(
            "https://auth.example.com/authorize?prompt=consent&response_type=code&client_id=client-42&redirect_uri=http%3A%2F%2F127.0.0.1%3A54321%2Fcallback&code_challenge=pkce-challenge&code_challenge_method=S256&state=state-99",
            withoutScope.AbsoluteUri);
    }

    [Fact]
    public async Task ExchangeAsync_and_RefreshAsync_send_rfc8707_resource_in_form_body()
    {
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1), new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var forms = new List<Dictionary<string, string>>();
        using var handler = new DelegateHttpHandler(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://auth.example.com/oauth/token", request.RequestUri!.AbsoluteUri);
            var raw = await request.Content!.ReadAsStringAsync(ct);
            forms.Add(ParseFormBody(raw));
            return forms.Count == 1
                ? JsonResponse(
                    HttpStatusCode.OK,
                    """{"access_token":"access-1","refresh_token":"refresh-1","token_type":"Bearer","scope":"mcp:tools","expires_in":1800}""")
                : JsonResponse(
                    HttpStatusCode.OK,
                    """{"access_token":"access-2","refresh_token":"refresh-2","token_type":"Bearer","scope":"mcp:tools","expires_in":3600}""");
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        var oauth = new McpOAuth(http, time: clock);
        var ct = TestContext.Current.CancellationToken;

        var exchanged = await oauth.ExchangeAsync(
            tokenEndpoint: "https://auth.example.com/oauth/token",
            clientId: "client-abc",
            code: "auth-code-1",
            verifier: "verifier-xyz",
            redirectUri: "http://127.0.0.1:51234/callback",
            resource: "https://mcp.example.com/v1",
            ct);

        Assert.Equal("access-1", exchanged.AccessToken);
        Assert.Equal("refresh-1", exchanged.RefreshToken);
        Assert.Equal("https://mcp.example.com/v1", exchanged.Resource);
        Assert.Equal(clock.GetUtcNow().AddSeconds(1800), exchanged.ExpiresAt);

        // Omit challenge.Resource on refresh to verify RefreshAsync falls back to the stored token's Resource indicator.
        var refreshed = await oauth.RefreshAsync(
            exchanged,
            new McpOAuthChallenge("https://mcp.example.com/.well-known/oauth-protected-resource", Resource: null),
            ct);

        Assert.Equal("access-2", refreshed.AccessToken);
        Assert.Equal("refresh-2", refreshed.RefreshToken);
        Assert.Equal("https://mcp.example.com/v1", refreshed.Resource);
        Assert.Equal(clock.GetUtcNow().AddSeconds(3600), refreshed.ExpiresAt);

        Assert.Equal(2, forms.Count);
        Assert.Equal("authorization_code", forms[0]["grant_type"]);
        Assert.Equal("auth-code-1", forms[0]["code"]);
        Assert.Equal("verifier-xyz", forms[0]["code_verifier"]);
        Assert.Equal("client-abc", forms[0]["client_id"]);
        Assert.Equal("https://mcp.example.com/v1", forms[0]["resource"]);

        Assert.Equal("refresh_token", forms[1]["grant_type"]);
        Assert.Equal("refresh-1", forms[1]["refresh_token"]);
        Assert.Equal("client-abc", forms[1]["client_id"]);
        Assert.Equal("https://mcp.example.com/v1", forms[1]["resource"]);
    }

    [Fact]
    public async Task Unexpired_cached_token_rejected_with_401_triggers_force_refresh_instead_of_resending_stale_token()
    {
        const string EndpointUrl = "https://mcp.example.com/mcp";
        const string MetadataUrl = "https://mcp.example.com/.well-known/oauth-protected-resource";
        const string Resource = "https://mcp.example.com";
        const string TokenUrl = "https://auth.example.com/oauth/token";

        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1), new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var serverConfig = new McpServerConfig { Name = "remote", Url = EndpointUrl };
        var tokenStore = new InMemoryTokenStore();
        var tokenKey = McpServerManager.OAuthKey(serverConfig, Resource);
        await tokenStore.SaveAsync(
            tokenKey,
            new McpTokenSet(
                AccessToken: "stale-token",
                RefreshToken: "refresh-1",
                ExpiresAt: clock.GetUtcNow().AddHours(1),
                TokenType: "Bearer",
                Scope: "mcp:tools",
                Resource: Resource,
                ClientId: "client-1",
                TokenEndpoint: TokenUrl),
            ct);

        var staleTokenRevoked = false;
        var refreshCalls = 0;
        Dictionary<string, string>? refreshForm = null;
        var toolCallAuthHeaders = new List<string?>();

        using var handler = new DelegateHttpHandler(async (request, requestCt) =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (string.Equals(url, TokenUrl, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref refreshCalls);
                Volatile.Write(ref refreshForm, ParseFormBody(await request.Content!.ReadAsStringAsync(requestCt)));
                return JsonResponse(
                    HttpStatusCode.OK,
                    """{"access_token":"fresh-token","refresh_token":"refresh-2","token_type":"Bearer","expires_in":3600}""");
            }

            if (request.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            }

            if (request.Method == HttpMethod.Delete)
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            var auth = request.Headers.Authorization?.ToString();
            var body = await request.Content!.ReadAsStringAsync(requestCt);
            using var doc = JsonDocument.Parse(body);
            var method = doc.RootElement.TryGetProperty("method", out var m) ? m.GetString() : null;
            if (string.Equals(method, "tools/call", StringComparison.Ordinal))
            {
                lock (toolCallAuthHeaders)
                {
                    toolCallAuthHeaders.Add(auth);
                }
            }

            var validBearer = Volatile.Read(ref staleTokenRevoked) ? "Bearer fresh-token" : "Bearer stale-token";
            if (!string.Equals(auth, validBearer, StringComparison.Ordinal))
            {
                return UnauthorizedChallengeResponse(MetadataUrl, Resource);
            }

            if (!doc.RootElement.TryGetProperty("id", out var id))
            {
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            var idRaw = id.GetRawText();
            return method switch
            {
                "initialize" => JsonResponse(
                    HttpStatusCode.OK,
                    $$$$"""{"jsonrpc":"2.0","id":{{{{idRaw}}}},"result":{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"remote","version":"1"}}}"""),
                "tools/list" => JsonResponse(
                    HttpStatusCode.OK,
                    $$$"""{"jsonrpc":"2.0","id":{{{idRaw}}},"result":{"tools":[{"name":"ping","description":"Ping remote","inputSchema":{"type":"object"}}]}}"""),
                "tools/call" => JsonResponse(
                    HttpStatusCode.OK,
                    $$$"""{"jsonrpc":"2.0","id":{{{idRaw}}},"result":{"content":[{"type":"text","text":"pong-with-fresh-token"}]}}"""),
                _ => JsonResponse(HttpStatusCode.OK, $$$"""{"jsonrpc":"2.0","id":{{{idRaw}}},"result":{}}"""),
            };
        });

        using var http = new HttpClient(handler, disposeHandler: false);
        await using var manager = new McpServerManager(
            new McpConfig([serverConfig], []),
            new McpServerManagerOptions
            {
                HttpClient = http,
                TokenStore = tokenStore,
                TimeProvider = clock,
            });

        var readyState = await manager.StartAsync("remote", ct);
        Assert.Equal(McpServerStatus.Ready, readyState.Status);

        // Revoke the unexpired token server-side without advancing the clock: ExpiresAt is still +1h, so only forceRefresh refreshes.
        Volatile.Write(ref staleTokenRevoked, true);
        var ping = Assert.Single(manager.Tools);
        var result = await ping.InvokeAsync(
            new ToolCall("call-1", ping.ExposedName, "{}"),
            new ToolContext("session-1", Environment.CurrentDirectory),
            ct);

        Assert.False(result.IsError, result.Content);
        Assert.Equal("pong-with-fresh-token", result.Content);
        Assert.Equal(1, Volatile.Read(ref refreshCalls));
        string?[] recordedHeaders;
        lock (toolCallAuthHeaders)
        {
            recordedHeaders = [.. toolCallAuthHeaders];
        }

        Assert.Equal(["Bearer stale-token", "Bearer fresh-token"], recordedHeaders);
        var capturedForm = Volatile.Read(ref refreshForm);
        Assert.NotNull(capturedForm);
        Assert.Equal("refresh-1", capturedForm["refresh_token"]);
        Assert.Equal(Resource, capturedForm["resource"]);

        var stored = await tokenStore.LoadAsync(tokenKey, ct);
        Assert.NotNull(stored);
        Assert.Equal("fresh-token", stored.AccessToken);
        Assert.Equal("refresh-2", stored.RefreshToken);
        Assert.Equal(clock.GetUtcNow().AddSeconds(3600), stored.ExpiresAt);
    }

    [Fact]
    public async Task OAuth_sign_in_required_marks_server_without_scheduling_reconnect_retries()
    {
        var ct = TestContext.Current.CancellationToken;
        var httpPosts = 0;
        using var handler = new DelegateHttpHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref httpPosts);
            }

            return Task.FromResult(UnauthorizedChallengeResponse(
                "https://mcp.example.com/.well-known/oauth-protected-resource",
                "https://mcp.example.com"));
        });
        using var http = new HttpClient(handler, disposeHandler: false);

        await using (var httpManager = new McpServerManager(
            new McpConfig([new McpServerConfig { Name = "oauth-srv", Url = "https://mcp.example.com/mcp" }], []),
            new McpServerManagerOptions
            {
                HttpClient = http,
                TokenStore = new InMemoryTokenStore(),
                InitialReconnectDelay = TimeSpan.Zero,
                MaxReconnectAttempts = 3,
            }))
        {
            await Assert.ThrowsAsync<McpOAuthRequiredException>(() => httpManager.StartAsync("oauth-srv", ct));

            var state = httpManager.GetState("oauth-srv");
            Assert.Equal(McpServerStatus.Failed, state.Status);
            Assert.True(state.NeedsSignIn);
            Assert.Equal(McpServerManager.SignInRequiredMessage, state.LastError);
            Assert.Equal(1, httpPosts);
        }

        // Mid-session disconnect comparison: a transport error schedules a reconnect (StartCount reaches 2), whereas an
        // McpOAuthRequiredException drop stops at StartCount == 1 and sets NeedsSignIn = true.
        var oauthTransport = new ControllableMcpTransport();
        var transientTransport = new ControllableMcpTransport();

        await using var manager = new McpServerManager(
            new McpConfig(
                [
                    new McpServerConfig { Name = "oauth-drop", Command = "fake" },
                    new McpServerConfig { Name = "transient-drop", Command = "fake" },
                ],
                []),
            new McpServerManagerOptions
            {
                InitialReconnectDelay = TimeSpan.Zero,
                MaxReconnectAttempts = 2,
                TransportFactory = cfg => string.Equals(cfg.Name, "oauth-drop", StringComparison.Ordinal)
                    ? oauthTransport
                    : transientTransport,
            });

        await manager.StartAllAsync(ct);
        Assert.Equal(1, oauthTransport.StartCount);
        Assert.Equal(1, transientTransport.StartCount);

        oauthTransport.Drop(new McpOAuthRequiredException(
            "OAuth token revoked",
            new McpOAuthChallenge("https://mcp.example.com/.well-known/oauth-protected-resource", "https://mcp.example.com")));
        transientTransport.Drop(new McpTransportException("pipe broken"));

        await transientTransport.SecondStart.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var oauthState = manager.GetState("oauth-drop");
        Assert.Equal(McpServerStatus.Failed, oauthState.Status);
        Assert.True(oauthState.NeedsSignIn);
        Assert.Equal(McpServerManager.SignInRequiredMessage, oauthState.LastError);
        Assert.Equal(1, oauthTransport.StartCount);
        Assert.Equal(2, transientTransport.StartCount);
    }

    [Fact]
    public async Task Post_sse_stream_closing_after_event_id_resumes_via_get_with_last_event_id()
    {
        var ct = TestContext.Current.CancellationToken;
        string? resumeLastEventId = null;
        string? resumeSessionId = null;
        long? pendingToolRequestId = null;

        using var handler = new DelegateHttpHandler(async (request, requestCt) =>
        {
            if (request.Method == HttpMethod.Delete)
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (request.Method == HttpMethod.Get)
            {
                resumeLastEventId = request.Headers.TryGetValues("Last-Event-ID", out var ids) ? string.Join(",", ids) : null;
                resumeSessionId = request.Headers.TryGetValues(McpProtocol.SessionIdHeader, out var sessions) ? string.Join(",", sessions) : null;
                var sseResume =
                    "id: evt-102\n" +
                    $$$"""data: {"jsonrpc":"2.0","id":{{{pendingToolRequestId}}},"result":{"content":[{"type":"text","text":"resumed-output"}]}}""" +
                    "\n\n";
                return SseResponse(sseResume, sessionId: "sess-42");
            }

            var body = await request.Content!.ReadAsStringAsync(requestCt);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("id", out var idElement))
            {
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            var id = idElement.GetInt64();
            var method = doc.RootElement.GetProperty("method").GetString();
            if (string.Equals(method, "initialize", StringComparison.Ordinal))
            {
                return JsonResponse(
                    HttpStatusCode.OK,
                    $$$$"""{"jsonrpc":"2.0","id":{{{{id}}}},"result":{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"sse-srv","version":"1"}}}""",
                    sessionId: "sess-42");
            }

            pendingToolRequestId = id;
            const string PartialPostSse =
                "id: evt-101\n" +
                """data: {"jsonrpc":"2.0","method":"notifications/custom","params":{"stage":"halfway"}}""" +
                "\n\n";
            return SseResponse(PartialPostSse, sessionId: "sess-42");
        });

        using var http = new HttpClient(handler, disposeHandler: false);
        await using var transport = new StreamableHttpTransport(new McpHttpOptions
        {
            Endpoint = new Uri("https://mcp.example.com/mcp"),
            HttpClient = http,
            OpenServerStream = false,
            ServerStreamRetryDelay = TimeSpan.FromMilliseconds(10),
            MaxServerStreamRetries = 2,
        });
        await using var client = new McpClient(transport);

        var notifications = new List<string>();
        client.NotificationReceived += notification => notifications.Add(notification.Method);

        await client.ConnectAsync(ct);
        var toolResult = await client.CallToolAsync("long_job", """{"input":1}""", ct);

        Assert.False(toolResult.IsError);
        Assert.Equal("resumed-output", toolResult.Text);
        Assert.Equal("evt-101", resumeLastEventId);
        Assert.Equal("sess-42", resumeSessionId);
        Assert.Equal(["notifications/custom"], notifications);
    }

    [Fact]
    public async Task StartAllAsync_skips_disabled_servers_without_creating_their_transports()
    {
        var ct = TestContext.Current.CancellationToken;
        var createdTransports = new ConcurrentQueue<string>();

        await using var manager = new McpServerManager(
            new McpConfig(
                [
                    new McpServerConfig { Name = "active", Command = "fake-active", Disabled = false },
                    new McpServerConfig { Name = "dormant", Command = "fake-dormant", Disabled = true },
                ],
                []),
            new McpServerManagerOptions
            {
                TransportFactory = cfg =>
                {
                    createdTransports.Enqueue(cfg.Name);
                    return new FakeMcpServer("""[{"name":"echo","inputSchema":{"type":"object"}}]""");
                },
            });

        await manager.StartAllAsync(ct);

        Assert.Equal(["active"], createdTransports.ToArray());

        var active = manager.GetState("active");
        Assert.Equal(McpServerStatus.Ready, active.Status);
        Assert.True(active.Enabled);

        var dormant = manager.GetState("dormant");
        Assert.Equal(McpServerStatus.Stopped, dormant.Status);
        Assert.False(dormant.Enabled);
        Assert.Null(dormant.LastError);
        Assert.Equal(0, dormant.ConsecutiveFailures);
    }

    [Fact]
    public async Task ServerInstructions_HasResourceServers_and_McpResourceTool_list_and_read_follow_ready_servers()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var manager = new McpServerManager(
            new McpConfig(
                [
                    new McpServerConfig { Name = "beta", Command = "fake-beta" },
                    new McpServerConfig { Name = "alpha", Command = "fake-alpha" },
                ],
                []),
            new McpServerManagerOptions
            {
                TransportFactory = cfg => string.Equals(cfg.Name, "alpha", StringComparison.Ordinal)
                    ? new RichFakeMcpServer(
                        instructions: "  Prefer alpha:// URIs for architecture docs.  ",
                        hasResources: true,
                        resourcesJson: """[{"uri":"alpha://guide","name":"Guide","description":"System guide","mimeType":"text/markdown"}]""",
                        resourceTextByUri: new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["alpha://guide"] = "# Architecture Overview",
                        })
                    : new RichFakeMcpServer(
                        instructions: "Beta tool usage notes.",
                        hasResources: false,
                        resourcesJson: "[]",
                        resourceTextByUri: new Dictionary<string, string>(StringComparer.Ordinal)),
            });

        Assert.False(manager.HasResourceServers);
        Assert.Empty(manager.ServerInstructions);

        await manager.StartAllAsync(ct);

        Assert.True(manager.HasResourceServers);
        Assert.Equal(["alpha"], manager.ReadyResourceServers());
        Assert.Equal(
            [
                ("alpha", "Prefer alpha:// URIs for architecture docs."),
                ("beta", "Beta tool usage notes."),
            ],
            manager.ServerInstructions);

        var resourceTool = new McpResourceTool(manager);
        var context = new ToolContext("session-1", Environment.CurrentDirectory);

        var listResult = await resourceTool.InvokeAsync(
            new ToolCall("c1", McpResourceTool.Name, """{"action":"list"}"""),
            context,
            ct);
        Assert.False(listResult.IsError, listResult.Content);
        Assert.Equal("- [alpha] alpha://guide (Guide) · text/markdown: System guide", listResult.Content);

        var readResult = await resourceTool.InvokeAsync(
            new ToolCall("c2", McpResourceTool.Name, """{"action":"read","server":"alpha","uri":"alpha://guide"}"""),
            context,
            ct);
        Assert.False(readResult.IsError, readResult.Content);
        Assert.Equal("[resource alpha://guide]\n# Architecture Overview", readResult.Content);

        await manager.StopAsync("alpha", ct);

        Assert.False(manager.HasResourceServers);
        Assert.Empty(manager.ReadyResourceServers());
        Assert.Equal([("beta", "Beta tool usage notes.")], manager.ServerInstructions);
    }

    [Fact]
    public void LocateExecutable_prefers_exe_over_cmd_and_cmd_over_extensionless_shim()
    {
        var dir1 = Path.Combine("synthetic-tools", "npm");
        var dir2 = Path.Combine("synthetic-tools", "uv");
        var pathEnv = string.Concat(dir1, Path.PathSeparator, dir2);

        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(dir1, "npx"),
            Path.Combine(dir1, "npx.cmd"),
            Path.Combine(dir2, "uvx"),
            Path.Combine(dir2, "uvx.cmd"),
            Path.Combine(dir2, "uvx.exe"),
        };

        Assert.Equal(
            Path.Combine(dir1, "npx.cmd"),
            StdioTransport.LocateExecutable("npx", pathEnv, WindowsExtensions, existing.Contains));

        Assert.Equal(
            Path.Combine(dir2, "uvx.exe"),
            StdioTransport.LocateExecutable("uvx", pathEnv, WindowsExtensions, existing.Contains));

        Assert.Equal(
            Path.Combine(dir1, "npx.cmd"),
            StdioTransport.LocateExecutable("npx.cmd", pathEnv, WindowsExtensions, existing.Contains));
    }

    [Fact]
    public void McpConfigLoader_expands_environment_variables_across_command_args_cwd_and_url_before_validation()
    {
        const string Json = """
            {
              "mcpServers": {
                "local": {
                  "command": "${TOOL_DIR}/mcp-local",
                  "args": ["--workspace", "${REPO_ROOT}", "--mode=${RUN_MODE}"],
                  "cwd": "${REPO_ROOT}/subdir",
                  "env": {
                    "API_KEY": "key-${TOKEN}"
                  }
                },
                "remote": {
                  "url": "${MCP_SCHEME}://${MCP_HOST}/v1/mcp",
                  "headers": {
                    "Authorization": "Bearer ${TOKEN}"
                  }
                }
              }
            }
            """;

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TOOL_DIR"] = "/opt/tools",
            ["REPO_ROOT"] = "/work/project",
            ["RUN_MODE"] = "strict",
            ["TOKEN"] = "secret-123",
            ["MCP_SCHEME"] = "https",
            ["MCP_HOST"] = "mcp.internal.example",
        };

        var config = McpConfigLoader.Parse(Json, "test-mcp.json", env);

        Assert.Empty(config.Diagnostics);
        Assert.Equal(2, config.Servers.Count);

        var local = config.Find("local");
        Assert.NotNull(local);
        Assert.Equal("/opt/tools/mcp-local", local.Command);
        Assert.Equal(["--workspace", "/work/project", "--mode=strict"], local.Args);
        Assert.Equal("/work/project/subdir", local.WorkingDirectory);
        Assert.Equal("key-secret-123", local.Env["API_KEY"]);

        var remote = config.Find("remote");
        Assert.NotNull(remote);
        Assert.Equal("https://mcp.internal.example/v1/mcp", remote.Url);
        Assert.Equal("Bearer secret-123", remote.Headers["Authorization"]);
    }

    [Fact]
    public void McpPresets_ToEntry_drops_dangling_repository_flag_when_path_is_omitted_and_keeps_it_when_supplied()
    {
        var git = McpPresets.Find("git");
        Assert.NotNull(git);

        var gitWithoutPath = McpPresets.ToEntry(git, "git", path: null);
        Assert.Equal("uvx", gitWithoutPath.Command);
        Assert.Equal(["mcp-server-git"], gitWithoutPath.Args);

        var gitWhitespacePath = McpPresets.ToEntry(git, "git", path: "   ");
        Assert.Equal(["mcp-server-git"], gitWhitespacePath.Args);

        var gitWithPath = McpPresets.ToEntry(git, "git", path: "/work/repo");
        Assert.Equal(["mcp-server-git", "--repository", "/work/repo"], gitWithPath.Args);

        var filesystem = McpPresets.Find("filesystem");
        Assert.NotNull(filesystem);

        var fsWithoutPath = McpPresets.ToEntry(filesystem, "filesystem", path: null);
        Assert.Equal("npx", fsWithoutPath.Command);
        Assert.Equal(["-y", "@modelcontextprotocol/server-filesystem"], fsWithoutPath.Args);

        var fsWithPath = McpPresets.ToEntry(filesystem, "filesystem", path: "/work/repo");
        Assert.Equal(["-y", "@modelcontextprotocol/server-filesystem", "/work/repo"], fsWithPath.Args);
    }

    [Fact]
    public void McpToolExposure_matches_cjk_queries_mixed_cjk_ascii_and_two_char_technical_tokens()
    {
        // Distractors sit first in ordinal catalog order so a zero-score fallback would select alpha__noop, not the target.
        McpToolAdapter[] catalog =
        [
            CreateDummyAdapter("alpha", "noop", "Health check endpoint"),
            CreateDummyAdapter("beta", "ping", "Check server latency"),
            CreateDummyAdapter("docs", "find", "全文搜索知识库与设计文档"),
            CreateDummyAdapter("github", "get_pr", "Fetch pull request metadata"),
            CreateDummyAdapter("sqlite", "query_db", "Execute read-only SQL statement"),
        ];

        var cjkExposure = new McpToolExposure();
        var cjkSelected = cjkExposure.Select(catalog, limit: 1, focus: "搜索", out var truncated);
        Assert.True(truncated);
        Assert.Equal(["docs__find"], cjkSelected.Select(static t => t.ExposedName));

        var searchExposure = new McpToolExposure();
        Assert.Equal(
            ["github__get_pr"],
            searchExposure.Search(catalog, "帮我查一下GitHub的PR", limit: 1).Select(static t => t.ExposedName));

        Assert.Equal(
            ["sqlite__query_db"],
            searchExposure.Search(catalog, "db", limit: 1).Select(static t => t.ExposedName));

        Assert.Equal(
            ["github__get_pr"],
            searchExposure.Search(catalog, "pr", limit: 1).Select(static t => t.ExposedName));

        // Common 2-letter English stop words ("in" is in "ping"/"find", "on" is in "only") must not produce noisy hits.
        Assert.Empty(searchExposure.Search(catalog, "to in of on", limit: 5));
    }

    private static McpToolAdapter CreateDummyAdapter(string serverName, string toolName, string description) =>
        new(
            serverName,
            toolName,
            $"{serverName}__{toolName}",
            description,
            """{"type":"object"}""",
            ToolSideEffect.ReadOnly,
            static (_, _, _) => Task.FromResult(new McpToolCallResult("ok")),
            maxResultChars: 4096);

    private static Dictionary<string, string> ParseFormBody(string formBody)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in formBody.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                continue;
            }

            var key = Uri.UnescapeDataString(pair[..eq].Replace('+', ' '));
            var value = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            map[key] = value;
        }

        return map;
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json, string? sessionId = null)
    {
        var response = new HttpResponseMessage(status);
        try
        {
            response.Content = new StringContent(json, Encoding.UTF8, "application/json");
            if (sessionId is not null)
            {
                response.Headers.TryAddWithoutValidation(McpProtocol.SessionIdHeader, sessionId);
            }

            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static HttpResponseMessage SseResponse(string ssePayload, string? sessionId = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        try
        {
            response.Content = new StringContent(ssePayload, Encoding.UTF8, "text/event-stream");
            if (sessionId is not null)
            {
                response.Headers.TryAddWithoutValidation(McpProtocol.SessionIdHeader, sessionId);
            }

            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static HttpResponseMessage UnauthorizedChallengeResponse(string metadataUrl, string resource)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        try
        {
            response.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue(
                "Bearer",
                $"resource_metadata=\"{metadataUrl}\", resource=\"{resource}\""));
            response.Content = new StringContent("""{"error":"unauthorized"}""", Encoding.UTF8, "application/json");
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private sealed class DelegateHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class InMemoryTokenStore : IMcpTokenStore
    {
        private readonly ConcurrentDictionary<string, McpTokenSet> store = new(StringComparer.Ordinal);

        public ValueTask<McpTokenSet?> LoadAsync(string serverKey, CancellationToken cancellationToken = default) =>
            new(store.TryGetValue(serverKey, out var tokens) ? tokens : null);

        public ValueTask SaveAsync(string serverKey, McpTokenSet tokens, CancellationToken cancellationToken = default)
        {
            store[serverKey] = tokens;
            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteAsync(string serverKey, CancellationToken cancellationToken = default)
        {
            store.TryRemove(serverKey, out _);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ControllableMcpTransport : IMcpTransport
    {
        private readonly TaskCompletionSource secondStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int startCount;

        public string Name => "controllable";

        public bool IsConnected { get; private set; }

        public int StartCount => Volatile.Read(ref startCount);

        public Task SecondStart => secondStart.Task;

        public event Action<ReadOnlyMemory<byte>>? MessageReceived;

        public event Action<Exception?>? Closed;

        public Task StartAsync(CancellationToken ct)
        {
            IsConnected = true;
            if (Interlocked.Increment(ref startCount) >= 2)
            {
                secondStart.TrySetResult();
            }

            return Task.CompletedTask;
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken ct, long? requestId = null)
        {
            using var request = JsonDocument.Parse(payload);
            if (!request.RootElement.TryGetProperty("id", out var id))
            {
                return ValueTask.CompletedTask;
            }

            var result = request.RootElement.GetProperty("method").GetString() switch
            {
                "initialize" => """{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"ctrl","version":"1"}}""",
                "tools/list" => """{"tools":[]}""",
                _ => "{}",
            };
            MessageReceived?.Invoke(Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{id.GetRawText()}},"result":{{result}}}"""));
            return ValueTask.CompletedTask;
        }

        public void Drop(Exception error)
        {
            IsConnected = false;
            Closed?.Invoke(error);
        }

        public Task StopAsync(CancellationToken ct)
        {
            IsConnected = false;
            Closed?.Invoke(null);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RichFakeMcpServer(
        string instructions,
        bool hasResources,
        string resourcesJson,
        IReadOnlyDictionary<string, string> resourceTextByUri) : IMcpTransport
    {
        public string Name => "rich-fake";

        public bool IsConnected { get; private set; }

        public event Action<ReadOnlyMemory<byte>>? MessageReceived;

        public event Action<Exception?>? Closed;

        public Task StartAsync(CancellationToken ct)
        {
            IsConnected = true;
            return Task.CompletedTask;
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken ct, long? requestId = null)
        {
            using var request = JsonDocument.Parse(payload);
            if (!request.RootElement.TryGetProperty("id", out var id))
            {
                return ValueTask.CompletedTask;
            }

            var method = request.RootElement.GetProperty("method").GetString();
            var capabilitiesJson = hasResources
                ? """{"tools":{},"resources":{}}"""
                : """{"tools":{}}""";
            var escapedInstructions = JsonEncodedText.Encode(instructions).ToString();

            string result;
            switch (method)
            {
                case "initialize":
                    result = $$$"""{"protocolVersion":"2025-06-18","capabilities":{{{capabilitiesJson}}},"instructions":"{{{escapedInstructions}}}","serverInfo":{"name":"rich","version":"1"}}""";
                    break;
                case "tools/list":
                    result = """{"tools":[]}""";
                    break;
                case "resources/list":
                    result = $$"""{"resources":{{resourcesJson}}}""";
                    break;
                case "resources/read":
                {
                    var uri = request.RootElement.GetProperty("params").GetProperty("uri").GetString()!;
                    var text = JsonEncodedText.Encode(resourceTextByUri[uri]).ToString();
                    var escapedUri = JsonEncodedText.Encode(uri).ToString();
                    result = $$"""{"contents":[{"uri":"{{escapedUri}}","mimeType":"text/markdown","text":"{{text}}"}]}""";
                    break;
                }
                default:
                    result = "{}";
                    break;
            }

            MessageReceived?.Invoke(Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{id.GetRawText()}},"result":{{result}}}"""));
            return ValueTask.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct)
        {
            IsConnected = false;
            Closed?.Invoke(null);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
