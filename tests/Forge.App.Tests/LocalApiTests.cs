using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The loopback HTTP API's compact route: admission returns the inbox-shaped item, validation rejects malformed requests,
/// and missing/conflicting sessions surface as 404/409 with tagged error bodies.
/// </summary>
[Collection("forge-app-ui")]
public sealed class LocalApiTests
{
    private const string ApiToken = "test-token-0123456789abcdef";

    [Fact]
    public Task Compact_endpoint_admits_idempotently_and_maps_errors() => SharedUi.RunAsync(async () =>
    {
        var calls = new List<(string Session, string? Id, string? Delivery)>();
        using var server = new LocalApiServer((sessionId, inputId, delivery, _) =>
        {
            calls.Add((sessionId, inputId, delivery));
            if (sessionId == "missing")
            {
                return Task.FromResult(LocalApiServer.SessionNotFound(sessionId));
            }

            if (sessionId == "closed")
            {
                return Task.FromResult(LocalApiServer.Conflict(sessionId, $"Session is closed: {sessionId}"));
            }

            if (inputId == "conflict")
            {
                return Task.FromResult(LocalApiServer.Conflict(inputId, $"Compaction input ID conflicts with an existing durable record: {inputId}"));
            }

            var id = inputId ?? "cmp_generated";
            var request = new ManualCompactionRequest(
                id,
                sessionId,
                delivery ?? "steer",
                DateTimeOffset.FromUnixTimeMilliseconds(1_234),
                Existing: false,
                CompactionStatus.Running,
                Seq: null,
                Task.FromResult(new ManualCompactionOutcome(CompactionStatus.Running, null, null)));
            return Task.FromResult(LocalApiServer.CompactionResponse(request));
        }, ApiToken);
        server.Start();
        Assert.NotNull(server.BaseUri);
        Assert.True(server.Port > 0);
        using var client = new HttpClient { BaseAddress = server.BaseUri };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiToken);
        using var anonymous = new HttpClient { BaseAddress = server.BaseUri };

        var unauthorized = await anonymous.PostAsync(
            "api/session/s1/compact",
            new ByteArrayContent([]),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.Contains(unauthorized.Headers.WwwAuthenticate, static header => header.Scheme == "Bearer");
        Assert.Contains("UnauthorizedError", await unauthorized.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        using (var wrongToken = new HttpRequestMessage(HttpMethod.Post, "api/session/s1/compact"))
        {
            wrongToken.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");
            using var response = await anonymous.SendAsync(wrongToken, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        var first = await client.PostAsync(
            "api/session/s1/compact",
            new StringContent("""{"id":"msg_1","delivery":"queue"}""", Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstJson = await first.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using (var document = JsonDocument.Parse(firstJson))
        {
            var data = document.RootElement.GetProperty("data");
            Assert.Equal("msg_1", data.GetProperty("id").GetString());
            Assert.Equal("s1", data.GetProperty("sessionID").GetString());
            Assert.Equal(1_234, data.GetProperty("time").GetProperty("created").GetInt64());
            Assert.Equal("compaction", data.GetProperty("type").GetString());
            Assert.Equal(JsonValueKind.Object, data.GetProperty("payload").ValueKind);
            Assert.Equal("queue", data.GetProperty("delivery").GetString());
        }

        var duplicate = await client.PostAsync(
            "api/session/s1/compact",
            new StringContent("""{"id":"msg_1","delivery":"queue"}""", Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, duplicate.StatusCode);
        Assert.Equal(
            await duplicate.Content.ReadAsStringAsync(TestContext.Current.CancellationToken),
            firstJson);

        var empty = await client.PostAsync("api/session/s1/compact", new ByteArrayContent([]), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        Assert.Contains("\"delivery\":\"steer\"", await empty.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);

        var missing = await client.PostAsync("api/session/missing/compact", new ByteArrayContent([]), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using (var document = JsonDocument.Parse(await missing.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)))
        {
            Assert.Equal("SessionNotFoundError", document.RootElement.GetProperty("_tag").GetString());
            Assert.Equal("missing", document.RootElement.GetProperty("sessionID").GetString());
        }

        var closed = await client.PostAsync("api/session/closed/compact", new ByteArrayContent([]), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, closed.StatusCode);
        Assert.Contains("\"ConflictError\"", await closed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);

        var conflict = await client.PostAsync(
            "api/session/s1/compact",
            new StringContent("""{"id":"conflict"}""", Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using (var document = JsonDocument.Parse(await conflict.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)))
        {
            Assert.Equal("conflict", document.RootElement.GetProperty("resource").GetString());
        }

        var badDelivery = await client.PostAsync(
            "api/session/s1/compact",
            new StringContent("""{"delivery":"later"}""", Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, badDelivery.StatusCode);
        Assert.Contains("InvalidRequestError", await badDelivery.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);

        var badId = await client.PostAsync(
            "api/session/s1/compact",
            new StringContent("""{"id":42}""", Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, badId.StatusCode);

        var badJson = await client.PostAsync(
            "api/session/s1/compact",
            new StringContent("{not json", Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, badJson.StatusCode);

        var wrongPath = await client.PostAsync("api/session/s1/other", new ByteArrayContent([]), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, wrongPath.StatusCode);

        var wrongMethod = await client.GetAsync("api/session/s1/compact", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, wrongMethod.StatusCode);

        using var badHostRequest = new HttpRequestMessage(HttpMethod.Post, "api/session/s1/compact")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        badHostRequest.Headers.Host = "evil.example";
        var badHost = await client.SendAsync(badHostRequest, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, badHost.StatusCode);

        var badContentType = await client.PostAsync(
            "api/session/s1/compact",
            new StringContent(new string('x', 64 * 1024), Encoding.UTF8, "text/plain"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, badContentType.StatusCode);
        Assert.Contains("InvalidRequestError", await badContentType.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);

        var tooLarge = await client.PostAsync(
            "api/session/s1/compact",
            new StringContent(new string('x', LocalApiServer.MaxBodyBytes + 1), Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);
        Assert.Equal((HttpStatusCode)413, tooLarge.StatusCode);
        Assert.Contains("InvalidRequestError", await tooLarge.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);

        Assert.Equal(
            [("s1", "msg_1", "queue"), ("s1", "msg_1", "queue"), ("s1", null, null), ("missing", null, null), ("closed", null, null), ("s1", "conflict", null)],
            calls);
    });

    [Fact]
    public void Token_file_is_generated_once_and_reused()
    {
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var directory = TempDirectories.Create("forge-local-api-token-");
        try
        {
            Directory.CreateDirectory(directory);
            var path = LocalApiToken.PathFor(directory);
            var first = LocalApiToken.LoadOrCreate(directory);
            Assert.Equal(64, first.Length);
            Assert.All(first, static character => Assert.True(char.IsAsciiHexDigitLower(character)));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(ownerOnly, File.GetUnixFileMode(path));
            }

            Assert.Equal(first, LocalApiToken.LoadOrCreate(directory));
            Assert.Equal(first, File.ReadAllText(path).Trim());

            File.WriteAllText(path, string.Empty);
            var replacement = LocalApiToken.LoadOrCreate(directory);
            Assert.Equal(64, replacement.Length);
            Assert.NotEqual(first, replacement);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(ownerOnly, File.GetUnixFileMode(path));
                File.SetUnixFileMode(
                    path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                Assert.Equal(replacement, LocalApiToken.LoadOrCreate(directory));
                Assert.Equal(ownerOnly, File.GetUnixFileMode(path));
            }
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public void Server_binds_a_fixed_port_and_refuses_a_second_server_on_it()
    {
        using var first = new LocalApiServer(
            static (_, _, _, _) => Task.FromResult(new LocalApiResponse(200, "{}")),
            ApiToken,
            0);
        first.Start();
        var port = first.Port;
        Assert.True(port > 0);
        using var second = new LocalApiServer(
            static (_, _, _, _) => Task.FromResult(new LocalApiResponse(200, "{}")),
            ApiToken,
            port);
        var error = Assert.Throws<InvalidOperationException>(() => second.Start());
        Assert.Contains($"127.0.0.1:{port}", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Compact_session_from_api_admits_idempotently_and_persists_delivery()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = TempDirectories.Create("forge-local-api-compact-");
        try
        {
            Directory.CreateDirectory(directory);
            await using var store = new SqliteSessionStore(directory);
            var root = await store.CreateSessionAsync(directory, "api compact", ct);
            await store.AppendAsync(root.Id, ChatMessage.User("question"), null, ct);
            await store.AppendAsync(root.Id, ChatMessage.Assistant("answer"), null, ct);
            var provider = new CompactionProvider();
            using var runtime = new SessionRuntime(
                new AgentRuntimeServices(
                    ProviderFactory: _ => provider,
                    HostClient: null,
                    Store: store,
                    Catalog: store,
                    Todos: TempDirectories.Todos(directory),
                    Model: new ModelSettings("test-model")),
                root);
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Sink(AgentEvent value)
            {
                if (value is AgentCompactionEnded)
                {
                    ended.TrySetResult();
                }
            }

            var first = await MainWindowViewModel.CompactSessionFromApiAsync(
                root.Id,
                "msg_api_1",
                "queue",
                unavailable: false,
                token => store.GetSessionAsync(root.Id, token),
                _ => runtime,
                _ => Sink,
                ct);
            Assert.Equal(200, first.Status);
            using (var document = JsonDocument.Parse(first.Json))
            {
                var data = document.RootElement.GetProperty("data");
                Assert.Equal("msg_api_1", data.GetProperty("id").GetString());
                Assert.Equal(root.Id, data.GetProperty("sessionID").GetString());
                Assert.Equal(JsonValueKind.Number, data.GetProperty("time").GetProperty("created").ValueKind);
                Assert.Equal("compaction", data.GetProperty("type").GetString());
                Assert.Equal(JsonValueKind.Object, data.GetProperty("payload").ValueKind);
                Assert.Equal("queue", data.GetProperty("delivery").GetString());
            }

            var duplicate = await MainWindowViewModel.CompactSessionFromApiAsync(
                root.Id,
                "msg_api_1",
                null,
                unavailable: false,
                token => store.GetSessionAsync(root.Id, token),
                _ => runtime,
                _ => Sink,
                ct);
            Assert.Equal(200, duplicate.Status);
            Assert.Equal(first.Json, duplicate.Json);

            await ended.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            var row = Assert.Single(await store.GetCompactionsAsync(root.Id, ct));
            Assert.Equal(CompactionStatus.Completed, row.Status);
            Assert.Equal(CompactionReason.Manual, row.Reason);
            Assert.Equal("msg_api_1", row.InputId);
            Assert.Equal("queue", row.InputDelivery);

            var repeated = await MainWindowViewModel.CompactSessionFromApiAsync(
                root.Id,
                "msg_api_1",
                "steer",
                unavailable: false,
                token => store.GetSessionAsync(root.Id, token),
                _ => runtime,
                _ => Sink,
                ct);
            Assert.Equal(200, repeated.Status);
            Assert.Equal(first.Json, repeated.Json);

            var messageId = SessionMessageIds.ForMessage(
                await store.AppendAsync(root.Id, ChatMessage.User("another row"), null, ct));
            var conflict = await MainWindowViewModel.CompactSessionFromApiAsync(
                root.Id,
                messageId,
                null,
                unavailable: false,
                token => store.GetSessionAsync(root.Id, token),
                _ => runtime,
                _ => Sink,
                ct);
            Assert.Equal(409, conflict.Status);
            using (var document = JsonDocument.Parse(conflict.Json))
            {
                Assert.Equal("ConflictError", document.RootElement.GetProperty("_tag").GetString());
                Assert.Equal(messageId, document.RootElement.GetProperty("resource").GetString());
            }

            Assert.Single(await store.GetCompactionsAsync(root.Id, ct));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task Compact_session_from_api_maps_not_found_closed_subagent_and_unavailable()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = TempDirectories.Create("forge-local-api-errors-");
        SessionRuntime Fail(SessionInfo _) => throw new InvalidOperationException("not used");

        var missing = await MainWindowViewModel.CompactSessionFromApiAsync(
            "missing",
            null,
            null,
            unavailable: false,
            _ => Task.FromResult<SessionInfo?>(null),
            Fail,
            id => null,
            ct);
        Assert.Equal(404, missing.Status);
        using (var document = JsonDocument.Parse(missing.Json))
        {
            Assert.Equal("SessionNotFoundError", document.RootElement.GetProperty("_tag").GetString());
            Assert.Equal("missing", document.RootElement.GetProperty("sessionID").GetString());
        }

        var closedInfo = new SessionInfo("closed", directory, "closed", DateTimeOffset.UnixEpoch)
        {
            Status = SessionStatus.Archived,
        };
        var closed = await MainWindowViewModel.CompactSessionFromApiAsync(
            "closed",
            null,
            null,
            unavailable: false,
            _ => Task.FromResult<SessionInfo?>(closedInfo),
            Fail,
            id => null,
            ct);
        Assert.Equal(409, closed.Status);
        using (var document = JsonDocument.Parse(closed.Json))
        {
            Assert.Equal("ConflictError", document.RootElement.GetProperty("_tag").GetString());
            Assert.Equal("closed", document.RootElement.GetProperty("resource").GetString());
        }

        var childInfo = new SessionInfo("child", directory, "child", DateTimeOffset.UnixEpoch)
        {
            ParentSessionId = "parent",
        };
        var child = await MainWindowViewModel.CompactSessionFromApiAsync(
            "child",
            null,
            null,
            unavailable: false,
            _ => Task.FromResult<SessionInfo?>(childInfo),
            Fail,
            id => null,
            ct);
        Assert.Equal(409, child.Status);
        Assert.Contains("Sub-agent sessions cannot be compacted directly", child.Json, StringComparison.Ordinal);

        var unavailable = await MainWindowViewModel.CompactSessionFromApiAsync(
            "any",
            null,
            null,
            unavailable: true,
            _ => throw new InvalidOperationException("not read while closing"),
            Fail,
            id => null,
            ct);
        Assert.Equal(503, unavailable.Status);
        using (var document = JsonDocument.Parse(unavailable.Json))
        {
            Assert.Equal("ServiceUnavailableError", document.RootElement.GetProperty("_tag").GetString());
        }

        var rootInfo = new SessionInfo("root", directory, "root", DateTimeOffset.UnixEpoch);
        var disposed = await MainWindowViewModel.CompactSessionFromApiAsync(
            "root",
            null,
            null,
            unavailable: false,
            _ => Task.FromResult<SessionInfo?>(rootInfo),
            _ => throw new ObjectDisposedException("runtime"),
            id => null,
            ct);
        Assert.Equal(503, disposed.Status);
        var refused = await MainWindowViewModel.CompactSessionFromApiAsync(
            "root",
            null,
            null,
            unavailable: false,
            _ => Task.FromResult<SessionInfo?>(rootInfo),
            Fail,
            id => null,
            ct);
        Assert.Equal(409, refused.Status);
    }

    private sealed class CompactionProvider : IChatProvider
    {
        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("## Objective\n- api compaction")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}
