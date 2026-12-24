using System.Diagnostics;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Acp.Protocol;
using Forge.Acp.Segments;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// EXPERIMENT (route B): one ACP connection (one agent process) hosting several Forge root sessions. Drives
/// <see cref="AcpClient"/> against <see cref="FakeAcpAgent"/> directly: the participant/host split here models what a
/// shared ACP host channel would do, so the protocol-level answers B depends on are measured before any product code moves.
/// </summary>
public sealed class AcpMultiplexExperimentTests
{
    private const string CwdA = @"C:\work\alpha";
    private const string CwdB = @"C:\work\beta";

    /// <summary>One Forge root session on the shared connection: its agent session id, its own segment mapper, its text.</summary>
    private sealed class Participant
    {
        private readonly Lock gate = new();
        private readonly List<string> chunks = [];
        private long firstChunkTicks;

        public Participant(string workingDirectory)
        {
            WorkingDirectory = workingDirectory;
            Mapper = new AcpSegmentMapper
            {
                TextDeltaReceived = chunk =>
                {
                    lock (gate)
                    {
                        if (firstChunkTicks == 0)
                        {
                            firstChunkTicks = Stopwatch.GetTimestamp();
                        }

                        chunks.Add(chunk);
                    }
                },
            };
        }

        public string SessionId { get; set; } = string.Empty;

        public string WorkingDirectory { get; }

        public AcpSegmentMapper Mapper { get; }

        public string Text
        {
            get
            {
                lock (gate)
                {
                    return string.Join(string.Empty, chunks);
                }
            }
        }

        public int ChunkCount
        {
            get
            {
                lock (gate)
                {
                    return chunks.Count;
                }
            }
        }

        public long FirstChunkTicks
        {
            get
            {
                lock (gate)
                {
                    return firstChunkTicks;
                }
            }
        }
    }

    /// <summary>The routing a shared host channel needs: updates reach the participant that owns the agent session id.</summary>
    private sealed class Host : IAsyncDisposable
    {
        private readonly Dictionary<string, Participant> bySessionId = new(StringComparer.Ordinal);
        private readonly List<AcpServerMessage> permissions = [];
        private readonly Lock gate = new();
        private readonly List<string> unansweredMethods = [];

        public Host(FakeAcpAgent agent)
        {
            Agent = agent;
        }

        public FakeAcpAgent Agent { get; }

        public AcpClient Client { get; private set; } = null!;

        public async Task ConnectAsync(CancellationToken ct)
        {
            Client = await AcpClient.ConnectAsync(
                Agent.ClientInput,
                Agent.ClientOutput,
                "test",
                OnMessage,
                ct);
        }

        public void Register(Participant participant)
        {
            lock (gate)
            {
                bySessionId[participant.SessionId] = participant;
            }
        }

        public Participant? ParticipantFor(string sessionId)
        {
            lock (gate)
            {
                return bySessionId.TryGetValue(sessionId, out var participant) ? participant : null;
            }
        }

        public IReadOnlyList<AcpServerMessage> Permissions
        {
            get
            {
                lock (gate)
                {
                    return [.. permissions];
                }
            }
        }

        public IReadOnlyList<string> UnansweredMethods
        {
            get
            {
                lock (gate)
                {
                    return [.. unansweredMethods];
                }
            }
        }

        private void OnMessage(AcpServerMessage message)
        {
            if (message.Method == "session/update"
                && message.Params.ValueKind == JsonValueKind.Object
                && message.Params.TryGetProperty("sessionId", out var element)
                && element.GetString() is { } sessionId)
            {
                ParticipantFor(sessionId)?.Mapper.OnUpdate(message.Params);
                return;
            }

            if (message.Method == "session/request_permission")
            {
                lock (gate)
                {
                    permissions.Add(message);
                }

                return;
            }

            if (message.RequestId is { } id)
            {
                lock (gate)
                {
                    unansweredMethods.Add(message.Method);
                }

                _ = Client.RespondUnsupportedAsync(id, message.Method, CancellationToken.None);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
        }
    }

    private static async Task<string> NewParticipantAsync(Host host, Participant participant, CancellationToken ct)
    {
        var created = await host.Client.NewSessionAsync(participant.WorkingDirectory, ct);
        var sessionId = created.GetProperty("sessionId").GetString()!;
        participant.SessionId = sessionId;
        host.Register(participant);
        return sessionId;
    }

    [Fact]
    public async Task One_initialized_connection_serves_two_root_sessions_their_own_cwd_and_their_own_streams()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new FakeAcpAgent();
        agent.PromptHandler = async prompt =>
        {
            for (var index = 0; index < 3; index++)
            {
                await prompt.ChunkAsync($"{prompt.SessionId}:{index} ");
                await Task.Yield();
            }

            await prompt.FinishAsync();
        };
        await using var host = new Host(agent);
        await host.ConnectAsync(ct);

        var alpha = new Participant(CwdA);
        var beta = new Participant(CwdB);
        var alphaSession = await NewParticipantAsync(host, alpha, ct);
        var betaSession = await NewParticipantAsync(host, beta, ct);

