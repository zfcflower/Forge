using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What a spilled tool result says about itself and how it is read back. The failure these pin down is asymmetric: the cut
/// itself costs nothing to get wrong, while a model that cannot reach the tail of a 500 KB log either re-runs the command or
/// reasons from a fragment - so the note has to carry the real counts and the next call, and the reader has to address lines.
/// </summary>
public sealed class ToolOutputRecoveryTests
{
    private sealed class DumpTool(string answer) : ITool
    {
        public ToolDefinition Definition { get; } = new("dump", "returns a fixed answer", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult(answer));
    }

    /// <summary>Answers from a script and keeps every request it was given, so a test can read the history the model saw.</summary>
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

    private static ChatMessage CallsTool(string id, string name) => new(
        MessageRole.Assistant,
        [new ToolCallBlock(id, name, "{}")]);

    private static ChatMessage Says(string text) => new(MessageRole.Assistant, [new TextBlock(text)]);

    /// <summary>The text of the tool message the second request carried - what the model actually sees of the call.</summary>
    private static string ToolResultText(ChatRequest request)
    {
        var message = request.Messages.Last(message => message.Role == MessageRole.Tool);
        return string.Join('\n', message.Content.OfType<ToolResultBlock>().SelectMany(block => block.Blocks).OfType<TextBlock>().Select(text => text.Text));
    }

