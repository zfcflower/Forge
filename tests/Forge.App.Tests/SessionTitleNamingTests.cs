using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Acp;
using Forge.Acp.Protocol;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The session's generated name, end to end: a real store, a real runtime and scripted main/summary providers. The first
/// persisted user message starts a background title request on the configured summary model; the title is written only
/// while the session is still unnamed, and a person's rename always wins.
/// </summary>
public sealed class SessionTitleNamingTests : IDisposable
{
    private const string FirstMessage = "修复登录跳转：src/Auth/Login.cs 里的重定向写错了";
    private const string SessionModelId = "test-model";
    private const string SummaryModelId = "summary-model";
    private const string CreationDefault = "会话 11-21 14:00";

    private readonly string directory = TempDirectories.Create("forge-title-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task First_message_generates_a_title_with_the_summary_model()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var main = new TextProvider("done");
        var title = new TextProvider("修复登录跳转");
        var (store, runtime) = await SessionAsync(main, title);
        using var disposed = runtime;
        var named = new TaskCompletionSource<(string SessionId, string Title, string Source)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TitleNamed += (sessionId, value, source) => named.TrySetResult((sessionId, value, source));

        await runtime.RunTurnAsync(FirstMessage, [], static _ => { }, ct);

        var result = await named.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal((runtime.SessionId, "修复登录跳转", SessionTitleSource.Agent), result);
        var row = await store.GetSessionAsync(runtime.SessionId, ct);
        Assert.NotNull(row);
        Assert.Equal("修复登录跳转", row.Title);
        Assert.Equal(SessionTitleSource.Agent, row.TitleSource);

        var mainRequest = Assert.Single(main.Requests);
        Assert.Equal(new ModelSettings(SessionModelId), mainRequest.Model);
        Assert.DoesNotContain(mainRequest.Tools, static tool => tool.Name == "set_title");

        var titleRequest = Assert.Single(title.Requests);
        Assert.Equal(new ModelSettings(SummaryModelId, MaxOutputTokens: SessionTitleGenerator.MaxOutputTokens), titleRequest.Model);
        Assert.Empty(titleRequest.Tools);
        Assert.Contains("You name conversations", titleRequest.SystemPrompt, StringComparison.Ordinal);
        var message = Assert.Single(titleRequest.Messages);
        Assert.Equal(MessageRole.User, message.Role);
        var text = Assert.IsType<TextBlock>(Assert.Single(message.Content)).Text;
        Assert.Contains($"<message>\n{FirstMessage}\n</message>", text, StringComparison.Ordinal);
        Assert.Contains("Reply with only the title.", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Title_request_turns_thinking_off_and_caps_its_output_tokens()
    {
        var request = SessionTitleGenerator.BuildRequest(
            new ModelSettings("m", ThinkingEffort.High, MaxOutputTokens: 4_096),
            "name this conversation",
            "s1");

        Assert.Equal(ThinkingEffort.Off, request.Model.Thinking);
        Assert.Equal(SessionTitleGenerator.MaxOutputTokens, request.Model.MaxOutputTokens);
    }

    [Fact]
    public async Task Title_generation_does_not_hold_the_turn()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var main = new TextProvider("done");
        var title = new TextProvider("后台标题", release: release.Task);
        var (store, runtime) = await SessionAsync(main, title);
        using var disposed = runtime;
        var named = new TaskCompletionSource<(string SessionId, string Title, string Source)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TitleNamed += (sessionId, value, source) => named.TrySetResult((sessionId, value, source));

        await runtime.RunTurnAsync(FirstMessage, [], static _ => { }, ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        await title.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.False(named.Task.IsCompleted);
        var before = await store.GetSessionAsync(runtime.SessionId, ct);
        Assert.NotNull(before);
        Assert.Equal(CreationDefault, before.Title);
        Assert.Null(before.TitleSource);

        release.SetResult();
        var result = await named.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal((runtime.SessionId, "后台标题", SessionTitleSource.Agent), result);
        var after = await store.GetSessionAsync(runtime.SessionId, ct);
        Assert.NotNull(after);
        Assert.Equal("后台标题", after.Title);
    }

    [Fact]
    public async Task A_manual_rename_is_kept_and_an_in_flight_title_cannot_replace_it()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var main = new TextProvider("done");
        var title = new TextProvider("修复登录跳转", release: release.Task);
        var (store, runtime) = await SessionAsync(main, title);
        using var disposed = runtime;
        var named = new List<string>();
        runtime.TitleNamed += (sessionId, value, source) => named.Add(sessionId + ":" + source + ":" + value);
        var catalog = (ISessionCatalog)store;

        await runtime.RunTurnAsync(FirstMessage, [], static _ => { }, ct);
        await title.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.True(await catalog.RenameAsync(runtime.SessionId, "我的叫法", ct));
        release.SetResult();
        await WaitForTitleAttemptAsync(runtime, ct);

        Assert.Empty(named);
        var row = await store.GetSessionAsync(runtime.SessionId, ct);
        Assert.NotNull(row);
        Assert.Equal("我的叫法", row.Title);
        Assert.Equal(SessionTitleSource.User, row.TitleSource);
        Assert.False(await catalog.TryTitleAsync(runtime.SessionId, "生成的名字", SessionTitleSource.Agent, ct));
        row = await store.GetSessionAsync(runtime.SessionId, ct);
        Assert.NotNull(row);
        Assert.Equal("我的叫法", row.Title);
        Assert.Equal(SessionTitleSource.User, row.TitleSource);
    }

    [Fact]
    public async Task A_failed_title_request_leaves_the_title_alone_and_the_next_turn_retries_from_the_first_message()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var attempts = 0;
        var main = new SessionModelProvider("done", _ => Interlocked.Increment(ref attempts) == 1
            ? new SequenceStep(Error: new ProviderException("title unavailable", retryable: true))
            : new SequenceStep(Reply: "重试后的标题"));
        var unusedTitle = new TextProvider("unused");
        var (store, runtime) = await SessionAsync(main, unusedTitle, summary: static _ => null);
        using var disposed = runtime;
        var named = new TaskCompletionSource<(string SessionId, string Title, string Source)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TitleNamed += (sessionId, value, source) => named.TrySetResult((sessionId, value, source));

        await runtime.RunTurnAsync(FirstMessage, [], static _ => { }, ct);
        await WaitForTitleAttemptAsync(runtime, ct);

        var failed = await store.GetSessionAsync(runtime.SessionId, ct);
        Assert.NotNull(failed);
        Assert.Equal(CreationDefault, failed.Title);
        Assert.Null(failed.TitleSource);
        Assert.Single(main.TitleRequests);

        await runtime.RunTurnAsync("第二条消息", [], static _ => { }, ct);
        var result = await named.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal((runtime.SessionId, "重试后的标题", SessionTitleSource.Agent), result);
        Assert.Equal(2, main.TitleRequests.Count);
        var retriedText = MessageText(Assert.Single(main.TitleRequests[1].Messages));
        Assert.Contains(FirstMessage, retriedText, StringComparison.Ordinal);
        Assert.DoesNotContain("第二条消息", retriedText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_summary_model_falls_back_to_the_session_model()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var summary = new TextProvider("unused", failure: new ProviderException("summary unavailable", retryable: true));
        var main = new SessionModelProvider("done", static _ => new SequenceStep(Reply: "会话模型标题"));
        var (store, runtime) = await SessionAsync(main, summary);
        using var disposed = runtime;
        var named = new TaskCompletionSource<(string SessionId, string Title, string Source)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TitleNamed += (sessionId, value, source) => named.TrySetResult((sessionId, value, source));

        await runtime.RunTurnAsync(FirstMessage, [], static _ => { }, ct);

        var result = await named.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal((runtime.SessionId, "会话模型标题", SessionTitleSource.Agent), result);
        Assert.Single(summary.Requests);
        Assert.Single(main.TitleRequests);
        var row = await store.GetSessionAsync(runtime.SessionId, ct);
        Assert.NotNull(row);
        Assert.Equal("会话模型标题", row.Title);
    }

    [Fact]
    public async Task A_summary_model_resolver_failure_falls_back_to_the_session_model()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var main = new SessionModelProvider("done", static _ => new SequenceStep(Reply: "回退标题"));
        var unusedTitle = new TextProvider("unused");
        var (store, runtime) = await SessionAsync(
            main,
            unusedTitle,
            summary: static _ => throw new InvalidOperationException("bad summary setting"));
        using var disposed = runtime;
        var named = new TaskCompletionSource<(string SessionId, string Title, string Source)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TitleNamed += (sessionId, value, source) => named.TrySetResult((sessionId, value, source));

        await runtime.RunTurnAsync(FirstMessage, [], static _ => { }, ct);

        var result = await named.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal((runtime.SessionId, "回退标题", SessionTitleSource.Agent), result);
        Assert.Single(main.TitleRequests);
        Assert.Empty(unusedTitle.Requests);
    }

