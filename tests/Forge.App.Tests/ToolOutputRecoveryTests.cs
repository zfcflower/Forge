using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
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

    /// <summary>Every tool result text of one request, in call order.</summary>
    private static string[] ToolResults(ChatRequest request)
    {
        var message = request.Messages.Last(message => message.Role == MessageRole.Tool);
        return message.Content.OfType<ToolResultBlock>()
            .Select(block => string.Join('\n', block.Blocks.OfType<TextBlock>().Select(text => text.Text)))
            .ToArray();
    }

    private async Task<CapturingProvider> RunAsync(string workspace, IArtifactStore artifacts, ITool tool, AgentOptions options, string arguments = "{}")
    {
        var provider = new CapturingProvider(index => index == 1
            ? new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", tool.Definition.Name, arguments)])
            : Says("done"));
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [tool],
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
                var whole = await new ReadArtifactTool(artifacts).InvokeAsync(
                    new ToolCall("c2", ReadArtifactTool.Name, $$"""{"artifact_id":"{{artifactId}}","offset":5999,"limit":2}"""),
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
                new AgentOptions { ArtifactThresholdChars = 400, ArtifactPreviewChars = 200 });

            var note = ToolResultText(provider.Requests[1]);

            // The real numbers: 500 lines, the whole length, and the byte window as characters (the unit the threshold uses).
            Assert.Contains($"of {text.Length.ToString("N0", CultureInfo.InvariantCulture)} characters", note, StringComparison.Ordinal);
            Assert.Contains(" · 500 lines · ", note, StringComparison.Ordinal);
            Assert.Contains("kept 100 + 100 of ", note, StringComparison.Ordinal);
            Assert.True(SpillNote.TryParse(note, out var artifactId, out var storedChars));
            Assert.Equal(text.Length, storedChars);
            Assert.Contains($"next: read_artifact {{\"artifact_id\":\"{artifactId}\",\"offset\":-400}}", note, StringComparison.Ordinal);

            // One call, no paging: the last five lines, numbered the way `read` numbers them.
            var tail = await new ReadArtifactTool(artifacts).InvokeAsync(
                new ToolCall("c2", ReadArtifactTool.Name, $$"""{"artifact_id":"{{artifactId}}","offset":-5,"limit":5}"""),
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

            var result = await new ReadArtifactTool(artifacts).InvokeAsync(
                new ToolCall("c1", ReadArtifactTool.Name, $$"""{"artifact_id":"{{info.Id}}","offset":20000}"""),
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
    public async Task A_window_that_ends_inside_a_chinese_character_is_still_text()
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

            var result = await new ReadArtifactTool(artifacts).InvokeAsync(
                new ToolCall("c1", ReadArtifactTool.Name, $$"""{"artifact_id":"{{info.Id}}"}"""),
                new ToolContext("session-tool-output", directory),
                TestContext.Current.CancellationToken);

            Assert.False(result.IsError);

            // 32,000 bytes hold 10,666 whole characters; the two bytes of the next one are dropped, not replaced.
            Assert.DoesNotContain('\uFFFD', result.Content);
            Assert.False(HasLoneSurrogate(result.Content));
            var first = result.Content.Split('\n').Single(line => line.StartsWith("1→", StringComparison.Ordinal));
            Assert.Equal(10_666, first.Length - 2);
            Assert.Contains("continue with offset=1, column=10666", result.Content, StringComparison.Ordinal);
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
                new AgentOptions { ArtifactThresholdChars = 100, ArtifactPreviewChars = 50 });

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
                new AgentOptions { ArtifactThresholdChars = 400, ArtifactPreviewChars = 200 });

            Assert.Equal("short answer", ToolResultText(provider.Requests[1]));
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task One_batch_divides_the_turn_budget_and_the_next_turn_starts_over()
    {
        var directory = TempDirectories.Create("forge-turn-budget");
        try
        {
            var artifacts = TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));
            // 1,200 lines of a fixed width: each read wants 32,000 characters and has to settle for its share.
            var lines = Enumerable.Range(1, 1_200).Select(index => $"line {index:D4} " + new string('x', 88)).ToArray();
            var text = string.Join('\n', lines);
            File.WriteAllText(Path.Combine(directory, "a.txt"), text);
            File.WriteAllText(Path.Combine(directory, "b.txt"), text);

            var provider = new CapturingProvider(index => index switch
            {
                1 => new ChatMessage(
                    MessageRole.Assistant,
                    [
                        new ToolCallBlock("c1", "read", "{\"path\":\"a.txt\"}"),
                        new ToolCallBlock("c2", "read", "{\"path\":\"b.txt\"}"),
                    ]),
                3 => new ChatMessage(
                    MessageRole.Assistant,
                    [new ToolCallBlock("c3", "read", "{\"path\":\"a.txt\"}")]),
                _ => Says("done"),
            });
            var host = new AgentHost(new AgentHostOptions
            {
                Providers = _ => provider,
                Tools = [new Forge.IO.Tools.ReadTool()],
                Layers = new PromptLayers("sys", null, null),
                Artifacts = artifacts,
                Options = new AgentOptions
                {
                    ArtifactThresholdChars = 32_000,
                    ArtifactPreviewChars = 2_000,
                    TurnToolOutputTokens = 2_500,
                },
            });
            var root = host.CreateRoot("session-turn-budget", directory);
            await foreach (var _ in host.RunAsync(root, "go", TestContext.Current.CancellationToken))
            {
            }

            // A second turn: the account is per turn, so this is where a reset shows up.
            await foreach (var _ in host.RunAsync(root, "again", TestContext.Current.CancellationToken))
            {
            }

            // Turn 1: two calls in one batch, so the turn's 10,000 characters are split between them - each sees the same
            // 5,000 whether it finishes first or second.
            var shared = ToolResults(provider.Requests[1]);
            Assert.Equal(2, shared.Length);
            Assert.All(shared, result =>
            {
                Assert.InRange(result.Length, 4_000, 5_400);
                Assert.Contains("Continue with offset=", result, StringComparison.Ordinal);
                Assert.DoesNotContain("full text: artifact", result, StringComparison.Ordinal);
            });
            Assert.Contains(lines[0], shared[0], StringComparison.Ordinal);
            Assert.Contains(lines[0], shared[1], StringComparison.Ordinal);

            // Turn 2: the account starts at zero again, so one call gets the whole 10,000 rather than the spent floor.
            var alone = ToolResults(provider.Requests[3]).Single();
            Assert.InRange(alone.Length, 9_000, 10_400);
            Assert.True(alone.Length > shared[0].Length);
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task By_default_a_long_result_of_a_tool_that_does_not_bound_itself_is_spilled_and_a_long_read_is_not()
    {
        var directory = TempDirectories.Create("forge-default-spill");
        try
        {
            var artifacts = TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));
            // 20,000 characters: past the 16,000 spill threshold, inside the 32,000 a read pages at.
            var answer = string.Join('\n', Enumerable.Range(1, 200).Select(index => $"row {index:D3} ".PadRight(99, 'z')));
            File.WriteAllText(Path.Combine(directory, "big.txt"), answer);

            var dumped = await RunAsync(directory, artifacts, new DumpTool(answer), new AgentOptions());
            var read = await RunAsync(directory, artifacts, new Forge.IO.Tools.ReadTool(), new AgentOptions(), """{"path":"big.txt"}""");

            Assert.True(SpillNote.TryParse(ToolResultText(dumped.Requests[1]), out _, out var stored));
            Assert.Equal(answer.Length, stored);
            var page = ToolResultText(read.Requests[1]);
            Assert.DoesNotContain("[truncated: kept", page, StringComparison.Ordinal);
            Assert.Contains("row 200 ", page, StringComparison.Ordinal);
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task The_turn_budget_is_spent_in_tokens_so_the_same_characters_in_Chinese_leave_less_room()
    {
        // 12,000 characters of Latin cost about 3,000 tokens and of Chinese about 7,500 (the loop's own estimate), so after the
        // same first read a Chinese-heavy turn has spent most of its 10,000 tokens and a Latin one still has most of them.
        async Task<int> SecondReadLengthAsync(char filler)
        {
            var directory = TempDirectories.Create("forge-turn-budget-tokens");
            try
            {
                var artifacts = TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));
                File.WriteAllText(
                    Path.Combine(directory, "first.txt"),
                    string.Join('\n', Enumerable.Range(1, 120).Select(_ => new string(filler, 100))));
                File.WriteAllText(
                    Path.Combine(directory, "big.txt"),
                    string.Join('\n', Enumerable.Range(1, 1_200).Select(index => $"line {index:D4} " + new string('x', 88))));
                var provider = new CapturingProvider(index => index switch
                {
                    1 => new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "read", "{\"path\":\"first.txt\"}")]),
                    2 => new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c2", "read", "{\"path\":\"big.txt\"}")]),
                    _ => Says("done"),
                });
                var host = new AgentHost(new AgentHostOptions
                {
                    Providers = _ => provider,
                    Tools = [new Forge.IO.Tools.ReadTool()],
                    Layers = new PromptLayers("sys", null, null),
                    Artifacts = artifacts,
                    Options = new AgentOptions { TurnToolOutputTokens = 10_000 },
                });
                await foreach (var _ in host.RunAsync(host.CreateRoot("session-turn-budget-tokens", directory), "go", TestContext.Current.CancellationToken))
                {
                }

                return ToolResults(provider.Requests[2]).Single().Length;
            }
            finally
            {
                TempDirectories.Delete(directory);
            }
        }

        var afterLatin = await SecondReadLengthAsync('a');
        var afterChinese = await SecondReadLengthAsync('字');

        Assert.InRange(afterLatin, 24_000, 28_500);
        Assert.InRange(afterChinese, 7_000, 10_500);
    }

    [Fact]
    public async Task Reading_an_artifact_back_takes_only_the_room_the_turn_has_left()
    {
        var directory = TempDirectories.Create("forge-artifact-room");
        try
        {
            var artifacts = TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));
            var text = string.Join('\n', Enumerable.Range(1, 400).Select(index => $"line {index:D3} ".PadRight(100, 'y')));
            var info = await artifacts.PutAsync("session-artifact-room", "dump", Encoding.UTF8.GetBytes(text), TestContext.Current.CancellationToken);
            var tool = new ReadArtifactTool(artifacts);
            var call = new ToolCall("c1", ReadArtifactTool.Name, $$"""{"artifact_id":"{{info.Id}}"}""");

            var roomy = await tool.InvokeAsync(call, new ToolContext("session-artifact-room", directory), TestContext.Current.CancellationToken);
            var spent = await tool.InvokeAsync(
                call,
                new ToolContext("session-artifact-room", directory) { InlineBudgetChars = 4_000 },
                TestContext.Current.CancellationToken);

            // 101 bytes a line: 316 lines fit the 32,000-byte window, 39 fit the 4,000 the spent turn leaves.
            Assert.Contains("Shown lines 1–316 of 400. Continue with offset=317.", roomy.Content, StringComparison.Ordinal);
            Assert.Contains("Shown lines 1–39 of 400. Continue with offset=40.", spent.Content, StringComparison.Ordinal);
        }
        finally
        {
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task A_spent_turn_budget_lowers_the_spill_threshold()
    {
        var directory = TempDirectories.Create("forge-turn-spill");
        try
        {
            var artifacts = TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));
            var answer = string.Join('\n', Enumerable.Range(1, 400).Select(index => $"row {index:D3} " + new string('y', 44)));

            var provider = await RunAsync(
                directory,
                artifacts,
                new DumpTool(answer),
                new AgentOptions
                {
                    ArtifactThresholdChars = 32_000,
                    ArtifactPreviewChars = 2_000,
                    TurnToolOutputTokens = 1_250,
                });

            // 20,000 characters with 5,000 of turn room left: below the configured threshold but past what the turn can
            // afford, so it still goes to an artifact and keeps the real counts.
            var text = ToolResultText(provider.Requests[1]);
            Assert.True(SpillNote.TryParse(text, out _, out var stored));
            Assert.Equal(answer.Length, stored);
            Assert.Contains("kept 1,000 + 1,000 of ", text, StringComparison.Ordinal);
            Assert.True(text.Length < answer.Length);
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
            var tool = new ReadArtifactTool(artifacts);

            var head = await tool.InvokeAsync(
                new ToolCall("c1", ReadArtifactTool.Name, $$"""{"artifact_id":"{{info.Id}}"}"""),
                new ToolContext("session-tool-output", directory),
                TestContext.Current.CancellationToken);

            Assert.False(head.IsError);
            var first = head.Content.Split('\n').Single(entry => entry.StartsWith("1→", StringComparison.Ordinal));
            Assert.Equal(line[..32_000], first[2..]);
            Assert.Contains("continue with offset=1, column=32000", head.Content, StringComparison.Ordinal);

            // The pointer it printed is the one that works: the line's own remainder, not "the line after it".
            var rest = await tool.InvokeAsync(
                new ToolCall("c2", ReadArtifactTool.Name, $$"""{"artifact_id":"{{info.Id}}","offset":1,"column":32000}"""),
                new ToolContext("session-tool-output", directory),
                TestContext.Current.CancellationToken);

            Assert.False(rest.IsError);
            var second = rest.Content.Split('\n').Single(entry => entry.StartsWith("1→", StringComparison.Ordinal));
            Assert.Equal("1→…" + line[32_000..64_000], second);
            Assert.Contains("continue with offset=1, column=64000", rest.Content, StringComparison.Ordinal);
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

            var result = await new ReadArtifactTool(artifacts).InvokeAsync(
                new ToolCall("c1", ReadArtifactTool.Name, $$"""{"artifact_id":"{{info.Id}}","offset":1,"column":20}"""),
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
            // 32,000 characters plus the terminator: the byte window stops one byte short of the end, so nothing is left to
            // continue - and printing `column=32000` would point past the line's own end.
            var info = await artifacts.PutAsync(
                "session-tool-output",
                "dump",
                Encoding.UTF8.GetBytes(new string('b', 32_000) + "\n"),
                TestContext.Current.CancellationToken);

            var result = await new ReadArtifactTool(artifacts).InvokeAsync(
                new ToolCall("c1", ReadArtifactTool.Name, $$"""{"artifact_id":"{{info.Id}}"}"""),
                new ToolContext("session-tool-output", directory),
                TestContext.Current.CancellationToken);

            Assert.False(result.IsError);
            Assert.Contains("Line 1 ends exactly at this window.", result.Content, StringComparison.Ordinal);
            Assert.DoesNotContain("column=", result.Content, StringComparison.Ordinal);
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

            var result = await new ReadArtifactTool(artifacts).InvokeAsync(
                new ToolCall("c1", ReadArtifactTool.Name, $$"""{"artifact_id":"{{info.Id}}","offset":1,"column":10}"""),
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
            var tool = new ReadArtifactTool(artifacts);

            var head = await tool.InvokeAsync(
                new ToolCall("c1", ReadArtifactTool.Name, $$"""{"artifact_id":"{{info.Id}}"}"""),
                new ToolContext("session-tool-output", directory),
                TestContext.Current.CancellationToken);

            Assert.False(head.IsError);
            Assert.Contains("continue with offset=1, column=32000", head.Content, StringComparison.Ordinal);

            var rest = await tool.InvokeAsync(
                new ToolCall("c2", ReadArtifactTool.Name, $$"""{"artifact_id":"{{info.Id}}","offset":1,"column":32000}"""),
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
