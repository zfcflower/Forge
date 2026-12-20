using System.Runtime.CompilerServices;
using System.Text.Json;
using AvaloniaTextBlock = Avalonia.Controls.TextBlock;
using Forge.Abstractions;
using Forge.Acp;
using Forge.Acp.Protocol;
using Forge.App.Agents;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.App.Workbench;
using Forge.App.Workbench.Controls;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Title regeneration and the title hook end to end: the runtime reads the original request and recent conversation under
/// the input bounds, asks for a different title, lets the hook rewrite the request or supply the title directly, and charges
/// a real model call's usage to the session store instead of the root loop's turn counters.
/// </summary>
public sealed class SessionTitleLifecycleTests : IDisposable
{
    private const string FirstMessage = "修复登录跳转：src/Auth/Login.cs 里的重定向写错了";
    private const string SessionModelId = "test-model";
    private const string SummaryModelId = "summary-model";
    private const string CreationDefault = "会话 11-21 14:00";

    private readonly string directory = TempDirectories.Create("forge-title-life-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Regenerate_replaces_a_typed_title_with_the_bounded_conversation_prompt()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var main = new FixedProvider("done");
        var title = new QueueProvider("初稿", "二稿", "二稿");
        var (store, created) = await CreateAsync(ct);
        using var runtime = Runtime(store, created, main, title);
        var named = new List<(string SessionId, string Title, string Source)>();
        var renamed = new TaskCompletionSource<(string SessionId, string Title, string Source)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TitleNamed += (sessionId, value, source) =>
        {
            lock (named)
            {
                named.Add((sessionId, value, source));
            }

            renamed.TrySetResult((sessionId, value, source));
        };

        await runtime.RunTurnAsync(FirstMessage, [], static _ => { }, ct);
        await renamed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var catalog = (ISessionCatalog)store;
        Assert.True(await catalog.RenameAsync(runtime.SessionId, "我的叫法", ct));
        runtime.NoteNamed(SessionTitleSource.User, "我的叫法");

        Assert.True(await runtime.RegenerateTitleAsync(ct));

        var row = await store.GetSessionAsync(runtime.SessionId, ct);
        Assert.NotNull(row);
        Assert.Equal("二稿", row.Title);
        Assert.Equal(SessionTitleSource.Agent, row.TitleSource);
        var request = title.Requests[1];
        Assert.Equal(new ModelSettings(SummaryModelId), request.Model);
        var text = MessageText(Assert.Single(request.Messages));
        Assert.StartsWith("Here is the conversation so far:\n\n<conversation>\nOriginal request:\n", text, StringComparison.Ordinal);
        Assert.Contains(FirstMessage, text, StringComparison.Ordinal);
        Assert.Contains("Recent conversation:\nAssistant: done", text, StringComparison.Ordinal);
        Assert.Contains("Current title: 我的叫法", text, StringComparison.Ordinal);
        Assert.Contains("Reply with only a different title.", text, StringComparison.Ordinal);

        // The model answers with the title the session already carries: nothing is written and no event is raised.
        Assert.False(await runtime.RegenerateTitleAsync(ct));
        Assert.Equal(3, title.Requests.Count);
        lock (named)
        {
            Assert.Equal(
                new[]
                {
                    (runtime.SessionId, "初稿", SessionTitleSource.Agent),
                    (runtime.SessionId, "二稿", SessionTitleSource.Agent),
                },
                named);
        }

        row = await store.GetSessionAsync(runtime.SessionId, ct);
        Assert.NotNull(row);
        Assert.Equal("二稿", row.Title);
    }