    [Fact]
    public async Task A_cancelled_turn_that_never_persisted_its_message_does_not_start_a_title_request()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var main = new TextProvider("done");
        var title = new TextProvider("修复登录跳转");
        var (store, runtime) = await SessionAsync(main, title);
        using var disposed = runtime;
        var named = new TaskCompletionSource<(string SessionId, string Title, string Source)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TitleNamed += (sessionId, value, source) => named.TrySetResult((sessionId, value, source));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runtime.RunTurnAsync(FirstMessage, [], static _ => { }, new CancellationToken(canceled: true)));
        Assert.Equal(0, await ((ISessionStore)store).LastSeqAsync(runtime.SessionId, ct));
        Assert.Empty(title.Requests);

        await runtime.RunTurnAsync(FirstMessage, [], static _ => { }, ct);
        var result = await named.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal((runtime.SessionId, "修复登录跳转", SessionTitleSource.Agent), result);
    }

    [Fact]
    public async Task A_generated_title_records_its_request_usage()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var mainUsage = new TokenUsage(11, 2);
        var titleUsage = new TokenUsage(17, 5, CacheReadTokens: 3);
        var main = new TextProvider("done", usage: mainUsage);
        var title = new TextProvider("修复登录跳转", usage: titleUsage);
        var (store, runtime) = await SessionAsync(main, title);
        using var disposed = runtime;
        var named = new TaskCompletionSource<(string SessionId, string Title, string Source)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TitleNamed += (sessionId, value, source) => named.TrySetResult((sessionId, value, source));
        var liveUsage = new TaskCompletionSource<TokenUsage>(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TitleUsageRecorded += (_, usage) => liveUsage.TrySetResult(usage);

        await runtime.RunTurnAsync(FirstMessage, [], static _ => { }, ct);

        await named.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        // The hidden call is charged to the session's usage, not the root loop's turn counters.
        Assert.Equal(mainUsage, runtime.ReadRootCounters().Usage);
        Assert.Equal(titleUsage, await liveUsage.Task.WaitAsync(TimeSpan.FromSeconds(10), ct));
        var recorded = Assert.Single(await ((ISessionUsageStore)store).ListAsync(runtime.SessionId, ct));
        Assert.Equal(SessionUsageSource.Title, recorded.Source);
        Assert.Equal(titleUsage, recorded.Usage);
        Assert.Equal(SummaryModelId, recorded.Model);
    }

    [Fact]
    public async Task A_title_request_sends_at_most_the_first_input_budget()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var main = new TextProvider("done");
        var title = new TextProvider("长输入标题");
        var (_, runtime) = await SessionAsync(main, title);
        using var disposed = runtime;
        var named = new TaskCompletionSource<(string SessionId, string Title, string Source)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TitleNamed += (sessionId, value, source) => named.TrySetResult((sessionId, value, source));
        var longMessage = "开头 " + new string('x', 4_000) + "TAIL_MARKER";

        await runtime.RunTurnAsync(longMessage, [], static _ => { }, ct);

        await named.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var text = MessageText(Assert.Single(Assert.Single(title.Requests).Messages));
        const string open = "<message>\n";
        const string close = "\n</message>";
        var start = text.IndexOf(open, StringComparison.Ordinal) + open.Length;
        var end = text.IndexOf(close, StringComparison.Ordinal);
        Assert.True(end > start, "the title request frames the first message");
        var input = text[start..end];
        Assert.Equal(SessionTitleGenerator.MaxFirstMessageLength, input.Length);
        Assert.StartsWith("开头 ", input, StringComparison.Ordinal);
        Assert.DoesNotContain("TAIL_MARKER", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_runtime_without_a_summary_model_resolver_never_starts_title_generation()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var main = new TextProvider("done", release: release.Task);
        var title = new TextProvider("unused");
        var store = TempDirectories.Sessions(directory);
        var created = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, CreationDefault), ct);
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: model => model.Model == SummaryModelId ? title : main,
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings(SessionModelId)),
            created);
        using var disposed = runtime;
        var turn = runtime.RunTurnAsync(FirstMessage, [], static _ => { }, ct);

        try
        {
            await main.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Null(runtime.PendingTitleTask);
            Assert.Single(main.Requests);
            Assert.Empty(title.Requests);
        }
        finally
        {
            release.TrySetResult();
            await turn.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }

        Assert.Null(runtime.CurrentTitleSource);
        Assert.Single(main.Requests);
        Assert.Empty(title.Requests);
    }

    [Fact]
    public async Task A_generated_title_keeps_its_first_line_while_the_label_cuts_it_to_one_tab_label()
    {
        const string FirstLine = "目前会话的命名出现了大段文本变成命名的情况；且没有约束到只有首轮才能命名";
        const string Label = "目前会话的命名出现了大段文本变成命名的情况";
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var main = new TextProvider("done");
        var title = new TextProvider("  \n  目前会话的命名出现了大段文本变成命名的情况；且没有约束到只有首轮才能命名  \nSecond line");
        var (store, runtime) = await SessionAsync(main, title);
        using var disposed = runtime;
        var named = new TaskCompletionSource<(string SessionId, string Title, string Source)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TitleNamed += (sessionId, value, source) => named.TrySetResult((sessionId, value, source));

        await runtime.RunTurnAsync(FirstMessage, [], static _ => { }, ct);

        var result = await named.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal((runtime.SessionId, FirstLine, SessionTitleSource.Agent), result);
        var row = await store.GetSessionAsync(runtime.SessionId, ct);
        Assert.NotNull(row);
        Assert.Equal(FirstLine, row.Title);
        Assert.Equal(Label, SessionTitles.Name(row.Title));
    }

    [Fact]
    public async Task A_root_agent_session_also_generates_its_title()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var main = new TextProvider("done");
        var title = new TextProvider("修复登录跳转");
        var (store, runtime) = await SessionAsync(main, title, agentKind: "Worker");
        using var disposed = runtime;
        var named = new TaskCompletionSource<(string SessionId, string Title, string Source)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TitleNamed += (sessionId, value, source) => named.TrySetResult((sessionId, value, source));

        await runtime.RunTurnAsync(FirstMessage, [], static _ => { }, ct);

        var result = await named.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal((runtime.SessionId, "修复登录跳转", SessionTitleSource.Agent), result);
        var row = await store.GetSessionAsync(runtime.SessionId, ct);
        Assert.NotNull(row);
        Assert.Equal("修复登录跳转", row.Title);
    }

    [Fact]
    public async Task The_orchestration_directive_is_stripped_from_the_title_input()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var main = new TextProvider("done");
        var title = new TextProvider("修复登录跳转");
        var (_, runtime) = await SessionAsync(main, title);
        using var disposed = runtime;
        var named = new TaskCompletionSource<(string SessionId, string Title, string Source)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TitleNamed += (sessionId, value, source) => named.TrySetResult((sessionId, value, source));
        var message = OrchestrationDirective.Apply(OrchestrationChoice.Direct, FirstMessage);

        await runtime.RunTurnAsync(message, [], static _ => { }, ct);
        await named.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        var text = MessageText(Assert.Single(Assert.Single(title.Requests).Messages));
        Assert.Contains($"<message>\n{FirstMessage}\n</message>", text, StringComparison.Ordinal);
        Assert.DoesNotContain("<orchestration>", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_skill_invocation_titles_from_its_arguments_not_the_command()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var main = new TextProvider("done");
        var title = new TextProvider("修复登录跳转");
        var (_, runtime) = await SessionAsync(main, title);
        using var disposed = runtime;
        var named = new TaskCompletionSource<(string SessionId, string Title, string Source)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TitleNamed += (sessionId, value, source) => named.TrySetResult((sessionId, value, source));
        var skill = new SkillInvocation("review", "full skill body", FirstMessage, "/review " + FirstMessage);

        await runtime.RunTurnAsync(skill.DisplayText, [], static _ => { }, ct, skill: skill);
        await named.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        var text = MessageText(Assert.Single(Assert.Single(title.Requests).Messages));
        Assert.Contains($"<message>\n{FirstMessage}\n</message>", text, StringComparison.Ordinal);
        Assert.DoesNotContain("/review", text, StringComparison.Ordinal);
        Assert.DoesNotContain("full skill body", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_named_session_syncs_its_cached_source_and_stops_starting_title_tasks()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var main = new TextProvider("done");
        var title = new TextProvider("不应出现");
        var (store, runtime) = await SessionAsync(main, title);
        using var disposed = runtime;
        Assert.True(await ((ISessionCatalog)store).RenameAsync(runtime.SessionId, "外部改名", ct));

        await runtime.RunTurnAsync(FirstMessage, [], static _ => { }, ct);
        await WaitForTitleAttemptAsync(runtime, ct);

        Assert.Empty(title.Requests);
        Assert.Equal(SessionTitleSource.User, runtime.CurrentTitleSource);
        await runtime.RunTurnAsync("第二条消息", [], static _ => { }, ct);
        await WaitForTitleAttemptAsync(runtime, ct);
        Assert.Empty(title.Requests);
    }

    [Fact]
    public async Task A_store_write_refuses_a_source_the_reader_would_not_understand()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var (store, runtime) = await SessionAsync(new TextProvider("done"), new TextProvider("unused"));
        using var disposed = runtime;
        var catalog = (ISessionCatalog)store;

        await Assert.ThrowsAsync<ArgumentException>(
            () => catalog.TryTitleAsync(runtime.SessionId, "名字", SessionTitleSource.User, ct));
        await Assert.ThrowsAsync<ArgumentException>(
            () => catalog.TryTitleAsync(runtime.SessionId, "名字", "derived", ct));

        var row = await store.GetSessionAsync(runtime.SessionId, ct);
        Assert.NotNull(row);
        Assert.Equal(CreationDefault, row.Title);
        Assert.Null(row.TitleSource);
    }

    [Fact]
    public async Task Disposing_the_runtime_cancels_a_blocked_title_request()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var main = new TextProvider("done");
        var title = new TextProvider("不应写入", release: release.Task);
        var (store, runtime) = await SessionAsync(main, title);
        var named = new List<string>();
        runtime.TitleNamed += (sessionId, value, source) => named.Add(sessionId + ":" + source + ":" + value);

        await runtime.RunTurnAsync(FirstMessage, [], static _ => { }, ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        await title.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        runtime.Dispose();

        await title.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Empty(named);
        var row = await store.GetSessionAsync(runtime.SessionId, ct);
        Assert.NotNull(row);
        Assert.Equal(CreationDefault, row.Title);
        Assert.Null(row.TitleSource);
    }

    [Fact]
    public void The_title_cleaner_keeps_the_first_line_and_cuts_on_a_code_point_boundary()
    {
        Assert.Equal("first", SessionTitleGenerator.Clean("\r\n  first \r\nsecond"));
        Assert.Null(SessionTitleGenerator.Clean(" \n\t "));
        Assert.Equal(new string('a', 100), SessionTitleGenerator.Clean(new string('a', 100)));
        Assert.Equal(new string('a', 97) + "...", SessionTitleGenerator.Clean(new string('a', 120)));
        Assert.Equal(new string('a', 96) + "...", SessionTitleGenerator.Clean(new string('a', 96) + "😀tail"));
    }

    [Fact]
    public void The_label_normalizer_keeps_a_colon_and_never_splits_a_surrogate_pair()
    {
        Assert.Equal("Bug: login redirect loop", SessionTitles.Name("Bug: login redirect loop in auth"));
        Assert.Equal(new string('a', 23), SessionTitles.Name(new string('a', 23) + "😀tail"));
    }

    [Fact]
    public async Task A_v31_database_clears_legacy_derived_sources_and_keeps_other_title_sources()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        string derivedId;
        string agentId;
        string userId;
        string unnamedId;
        await using (var store = new SqliteSessionStore(directory))
        {
            derivedId = (await store.CreateAsync(new SessionCreate(directory, "derived placeholder"), ct)).Id;
            agentId = (await store.CreateAsync(new SessionCreate(directory, "generated title"), ct)).Id;
            userId = (await store.CreateAsync(new SessionCreate(directory, "my title"), ct)).Id;
            unnamedId = (await store.CreateAsync(new SessionCreate(directory, CreationDefault), ct)).Id;
        }

        SqliteConnection.ClearAllPools();
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "forge.db")}"))
        {
            await connection.OpenAsync(ct);
            await using var update = connection.CreateCommand();
            update.CommandText = """
                UPDATE sessions SET title_source = 'derived' WHERE id = $derived;
                UPDATE sessions SET title_source = 'agent' WHERE id = $agent;
                UPDATE sessions SET title_source = 'user' WHERE id = $user;
                PRAGMA user_version = 31;
                """;
            update.Parameters.AddWithValue("$derived", derivedId);
            update.Parameters.AddWithValue("$agent", agentId);
            update.Parameters.AddWithValue("$user", userId);
            await update.ExecuteNonQueryAsync(ct);
        }

        SqliteConnection.ClearAllPools();
        await using var upgraded = new SqliteSessionStore(directory);
        var derived = await upgraded.GetSessionAsync(derivedId, ct);
        var agent = await upgraded.GetSessionAsync(agentId, ct);
        var user = await upgraded.GetSessionAsync(userId, ct);
        var unnamed = await upgraded.GetSessionAsync(unnamedId, ct);
        Assert.NotNull(derived);
        Assert.Equal("derived placeholder", derived.Title);
        Assert.Null(derived.TitleSource);
        Assert.NotNull(agent);
        Assert.Equal(SessionTitleSource.Agent, agent.TitleSource);
        Assert.NotNull(user);
        Assert.Equal(SessionTitleSource.User, user.TitleSource);
        Assert.NotNull(unnamed);
        Assert.Null(unnamed.TitleSource);
    }

    [Fact]
    public async Task An_acp_summary_model_generates_the_title_through_a_temporary_acp_session()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new ProviderCatalogFixture();
        var catalog = fixture.Create(
            "http",
            new FixtureProvider("http", "HTTP", ["http-model"]),
            new FixtureProvider(
                "acp",
                "ACP",
                ["acp-model"],
                Protocol: ProviderProtocol.Acp,
                Acp: new AcpProviderConfig("fake-agent", [], new Dictionary<string, string?>(), null, null, null)));
        var store = TempDirectories.Sessions(directory);
        var created = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, CreationDefault), ct);
        var mainUsage = new TokenUsage(5, 1);
        var main = new TextProvider("done", usage: mainUsage);
        await using var agent = new FakeAcpAgent();
        await using var acpHosts = new AcpHostPool(
            _ => (onMessage, token) => AcpClient.ConnectAsync(agent.ClientInput, agent.ClientOutput, "test", onMessage, token));
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => main,
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings(SessionModelId))
            {
                SummaryModel = _ => new ModelSettings("acp-model", ProviderId: "acp"),
                Providers = () => catalog,
                AcpHosts = acpHosts,
            },
            created);
        using var disposed = runtime;
        var named = new TaskCompletionSource<(string SessionId, string Title, string Source)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TitleNamed += (sessionId, value, source) => named.TrySetResult((sessionId, value, source));

        await runtime.RunTurnAsync(FirstMessage, [], static _ => { }, ct);

        var result = await named.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal((runtime.SessionId, "delegated work done", SessionTitleSource.Agent), result);
        Assert.Equal(mainUsage, runtime.ReadRootCounters().Usage);
        var mainRequest = Assert.Single(main.Requests);
        Assert.Equal(new ModelSettings(SessionModelId), mainRequest.Model);
        var recorded = Assert.Single(await ((ISessionUsageStore)store).ListAsync(runtime.SessionId, ct));
        Assert.Equal(SessionUsageSource.Title, recorded.Source);
        Assert.Equal(new TokenUsage(120, 10, 40), recorded.Usage);
        Assert.Equal("acp", recorded.ProviderId);
        Assert.Equal("acp-model", recorded.Model);
    }

    private async Task<(SqliteSessionStore Store, SessionRuntime Runtime)> SessionAsync(
        IChatProvider main,
        IChatProvider title,
        Func<ModelSettings, ModelSettings?>? summary = null,
        string? agentKind = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var store = TempDirectories.Sessions(directory);
        var created = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, CreationDefault) { AgentKind = agentKind },
            ct);
        Assert.Null(created.TitleSource);
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: model => model.Model == SummaryModelId ? title : main,
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings(SessionModelId))
            {
                SummaryModel = summary ?? (_ => new ModelSettings(SummaryModelId)),
            },
            created);
        return (store, runtime);
    }

    private static string MessageText(ChatMessage message) =>
        string.Join("\n", message.Content.OfType<TextBlock>().Select(static block => block.Text));

    private static async Task WaitForTitleAttemptAsync(SessionRuntime runtime, CancellationToken ct)
    {
        if (runtime.PendingTitleTask is { } task)
        {
            await task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    private sealed record SequenceStep(string? Reply = null, Exception? Error = null);

    /// <summary>Answers one scripted reply or failure per request.</summary>
    private sealed class TextProvider(
        string reply,
        Task? release = null,
        Exception? failure = null,
        TokenUsage? usage = null) : IChatProvider
    {
        private readonly Lock requestsLock = new();
        private readonly List<ChatRequest> requests = [];

        public string Id => "scripted";

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<ChatRequest> Requests
        {
            get
            {
                lock (requestsLock)
                {
                    return [.. requests];
                }
            }
        }

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            lock (requestsLock)
            {
                requests.Add(request);
            }

            Entered.TrySetResult();
            if (release is not null)
            {
                try
                {
                    await release.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    Canceled.TrySetResult();
                    throw;
                }
            }

            ct.ThrowIfCancellationRequested();
            if (failure is not null)
            {
                throw failure;
            }

            yield return new TextDelta(reply);
            yield return new MessageCompleted(ChatMessage.Assistant(reply), usage ?? TokenUsage.Empty, StopReason.EndTurn);
        }
    }

    /// <summary>Answers main turns and title requests separately in one scripted session-model provider.</summary>
    private sealed class SessionModelProvider(string mainReply, Func<ChatRequest, SequenceStep> titleStep) : IChatProvider
    {
        private readonly Lock requestsLock = new();
        private readonly List<ChatRequest> requests = [];

        public string Id => "scripted";

        public IReadOnlyList<ChatRequest> TitleRequests
        {
            get
            {
                lock (requestsLock)
                {
                    return [.. requests.Where(IsTitleRequest)];
                }
            }
        }

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            lock (requestsLock)
            {
                requests.Add(request);
            }

            await Task.CompletedTask;
            ct.ThrowIfCancellationRequested();
            var step = IsTitleRequest(request) ? titleStep(request) : new SequenceStep(Reply: mainReply);
            if (step.Error is not null)
            {
                throw step.Error;
            }

            var reply = step.Reply!;
            yield return new TextDelta(reply);
            yield return new MessageCompleted(ChatMessage.Assistant(reply), TokenUsage.Empty, StopReason.EndTurn);
        }

        private static bool IsTitleRequest(ChatRequest request) =>
            request.SystemPrompt.Contains("You name conversations", StringComparison.Ordinal);
    }
}

