using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Logging;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The cache probe is silent at the default log level and emits one bounded diagnostic line when debug logging is active:
/// changing the offered tools between two requests names the tool change and the stripped missed tokens.
/// </summary>
[Collection(ForgeLogCollection.Name)]
public sealed class PromptCacheProbeLogTests
{
    private const string BaseUrl = "https://gateway.example/v1";

    private static HttpResponseMessage Answer(string usage) =>
        FakeSse.Ok(FakeSse.Body(
        [
            FakeSse.Frame("""{"type":"message_start","message":{""" + "\"usage\":" + usage + "}}"),
            FakeSse.Frame("""{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""),
            FakeSse.Frame("""{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ok"}}"""),
            FakeSse.Frame("""{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":3}}"""),
            FakeSse.Frame("""{"type":"message_stop"}"""),
        ]));

    private static async Task<IReadOnlyList<(string Category, LogLevel Level, string Message)>> RunToolChangeAsync(LogLevel minimum)
    {
        var factory = new CapturingLoggerFactory(minimum);
        using var logging = ForgeLog.Use(factory);
        var handler = new FakeSse.Handler(attempt => attempt == 1
            ? Answer("""{"input_tokens":1000,"cache_creation_input_tokens":9000,"cache_creation":{"ephemeral_5m_input_tokens":9000}}""")
            : Answer("""{"input_tokens":10000,"cache_read_input_tokens":0,"cache_creation_input_tokens":0}"""));
        using var http = new HttpClient(handler);
        var provider = new AnthropicProvider(new ProviderConfig("probe", "anthropic", BaseUrl, "k"), http);
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            CacheDiagnostics = static _ => { },
        });
        host.ReplaceExternalTools([new NamedTool("alpha")]);
        var root = host.CreateRoot("session-cache-probe", Directory.GetCurrentDirectory());

        await foreach (var _ in host.RunAsync(root, "first turn", TestContext.Current.CancellationToken))
        {
        }

        host.ReplaceExternalTools([new NamedTool("beta")]);
        await foreach (var _ in host.RunAsync(root, "second turn", TestContext.Current.CancellationToken))
        {
        }

        return factory.Snapshot();
    }

    [Fact]
    public async Task Debug_level_logs_the_changed_tools_and_missed_tokens_without_prompt_text()
    {
        var lines = await RunToolChangeAsync(LogLevel.Debug);
        var line = Assert.Single(
            lines,
            static entry => entry.Category == "cache" && entry.Level == LogLevel.Debug);

        Assert.Equal(
            "[cache] miss session=session-cache-probe step=2 model=/default#Off missed=10000 read=0 write=0 "
            + "reason=tools-changed detail=+beta -alpha",
            line.Message);
        Assert.DoesNotContain("first turn", line.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("second turn", line.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("prompt", line.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Info_level_emits_no_cache_miss_diagnostic()
    {
        var lines = await RunToolChangeAsync(LogLevel.Information);

        Assert.DoesNotContain(lines, static entry => entry.Category == "cache");
        Assert.DoesNotContain(lines, static entry => entry.Message.Contains("reason=", StringComparison.Ordinal));
    }

    [Fact]
    public void ObserveIfEnabled_does_not_touch_the_tracker_unless_debug_logging_is_enabled()
    {
        var tracker = new PromptCacheProbe.Tracker();
        var request = new ChatRequest("sys", [], [ChatMessage.User("hi")], new ModelSettings("model"));

        using (ForgeLog.Use(new CapturingLoggerFactory(LogLevel.Information)))
        {
            Assert.Null(tracker.ObserveIfEnabled("session-info", request));
        }

        Assert.Equal(0, tracker.Count);
        using (ForgeLog.Use(new CapturingLoggerFactory(LogLevel.Debug)))
        {
            Assert.NotNull(tracker.ObserveIfEnabled("session-debug", request));
        }

        Assert.Equal(1, tracker.Count);
    }

    private sealed class NamedTool(string name) : ITool
    {
        public ToolDefinition Definition { get; } = new(name, name + " tool", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class CapturingLoggerFactory(LogLevel minimum) : ILoggerFactory
    {
        private readonly Lock gate = new();
        private readonly List<(string Category, LogLevel Level, string Message)> lines = [];

        public IReadOnlyList<(string Category, LogLevel Level, string Message)> Snapshot()
        {
            lock (gate)
            {
                return [.. lines];
            }
        }

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this, categoryName, minimum);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private void Add(string category, LogLevel level, string message)
        {
            lock (gate)
            {
                lines.Add((category, level, message));
            }
        }

        private sealed class CapturingLogger(CapturingLoggerFactory owner, string category, LogLevel minimum) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= minimum;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel))
                {
                    return;
                }

                owner.Add(category, logLevel, formatter(state, exception));
            }
        }
    }
}