    [Fact]
    public void Regeneration_context_is_capped_and_keeps_the_original_request_and_latest_reply()
    {
        var first = "OPEN " + new string('a', 2_500) + " FIRST_TAIL";
        var recent = "OLD_RECENT " + new string('b', 9_000) + " RECENT_TAIL";

        var prompt = SessionTitleGenerator.BuildConversationPrompt(first, "Old title", recent);

        Assert.True(prompt.Length <= SessionTitleGenerator.MaxContextLength);
        Assert.Contains(
            "Original request:\n" + first[..SessionTitleGenerator.MaxFirstMessageLength],
            prompt,
            StringComparison.Ordinal);
        Assert.DoesNotContain("FIRST_TAIL", prompt, StringComparison.Ordinal);
        Assert.Contains("RECENT_TAIL", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("OLD_RECENT", prompt, StringComparison.Ordinal);
        Assert.Contains("Current title: Old title", prompt, StringComparison.Ordinal);
        Assert.Contains("Reply with only a different title.", prompt, StringComparison.Ordinal);

        var firstOnly = SessionTitleGenerator.BuildConversationPrompt(first, "Old title", recentConversation: null);
        Assert.StartsWith(
            "Here is the conversation so far:\n\n<conversation>\nOriginal request:\n",
            firstOnly,
            StringComparison.Ordinal);
        Assert.DoesNotContain("Recent conversation:", firstOnly, StringComparison.Ordinal);
        Assert.DoesNotContain("FIRST_TAIL", firstOnly, StringComparison.Ordinal);
        Assert.EndsWith(
            "\n</conversation>\n\nCurrent title: Old title\nReply with only a different title.",
            firstOnly,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_title_hook_can_rewrite_the_request_before_the_model_call()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var main = new FixedProvider("done");
        var title = new QueueProvider("模型标题");
        var (store, created) = await CreateAsync(ct);
        var seen = new TaskCompletionSource<(string SessionId, bool Regenerate, ModelSettings Model, string SystemPrompt, IReadOnlyList<ChatMessage> Messages)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var runtime = Runtime(
            store,
            created,
            main,
            title,
            request =>
            {
                seen.TrySetResult((request.SessionId, request.Regenerate, request.Model, request.SystemPrompt, request.Messages));
                request.SystemPrompt = "HOOK SYSTEM PROMPT";
                request.Messages = [ChatMessage.User("HOOK MESSAGE")];
                request.Model = new ModelSettings("hook-model");
                return null;
            });
        var named = new TaskCompletionSource<(string SessionId, string Title, string Source)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TitleNamed += (sessionId, value, source) => named.TrySetResult((sessionId, value, source));

        await runtime.RunTurnAsync(FirstMessage, [], static _ => { }, ct);

        var result = await named.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal((runtime.SessionId, "模型标题", SessionTitleSource.Agent), result);
        var original = await seen.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal((runtime.SessionId, false, new ModelSettings(SummaryModelId)), (original.SessionId, original.Regenerate, original.Model));
        Assert.Contains("You name conversations", original.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains(FirstMessage, MessageText(Assert.Single(original.Messages)), StringComparison.Ordinal);
        var request = Assert.Single(title.Requests);
        Assert.Equal("HOOK SYSTEM PROMPT", request.SystemPrompt);
        Assert.Equal("HOOK MESSAGE", MessageText(Assert.Single(request.Messages)));
        Assert.Equal(new ModelSettings("hook-model"), request.Model);
    }

    [Fact]
    public async Task A_title_hook_result_supplies_the_title_without_a_model_call_or_usage()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var main = new FixedProvider("done");
        var title = new QueueProvider("unused");
        var (store, created) = await CreateAsync(ct);
        var hookTitle = new string('长', 120);
        using var runtime = Runtime(store, created, main, title, _ => new TitleHookResult(hookTitle));
        var named = new TaskCompletionSource<(string SessionId, string Title, string Source)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TitleNamed += (sessionId, value, source) => named.TrySetResult((sessionId, value, source));

        await runtime.RunTurnAsync(FirstMessage, [], static _ => { }, ct);

        var result = await named.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var expected = new string('长', 97) + "...";
        Assert.Equal((runtime.SessionId, expected, SessionTitleSource.Agent), result);
        Assert.Empty(title.Requests);
        Assert.Empty(await ((ISessionUsageStore)store).ListAsync(runtime.SessionId, ct));
        var row = await store.GetSessionAsync(runtime.SessionId, ct);
        Assert.NotNull(row);
        Assert.Equal(expected, row.Title);
    }

    [Fact]
    public async Task An_acp_title_completion_rejects_permissions_and_closes_its_temporary_session()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var store = TempDirectories.Sessions(directory);
        var created = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, CreationDefault), ct);
        await using var agent = new FakeAcpAgent();
        string? permissionOption = null;
        agent.PromptHandler = async prompt =>
        {
            permissionOption = await prompt.AskAsync("tool-1", "run command", "execute").ConfigureAwait(false);
            await prompt.ChunkAsync("ACP 标题").ConfigureAwait(false);
            await prompt.FinishAsync("end_turn", input: 50, output: 3, cached: 10).ConfigureAwait(false);
        };
        await using var channel = new AcpChannel(
            new AcpSessionOptions
            {
                Command = "fake-agent",
                SessionId = created.Id,
                ProviderId = "acp-title",
                WorkingDirectory = directory,
            },
            store,
            transcriptSummary: null,
            connect: (onMessage, token) => AcpClient.ConnectAsync(agent.ClientInput, agent.ClientOutput, "test", onMessage, token));