    private static async Task<CapturingProvider> RunAsync(
        string workspace,
        IArtifactStore artifacts,
        ITool tool,
        AgentOptions options,
        string arguments = "{}",
        params ITool[] alsoHeld)
    {
        var provider = new CapturingProvider(index => index == 1
            ? new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", tool.Definition.Name, arguments)])
            : Says("done"));
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [tool, .. alsoHeld],
            Layers = new PromptLayers("sys", null, null),
            Artifacts = artifacts,
            Options = options,
        });
        var root = host.CreateRoot("session-tool-output", workspace);
        await foreach (var _ in host.RunAsync(root, "go", TestContext.Current.CancellationToken))
        {
        }

        return provider;
    }

    [Fact]
    public async Task A_long_script_result_is_spilled_whole_instead_of_cut()
    {
        var directory = TempDirectories.Create("forge-spill-script");
        try
        {
            var artifacts = TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));
            var text = string.Concat(Enumerable.Range(1, 6000).Select(index => $"row {index:D5}\n"));
            var (host, client) = await FakeExtensionHost.ConnectAsync(
                _ => Task.FromResult(new Forge.Plugin.Sdk.CodeExecutionResult(text)),
                (_, _) => ValueTask.FromResult(ApprovalDecision.Allow));
            await using (host)
            await using (client)
            {
                var runCode = client.CreateRunCodeTool(new RunCodeEndToEndTests.Registry());

                var provider = await RunAsync(
                    directory, artifacts, runCode, new AgentOptions(), """{"code":"return rows;"}""");

                var note = ToolResultText(provider.Requests[1]);
                Assert.True(SpillNote.TryParse(note, out var artifactId, out var storedChars));
                Assert.Equal(text.Length, storedChars);
                var whole = await new ReadArtifactTool(artifacts, OutputBudget.DefaultInlineChars).InvokeAsync(
                    new ToolCall("c2", ReadArtifactTool.Name, $$"""{"artifactId":"{{artifactId}}","offset":5999,"limit":2}"""),
                    new ToolContext("session-tool-output", directory),
                    TestContext.Current.CancellationToken);
                Assert.Contains("6000→row 06000", whole.Content, StringComparison.Ordinal);
            }
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    // forge-core/R7
    [Fact]
    public async Task A_spilled_result_names_what_it_kept_and_the_call_that_reads_the_tail()
    {
        var directory = TempDirectories.Create("forge-spill-note");
        try
        {
            var artifacts = TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));
            var lines = Enumerable.Range(1, 500).Select(index => $"line {index:D3} of the dump").ToArray();
            var text = string.Join('\n', lines);

            var provider = await RunAsync(
                directory,
                artifacts,
                new DumpTool(text),
                new AgentOptions { Budget = OutputBudget.Create(400, 200) });

            var note = ToolResultText(provider.Requests[1]);

            // The real numbers: 500 lines, the whole length, and the byte window as characters (the unit the threshold uses).
            Assert.Contains($"of {text.Length.ToString("N0", CultureInfo.InvariantCulture)} characters", note, StringComparison.Ordinal);
            Assert.Contains(" · 500 lines · ", note, StringComparison.Ordinal);
            Assert.Contains("kept 100 + 100 of ", note, StringComparison.Ordinal);
            Assert.True(SpillNote.TryParse(note, out var artifactId, out var storedChars));
            Assert.Equal(text.Length, storedChars);
            Assert.Contains($"next: read_artifact {{\"artifactId\":\"{artifactId}\",\"offset\":-400}}", note, StringComparison.Ordinal);

            // One call, no paging: the last five lines, numbered the way `read` numbers them.
            var tail = await new ReadArtifactTool(artifacts, OutputBudget.DefaultInlineChars).InvokeAsync(
                new ToolCall("c2", ReadArtifactTool.Name, $$"""{"artifactId":"{{artifactId}}","offset":-5,"limit":5}"""),
                new ToolContext("session-tool-output", directory),
                TestContext.Current.CancellationToken);

            Assert.False(tail.IsError);
            var body = tail.Content.Split('\n').Where(line => line.Contains('→', StringComparison.Ordinal)).ToArray();
            Assert.Equal(
                [$"496→{lines[495]}", $"497→{lines[496]}", $"498→{lines[497]}", $"499→{lines[498]}", $"500→{lines[499]}"],
                body);
            Assert.Contains("the artifact ends here", tail.Content, StringComparison.Ordinal);
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_byte_offset_is_refused_with_the_line_count()
    {
        var directory = TempDirectories.Create("forge-spill-offset");
        try
        {
            var artifacts = TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));
            var info = await artifacts.PutAsync(
                "session-tool-output",
                "dump",
                Encoding.UTF8.GetBytes("alpha\nbeta\ngamma\n"),
                TestContext.Current.CancellationToken);

            var result = await new ReadArtifactTool(artifacts, OutputBudget.DefaultInlineChars).InvokeAsync(
                new ToolCall("c1", ReadArtifactTool.Name, $$"""{"artifactId":"{{info.Id}}","offset":20000}"""),
                new ToolContext("session-tool-output", directory),
                TestContext.Current.CancellationToken);

            Assert.True(result.IsError);
            Assert.Contains("has 3 lines; offset 20000 is past the end", result.Content, StringComparison.Ordinal);
            Assert.Contains("Offsets are lines", result.Content, StringComparison.Ordinal);
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_chinese_artifact_is_counted_in_characters_so_one_call_covers_what_it_spilled()
    {
        var directory = TempDirectories.Create("forge-spill-utf8");
        try
        {
            var artifacts = TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));
            var line = new string('中', 20_000);
            var info = await artifacts.PutAsync(
                "session-tool-output",
                "dump",
                Encoding.UTF8.GetBytes(line + "\nsecond line\n"),
                TestContext.Current.CancellationToken);

            var result = await new ReadArtifactTool(artifacts, OutputBudget.DefaultInlineChars).InvokeAsync(
                new ToolCall("c1", ReadArtifactTool.Name, $$"""{"artifactId":"{{info.Id}}"}"""),
                new ToolContext("session-tool-output", directory),
                TestContext.Current.CancellationToken);

            Assert.False(result.IsError);

            // 20,000 Chinese characters fit one answer budget now that the window counts characters: the same call that was cut
            // at 10,666 characters (32,000 bytes) brings the whole line, and no character is ever split by the cut.
            Assert.DoesNotContain('\uFFFD', result.Content);
            Assert.False(HasLoneSurrogate(result.Content));
            var printed = result.Content.Split('\n').Single(entry => entry.StartsWith("1→", StringComparison.Ordinal));
            Assert.Equal(line, printed[2..]);
            Assert.DoesNotContain("column=", result.Content, StringComparison.Ordinal);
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
            var artifacts = TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));
            // The head boundary lands on the low half of the pair: a naive cut sends a lone surrogate to the provider.
            var answer = new string('a', 24) + "😀" + new string('b', 500);

            var provider = await RunAsync(
                directory,
                artifacts,
                new DumpTool(answer),
                new AgentOptions { Budget = OutputBudget.Create(100, 50) });

            var text = ToolResultText(provider.Requests[1]);
            Assert.False(HasLoneSurrogate(text));
            Assert.DoesNotContain("😀", text, StringComparison.Ordinal);
            Assert.Contains(
                $"kept 24 + 25 of {answer.Length.ToString("N0", CultureInfo.InvariantCulture)} characters",
                text,
                StringComparison.Ordinal);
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
            var artifacts = TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));

            var provider = await RunAsync(
                directory,
                artifacts,
                new DumpTool("short answer"),
                new AgentOptions { Budget = OutputBudget.Create(400, 200) });

            Assert.Equal("short answer", ToolResultText(provider.Requests[1]));
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    // forge-core/R7
    [Fact]
    public async Task By_default_the_inline_limit_is_one_number_for_spilling_and_for_read_paging()
    {
        var directory = TempDirectories.Create("forge-default-spill");
        try
        {
            var artifacts = TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));
            // 20,000 characters: under the default 32,000 inline limit, so neither the dump nor the read is cut at all.
            var answer = string.Join('\n', Enumerable.Range(1, 200).Select(index => $"row {index:D3} ".PadRight(99, 'z')));
            File.WriteAllText(Path.Combine(directory, "big.txt"), answer);

            var dumped = await RunAsync(directory, artifacts, new DumpTool(answer), new AgentOptions());
            var read = await RunAsync(directory, artifacts, new Forge.IO.Tools.ReadTool(), new AgentOptions(), """{"path":"big.txt"}""");

            Assert.Equal(answer, ToolResultText(dumped.Requests[1]));
            Assert.Equal(answer, ToolResultText(read.Requests[1]));

            // 40,000 characters: past the same limit. The unbound result spills whole to an artifact; the read pages at
            // exactly that limit and names where to continue, so one setting governs both and a read never becomes an artifact.
            var longAnswer = string.Join('\n', Enumerable.Range(1, 400).Select(index => $"row {index:D3} ".PadRight(99, 'z')));
            File.WriteAllText(Path.Combine(directory, "long.txt"), longAnswer);
            var spilled = await RunAsync(directory, artifacts, new DumpTool(longAnswer), new AgentOptions());
            Assert.True(SpillNote.TryParse(ToolResultText(spilled.Requests[1]), out _, out var stored));
            Assert.Equal(longAnswer.Length, stored);

            var page = ToolResultText((await RunAsync(
                directory, artifacts, new Forge.IO.Tools.ReadTool(), new AgentOptions(), """{"path":"long.txt"}""")).Requests[1]);
            Assert.Contains("next: read {\"path\":\"long.txt\",", page, StringComparison.Ordinal);
            Assert.DoesNotContain("[truncated: kept", page, StringComparison.Ordinal);
            Assert.DoesNotContain("row 400 ", page, StringComparison.Ordinal);
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_long_directory_listing_spills_whole_instead_of_being_cut_by_the_tool()
    {
        var directory = TempDirectories.Create("forge-spill-list");
        try
        {
            var artifacts = TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));
            for (var index = 0; index < 300; index++)
            {
                File.WriteAllText(Path.Combine(directory, $"file{index:D3}.txt"), "x");
            }

            // `find` no longer carries its own 32,000-character cut: the loop spills the complete listing at the configured
            // limit, so the artifact still holds the paths a preview had to drop.
            var provider = await RunAsync(
                directory,
                artifacts,
                new FindTool(),
                new AgentOptions { Budget = OutputBudget.Create(400, 100) },
                """{"pattern":"*.txt","path":".","limit":1000}""");

            var note = ToolResultText(provider.Requests[1]);
            Assert.DoesNotContain("output cut after", note, StringComparison.Ordinal);
            Assert.True(SpillNote.TryParse(note, out var artifactId, out var stored));
            Assert.True(stored > 3_000, $"the artifact kept {stored} characters - the tool cut the listing");

            var whole = await new ReadArtifactTool(artifacts, OutputBudget.DefaultInlineChars).InvokeAsync(
                new ToolCall("c2", ReadArtifactTool.Name, $$"""{"artifactId":"{{artifactId}}"}"""),
                new ToolContext("session-tool-output", directory),
                TestContext.Current.CancellationToken);
            Assert.False(whole.IsError, whole.Content);
            Assert.Contains("file000.txt", whole.Content, StringComparison.Ordinal);
            Assert.Contains("file299.txt", whole.Content, StringComparison.Ordinal);
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_line_longer_than_the_window_continues_inside_that_line()
    {
        var directory = TempDirectories.Create("forge-spill-column");
        try
        {
            var artifacts = TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));
            var line = new string('a', 100_000);
            var info = await artifacts.PutAsync(
                "session-tool-output",
                "dump",
                Encoding.UTF8.GetBytes(line + "\nsecond line\n"),
                TestContext.Current.CancellationToken);
            var tool = new ReadArtifactTool(artifacts, OutputBudget.DefaultInlineChars);

            var head = await tool.InvokeAsync(
                new ToolCall("c1", ReadArtifactTool.Name, $$"""{"artifactId":"{{info.Id}}"}"""),
                new ToolContext("session-tool-output", directory),
                TestContext.Current.CancellationToken);

            Assert.False(head.IsError);
            var first = head.Content.Split('\n').Single(entry => entry.StartsWith("1→", StringComparison.Ordinal));
            Assert.Equal(line[..32_000], first[2..]);
            Assert.Contains("\"offset\":1,\"column\":32000}", head.Content, StringComparison.Ordinal);

            // The pointer it printed is the one that works: the line's own remainder, not "the line after it".
            var rest = await tool.InvokeAsync(
                new ToolCall("c2", ReadArtifactTool.Name, $$"""{"artifactId":"{{info.Id}}","offset":1,"column":32000}"""),
                new ToolContext("session-tool-output", directory),
                TestContext.Current.CancellationToken);

            Assert.False(rest.IsError);
            var second = rest.Content.Split('\n').Single(entry => entry.StartsWith("1→", StringComparison.Ordinal));
            // The window's own description rides the header fact; the artifact's line carries the artifact's text alone.
            Assert.Equal("1→" + line[32_000..64_000], second);
            Assert.Contains(
                $"[--- artifact '{info.Id}' · 2 lines · {info.SizeBytes.ToString("N0", CultureInfo.InvariantCulture)} bytes"
                + " · window starts at character 32,000 of line 1 ---]",
                rest.Content,
                StringComparison.Ordinal);
            Assert.Contains("\"offset\":1,\"column\":64000}", rest.Content, StringComparison.Ordinal);
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_column_past_the_end_of_its_line_is_refused()
    {
        var directory = TempDirectories.Create("forge-spill-column-past");
        try
        {
            var artifacts = TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));
            var info = await artifacts.PutAsync(
                "session-tool-output",
                "dump",
                Encoding.UTF8.GetBytes("0123456789\nnext\n"),
                TestContext.Current.CancellationToken);

            var result = await new ReadArtifactTool(artifacts, OutputBudget.DefaultInlineChars).InvokeAsync(
                new ToolCall("c1", ReadArtifactTool.Name, $$"""{"artifactId":"{{info.Id}}","offset":1,"column":20}"""),
                new ToolContext("session-tool-output", directory),
                TestContext.Current.CancellationToken);

            Assert.True(result.IsError);
            Assert.Contains("Column 20 is past the end of line 1, which has 10 characters", result.Content, StringComparison.Ordinal);
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_window_that_ends_exactly_at_its_line_offers_no_dead_pointer()
    {
        var directory = TempDirectories.Create("forge-spill-exact");
        try
        {
            var artifacts = TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));
            // Exactly one character budget of text plus the terminator: the whole line fits, so the answer ends with no pointer
            // at all - a `column=32000` here would address the position past the line's own end.
            var info = await artifacts.PutAsync(
                "session-tool-output",
                "dump",
                Encoding.UTF8.GetBytes(new string('b', 32_000) + "\n"),
                TestContext.Current.CancellationToken);

            var result = await new ReadArtifactTool(artifacts, OutputBudget.DefaultInlineChars).InvokeAsync(
                new ToolCall("c1", ReadArtifactTool.Name, $$"""{"artifactId":"{{info.Id}}"}"""),
                new ToolContext("session-tool-output", directory),
                TestContext.Current.CancellationToken);

            Assert.False(result.IsError);
            Assert.DoesNotContain("column=", result.Content, StringComparison.Ordinal);
            Assert.DoesNotContain("next:", result.Content, StringComparison.Ordinal);
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_column_that_lands_on_the_line_terminator_is_refused()
    {
        var directory = TempDirectories.Create("forge-spill-column-end");
        try
        {
            var artifacts = TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));
            var info = await artifacts.PutAsync(
                "session-tool-output",
                "dump",
                Encoding.UTF8.GetBytes("0123456789\nnext\n"),
                TestContext.Current.CancellationToken);

            var result = await new ReadArtifactTool(artifacts, OutputBudget.DefaultInlineChars).InvokeAsync(
                new ToolCall("c1", ReadArtifactTool.Name, $$"""{"artifactId":"{{info.Id}}","offset":1,"column":10}"""),
                new ToolContext("session-tool-output", directory),
                TestContext.Current.CancellationToken);

            Assert.True(result.IsError);
            Assert.Contains("Column 10 is past the end of line 1, which has 10 characters", result.Content, StringComparison.Ordinal);
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_bare_carriage_return_is_content_and_its_column_works()
    {
        var directory = TempDirectories.Create("forge-spill-cr");
        try
        {
            var artifacts = TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));
            // A progress bar's carriage return sits past the first window: the pointer must count it as content, or the
            // answer would print a column its own next call refuses.
            var info = await artifacts.PutAsync(
                "session-tool-output",
                "dump",
                Encoding.UTF8.GetBytes(new string('x', 32_000) + '\r' + new string('y', 10) + '\n'),
                TestContext.Current.CancellationToken);
            var tool = new ReadArtifactTool(artifacts, OutputBudget.DefaultInlineChars);

            var head = await tool.InvokeAsync(
                new ToolCall("c1", ReadArtifactTool.Name, $$"""{"artifactId":"{{info.Id}}"}"""),
                new ToolContext("session-tool-output", directory),
                TestContext.Current.CancellationToken);

            Assert.False(head.IsError);
            Assert.Contains("\"offset\":1,\"column\":32000}", head.Content, StringComparison.Ordinal);

            var rest = await tool.InvokeAsync(
                new ToolCall("c2", ReadArtifactTool.Name, $$"""{"artifactId":"{{info.Id}}","offset":1,"column":32000}"""),
                new ToolContext("session-tool-output", directory),
                TestContext.Current.CancellationToken);

            Assert.False(rest.IsError);
            var first = rest.Content.Split('\n').Single(entry => entry.StartsWith("1→", StringComparison.Ordinal));
            Assert.EndsWith("yyyyyyyyyy", first, StringComparison.Ordinal);
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    /// <summary>
    /// A script's call ledger is harness annotation, not tool output: a result long enough to spill keeps it whole after the
    /// receipt, so the calls that did not succeed - the lines a reader needs - are never the ones a preview cuts.
    /// </summary>
    // forge-core/R7, forge-host-client/R8
    [Fact]
    public async Task A_spilled_script_result_keeps_its_whole_call_ledger_after_the_receipt()
    {
        var directory = TempDirectories.Create("forge-spill-ledger");
        try
        {
            var artifacts = TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));
            var text = string.Concat(Enumerable.Range(1, 6000).Select(index => $"row {index:D5}\n"));
            var echo = new RunCodeEndToEndTests.RecordingTool("echo", ToolSideEffect.ReadOnly, arguments => "echo:" + arguments);
            var (host, client) = await FakeExtensionHost.ConnectAsync(
                async run =>
                {
                    try
                    {
                        await run.CallAsync("echo", """{"path":"src/secret.cs"}""");
                    }
                    catch (Exception)
                    {
                        // The denied call throws where the script called it; the run goes on and returns its answer.
                    }

                    await run.CallAsync("echo", """{"path":"src/a.cs"}""");
                    return new Forge.Plugin.Sdk.CodeExecutionResult(text);
                },
                (request, _) => ValueTask.FromResult(
                    request.ArgumentsJson.Contains("secret", StringComparison.Ordinal)
                        ? ApprovalDecision.Deny
                        : ApprovalDecision.Allow));
            await using (host)
            await using (client)
            {
                var runCode = client.CreateRunCodeTool(new RunCodeEndToEndTests.Registry(echo));

                var provider = await RunAsync(
                    directory,
                    artifacts,
                    runCode,
                    new AgentOptions(),
                    """{"code":"await Tools.CallAsync(\"echo\", new { path = \"src/a.cs\" });"}""",
                    echo);

                var note = ToolResultText(provider.Requests[1]);

                // Spilled, and the ledger survived the cut: the header's count, the number of the call that did not succeed,
                // and that call's line are all after the receipt, in call order.
                Assert.True(SpillNote.TryParse(note, out _, out _), note);
                Assert.EndsWith(
                    "[--- calls 2 total · 1 denied ---]\n"
                    + "#1 echo · denied · src/secret.cs — The main program denied 'echo'.\n"
                    + "#2 echo · ok · src/a.cs",
                    note,
                    StringComparison.Ordinal);
            }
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