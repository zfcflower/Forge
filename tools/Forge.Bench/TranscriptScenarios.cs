using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Markup.Xaml.Templates;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.App.Views;

namespace Forge.Bench;

/// <summary>
/// The transcript list on a real Avalonia window, with a synthetic conversation of N turns (each: a user message, an agent
/// card with a markdown reply and six tool rows). It compares the two panels the list can use: the default virtualizing
/// panel and a plain <c>StackPanel</c>. <c>open</c> is the time from handing the list its items until the second frame after
/// has been presented; <c>scroll</c> is one jump of the scroll position to each of eight offsets across the extent, each
/// followed by a presented frame. Both run on the same window size, so the numbers are comparable with each other only.
/// Run with <c>--filter transcript.</c> (the Avalonia platform is set up once per process, so not together with the composer scenarios).
/// </summary>
internal static partial class TranscriptScenarios
{
    private static readonly int[] TurnCounts = [20, 100, 400];

    public static IEnumerable<BenchScenario> Create(Fixtures fixtures)
    {
        foreach (var turns in TurnCounts)
        {
            foreach (var stack in new[] { "stack", "virtual" })
            {
                yield return Open(turns, stack);
                yield return Scroll(turns, stack);
            }

            // The app's panel (keeps its first visible row in place) on its own, and the app as it is: that panel with the
            // follower and content anchor attached (paused), which must not fight the jumps.
            yield return Scroll(turns, "anchored");
            yield return Open(turns, "pinned");
            yield return Scroll(turns, "pinned");
        }

        // One agentic turn is one round of hundreds of rows: what the list realizes when such a round is on screen.
        yield return Open(LongTurns, "pinned", "long");
        yield return Scroll(LongTurns, "pinned", "long");

        yield return BarLayout();
        yield return BarRenderRunning();
        yield return BarRenderStatic();
        yield return BarStream();
        yield return BarAttach();

        foreach (var scenario in AnchorScenarios().Concat(FrameScenarios()))
        {
            yield return scenario;
        }

        foreach (var scenario in PrefetchScenarios(fixtures))
        {
            yield return scenario;
        }

        yield return MarkdownRender();
    }

    /// <summary>
    /// A long final reply rendered through the real chat view: the blocks, their layout and the retained heap after the first
    /// frames. The retained heap is what makes a Markdown reply cost memory in a long conversation.
    /// </summary>
    private static BenchScenario MarkdownRender()
    {
        var reply = new StringBuilder();
        for (var i = 0; i < 60; i++)
        {
            reply.Append("Paragraph ").Append(i)
                .Append(": the agent's reply with `inline code`, a **bold** word and a [link](https://example.com/a/b) that wraps over a couple of lines in the transcript column. ")
                .Append("The quick brown fox jumps over the lazy dog and keeps going for a while.\n\n");
        }

        var text = reply.ToString();
        return new BenchScenario(
            "transcript.markdown.render",
            "transcript",
            Heavy: false,
            PrepareAsync: async cancellationToken =>
            {
                var rig = await Rig.GetAsync(cancellationToken).ConfigureAwait(false);
                var model = await Rig.PrepareMarkdownAsync(text).ConfigureAwait(false);
                return new BenchCase
                {
                    Warmup = 1,
                    Iterations = 5,
                    ProcessWideAllocation = true,
                    Note = "60-block reply rendered through ChatMarkdownView: first layout + two frames, retained heap after GC",
                    Run = async _ =>
                    {
                        var (ms, retainedKb, blocks, runs) = await rig.RenderMarkdownAsync(model).ConfigureAwait(false);
                        return new OpResult(
                            Items: blocks,
                            Signature: runs,
                            Observation: $"{blocks} realized blocks, {runs} runs, retained {retainedKb:F1} KB, layout {ms:F1} ms");
                    },
                };
            });
    }