        var completion = await channel.CompleteAsync(new ModelSettings("gemini-4-carbon"), "name this", ct);

        Assert.Equal("ACP 标题", completion.Text);
        Assert.Equal(new TokenUsage(50, 5, 10), completion.Usage.ToTokenUsage());
        Assert.Equal("deny", permissionOption);
        Assert.Null(channel.AgentSessionId);
        Assert.Empty(channel.Config);
        Assert.Contains(agent.Received, entry => entry.Method == "session/set_config_option");
        Assert.Contains(agent.Received, entry => entry.Method == "session/close");
        Assert.Null(await ((IProviderSessionStore)store).GetAsync(created.Id, ct));
    }

    [Fact]
    public async Task The_local_api_renames_a_session_and_an_empty_title_regenerates_it()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var main = new FixedProvider("done");
        var title = new QueueProvider("重生成标题");
        var (store, created) = await CreateAsync(ct);
        using var runtime = Runtime(store, created, main, title);
        var catalog = (ISessionCatalog)store;
        var retitled = new List<(string SessionId, string Title, string? Source)>();

        var renamed = await MainWindowViewModel.UpdateSessionFromApiAsync(
            created.Id,
            "  手改标题  ",
            unavailable: false,
            token => store.GetSessionAsync(created.Id, token),
            (id, value, token) => catalog.RenameAsync(id, value, token),
            _ => runtime,
            (id, value, source) =>
            {
                retitled.Add((id, value, source));
                runtime.NoteNamed(source ?? SessionTitleSource.User, value);
            },
            ct);

        Assert.Equal(200, renamed.Status);
        using (var document = JsonDocument.Parse(renamed.Json))
        {
            var data = document.RootElement.GetProperty("data");
            Assert.Equal(created.Id, data.GetProperty("sessionID").GetString());
            Assert.Equal("手改标题", data.GetProperty("title").GetString());
            Assert.Equal(SessionTitleSource.User, data.GetProperty("titleSource").GetString());
        }

        var row = await store.GetSessionAsync(created.Id, ct);
        Assert.NotNull(row);
        Assert.Equal("手改标题", row.Title);
        Assert.Equal(SessionTitleSource.User, row.TitleSource);
        Assert.Equal(new[] { (created.Id, "手改标题", (string?)SessionTitleSource.User) }, retitled);

        await runtime.RunTurnAsync(FirstMessage, [], static _ => { }, ct);
        Assert.Empty(title.Requests);

        var regenerated = await MainWindowViewModel.UpdateSessionFromApiAsync(
            created.Id,
            string.Empty,
            unavailable: false,
            token => store.GetSessionAsync(created.Id, token),
            (id, value, token) => catalog.RenameAsync(id, value, token),
            _ => runtime,
            (id, value, source) =>
            {
                retitled.Add((id, value, source));
                runtime.NoteNamed(source ?? SessionTitleSource.Agent, value);
            },
            ct);

        Assert.Equal(200, regenerated.Status);
        using (var document = JsonDocument.Parse(regenerated.Json))
        {
            var data = document.RootElement.GetProperty("data");
            Assert.Equal(created.Id, data.GetProperty("sessionID").GetString());
            Assert.Equal("重生成标题", data.GetProperty("title").GetString());
            Assert.Equal(SessionTitleSource.Agent, data.GetProperty("titleSource").GetString());
        }

        row = await store.GetSessionAsync(created.Id, ct);
        Assert.NotNull(row);
        Assert.Equal("重生成标题", row.Title);
        Assert.Equal(SessionTitleSource.Agent, row.TitleSource);
        Assert.Equal(
            new[]
            {
                (created.Id, "手改标题", (string?)SessionTitleSource.User),
                (created.Id, "重生成标题", (string?)SessionTitleSource.Agent),
            },
            retitled);
    }

    private async Task<(SqliteSessionStore Store, SessionInfo Created)> CreateAsync(CancellationToken ct)
    {
        var store = TempDirectories.Sessions(directory);
        var created = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, CreationDefault),
            ct);
        return (store, created);
    }

    private SessionRuntime Runtime(
        SqliteSessionStore store,
        SessionInfo session,
        IChatProvider main,
        IChatProvider title,
        Func<TitleHookRequest, TitleHookResult?>? hook = null) =>
        new(
            new AgentRuntimeServices(
                ProviderFactory: model => model.Model == SummaryModelId || model.Model == "hook-model" ? title : main,
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings(SessionModelId))
            {
                SummaryModel = static _ => new ModelSettings(SummaryModelId),
                TitleHook = hook,
            },
            session);

    private static string MessageText(ChatMessage message) =>
        string.Join("\n", message.Content.OfType<TextBlock>().Select(static block => block.Text));

    private sealed class FixedProvider(string reply) : IChatProvider
    {
        public string Id => "fixed";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            ct.ThrowIfCancellationRequested();
            yield return new TextDelta(reply);
            yield return new MessageCompleted(ChatMessage.Assistant(reply), TokenUsage.Empty, StopReason.EndTurn);
        }
    }

    private sealed class QueueProvider(params string[] replies) : IChatProvider
    {
        private readonly Lock gate = new();
        private readonly Queue<string> pending = new(replies);
        private readonly List<ChatRequest> requests = [];

        public string Id => "scripted-title";

        public IReadOnlyList<ChatRequest> Requests
        {
            get
            {
                lock (gate)
                {
                    return [.. requests];
                }
            }
        }

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            string reply;
            lock (gate)
            {
                requests.Add(request);
                reply = pending.Count > 0 ? pending.Dequeue() : "unused";
            }

            await Task.CompletedTask;
            ct.ThrowIfCancellationRequested();
            yield return new TextDelta(reply);
            yield return new MessageCompleted(ChatMessage.Assistant(reply), TokenUsage.Empty, StopReason.EndTurn);
        }
    }
}