        Assert.Equal(1, agent.Received.Count(entry => entry.Method == "initialize"));
        Assert.NotEqual(alphaSession, betaSession);
        Assert.Equal(
            new string?[] { CwdA, CwdB },
            agent.Received.Where(entry => entry.Method == "session/new").Select(entry => entry.Params.GetProperty("cwd").GetString()).ToArray());

        // One connection, two prompts in flight at once.
        var alphaPrompt = host.Client.PromptAsync(alphaSession, "first", ct);
        var betaPrompt = host.Client.PromptAsync(betaSession, "second", ct);
        var answers = await Task.WhenAll(alphaPrompt, betaPrompt);

        Assert.Equal("end_turn", answers[0].GetProperty("stopReason").GetString());
        Assert.Equal("end_turn", answers[1].GetProperty("stopReason").GetString());
        Assert.Equal($"{alphaSession}:0 {alphaSession}:1 {alphaSession}:2 ", alpha.Text);
        Assert.Equal($"{betaSession}:0 {betaSession}:1 {betaSession}:2 ", beta.Text);
    }

    [Fact]
    public async Task Each_session_keeps_its_own_model_and_thinking_on_the_shared_connection()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new FakeAcpAgent();
        await using var host = new Host(agent);
        await host.ConnectAsync(ct);

        var alpha = new Participant(CwdA);
        var beta = new Participant(CwdB);
        var alphaSession = await NewParticipantAsync(host, alpha, ct);
        var betaSession = await NewParticipantAsync(host, beta, ct);

        var alphaConfig = await host.Client.SetConfigOptionAsync(alphaSession, "model", "gemini-4-carbon", ct);
        var betaConfig = await host.Client.SetConfigOptionAsync(betaSession, "model", "claude-opus-5-5", ct);

        Assert.Equal("gemini-4-carbon", CurrentModel(alphaConfig));
        Assert.Equal("claude-opus-5-5", CurrentModel(betaConfig));
        Assert.Equal(("gemini-4-carbon", "high"), agent.StateOf(alphaSession));
        Assert.Equal(("claude-opus-5-5", "high"), agent.StateOf(betaSession));