/// <summary>
/// The automation path through the view: an automation turn must not start a title request or rename the session the
/// automation named.
/// </summary>
[Collection("forge-app-ui")]
public sealed class SessionTitleAutomationTurnTests : IDisposable
{
    private const string CreationDefault = "Nightly triage 11-21 14:00";
    private const string Prompt = "修复登录跳转：src/Auth/Login.cs 里的重定向写错了";

    private readonly string directory = TempDirectories.Create("forge-title-auto-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task An_automation_turn_neither_renames_the_session_nor_starts_title_generation() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        var store = TempDirectories.Sessions(directory);
        var created = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, CreationDefault), CancellationToken.None);
        var provider = new EndTurnProvider();
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => provider,
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model"))
            {
                SummaryModel = _ => new ModelSettings("summary-model"),
            },
            created);
        using var http = new HttpClient();
        var view = new SessionWorkspaceViewModel(
            created,
            runtime,
            checkpoints: null,
            store,
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http));
        var named = new List<string>();
        runtime.TitleNamed += (sessionId, title, source) => named.Add(sessionId + ":" + source + ":" + title);

        var result = await view.RunAutomationTurnAsync(Prompt, LocText.Literal("Nightly triage"), agent: null);

        Assert.Equal(MailboxStatus.Completed, result.Status);
        Assert.Empty(named);
        Assert.Null(runtime.PendingTitleTask);
        var row = await store.GetSessionAsync(runtime.SessionId, CancellationToken.None);
        Assert.NotNull(row);
        Assert.Equal(CreationDefault, row.Title);
        Assert.Null(row.TitleSource);
        var request = Assert.Single(provider.Requests);
        Assert.DoesNotContain("You name conversations", request.SystemPrompt, StringComparison.Ordinal);
    });

    [Fact]
    public Task The_unread_mark_changes_only_the_tab_label_not_the_stored_title_source() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        var store = TempDirectories.Sessions(directory);
        var created = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, CreationDefault), CancellationToken.None);
        using var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => new EndTurnProvider(),
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model"))
            {
                SummaryModel = _ => new ModelSettings("summary-model"),
            },
            created);
        using var http = new HttpClient();
        using var view = new SessionWorkspaceViewModel(
            created,
            runtime,
            checkpoints: null,
            store,
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http));
        var titleChanges = 0;
        var tabTitleChanges = 0;
        view.TitleChanged += (_, _) => titleChanges++;
        view.TabTitleChanged += (_, _) => tabTitleChanges++;

        view.HasUnread = true;
        view.HasUnread = false;

        Assert.Equal(0, titleChanges);
        Assert.Equal(2, tabTitleChanges);
        Assert.Equal(CreationDefault, view.Info.Title);
        Assert.Null(view.Info.TitleSource);
        Assert.Null(runtime.CurrentTitleSource);

        view.Rename("新标题", SessionTitleSource.Agent);

        Assert.Equal(1, titleChanges);
        Assert.Equal(SessionTitleSource.Agent, view.Info.TitleSource);
        Assert.Equal(SessionTitleSource.Agent, runtime.CurrentTitleSource);
        Assert.Equal("新标题", runtime.CurrentTitle);
    });

    /// <summary>Answers every request by ending the turn, recording what the model was sent.</summary>
    private sealed class EndTurnProvider : IChatProvider
    {
        public string Id => "end-turn";

        public List<ChatRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            Requests.Add(request);
            yield return new MessageCompleted(ChatMessage.Assistant("done"), TokenUsage.Empty, StopReason.EndTurn);
        }
    }
}
