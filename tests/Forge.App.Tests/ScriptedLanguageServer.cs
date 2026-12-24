using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Forge.Editor.Lsp;

namespace Forge.App.Tests;

/// <summary>A process whose "executable" is a <see cref="ScriptedServer"/> on the other end of two pipes.</summary>
internal sealed class ScriptedProcess(ScriptedServer server) : LanguageServerProcess(new LanguageServerLaunch("scripted"))
{
    private bool started;

    public override bool IsRunning => started;

    /// <summary>When set, the next start fails like a missing executable (a server that was uninstalled while it ran).</summary>
    public bool FailStart { get; set; }

    public override ProcessStreams Start()
    {
        if (FailStart)
        {
            throw new LanguageServerNotFoundException(Launch.Command);
        }

        started = true;
        return server.Connect();
    }

    /// <summary>A restart is a start at once: the test does not wait for the backoff delay.</summary>
    public override Task<ProcessStreams> RestartAsync(CancellationToken ct = default) => Task.FromResult(Start());

    public override ValueTask StopAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

    public override ValueTask DisposeAsync() => base.DisposeAsync();
}

/// <summary>A process that cannot be started: its executable does not exist.</summary>
internal sealed class MissingProcess(LanguageServerLaunch launch) : LanguageServerProcess(launch)
{
    public override ProcessStreams Start() => throw new LanguageServerNotFoundException(Launch.Command);

    public override ValueTask StopAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

    public override ValueTask DisposeAsync() => base.DisposeAsync();
}

/// <summary>
/// A language server for tests, on the other end of a pipe: it answers the requests the tests make with fixed results, records
/// everything it receives, and sends the client the server-initiated requests a real server sends once the handshake is done
/// (a configuration query and a file-watch registration).
/// </summary>
internal sealed class ScriptedServer
{
    private const string AfterInitialized = """{"jsonrpc":"2.0","id":9000,"method":"workspace/configuration","params":{"items":[{"section":"implicitProjectConfiguration.checkJs"},{"section":"flat.key"},{"section":"missing"}]}}""";

    private const string Registration = """{"jsonrpc":"2.0","id":9001,"method":"client/registerCapability","params":{"registrations":[{"id":"w1","method":"workspace/didChangeWatchedFiles","registerOptions":{"watchers":[{"globPattern":"**/*.cs"},{"globPattern":"C:/pkgs/**","kind":1},{"globPattern":{"baseUri":"file:///c%3A/obj dir","pattern":"**/*.json"}},{"globPattern":{"baseUri":{"uri":"file:///c%3A/ws","name":"ws"},"pattern":"*.sln"}}]}}]}}""";

    private readonly Pipe toServer = new();
    private readonly Pipe toClient = new();
    private readonly ConcurrentQueue<(string Method, JsonElement Params)> received = [];
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> firsts = new();
    private readonly TaskCompletionSource<JsonElement> configurationAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The method this server answers with a JSON-RPC error instead of its fixed result.</summary>
    public string? FailMethod { get; init; }

    /// <summary>The JSON result for <c>textDocument/inlayHint</c>; empty list by default.</summary>
    public string InlayHintResult { get; init; } = "[]";

    /// <summary>The JSON result for <c>inlayHint/resolve</c>; null by default.</summary>
    public string InlayHintResolveResult { get; init; } = "null";

    public Task<JsonElement> ConfigurationAnswer => configurationAnswer.Task;

    public IEnumerable<string> Methods => received.Select(message => message.Method);

    public Task<JsonElement> Received(string method) => First(method).Task;

    public IEnumerable<JsonElement> All(string method) => received.Where(message => message.Method == method).Select(message => message.Params);

    public ProcessStreams Connect()
    {
        _ = Task.Run(RunAsync);
        return new ProcessStreams(toServer.Writer.AsStream(), toClient.Reader.AsStream());
    }