/// <summary>
/// The display side of the stored title: the tab and tree labels keep the short display form while the stored title (up to
/// 100 characters) stays intact for tooltips, and a title request's recorded usage is counted when the session reopens.
/// </summary>
[Collection("forge-app-ui")]
public sealed class SessionTitleDisplayTests : IDisposable
{
    private const string StoredTitle = "目前会话的命名出现了大段文本变成命名的情况；且没有约束到只有首轮才能命名";

    private readonly string directory = TempDirectories.Create("forge-title-display-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task A_long_title_keeps_the_stored_text_for_tips_while_labels_are_shortened() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        var store = TempDirectories.Sessions(directory);
        var created = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, StoredTitle),
            CancellationToken.None);
        using var http = new HttpClient();
        using var view = new SessionWorkspaceViewModel(
            created,
            runtime: null,
            checkpoints: null,
            store,
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http));
        var label = SessionTitles.Name(StoredTitle);
        Assert.NotNull(label);
        Assert.True(label.Length <= SessionTitles.MaxLength);

        Assert.Equal(StoredTitle, view.Info.Title);
        Assert.Equal(label, view.Title);
        Assert.Equal(label, view.TabTitle);
        Assert.Equal(StoredTitle, view.AgentFullTitle);

        view.HasUnread = true;
        Assert.Equal(AgentSessionLabel.UnreadMark + label, view.TabTitle);

        var header = new TabHeaderView
        {
            Model = new TabModel("session:" + created.Id, TabKind.Session, view, view.TabTitle),
        };
        var tip = Assert.IsType<AvaloniaTextBlock>(Avalonia.Controls.ToolTip.GetTip(header));
        Assert.Equal(StoredTitle, tip.Text);
    });

    [Fact]
    public Task Title_usage_is_included_when_a_session_is_reopened() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        var store = TempDirectories.Sessions(directory);
        var created = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, "Readable title"),
            CancellationToken.None);
        await ((ISessionUsageStore)store).RecordAsync(
            new SessionUsageRecord(
                created.Id,
                SessionUsageSource.Title,
                new TokenUsage(17, 5, CacheReadTokens: 3),
                "summary-provider",
                "summary-model",
                DateTimeOffset.UtcNow),
            CancellationToken.None);
        using var http = new HttpClient();
        using var view = new SessionWorkspaceViewModel(
            created,
            runtime: null,
            checkpoints: null,
            store,
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http));

        await view.EnsureHistoryAsync(CancellationToken.None);

        Assert.True(view.Instruments.HasUsage);
        Assert.Equal("17", view.Instruments.UsageInputText);
        Assert.Equal("5", view.Instruments.UsageOutputText);
        Assert.Equal("3", view.Instruments.UsageCacheReadText);
    });
}