    /// <summary>
    /// The duration bar's LOD, priced per repaint: a running turn redraws its bar every 33 ms, and each redraw lays the whole
    /// step list out again (the active step grew, the rest shrank). 120 steps is the turn the layout's own rules are sized for.
    /// One call here is one repaint's geometry, and its allocation is what that repaint hands the GC.
    /// </summary>
    private static BenchScenario BarLayout() =>
        new(
            "transcript.steps.bar-layout",
            "transcript",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var durations = new double[120];
                var flags = new byte[120];
                for (var index = 0; index < durations.Length; index++)
                {
                    durations[index] = index % 7 == 0 ? 2400 : 90 + index;
                }

                flags[^2] = TurnBarLayout.FlagError;
                flags[^1] = TurnBarLayout.FlagActive;
                var slots = new TurnBarSlot[120];
                var count = TurnBarLayout.Compute(durations, flags, 720, slots);
                // The result is built once: an interpolated observation per call would be the benchmark's own allocation,
                // and this row is read for the layout's bytes, which must be zero.
                var result = new OpResult(Items: count, Observation: $"{count} slots for 120 steps at 720 DIP");
                return Task.FromResult(new BenchCase
                {
                    Warmup = 200,
                    Iterations = 500,
                    Note = "one LOD pass for a 120-step bar, the work of one 33 ms repaint",
                    Run = _ =>
                    {
                        TurnBarLayout.Compute(durations, flags, 720, slots);
                        return Task.FromResult(result);
                    },
                });
            });

    private static TurnBarViewModel BuildBenchBar(int stepCount, bool keepLastRunning)
    {
        var at = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("bench", at);
        var card = transcript.BeginTurn(at);
        string[] tools = ["read", "grep", "edit", "shell", "find", "run_code"];
        for (var i = 0; i < stepCount; i++)
        {
            var name = tools[i % tools.Length];
            var call = new ToolCall($"c{i}", name, "{\"path\":\"src/File.cs\"}");
            card.AddTool(call, at.AddMilliseconds(i * 120));
            if (!keepLastRunning || i < stepCount - 1)
            {
                card.CompleteTool(call, new ToolResult("ok"), at.AddMilliseconds(i * 120 + (i % 5 == 0 ? 450 : 25)));
            }
        }

        return card.LastBar!;
    }

    private static BenchScenario BarRenderRunning() =>
        new(
            "transcript.steps.bar-render-running",
            "transcript",
            Heavy: false,
            PrepareAsync: async cancellationToken =>
            {
                var rig = await Rig.GetAsync(cancellationToken).ConfigureAwait(false);
                return new BenchCase
                {
                    Warmup = 2,
                    Iterations = 10,
                    ProcessWideAllocation = true,
                    Note = "30 frames of Render() on a 40-step running TurnDurationBar at 720 DIP",
                    Run = async _ =>
                    {
                        var (ms, bytes) = await rig.RenderBarAsync(running: true, frames: 30).ConfigureAwait(false);
                        return new OpResult(Items: 30, Observation: $"30 frames in {ms.ToString("F2", CultureInfo.InvariantCulture)} ms, UI alloc {(bytes / 1024.0).ToString("F1", CultureInfo.InvariantCulture)} KB");
                    },
                };
            });

    private static BenchScenario BarRenderStatic() =>
        new(
            "transcript.steps.bar-render-static",
            "transcript",
            Heavy: false,
            PrepareAsync: async cancellationToken =>
            {
                var rig = await Rig.GetAsync(cancellationToken).ConfigureAwait(false);
                return new BenchCase
                {
                    Warmup = 2,
                    Iterations = 10,
                    ProcessWideAllocation = true,
                    Note = "30 frames of Render() on a 40-step finished TurnDurationBar at 720 DIP",
                    Run = async _ =>
                    {
                        var (ms, bytes) = await rig.RenderBarAsync(running: false, frames: 30).ConfigureAwait(false);
                        return new OpResult(Items: 30, Observation: $"30 frames in {ms.ToString("F2", CultureInfo.InvariantCulture)} ms, UI alloc {(bytes / 1024.0).ToString("F1", CultureInfo.InvariantCulture)} KB");
                    },
                };
            });

    private static BenchScenario BarStream() =>
        new(
            "transcript.steps.bar-stream",
            "transcript",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var at = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
                string[] tools = ["read", "grep", "edit", "shell", "find", "run_code"];
                return Task.FromResult(new BenchCase
                {
                    Warmup = 3,
                    Iterations = 30,
                    Note = "60 steps added + 300 RaiseHeader ticks reading HeaderText/LiveText/StageName/Elapsed",
                    Run = _ =>
                    {
                        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
                        transcript.AddUserMessage("bench", at);
                        var card = transcript.BeginTurn(at);
                        var sumLen = 0;
                        for (var i = 0; i < 60; i++)
                        {
                            var call = new ToolCall($"c{i}", tools[i % tools.Length], "{\"path\":\"src/File.cs\"}");
                            card.AddTool(call, at.AddMilliseconds(i * 100));
                            var bar = card.LastBar!;
                            for (var tick = 0; tick < 5; tick++)
                            {
                                bar.RaiseHeader();
                                sumLen += bar.HeaderText.Length + bar.LiveText.Length + bar.StageName.Length;
                                sumLen += (int)bar.Elapsed.Ticks;
                            }

                            card.CompleteTool(call, new ToolResult("ok"), at.AddMilliseconds(i * 100 + 40));
                        }

                        card.Finish(TimeSpan.FromSeconds(6), null, at: at.AddSeconds(6));
                        return Task.FromResult(new OpResult(Items: 60, Signature: sumLen));
                    },
                });
            });

    private static BenchScenario BarAttach() =>
        new(
            "transcript.steps.bar-attach",
            "transcript",
            Heavy: false,
            PrepareAsync: async cancellationToken =>
            {
                var rig = await Rig.GetAsync(cancellationToken).ConfigureAwait(false);
                var bars = new TurnBarViewModel[20];
                for (var i = 0; i < bars.Length; i++)
                {
                    bars[i] = BuildBenchBar(20, keepLastRunning: false);
                }

                return new BenchCase
                {
                    Warmup = 2,
                    Iterations = 10,
                    ProcessWideAllocation = true,
                    Note = "create + attach + layout + first render of 20 TurnBarView controls (20 steps each)",
                    Run = async _ =>
                    {
                        var (ms, bytes) = await rig.AttachBarsAsync(bars).ConfigureAwait(false);
                        return new OpResult(Items: bars.Length, Observation: $"20 bars in {ms.ToString("F2", CultureInfo.InvariantCulture)} ms, UI alloc {(bytes / 1024.0).ToString("F1", CultureInfo.InvariantCulture)} KB");
                    },
                };
            });

    /// <summary>Turns in the long shape, each a round of <see cref="LongSteps"/> steps of three rows.</summary>
    private const int LongTurns = 3;

    private const int LongSteps = 100;

    private static string Name(string what, int turns, string stack, string shape) =>
        shape == "long" ? $"transcript.{stack}.long.{what}" : $"transcript.{stack}.{turns}.{what}";

    private static BenchScenario Open(int turns, string stack, string shape = "short") =>
        new(
            Name("open", turns, stack, shape),
            "transcript",
            Heavy: false,
            PrepareAsync: async cancellationToken =>
            {
                var rig = await Rig.GetAsync(cancellationToken).ConfigureAwait(false);
                return new BenchCase
                {
                    Warmup = 1,
                    Iterations = turns >= 400 ? 5 : 10,
                    ProcessWideAllocation = true,
                    WatchMemory = true,
                    Note = $"{turns} {shape} turns, {stack}; items handed over to the second presented frame",
                    Run = async _ =>
                    {
                        var (milliseconds, visuals, modelMb, viewMb) = await rig.OpenAsync(turns, stack, shape).ConfigureAwait(false);
                        return new OpResult(Items: turns, Observation: $"first-layout {milliseconds.ToString("F0", CultureInfo.InvariantCulture)} ms, {visuals} visuals, heap: view models {modelMb.ToString("F1", CultureInfo.InvariantCulture)} MB + views {viewMb.ToString("F1", CultureInfo.InvariantCulture)} MB");
                    },
                };
            });

    private static BenchScenario Scroll(int turns, string stack, string shape = "short") =>
        new(
            Name("scroll", turns, stack, shape),
            "transcript",
            Heavy: false,
            PrepareAsync: async cancellationToken =>
            {
                var rig = await Rig.GetAsync(cancellationToken).ConfigureAwait(false);
                await rig.PrepareScrollAsync(turns, stack, shape).ConfigureAwait(false);
                return new BenchCase
                {
                    Warmup = 1,
                    Iterations = 8,
                    ProcessWideAllocation = true,
                    Note = $"{turns} {shape} turns, {stack}; eight jumps across the extent, a presented frame after each",
                    Run = async _ =>
                    {
                        var (drift, visuals) = await rig.ScrollAsync().ConfigureAwait(false);
                        return new OpResult(Items: 8, Observation: $"thumb/content drift {drift.ToString("F0", CultureInfo.InvariantCulture)} px (max over jumps), at most {visuals} visuals after a jump");
                    },
                };
            });

    private sealed partial class Rig
    {
        private static Task<Rig>? starting;
        private Window window = null!;
        private Control? list;

        public static Task<Rig> GetAsync(CancellationToken cancellationToken) => starting ??= StartAsync(cancellationToken);

        private static async Task<Rig> StartAsync(CancellationToken cancellationToken)
        {
            var ready = new TaskCompletionSource<Rig>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    Forge.App.Program.BuildAvaloniaApp().SetupWithoutStarting();
                    var rig = new Rig();
                    rig.window = new Window { Width = 900, Height = 900, ShowInTaskbar = false, Title = "forge-bench transcript" };
                    rig.window.Show();
                    Dispatcher.UIThread.RunJobs();
                    ready.SetResult(rig);
                    Dispatcher.UIThread.MainLoop(CancellationToken.None);
                }
                catch (Exception exception)
                {
                    ready.TrySetException(exception);
                }
            })
            {
                IsBackground = true,
                Name = "avalonia-ui",
            };
            if (OperatingSystem.IsWindows())
            {
                thread.SetApartmentState(ApartmentState.STA);
            }

            thread.Start();
            return await ready.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
        }

        private Task NextFrameAsync()
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.RequestAnimationFrame(_ => done.TrySetResult());
            return done.Task;
        }

        private static TranscriptViewModel Build(int turns)
        {
            var transcript = new TranscriptViewModel(collapseOlderTurns: false);
            var reply = new StringBuilder();
            for (var paragraph = 0; paragraph < 4; paragraph++)
            {
                reply.Append("Paragraph ").Append(paragraph).Append(": this is the agent's reply with `inline code`, a **bold** word and some more text so that it wraps over a couple of lines in the transcript column. ");
                reply.Append("The quick brown fox jumps over the lazy dog and keeps going for a while.\n\n");
            }

            reply.Append("- first item\n- second item\n- third item\n");
            var output = string.Join('\n', Enumerable.Range(0, 40).Select(line => $"line {line}: some tool output that is long enough to look like a real result"));
            var at = DateTimeOffset.UtcNow;
            for (var turn = 0; turn < turns; turn++)
            {
                transcript.AddUserMessage($"Turn {turn}: please look at the files and tell me what you find, with a short summary.", at);
                var card = transcript.BeginTurn(at, closePrevious: true);
                card.AppendText(reply.ToString());
                for (var tool = 0; tool < 6; tool++)
                {
                    var call = new ToolCall($"t{turn}-{tool}", tool % 2 == 0 ? "read_file" : "shell", $"{{\"path\":\"src/File{tool}.cs\",\"command\":\"dir src\"}}");
                    card.AddTool(call);
                    card.CompleteTool(call, new ToolResult(output));
                }

                card.Finish(TimeSpan.FromSeconds(3), null);
            }

            return transcript;
        }

        /// <summary>
        /// Agentic turns: each a user message and one card of <see cref="LongSteps"/> steps of thinking, a short reply and two
        /// tool calls, so every turn is one round of about 300 rows.
        /// </summary>
        private static TranscriptViewModel BuildLong(int turns)
        {
            var transcript = new TranscriptViewModel(collapseOlderTurns: false);
            var output = string.Join('\n', Enumerable.Range(0, 20).Select(line => $"line {line}: some tool output that is long enough to look like a real result"));
            var at = DateTimeOffset.UtcNow;
            for (var turn = 0; turn < turns; turn++)
            {
                transcript.AddUserMessage($"Turn {turn}: please work through the files and fix what you find.", at);
                var card = transcript.BeginTurn(at, closePrevious: true);
                for (var step = 0; step < LongSteps; step++)
                {
                    card.AppendThinking($"step {step}: weighing the next file against what the last one said");
                    card.AppendText($"Step {step}: looking at `src/File{step}.cs` next, it is referenced from the last result.");
                    for (var tool = 0; tool < 2; tool++)
                    {
                        var call = new ToolCall($"t{turn}-{step}-{tool}", tool == 0 ? "read_file" : "shell", $"{{\"path\":\"src/File{step}.cs\",\"command\":\"dir src\"}}");
                        card.AddTool(call);
                        card.CompleteTool(call, new ToolResult(output));
                    }
                }

                card.Finish(TimeSpan.FromSeconds(3), null);
            }

            return transcript;
        }

        /// <summary>Bench switch: disables TranscriptPanel row control pooling (the cases ending in "-unpooled").</summary>
        private static bool Unpooled
        {
            get => unpooled;
            set
            {
                unpooled = value;
                TranscriptPanel.PoolEnabled = !value;
            }
        }

        private static bool unpooled;

        private static Control NewList(TranscriptViewModel transcript, string stack)
        {
            if (stack is "pinned" or "anchored")
            {
                return new Forge.App.Views.TranscriptListView
                {
                    Padding = new Thickness(8),
                    ItemsSource = transcript.Rows,
                };
            }

            var box = new ListBox
            {
                Padding = new Thickness(8),
                SelectionMode = SelectionMode.Single,
                AutoScrollToSelectedItem = false,
                ItemsSource = transcript.Rows,
            };
            ScrollViewer.SetHorizontalScrollBarVisibility(box, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
            if (stack == "stack")
            {
                box.ItemsPanel = new ItemsPanelTemplate { Content = new Func<IServiceProvider?, TemplateResult<Control>?>(_ => new TemplateResult<Control>(new StackPanel(), new Avalonia.Controls.NameScope())) };
            }

            return box;
        }

        private static int CountVisuals(Visual root)
        {
            var count = 1;
            foreach (var child in root.GetVisualChildren())
            {
                count += CountVisuals(child);
            }

            return count;
        }

        public Task<(double Milliseconds, int Visuals, double ModelMb, double ViewMb)> OpenAsync(int turns, string stack, string shape) =>
            Dispatcher.UIThread.InvokeAsync(async () =>
            {
                var baseline = GC.GetTotalMemory(true);
                var transcript = shape == "long" ? BuildLong(turns) : Build(turns);
                var withModel = GC.GetTotalMemory(true);
                var box = NewList(transcript, stack);
                var watch = Stopwatch.StartNew();
                window.Content = box;
                window.UpdateLayout();
                await NextFrameAsync().ConfigureAwait(true);
                await NextFrameAsync().ConfigureAwait(true);
                var elapsed = watch.Elapsed.TotalMilliseconds;
                var visuals = CountVisuals(box);
                var withView = GC.GetTotalMemory(true);
                GC.KeepAlive(transcript);
                window.Content = null;
                return (elapsed, visuals, (withModel - baseline) / 1048576d, (withView - withModel) / 1048576d);
            });

        public Task PrepareScrollAsync(int turns, string stack, string shape) =>
            Dispatcher.UIThread.InvokeAsync(async () =>
            {
                list = NewList(shape == "long" ? BuildLong(turns) : Build(turns), stack == "anchored" ? "pinned" : stack);
                if (stack == "anchored")
                {
                    var host = new Grid();
                    host.Children.Add(list);
                    window.Content = host;
                    if (list is Forge.App.Views.TranscriptListView listView)
                    {
                        Forge.App.Views.TranscriptFollower.Attach(listView)!.StopFollowing();
                    }
                }
                else
                {
                    window.Content = list;
                }

                window.UpdateLayout();
                await NextFrameAsync().ConfigureAwait(true);
                await NextFrameAsync().ConfigureAwait(true);
            });

        /// <summary>Jumps to eight fractions of the extent; the drift is how far the offset ended from where it was put after the frame.</summary>
        public Task<(double Drift, int Visuals)> ScrollAsync() =>
            Dispatcher.UIThread.InvokeAsync(async () =>
            {
                var scroller = list!.GetVisualDescendants().OfType<ScrollViewer>().First();
                var worst = 0d;
                var visuals = 0;
                for (var step = 0; step < 8; step++)
                {
                    var target = (scroller.Extent.Height - scroller.Viewport.Height) * (step % 2 == 0 ? step / 7d : 1 - step / 7d);
                    scroller.Offset = new Vector(0, target);
                    await NextFrameAsync().ConfigureAwait(true);
                    worst = Math.Max(worst, Math.Abs(scroller.Offset.Y - target));
                    visuals = Math.Max(visuals, CountVisuals(list!));
                }

                return (worst, visuals);
            });

        public Task<(double Ms, long Bytes)> RenderBarAsync(bool running, int frames) =>
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                var vm = BuildBenchBar(40, keepLastRunning: running);
                var bar = new TurnDurationBar { Bar = vm, Width = 720, Height = 24 };
                var host = new Border { Width = 720, Height = 24, Child = bar };
                window.Content = host;
                window.UpdateLayout();
                using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(720, 24), new Vector(96, 96));
                bitmap.Render(bar);

                var allocBefore = GC.GetAllocatedBytesForCurrentThread();
                var started = Stopwatch.GetTimestamp();
                for (var i = 0; i < frames; i++)
                {
                    bitmap.Render(bar);
                }

                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                var alloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                window.Content = null;
                return (elapsed, alloc);
            }).GetTask();

        public Task<(double Ms, long Bytes)> AttachBarsAsync(TurnBarViewModel[] bars) =>
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                var host = new StackPanel { Width = 760 };
                window.Content = host;
                window.UpdateLayout();
                using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(760, 1400), new Vector(96, 96));

                var allocBefore = GC.GetAllocatedBytesForCurrentThread();
                var started = Stopwatch.GetTimestamp();
                foreach (var vm in bars)
                {
                    host.Children.Add(new TurnBarView { DataContext = vm });
                }

                window.UpdateLayout();
                bitmap.Render(host);
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                var alloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                host.Children.Clear();
                window.Content = null;
                return (elapsed, alloc);
            }).GetTask();

        public static Task<TurnTextViewModel> PrepareMarkdownAsync(string text) =>
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                var model = new TurnTextViewModel();
                model.Append(text);
                model.Complete();
                return model;
            }).GetTask();

        public Task<(double Ms, double RetainedKb, int Blocks, int Runs)> RenderMarkdownAsync(TurnTextViewModel model) =>
            Dispatcher.UIThread.InvokeAsync(async () =>
            {
                window.Content = null;
                await NextFrameAsync().ConfigureAwait(true);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                var baseline = GC.GetTotalMemory(true);
                var view = new Forge.App.Views.ChatMarkdownView { DataContext = model };
                var host = new ScrollViewer
                {
                    Content = new Border { Padding = new Thickness(12), Child = view },
                    HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                };
                var watch = Stopwatch.StartNew();
                window.Content = host;
                window.UpdateLayout();
                await NextFrameAsync().ConfigureAwait(true);
                await NextFrameAsync().ConfigureAwait(true);
                var ms = watch.Elapsed.TotalMilliseconds;
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                var retainedKb = (GC.GetTotalMemory(true) - baseline) / 1024.0;
                var blocks = view.GetVisualDescendants().OfType<Forge.App.Changes.Markdown.MarkdownTextBlock>().Count();
                var runs = 0;
                foreach (var block in view.GetVisualDescendants().OfType<Forge.App.Changes.Markdown.MarkdownTextBlock>())
                {
                    if (block.Inlines is { } inlines)
                    {
                        runs += CountRuns(inlines);
                    }
                }

                window.Content = null;
                GC.KeepAlive(model);
                return (ms, retainedKb, blocks, runs);
            });

        private static int CountRuns(Avalonia.Controls.Documents.InlineCollection inlines)
        {
            var count = 0;
            foreach (var inline in inlines)
            {
                if (inline is Avalonia.Controls.Documents.Run) count++;
                else if (inline is Avalonia.Controls.Documents.Span span) count += CountRuns(span.Inlines);
            }
            return count;
        }
    }
}