        await host.Client.SetConfigOptionAsync(alphaSession, "thought_level", "low", ct);
        Assert.Equal(("gemini-4-carbon", "low"), agent.StateOf(alphaSession));
        Assert.Equal(("claude-opus-5-5", "high"), agent.StateOf(betaSession));
    }

    [Fact]
    public async Task Cancelling_one_session_leaves_the_other_session_running()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new FakeAcpAgent();
        agent.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"{prompt.SessionId}:hello ");
            await prompt.WhenCancelledAsync();
        };
        await using var host = new Host(agent);
        await host.ConnectAsync(ct);

        var alpha = new Participant(CwdA);
        var beta = new Participant(CwdB);
        var alphaSession = await NewParticipantAsync(host, alpha, ct);
        var betaSession = await NewParticipantAsync(host, beta, ct);

        var alphaPrompt = host.Client.PromptAsync(alphaSession, "first", ct);
        var betaPrompt = host.Client.PromptAsync(betaSession, "second", ct);
        await WaitForFirstChunkAsync(alpha, beta, ct);

        await host.Client.CancelAsync(alphaSession, ct);
        var cancelled = await alphaPrompt;

        Assert.Equal("cancelled", cancelled.GetProperty("stopReason").GetString());
        Assert.False(betaPrompt.IsCompleted);
        Assert.Equal($"{alphaSession}:hello ", alpha.Text);
        Assert.Equal($"{betaSession}:hello ", beta.Text);

        await host.Client.CancelAsync(betaSession, ct);
        Assert.Equal("cancelled", (await betaPrompt).GetProperty("stopReason").GetString());
    }

    [Fact]
    public async Task A_permission_request_names_the_session_that_asked_and_is_answered_for_that_session()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new FakeAcpAgent();
        var answers = new System.Collections.Concurrent.ConcurrentDictionary<string, string?>(StringComparer.Ordinal);
        agent.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"{prompt.SessionId}:asked ");
            answers[prompt.SessionId] = await prompt.AskAsync("c1", "edit a.txt", "edit");
            await prompt.FinishAsync();
        };
        await using var host = new Host(agent);
        await host.ConnectAsync(ct);

        var alpha = new Participant(CwdA);
        var beta = new Participant(CwdB);
        var alphaSession = await NewParticipantAsync(host, alpha, ct);
        var betaSession = await NewParticipantAsync(host, beta, ct);

        var alphaPrompt = host.Client.PromptAsync(alphaSession, "first", ct);
        while (host.Permissions.Count == 0)
        {
            await Task.Yield();
        }

        var permission = host.Permissions[0];
        Assert.Equal(alphaSession, permission.Params.GetProperty("sessionId").GetString());
        await host.Client.RespondPermissionAsync(permission.RequestId!.Value, "allow", ct);
        await alphaPrompt;

        var betaPrompt = host.Client.PromptAsync(betaSession, "second", ct);
        while (host.Permissions.Count < 2)
        {
            await Task.Yield();
        }

        var second = host.Permissions[1];
        Assert.Equal(betaSession, second.Params.GetProperty("sessionId").GetString());
        await host.Client.RespondPermissionAsync(second.RequestId!.Value, "deny", ct);
        await betaPrompt;

        Assert.Equal("allow", answers[alphaSession]);
        Assert.Equal("deny", answers[betaSession]);
        Assert.Empty(host.UnansweredMethods);
    }

    [Fact]
    public async Task A_second_turn_on_one_session_reuses_its_agent_session_id()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new FakeAcpAgent();
        var turns = 0;
        agent.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"{prompt.SessionId}:turn{Interlocked.Increment(ref turns)} ");
            await prompt.FinishAsync();
        };
        await using var host = new Host(agent);
        await host.ConnectAsync(ct);

        var alpha = new Participant(CwdA);
        var alphaSession = await NewParticipantAsync(host, alpha, ct);

        await host.Client.PromptAsync(alphaSession, "first", ct);
        await host.Client.PromptAsync(alphaSession, "second", ct);

        Assert.Equal(1, agent.Received.Count(entry => entry.Method == "session/new"));
        Assert.Equal(
            new string?[] { alphaSession, alphaSession },
            agent.Received
                .Where(entry => entry.Method == "session/prompt")
                .Select(entry => entry.Params.GetProperty("sessionId").GetString())
                .ToArray());
        Assert.Equal($"{alphaSession}:turn1 {alphaSession}:turn2 ", alpha.Text);
    }

    [Theory]
    [InlineData(true, "session/resume")]
    [InlineData(false, "session/load")]
    public async Task Two_sessions_continue_independently_after_the_connection_ends(bool advertiseResume, string continueMethod)
    {
        var ct = TestContext.Current.CancellationToken;
        string alphaSession;
        string betaSession;

        // The first agent process: two root sessions, two turns.
        await using (var firstAgent = new FakeAcpAgent { AdvertiseResume = advertiseResume })
        {
            await using var first = new Host(firstAgent);
            await first.ConnectAsync(ct);
            Assert.Equal(advertiseResume, first.Client.SupportsResume);
            alphaSession = await NewParticipantAsync(first, new Participant(CwdA), ct);
            betaSession = await NewParticipantAsync(first, new Participant(CwdB), ct);
            await first.Client.PromptAsync(alphaSession, "first", ct);
            await first.Client.PromptAsync(betaSession, "second", ct);
        }

        // That process is gone; a fresh one continues both Forge sessions over one connection.
        await using var agent = new FakeAcpAgent { AdvertiseResume = advertiseResume };
        agent.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"{prompt.SessionId}:continued ");
            await prompt.FinishAsync();
        };
        await using var host = new Host(agent);
        await host.ConnectAsync(ct);
        Assert.Equal(advertiseResume, host.Client.SupportsResume);

        var alpha = new Participant(CwdA) { SessionId = alphaSession };
        host.Register(alpha);
        var beta = new Participant(CwdB) { SessionId = betaSession };
        host.Register(beta);

        await ContinueAsync(host, alphaSession, CwdA, ct);
        await ContinueAsync(host, betaSession, CwdB, ct);

        Assert.Equal(
            new[] { (alphaSession, CwdA), (betaSession, CwdB) },
            agent.Received
                .Where(entry => entry.Method == continueMethod)
                .Select(entry => (entry.Params.GetProperty("sessionId").GetString()!, entry.Params.GetProperty("cwd").GetString()!))
                .ToArray());
        Assert.DoesNotContain(agent.Received, entry => entry.Method == "session/new");

        await Task.WhenAll(
            host.Client.PromptAsync(alphaSession, "again", ct),
            host.Client.PromptAsync(betaSession, "again", ct));
        Assert.Equal($"{alphaSession}:continued ", alpha.Text);
        Assert.Equal($"{betaSession}:continued ", beta.Text);
    }

    private static Task ContinueAsync(Host host, string sessionId, string workingDirectory, CancellationToken ct) =>
        host.Client.SupportsResume
            ? host.Client.ResumeSessionAsync(sessionId, workingDirectory, ct)
            : host.Client.LoadSessionAsync(sessionId, workingDirectory, ct);

    private static string? CurrentModel(JsonElement result) =>
        result.ValueKind == JsonValueKind.Object && result.TryGetProperty("configOptions", out var options)
            ? options.EnumerateArray()
                .FirstOrDefault(option => option.TryGetProperty("id", out var id) && id.GetString() == "model")
                .TryGetProperty("currentValue", out var current) ? current.GetString() : null
            : null;

    private static async Task WaitForFirstChunkAsync(Participant alpha, Participant beta, CancellationToken ct)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 5);
        while ((alpha.ChunkCount == 0 || beta.ChunkCount == 0) && Stopwatch.GetTimestamp() < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
        }

        Assert.True(alpha.ChunkCount > 0 && beta.ChunkCount > 0, "both sessions must have streamed their first chunk");
    }
}