    private TaskCompletionSource<JsonElement> First(string method) =>
        firsts.GetOrAdd(method, static _ => new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously));

    private async Task RunAsync()
    {
        var input = toServer.Reader.AsStream();
        var output = toClient.Writer.AsStream();
        try
        {
            while (await ReadFrameAsync(input) is { } frame)
            {
                var message = frame.RootElement;
                var hasId = message.TryGetProperty("id", out var id);
                if (message.TryGetProperty("method", out var methodElement))
                {
                    var method = methodElement.GetString()!;
                    var parameters = message.TryGetProperty("params", out var p) ? p : default;
                    received.Enqueue((method, parameters));
                    First(method).TrySetResult(parameters);
                    if (hasId)
                    {
                        await WriteAsync(
                            output,
                            method == FailMethod
                                ? $$$"""{"jsonrpc":"2.0","id":{{{id.GetRawText()}}},"error":{"code":-32603,"message":"boom"}}"""
                                : $$"""{"jsonrpc":"2.0","id":{{id.GetRawText()}},"result":{{ResultFor(method)}}}""");
                    }
                    else if (method == "initialized")
                    {
                        await WriteAsync(output, AfterInitialized);
                        await WriteAsync(output, Registration);
                    }
                }
                else if (hasId && id.GetInt32() == 9000)
                {
                    configurationAnswer.TrySetResult(message.GetProperty("result"));
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            // The client closed its end: the test is over.
        }
    }

    private string ResultFor(string method) => method switch
    {
        "initialize" => """{"capabilities":{"textDocumentSync":2,"completionProvider":{"triggerCharacters":["."],"resolveProvider":true},"signatureHelpProvider":{"triggerCharacters":["("],"retriggerCharacters":[","]},"documentHighlightProvider":true,"documentFormattingProvider":true,"workspaceSymbolProvider":true,"inlayHintProvider":{"resolveProvider":true}}}""",
        "textDocument/completion" => """{"isIncomplete":false,"items":[{"label":"Foo","kind":3,"data":{"id":7}}]}""",
        "completionItem/resolve" => """{"label":"Foo","kind":3,"data":{"id":7},"additionalTextEdits":[{"range":{"start":{"line":0,"character":0},"end":{"line":0,"character":0}},"newText":"import { Foo } from './foo';\n"}]}""",
        "textDocument/signatureHelp" => """{"signatures":[{"label":"add(a: number, b: number)","parameters":[{"label":[4,13]},{"label":"b: number"}]}],"activeSignature":0,"activeParameter":1}""",
        "textDocument/documentHighlight" => """[{"range":{"start":{"line":0,"character":6},"end":{"line":0,"character":9}},"kind":2},{"range":{"start":{"line":1,"character":0},"end":{"line":1,"character":3}}}]""",
        "textDocument/formatting" => """[{"range":{"start":{"line":0,"character":0},"end":{"line":0,"character":1}},"newText":"x"}]""",
        "workspace/symbol" => """[{"name":"Widget","kind":5,"containerName":"Ui","location":{"uri":"file:///c%3A/src/Widget.cs","range":{"start":{"line":3,"character":4},"end":{"line":3,"character":10}}}}]""",
        "textDocument/inlayHint" => InlayHintResult,
        "inlayHint/resolve" => InlayHintResolveResult,
        _ => "null",
    };

    private static async Task WriteAsync(Stream output, string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        await output.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
        await output.WriteAsync(body);
        await output.FlushAsync();
    }

    private static async Task<JsonDocument?> ReadFrameAsync(Stream input)
    {
        var header = new StringBuilder();
        var single = new byte[1];
        while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await input.ReadAsync(single) == 0)
            {
                return null;
            }

            header.Append((char)single[0]);
        }

        var length = int.Parse(header.ToString().Split("Content-Length:")[1].Split("\r\n")[0].Trim(), System.Globalization.CultureInfo.InvariantCulture);
        var body = new byte[length];
        await input.ReadExactlyAsync(body);
        return JsonDocument.Parse(body);
    }
}
