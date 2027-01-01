using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.IO.Tools;
using Forge.RunCodeHost;
using Xunit;

namespace Forge.App.Tests;

public sealed class ToolOutputRecoveryTests
{
    private sealed class DumpTool(string answer) : ITool
    {
        public ToolDefinition Definition { get; } = new("dump", "returns a fixed answer", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult(answer));
    }

    private sealed class ErrorDumpTool(string answer) : ITool
    {
        public ToolDefinition Definition { get; } = new("error_dump", "returns a fixed error answer", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult(answer, IsError: true));
    }

    private sealed class SelfBoundedDumpTool(string answer) : ITool
    {
        public ToolDefinition Definition { get; } = new("shaped_dump", "returns a fixed self-bounded answer", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult(answer) { SelfBounded = true });
    }

    private sealed class CapturingProvider(Func<int, ChatMessage> script) : IChatProvider
    {
        public List<ChatRequest> Requests { get; } = [];

        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            Requests.Add(request);
            var message = script(Requests.Count);
            foreach (var block in message.Content)
            {
                if (block is TextBlock text)
                {
                    yield return new TextDelta(text.Text);
                }
            }

            yield return new MessageCompleted(message, TokenUsage.Empty, StopReason.ToolUse);
        }
    }

    private sealed class AskPolicy : IApprovalPolicy
    {
        public ApprovalMode Evaluate(ApprovalRequest request) => ApprovalMode.Ask;
    }

    private sealed class ThrowingApprovalHandler(string message) : IApprovalHandler
    {
        public ValueTask<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken ct) =>
            ValueTask.FromException<ApprovalDecision>(new InvalidOperationException(message));
    }

    private sealed class FailingOutputStore : IToolOutputStore
    {
        public Task<string> SaveAsync(ReadOnlyMemory<byte> content, CancellationToken ct) =>
            throw new IOException("disk full");

        public string CreatePath() => throw new IOException("disk full");
    }

    private static ChatMessage Says(string text) => new(MessageRole.Assistant, [new TextBlock(text)]);

    private static string ToolResultText(ChatRequest request)
    {
        var message = request.Messages.Last(message => message.Role == MessageRole.Tool);
        return string.Join('\n', message.Content.OfType<ToolResultBlock>().SelectMany(block => block.Blocks).OfType<TextBlock>().Select(text => text.Text));
    }

    private static string OutputDirectory(string directory) => Path.Combine(directory, FileToolOutputStore.FolderName);

    private static async Task<CapturingProvider> RunAsync(
        string workspace,
        IToolOutputStore? outputs,
        ITool tool,
        AgentOptions options,
        string arguments = "{}",
        params ITool[] alsoHeld)
    {
        var provider = new CapturingProvider(index => index == 1
            ? new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", tool.Definition.Name, arguments)])
            : Says("done"));
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [tool, .. alsoHeld],
            Layers = new PromptLayers("sys", null, null),
            ToolOutputs = outputs,
            Options = options,
        });
        var root = host.CreateRoot("session-tool-output", workspace);
        await foreach (var _ in host.RunAsync(root, "go", TestContext.Current.CancellationToken))
        {
        }

        return provider;
    }

    [Fact]
    public async Task A_long_script_result_is_saved_whole_instead_of_cut()
    {
        var directory = TempDirectories.Create("forge-spill-script");
        try
        {
            var outputs = new FileToolOutputStore(OutputDirectory(directory));
            var text = string.Concat(Enumerable.Range(1, 6000).Select(index => $"row {index:D5}\n"));
            var code = """return string.Concat(System.Linq.Enumerable.Range(1, 6000).Select(index => $"row {index:D5}\n"));""";
            await using var host = new RunCodeTestHost(directory);
            var runCode = host.CreateTool(new RunCodeEndToEndTests.Registry());

            var provider = await RunAsync(
                directory, outputs, runCode, new AgentOptions(), JsonSerializer.Serialize(new { code }));

            var note = ToolResultText(provider.Requests[1]);
            var expected = "[--- result ---]\n" + text;
            Assert.True(SpillNote.TryParse(note, out var path, out var storedBytes));
            Assert.Equal(OutputText.ByteCount(expected), storedBytes);
            Assert.Equal(expected, await File.ReadAllTextAsync(path, Encoding.UTF8, TestContext.Current.CancellationToken));
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_spilled_result_shows_head_and_tail_with_a_cut_note_and_saved_path()
    {
        var directory = TempDirectories.Create("forge-spill-note");
        try
        {
            var outputs = new FileToolOutputStore(OutputDirectory(directory));
            var lines = Enumerable.Range(1, 500).Select(index => $"line {index:D3} of the dump").ToArray();
            var text = string.Join('\n', lines);

            var provider = await RunAsync(
                directory,
                outputs,
                new DumpTool(text),
                new AgentOptions { Budget = OutputBudget.Create(400, 200) });

            var note = ToolResultText(provider.Requests[1]);
            Assert.True(SpillNote.TryParse(note, out var path, out var storedBytes));
            Assert.Equal(OutputText.ByteCount(text), storedBytes);
            Assert.Equal(text, await File.ReadAllTextAsync(path, Encoding.UTF8, TestContext.Current.CancellationToken));

            // Head and tail are both present, the cut note names the line range and saved path, and no artifact/read_artifact
            // pointer remains.
            Assert.StartsWith("line 001 of the dump\nline 002 of the dump\n", note, StringComparison.Ordinal);
            Assert.EndsWith(lines[^2] + "\n" + lines[^1], note, StringComparison.Ordinal);
            Assert.Contains(" cut (", note, StringComparison.Ordinal);
            Assert.Contains(" of 500 cut (", note, StringComparison.Ordinal);
            Assert.Contains("full output saved to " + path + "]", note, StringComparison.Ordinal);
            Assert.DoesNotContain("read_artifact", note, StringComparison.Ordinal);
            Assert.DoesNotContain("full text: artifact", note, StringComparison.Ordinal);
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_single_long_line_is_cut_at_both_ends_with_part_of_line_note()
    {
        var directory = TempDirectories.Create("forge-spill-long-line");
        try
        {
            var outputs = new FileToolOutputStore(OutputDirectory(directory));
            var text = new string('a', 1000);
            var result = await SpillNote.SpillTextAsync(
                text, OutputBudget.Create(100, 50), outputs, TestContext.Current.CancellationToken);

            Assert.True(SpillNote.TryParse(result, out var path, out var storedBytes));
            Assert.Equal(1000, storedBytes);
            var expectedNote = $"[part of line 1 of 1 cut (900 bytes); full output saved to {path}]";
            Assert.Equal(new string('a', 50) + "\n\n" + expectedNote + "\n\n" + new string('a', 50), result);
            Assert.Equal(text, await File.ReadAllTextAsync(path, Encoding.UTF8, TestContext.Current.CancellationToken));
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_head_that_lands_on_a_line_break_keeps_the_whole_line()
    {
        var directory = TempDirectories.Create("forge-spill-line");
        try
        {
            var outputs = new FileToolOutputStore(OutputDirectory(directory));
            var first = new string('a', 50);
            var tail = new string('b', 200);
            var text = first + "\n" + tail;
            var result = await SpillNote.SpillTextAsync(
                text, OutputBudget.Create(100, 50), outputs, TestContext.Current.CancellationToken);

            Assert.StartsWith(first + "\n\n[", result, StringComparison.Ordinal);
            Assert.Contains("part of line 2 of 2 cut (151 bytes);", result, StringComparison.Ordinal);
            Assert.EndsWith("\n\n" + new string('b', 49), result, StringComparison.Ordinal);
            Assert.True(SpillNote.TryParse(result, out var path, out var storedBytes), result);
            Assert.Equal(OutputText.ByteCount(text), storedBytes);
            var cut = System.Text.RegularExpressions.Regex.Match(result, @"cut \((\d+) bytes?\)");
            Assert.True(cut.Success, result);
            var cutBytes = int.Parse(cut.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(storedBytes - cutBytes <= 100, $"kept {storedBytes - cutBytes} bytes over 100");
            Assert.Equal(text, await File.ReadAllTextAsync(path, Encoding.UTF8, TestContext.Current.CancellationToken));
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_retained_path_with_brackets_and_separator_round_trips()
    {
        var directory = TempDirectories.Create("forge-spill-path");
        try
        {
            var outputs = new FileToolOutputStore(Path.Combine(directory, "out[1] · dir", FileToolOutputStore.FolderName));
            var text = new string('p', 300);
            var result = await SpillNote.SpillTextAsync(
                text, OutputBudget.Create(100, 10), outputs, TestContext.Current.CancellationToken);

            Assert.True(SpillNote.TryParse(result, out var path, out var storedBytes), result);
            Assert.Contains("out[1] · dir", path, StringComparison.Ordinal);
            Assert.Equal(300, storedBytes);
            Assert.Equal(text, await File.ReadAllTextAsync(path, Encoding.UTF8, TestContext.Current.CancellationToken));
            Assert.True(SpillNote.TryParse(
                $"[--- full output saved to {path} · partial · 11 bytes kept ---]",
                out var partialPath,
                out var partialBytes), path);
            Assert.Equal(path, partialPath);
            Assert.Equal(300, partialBytes);
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_spill_preview_cuts_utf8_on_character_boundaries()
    {
        var directory = TempDirectories.Create("forge-spill-utf8");
        try
        {
            var outputs = new FileToolOutputStore(OutputDirectory(directory));
            var text = string.Concat(Enumerable.Repeat("你", 10));

            var result = await SpillNote.SpillTextAsync(
                text, OutputBudget.Create(25, 8), outputs, TestContext.Current.CancellationToken);

            Assert.DoesNotContain('\uFFFD', result);
            Assert.False(HasLoneSurrogate(result));
            Assert.StartsWith("你你你你\n\n[part of line 1 of 1 cut (6 bytes); full output saved to ", result, StringComparison.Ordinal);
            Assert.EndsWith("\n\n你你你你", result, StringComparison.Ordinal);
            Assert.True(SpillNote.TryParse(result, out var path, out var storedBytes));
            Assert.Equal(30, storedBytes);
            Assert.Equal(text, await File.ReadAllTextAsync(path, Encoding.UTF8, TestContext.Current.CancellationToken));
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_multi_megabyte_result_is_saved_whole_and_previewed_with_bounded_buffers()
    {
        var directory = TempDirectories.Create("forge-spill-megabyte");
        try
        {
            var outputs = new FileToolOutputStore(OutputDirectory(directory));
            var lines = Enumerable.Range(1, 30_000).Select(index => $"line {index:D5} " + new string('x', 80)).ToArray();
            var text = string.Join('\n', lines);

            var result = await SpillNote.SpillTextAsync(
                text, OutputBudget.Create(400, 200), outputs, TestContext.Current.CancellationToken);

            Assert.True(SpillNote.TryParse(result, out var path, out var storedBytes), result);
            Assert.Equal(OutputText.ByteCount(text), storedBytes);
            Assert.Equal(text, await File.ReadAllTextAsync(path, Encoding.UTF8, TestContext.Current.CancellationToken));
            Assert.StartsWith(lines[0] + "\n" + lines[1] + "\n", result, StringComparison.Ordinal);
            Assert.Contains(" of 30000 cut (", result, StringComparison.Ordinal);
            Assert.EndsWith(lines[^2] + "\n" + lines[^1], result, StringComparison.Ordinal);
            Assert.True(OutputText.ByteCount(result) < 2_000, $"preview took {OutputText.ByteCount(result)} bytes");
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task The_preview_never_cuts_an_emoji_in_half()
    {
        var directory = TempDirectories.Create("forge-spill-surrogate");
        try
        {
            var outputs = new FileToolOutputStore(OutputDirectory(directory));
            const string emoji = "\U0001F600";
            var answer = new string('a', 48) + emoji + new string('b', 500);

            var provider = await RunAsync(
                directory,
                outputs,
                new DumpTool(answer),
                new AgentOptions { Budget = OutputBudget.Create(100, 50) });

            var result = ToolResultText(provider.Requests[1]);
            Assert.False(HasLoneSurrogate(result));
            Assert.DoesNotContain('\uFFFD', result);
            Assert.DoesNotContain(emoji, result, StringComparison.Ordinal);
            Assert.StartsWith(new string('a', 48) + "\n\n[", result, StringComparison.Ordinal);
            Assert.EndsWith(new string('b', 50), result, StringComparison.Ordinal);
            Assert.True(SpillNote.TryParse(result, out var path, out var storedBytes));
            Assert.Equal(OutputText.ByteCount(answer), storedBytes);
            Assert.Equal(answer, await File.ReadAllTextAsync(path, Encoding.UTF8, TestContext.Current.CancellationToken));
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_result_under_the_threshold_reaches_the_model_untouched()
    {
        var directory = TempDirectories.Create("forge-spill-small");
        try
        {
            var outputs = new FileToolOutputStore(OutputDirectory(directory));

            var provider = await RunAsync(
                directory,
                outputs,
                new DumpTool("short answer"),
                new AgentOptions { Budget = OutputBudget.Create(400, 200) });

            Assert.Equal("short answer", ToolResultText(provider.Requests[1]));
            Assert.False(Directory.Exists(OutputDirectory(directory)) && Directory.EnumerateFiles(OutputDirectory(directory)).Any());
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task By_default_the_inline_limit_is_one_number_for_saving_and_for_read_paging()
    {
        var directory = TempDirectories.Create("forge-default-spill");
        try
        {
            var outputs = new FileToolOutputStore(OutputDirectory(directory));
            var answer = string.Join('\n', Enumerable.Range(1, 200).Select(index => $"row {index:D3} ".PadRight(99, 'z')));
            File.WriteAllText(Path.Combine(directory, "big.txt"), answer);

            var dumped = await RunAsync(directory, outputs, new DumpTool(answer), new AgentOptions());
            var read = await RunAsync(directory, outputs, new Forge.IO.Tools.ReadTool(), new AgentOptions(), """{"path":"big.txt"}""");

            Assert.Equal(answer, ToolResultText(dumped.Requests[1]));
            Assert.Equal(answer, ToolResultText(read.Requests[1]));

            // 600 lines (~60 KB): past the same byte limit. The unbound result saves whole to a retained file; the read pages
            // at that limit and names where to continue, so one setting governs both.
            var longAnswer = string.Join('\n', Enumerable.Range(1, 600).Select(index => $"row {index:D3} ".PadRight(99, 'z')));
            File.WriteAllText(Path.Combine(directory, "long.txt"), longAnswer);
            var spilled = await RunAsync(directory, outputs, new DumpTool(longAnswer), new AgentOptions());
            Assert.True(SpillNote.TryParse(ToolResultText(spilled.Requests[1]), out var path, out var stored));
            Assert.Equal(OutputText.ByteCount(longAnswer), stored);
            Assert.Equal(longAnswer, await File.ReadAllTextAsync(path, Encoding.UTF8, TestContext.Current.CancellationToken));

            var page = ToolResultText((await RunAsync(
                directory, outputs, new Forge.IO.Tools.ReadTool(), new AgentOptions(), """{"path":"long.txt"}""")).Requests[1]);
            Assert.Contains("next: read {\"path\":\"long.txt\",", page, StringComparison.Ordinal);
            Assert.DoesNotContain("full output saved to", page, StringComparison.Ordinal);
            Assert.DoesNotContain("row 600 ", page, StringComparison.Ordinal);
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_long_directory_listing_is_trimmed_by_the_tool_to_the_loop_budget_and_not_spilled()
    {
        var directory = TempDirectories.Create("forge-spill-list");
        try
        {
            var outputs = new FileToolOutputStore(OutputDirectory(directory));
            for (var index = 0; index < 300; index++)
            {
                File.WriteAllText(Path.Combine(directory, $"file{index:D3}.txt"), "x");
            }

            var provider = await RunAsync(
                directory,
                outputs,
                new FindTool(),
                new AgentOptions { Budget = OutputBudget.Create(400, 100) },
                """{"glob":"*.txt","path":"."}""");

            var note = ToolResultText(provider.Requests[1]);
            Assert.True(OutputText.ByteCount(note) <= 400, $"bytes {OutputText.ByteCount(note)}");
            Assert.True(OutputText.LineCount(note) <= 100, $"lines {OutputText.LineCount(note)}");
            Assert.Contains("[--- truncated", note, StringComparison.Ordinal);
            Assert.Contains("of 300 entries", note, StringComparison.Ordinal);
            Assert.DoesNotContain("file299.txt", note, StringComparison.Ordinal);
            Assert.False(SpillNote.TryParse(note, out _, out _), note);
            Assert.False(
                Directory.Exists(OutputDirectory(directory)) && Directory.EnumerateFiles(OutputDirectory(directory)).Any(),
                "a self-trimmed listing must not create a spill file");
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_self_bounded_result_is_not_cut_or_saved_a_second_time_by_the_loop()
    {
        var directory = TempDirectories.Create("forge-self-bounded");
        try
        {
            var outputs = new FileToolOutputStore(OutputDirectory(directory));
            var text = string.Join('\n', Enumerable.Range(1, 500).Select(index => $"shaped line {index:D3}"));

            var provider = await RunAsync(
                directory,
                outputs,
                new SelfBoundedDumpTool(text),
                new AgentOptions { Budget = OutputBudget.Create(400, 200) });

            Assert.Equal(text, ToolResultText(provider.Requests[1]));
            Assert.False(
                Directory.Exists(OutputDirectory(directory)) && Directory.EnumerateFiles(OutputDirectory(directory)).Any(),
                "the loop must trust the tool's own output handling");
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_spilled_result_is_read_back_whole_through_read_pages_outside_the_workspace()
    {
        var directory = TempDirectories.Create("forge-spill-readback");
        try
        {
            var outputs = new FileToolOutputStore(OutputDirectory(directory));
            var lines = Enumerable.Range(1, 6_000).Select(index => $"row {index:D5}").ToArray();
            var text = string.Join('\n', lines);

            var provider = await RunAsync(directory, outputs, new DumpTool(text), new AgentOptions());
            var note = ToolResultText(provider.Requests[1]);
            Assert.True(SpillNote.TryParse(note, out var path, out var stored), note);
            Assert.Equal(OutputText.ByteCount(text), stored);

            var collected = new List<string>(lines.Length);
            var read = new Forge.IO.Tools.ReadTool();
            var offset = 1;
            var complete = false;
            for (var pageNumber = 0; pageNumber < 10; pageNumber++)
            {
                var result = await read.InvokeAsync(
                    new ToolCall(
                        "read",
                        "read",
                        JsonSerializer.Serialize(new { path, offset, limit = 2_000 })),
                    new ToolContext("session", directory),
                    TestContext.Current.CancellationToken);
                Assert.False(result.IsError, result.Content);
                Assert.True(result.SelfBounded);
                var page = result.Content.Split('\n');
                var pointer = Array.FindIndex(
                    page,
                    line => line.StartsWith("[--- ", StringComparison.Ordinal) && line.Contains("next: read", StringComparison.Ordinal));
                if (pointer < 0)
                {
                    collected.AddRange(page);
                    complete = true;
                    break;
                }

                collected.AddRange(page.Take(pointer - 1));
                var match = System.Text.RegularExpressions.Regex.Match(
                    page[pointer],
                    "\"offset\":(\\d+)");
                Assert.True(match.Success, page[pointer]);
                offset = int.Parse(
                    match.Groups[1].Value,
                    CultureInfo.InvariantCulture);
            }

            Assert.True(complete, "the read pager did not reach the end of the saved file");
            Assert.Equal(text, string.Join('\n', collected));
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_long_script_result_hard_capped_by_transport_is_spilled_as_that_bounded_result()
    {
        var directory = TempDirectories.Create("forge-spill-runcode-cap");
        try
        {
            var outputs = new FileToolOutputStore(OutputDirectory(directory));
            await using var host = new RunCodeTestHost(directory);
            var runCode = host.CreateTool(
                new RunCodeEndToEndTests.Registry(),
                new RunCodeProxyOptions
                {
                    Execution = new Forge.Plugin.Sdk.CodeExecutionOptions { MaxResultBytes = 256 },
                });

            var provider = await RunAsync(
                directory,
                outputs,
                runCode,
                new AgentOptions { Budget = OutputBudget.Create(120, 200) },
                JsonSerializer.Serialize(new { code = "return new string('x', 5_000);" }));

            var note = ToolResultText(provider.Requests[1]);
            Assert.True(SpillNote.TryParse(note, out var path, out var stored), note);
            Assert.True(stored <= 256, $"the transport cap saved {stored} bytes");
            var saved = await File.ReadAllTextAsync(path, Encoding.UTF8, TestContext.Current.CancellationToken);
            Assert.StartsWith("[--- result ---]\n", saved, StringComparison.Ordinal);
            Assert.Contains("result truncated", saved, StringComparison.Ordinal);
            Assert.Equal(saved.IndexOf("result truncated", StringComparison.Ordinal), saved.LastIndexOf("result truncated", StringComparison.Ordinal));
            Assert.Equal(stored, OutputText.ByteCount(saved));
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public void A_shell_full_output_fact_line_names_the_retained_file()
    {
        var directory = TempDirectories.Create("forge-shell-note-parse");
        try
        {
            var store = new FileToolOutputStore(OutputDirectory(directory));
            var path = store.CreatePath();
            File.WriteAllText(path, "full output");
            Assert.True(SpillNote.TryParse($"[--- full output saved to {path} ---]", out var parsed, out var stored));
            Assert.Equal(path, parsed);
            Assert.Equal(11, stored);
            Assert.True(SpillNote.TryParse(
                $"[--- full output saved to {path} · partial · 11 bytes kept ---]", out parsed, out stored));
            Assert.Equal(path, parsed);
            Assert.Equal(11, stored);

            var elsewhere = Path.Combine(directory, "elsewhere");
            Directory.CreateDirectory(elsewhere);
            var forged = Path.Combine(elsewhere, "tool_0123456789ab");
            File.WriteAllText(forged, "x");
            Assert.False(SpillNote.TryParse($"[--- full output saved to {forged} ---]", out _, out _));

            var shellDirectory = Path.Combine(directory, "shell");
            Directory.CreateDirectory(shellDirectory);
            var forgedShell = Path.Combine(shellDirectory, "tool_0123456789ab");
            File.WriteAllText(forgedShell, "x");
            Assert.False(SpillNote.TryParse($"[--- full output saved to {forgedShell} ---]", out _, out _));
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    /// <summary>
    /// A script's call ledger is harness annotation, not tool output: a result long enough to spill keeps it whole after the
    /// cut view, so the calls that did not succeed - the lines a reader needs - are never the ones a preview cuts.
    /// </summary>
    [Fact]
    public async Task A_spilled_script_result_keeps_its_whole_call_ledger_after_the_cut_view()
    {
        var directory = TempDirectories.Create("forge-spill-ledger");
        try
        {
            var outputs = new FileToolOutputStore(OutputDirectory(directory));
            var echo = new RunCodeEndToEndTests.RecordingTool("echo", ToolSideEffect.ReadOnly, arguments => "echo:" + arguments);
            var code = """
                await Tools.CallExternalAsync("echo", new { path = "src/secret.cs" });
                await Tools.CallExternalAsync("echo", new { path = "src/a.cs" });
                return string.Concat(System.Linq.Enumerable.Range(1, 6000).Select(index => $"row {index:D5}\n"));
                """;
            await using var host = new RunCodeTestHost(
                directory,
                (sessionId, request, ct) => ValueTask.FromResult(
                    request.ArgumentsJson.Contains("secret", StringComparison.Ordinal)
                        ? ApprovalDecision.Deny
                        : ApprovalDecision.Allow));
            var runCode = host.CreateTool(new RunCodeEndToEndTests.Registry(echo));

            var provider = await RunAsync(
                directory,
                outputs,
                runCode,
                new AgentOptions(),
                JsonSerializer.Serialize(new { code }),
                echo);

            var note = ToolResultText(provider.Requests[1]);
            Assert.True(SpillNote.TryParse(note, out _, out _), note);
            Assert.EndsWith(
                "[--- calls 2 total · 1 denied ---]\n"
                + "#1 echo · denied · src/secret.cs — The main program denied 'echo'.\n"
                + "#2 echo · ok · src/a.cs",
                note,
                StringComparison.Ordinal);
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task An_error_result_over_the_budget_is_saved_like_any_other_output()
    {
        var directory = TempDirectories.Create("forge-spill-error");
        try
        {
            var outputs = new FileToolOutputStore(OutputDirectory(directory));
            var text = string.Join('\n', Enumerable.Range(1, 200).Select(index => $"error line {index:D3} " + new string('e', 80)));

            var provider = await RunAsync(
                directory,
                outputs,
                new ErrorDumpTool(text),
                new AgentOptions { Budget = OutputBudget.Create(400, 200) });

            var result = ToolResultText(provider.Requests[1]);
            var block = Assert.Single(
                Assert.Single(provider.Requests[1].Messages, message => message.Role == MessageRole.Tool)
                    .Content.OfType<ToolResultBlock>());
            Assert.True(block.IsError);
            Assert.True(SpillNote.TryParse(result, out var path, out var storedBytes));
            Assert.Equal(OutputText.ByteCount(text), storedBytes);
            Assert.Contains("full output saved to " + path + "]", result, StringComparison.Ordinal);
            Assert.DoesNotContain(text, result, StringComparison.Ordinal);
            Assert.Equal(text, await File.ReadAllTextAsync(path, Encoding.UTF8, TestContext.Current.CancellationToken));
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_result_without_an_output_store_is_still_bounded_and_names_the_save_failure()
    {
        var directory = TempDirectories.Create("forge-spill-no-store");
        try
        {
            var text = string.Join('\n', Enumerable.Range(1, 60).Select(index => $"no-store line {index:D3} " + new string('n', 60)));

            var provider = await RunAsync(
                directory,
                null,
                new DumpTool(text),
                new AgentOptions { Budget = OutputBudget.Create(300, 120) });

            var result = ToolResultText(provider.Requests[1]);
            Assert.False(SpillNote.TryParse(result, out _, out _));
            Assert.Contains("full output could not be saved: no output store is configured", result, StringComparison.Ordinal);
            Assert.DoesNotContain("full output saved to", result, StringComparison.Ordinal);
            Assert.DoesNotContain(text, result, StringComparison.Ordinal);
            Assert.StartsWith("no-store line 001 ", result, StringComparison.Ordinal);
            Assert.True(OutputText.ByteCount(result) < OutputText.ByteCount(text));
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_result_over_only_the_line_limit_is_still_saved_and_bounded()
    {
        var directory = TempDirectories.Create("forge-spill-lines");
        try
        {
            var outputs = new FileToolOutputStore(OutputDirectory(directory));
            // 2,001 one-byte lines fit the byte budget and cross only the line limit.
            var text = string.Join('\n', Enumerable.Repeat("x", 2_001));

            var provider = await RunAsync(
                directory,
                outputs,
                new DumpTool(text),
                new AgentOptions { Budget = OutputBudget.Create(50_000, 1_000) });

            var result = ToolResultText(provider.Requests[1]);
            Assert.True(SpillNote.TryParse(result, out var path, out var storedBytes));
            Assert.Equal(OutputText.ByteCount(text), storedBytes);
            Assert.Contains(" of 2001 cut (", result, StringComparison.Ordinal);
            Assert.Equal(1_003, OutputText.LineCount(result));
            Assert.True(OutputText.ByteCount(result) < OutputText.ByteCount(text));
            Assert.Equal(text, await File.ReadAllTextAsync(path, Encoding.UTF8, TestContext.Current.CancellationToken));
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task An_exception_escaping_a_batched_call_is_saved_like_any_other_error()
    {
        var directory = TempDirectories.Create("forge-spill-batch-error");
        try
        {
            var outputs = new FileToolOutputStore(OutputDirectory(directory));
            var message = new string('e', 2_000);
            var provider = new CapturingProvider(index => index == 1
                ? new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "dump", "{}")])
                : Says("done"));
            using var host = new AgentHost(new AgentHostOptions
            {
                Providers = _ => provider,
                Tools = [new DumpTool("never reached")],
                Layers = new PromptLayers("sys", null, null),
                ToolOutputs = outputs,
                Policy = new AskPolicy(),
                ApprovalHandler = new ThrowingApprovalHandler(message),
                Options = new AgentOptions { Budget = OutputBudget.Create(400, 200) },
            });
            var root = host.CreateRoot("session-tool-output", directory);
            await foreach (var _ in host.RunAsync(root, "go", TestContext.Current.CancellationToken))
            {
            }

            var result = ToolResultText(provider.Requests[1]);
            var block = Assert.Single(
                Assert.Single(provider.Requests[1].Messages, entry => entry.Role == MessageRole.Tool)
                    .Content.OfType<ToolResultBlock>());
            Assert.True(block.IsError);
            Assert.True(SpillNote.TryParse(result, out var path, out var storedBytes), result);
            Assert.Equal(OutputText.ByteCount(message), storedBytes);
            Assert.Equal(message, await File.ReadAllTextAsync(path, Encoding.UTF8, TestContext.Current.CancellationToken));
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_failed_output_store_still_returns_a_bounded_view_naming_the_failure()
    {
        var directory = TempDirectories.Create("forge-spill-store-failure");
        try
        {
            var text = string.Join('\n', Enumerable.Range(1, 80).Select(index => $"store-failure line {index:D3} " + new string('f', 60)));

            var provider = await RunAsync(
                directory,
                new FailingOutputStore(),
                new DumpTool(text),
                new AgentOptions { Budget = OutputBudget.Create(300, 120) });

            var result = ToolResultText(provider.Requests[1]);
            Assert.False(SpillNote.TryParse(result, out _, out _));
            Assert.Contains("full output could not be saved: disk full", result, StringComparison.Ordinal);
            Assert.DoesNotContain("full output saved to", result, StringComparison.Ordinal);
            Assert.StartsWith("store-failure line 001 ", result, StringComparison.Ordinal);
            Assert.DoesNotContain(text, result, StringComparison.Ordinal);
            Assert.True(OutputText.ByteCount(result) < OutputText.ByteCount(text));
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public void Retained_output_files_are_swept_after_seven_days_and_only_generated_names_are_touched()
    {
        var directory = TempDirectories.Create("forge-tool-output-retention");
        try
        {
            Directory.CreateDirectory(directory);
            var now = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
            var store = new FileToolOutputStore(directory, new ManualTimeProvider(TimeSpan.FromHours(1), now));
            var old = Path.Combine(directory, "tool_000000000001");
            var fresh = Path.Combine(directory, "tool_000000000002");
            var alien = Path.Combine(directory, "notes.txt");
            File.WriteAllText(old, "old");
            File.WriteAllText(fresh, "fresh");
            File.WriteAllText(alien, "keep");
            File.SetLastWriteTimeUtc(old, now.UtcDateTime - TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1));
            File.SetLastWriteTimeUtc(fresh, now.UtcDateTime - TimeSpan.FromDays(6));
            File.SetLastWriteTimeUtc(alien, now.UtcDateTime - TimeSpan.FromDays(30));

            store.SweepExpired();

            Assert.False(File.Exists(old));
            Assert.True(File.Exists(fresh));
            Assert.True(File.Exists(alien));
            Assert.False(SpillNote.TryParse(
                $"[part of line 1 of 1 cut (1 byte); full output saved to {alien}]", out _, out _));
            Assert.False(SpillNote.TryParse(
                $"[part of line 1 of 1 cut (1 byte); full output saved to {old}]", out _, out _));
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    private static bool HasLoneSurrogate(string text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            if (char.IsHighSurrogate(text[index]))
            {
                if (index + 1 >= text.Length || !char.IsLowSurrogate(text[index + 1]))
                {
                    return true;
                }

                index++;
            }
            else if (char.IsLowSurrogate(text[index]))
            {
                return true;
            }
        }

        return false;
    }
}
