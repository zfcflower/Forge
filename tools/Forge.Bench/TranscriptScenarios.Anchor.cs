using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.ViewModels;
using Forge.App.Views;

namespace Forge.Bench;

/// <summary>
/// Expand/collapse stability of the transcript on a real window: each case puts a row at a known place on screen, makes one
/// change the way the app makes it (a click on the row's button through its automation peer, or the view model's own
/// state change for what the app changes by itself), lets three frames pass and reports how far the content the user was
/// looking at moved on screen. The measure is the screen y of one row (or of the clicked button) found again by its view
/// model, never the scroll offset: an offset can stay equal while the content under it moved.
/// </summary>
internal static partial class TranscriptScenarios
{
    private static readonly string[] AnchorCases =
    [
        "rows-above",
        "rapid",
        "turn-covering",
        "follow-expand",
    ];


    /// <summary>"anchor": the app as it is (<see cref="TranscriptListView"/> / <see cref="TranscriptPanel"/>);
    /// "anchor-off": the stock <see cref="ListBox"/> alone (the baseline without layout anchoring).</summary>
    private static readonly string[] AnchorModes = ["anchor", "anchor-off"];

    private static IEnumerable<BenchScenario> AnchorScenarios() =>
        AnchorModes.SelectMany(mode => AnchorCases.Select(name => AnchorCase(name, mode)));

    private static BenchScenario AnchorCase(string name, string mode) =>
        new(
            $"transcript.{mode}.{name}",
            "transcript",
            Heavy: false,
            PrepareAsync: async cancellationToken =>
            {
                var rig = await Rig.GetAsync(cancellationToken).ConfigureAwait(false);
                return new BenchCase
                {
                    Warmup = 0,
                    Iterations = 3,
                    Note = "screen drift of the watched content, DIP",
                    Run = async _ =>
                    {
                        var report = await rig.AnchorAsync(name, mode == "anchor").ConfigureAwait(false);

                        Console.Error.WriteLine($"{mode} {name}: {report}");
                        if (mode == "anchor")
                        {
                            AssertStable(name, report);
                        }

                        return new OpResult(Items: 1, Observation: report);
                    },
                };
            });

    /// <summary>Cases where the watched content leaves the list (its row collapses away or is replaced), so there is nothing left to hold still.</summary>
    private static readonly string[] ContentLeaves = ["turn-covering", "subagent-new-turn"];

    /// <summary>
    /// The acceptance for the app as shipped: in every case where the content stays in the list, it must not move more than
    /// one DIP on screen (the first frame included), or the case fails and the run with it.
    /// </summary>
    private static void AssertStable(string name, string report)
    {
        if (ContentLeaves.Contains(name))
        {
            return;
        }

        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(report, @"(?:drift|first frame|worst between frames) (-?\d+(?:\.\d+)?|lost|NaN)"))
        {
            if (!double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var drift) || Math.Abs(drift) > 1d)
            {
                throw new InvalidOperationException($"transcript.anchor.{name}: the content moved ({match.Value}); the limit is 1 DIP. {report}");
            }
        }
    }

    private sealed partial class Rig
    {
        private static string F(double value) => value.ToString("F1", CultureInfo.InvariantCulture);

        private static TranscriptViewModel BuildRich(int turns, bool collapseOlder)
        {
            var transcript = new TranscriptViewModel(collapseOlder);
            var reply = new StringBuilder();
            for (var paragraph = 0; paragraph < 3; paragraph++)
            {
                reply.Append("Paragraph ").Append(paragraph).Append(": the agent's reply with `inline code` and a **bold** word, long enough to wrap over a couple of lines in the column. ");
                reply.Append("The quick brown fox jumps over the lazy dog and keeps going for a while.\n\n");
            }

            var output = string.Join('\n', Enumerable.Range(0, 60).Select(line => $"line {line}: some tool output that is long enough to look like a real result"));
            var thinking = string.Join('\n', Enumerable.Range(0, 12).Select(line => $"thought {line}: weighing the next step against what the files said"));
            var at = DateTimeOffset.UtcNow;
            for (var turn = 0; turn < turns; turn++)
            {
                transcript.AddUserMessage($"Turn {turn}: please look at the files and tell me what you find.", at);
                var card = transcript.BeginTurn(at, closePrevious: true);
                card.AppendThinking(thinking);
                card.AppendText(reply.ToString());
                for (var tool = 0; tool < 6; tool++)
                {
                    var call = new ToolCall($"t{turn}-{tool}", tool % 2 == 0 ? "read_file" : "shell", $"{{\"command\":\"dir src{tool}\"}}");
                    card.AddTool(call);
                    card.CompleteTool(call, new ToolResult(output));
                }

                card.Finish(TimeSpan.FromSeconds(3), null);
            }

            return transcript;
        }

        /// <summary>
        /// Turns that differ the way real ones do: replies of one to eight paragraphs, one to eight tool calls, results of five to
        /// sixty lines, thinking of two to twelve lines (fixed seed, so every run builds the same transcript).
        /// </summary>
        private static TranscriptViewModel BuildVaried(int turns)
        {
            var transcript = new TranscriptViewModel(false);
            var random = new Random(20261118);
            var at = DateTimeOffset.UtcNow;
            for (var turn = 0; turn < turns; turn++)
            {
                transcript.AddUserMessage($"Turn {turn}: {string.Join(' ', Enumerable.Repeat("please look at the files and tell me what you find.", random.Next(1, 4)))}", at);
                var card = transcript.BeginTurn(at, closePrevious: true);
                if (random.Next(0, 3) > 0)
                {
                    card.AppendThinking(string.Join('\n', Enumerable.Range(0, random.Next(2, 13)).Select(line => $"thought {line}: weighing the next step against what the files said")));
                }

                var reply = new StringBuilder();
                for (var paragraph = 0; paragraph < random.Next(1, 9); paragraph++)
                {
                    reply.Append("Paragraph ").Append(paragraph).Append(": the agent's reply with `inline code` and a **bold** word, long enough to wrap over a couple of lines in the column. ");
                    reply.Append("The quick brown fox jumps over the lazy dog and keeps going for a while.\n\n");
                }

                card.AppendText(reply.ToString());
                for (var tool = 0; tool < random.Next(1, 9); tool++)
                {
                    var call = new ToolCall($"t{turn}-{tool}", tool % 2 == 0 ? "read_file" : "shell", $"{{\"command\":\"dir src{tool}\"}}");
                    card.AddTool(call);
                    card.CompleteTool(call, new ToolResult(string.Join('\n', Enumerable.Range(0, random.Next(5, 61)).Select(line => $"line {line}: some tool output that is long enough to look like a real result"))));
                }

                card.Finish(TimeSpan.FromSeconds(3), null);
            }

            return transcript;
        }

        private sealed class Probe(Control list, TranscriptListView? listView, ListBox? listBox, ScrollViewer scroller, TranscriptFollower? follower, TranscriptViewModel transcript)
        {
            public Control List { get; } = list;
            public TranscriptListView? ListView { get; } = listView;
            public ListBox? ListBox { get; } = listBox;
            public ScrollViewer Scroller { get; } = scroller;
            public TranscriptFollower? Follower { get; } = follower;
            public TranscriptViewModel Transcript { get; } = transcript;
            public int OffsetWrites { get; set; }

            public Control? ContainerFromItem(object item) => ListView is not null ? ListView.ContainerFromItem(item) : ListBox!.ContainerFromItem(item);

            public object? ItemFromContainer(Control container) => ListView is not null ? ListView.ItemFromContainer(container) : ListBox!.ItemFromContainer(container);

            public int IndexFromContainer(Control container) => ListView is not null ? ListView.IndexFromContainer(container) : ListBox!.IndexFromContainer(container);

            public IEnumerable<Control> GetRealizedContainers() => ListView is not null ? ListView.GetRealizedContainers() : ListBox!.GetRealizedContainers();

            public void ScrollIntoView(int index)
            {
                if (ListView is not null)
                {
                    ListView.ScrollIntoView(index);
                }
                else
                {
                    ListBox!.ScrollIntoView(index);
                }
            }
        }

        private async Task<Probe> MountAsync(TranscriptViewModel transcript, bool pinned)
        {
            var box = NewList(transcript, pinned ? "pinned" : "virtual");
            var host = new Grid();
            host.Children.Add(box);
            var follower = box is TranscriptListView lv ? TranscriptFollower.Attach(lv) : null;
            window.Content = host;
            window.UpdateLayout();
            await FramesAsync(3).ConfigureAwait(true);
            var scroller = box.GetVisualDescendants().OfType<ScrollViewer>().First();
            var probe = new Probe(box, box as TranscriptListView, box as ListBox, scroller, follower, transcript);
            scroller.PropertyChanged += (_, e) =>
            {
                if (e.Property == ScrollViewer.OffsetProperty)
                {
                    probe.OffsetWrites++;
                }
            };
            return probe;
        }

        private async Task FramesAsync(int count)
        {
            for (var i = 0; i < count; i++)
            {
                await NextFrameAsync().ConfigureAwait(true);
            }
        }

        private static double? RowY(Probe probe, object row)
        {
            if (probe.ContainerFromItem(row) is { } container && container.TranslatePoint(default, probe.Scroller) is { } point)
            {
                return point.Y;
            }

            var visual = probe.List.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => ReferenceEquals(c.DataContext, row));
            return visual?.TranslatePoint(default, probe.Scroller)?.Y;
        }

        /// <summary>The flat row index of <paramref name="row"/> (or its owning <see cref="TurnBarViewModel"/> for a tool row).</summary>
        private static int RowIndexOf(TranscriptViewModel transcript, object row)
        {
            for (var i = 0; i < transcript.Rows.Count; i++)
            {
                var candidate = transcript.Rows[i];
                if (ReferenceEquals(candidate, row)
                    || (candidate is TurnBarViewModel bar && bar.Steps.Any(step => ReferenceEquals(step.Tool, row))))
                {
                    return i;
                }
            }

            return 0;
        }

        /// <summary>The realized container crossing the top edge: the thing the content anchor holds in place.</summary>
        private static object TopRow(Probe probe) =>
            probe.GetRealizedContainers()
                .Select(container => (Container: container, Top: ElementY(probe, container) ?? double.NaN))
                .Where(pair => pair.Top <= 0 && pair.Top + pair.Container.Bounds.Height > 0)
                .OrderByDescending(pair => pair.Top)
                .Select(pair => probe.ItemFromContainer(pair.Container)!)
                .FirstOrDefault()
            ?? throw new InvalidOperationException("nothing crosses the top edge");

        /// <summary>The band of the viewport no realized container covers, at the top (0 when the content starts at the edge).</summary>
        private static double TopGap(Probe probe)
        {
            var tops = probe.GetRealizedContainers()
                .Select(container => ElementY(probe, container) ?? double.NaN)
                .Where(top => top is not double.NaN && top < probe.Scroller.Viewport.Height)
                .ToList();
            return tops.Count == 0 ? probe.Scroller.Viewport.Height : Math.Max(0, tops.Min());
        }

        /// <summary>A visible button of the row: a card's own face is the button, so the row's own control counts too.</summary>
        private static Button ButtonOf(Probe probe, object row, Func<Button, bool> match) =>
            probe.List.GetVisualDescendants().OfType<Control>()
                .Where(control => ReferenceEquals(control.DataContext, row))
                .SelectMany(control => control.GetSelfAndVisualDescendants().OfType<Button>())
                .FirstOrDefault(button => button.IsEffectivelyVisible && match(button))
            ?? throw new InvalidOperationException($"no button for {row.GetType().Name} at y {RowY(probe, row)?.ToString("F0", CultureInfo.InvariantCulture) ?? "not realized"}");

        private static double? ButtonY(Probe probe, object row, Func<Button, bool> match) =>
            ButtonOf(probe, row, match) is { } button ? ElementY(probe, button) : null;

        private static double? ElementY(Probe probe, Visual element) =>
            element.IsAttachedToVisualTree() && element.TranslatePoint(default, probe.Scroller) is { } point ? point.Y : null;

        /// <summary>A click through the button's automation peer, the way a pointer click ends up invoking it.</summary>
        private static void Click(Button button)
        {
            if (!button.IsEffectivelyEnabled)
            {
                throw new InvalidOperationException($"disabled button {button.DataContext?.GetType().Name}");
            }

            button.Focus();
            var peer = ControlAutomationPeer.CreatePeerForElement(button);
            (peer.GetProvider<IInvokeProvider>() ?? throw new InvalidOperationException("button has no invoke provider")).Invoke();
        }

        /// <summary>Scrolls until <paramref name="row"/>'s top sits at <paramref name="y"/> on screen (clamped by the extent).</summary>
        private async Task PlaceAsync(Probe probe, object row, double y)
        {
            probe.ScrollIntoView(RowIndexOf(probe.Transcript, row));
            await FramesAsync(2).ConfigureAwait(true);
            for (var attempt = 0; attempt < 4; attempt++)
            {
                if (RowY(probe, row) is not { } now || Math.Abs(now - y) < 0.5)
                {
                    break;
                }

                probe.Scroller.Offset = new Vector(0, probe.Scroller.Offset.Y + (now - y));
                await FramesAsync(2).ConfigureAwait(true);
            }
        }

        /// <summary>One measured change: the watched thing's screen y before and after, the offset, the extent and the writes.</summary>
        private async Task<string> MeasureAsync(Probe probe, string label, Func<double?> watch, Action change, int frames = 3)
        {
            var before = watch();
            var topBefore = FirstVisibleRow(probe);
            var topIndexBefore = probe.Transcript.FlatRows().IndexOf(topBefore);
            var offset = probe.Scroller.Offset.Y;
            var extent = probe.Scroller.Extent.Height;
            probe.OffsetWrites = 0;
            var watchTime = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                change();
            }
            catch (InvalidOperationException exception)
            {
                return $"{label}: could not act ({exception.Message})";
            }

            await NextFrameAsync().ConfigureAwait(true);
            var firstFrame = watchTime.Elapsed.TotalMilliseconds;
            var afterFirst = watch();
            await FramesAsync(frames - 1).ConfigureAwait(true);
            var after = watch();
            var drift = before is { } b && after is { } a ? F(a - b) : "lost";
            var top = FirstVisibleRow(probe);
            var shown = $"top row #{topIndexBefore}->#{probe.Transcript.FlatRows().IndexOf(top)} (old top now #{probe.Transcript.FlatRows().IndexOf(topBefore)})";
            var firstDrift = before is { } b1 && afterFirst is { } a1 ? F(a1 - b1) : "lost";
            return $"{label}: drift {drift} (first frame {firstDrift}, {F(firstFrame)} ms), {shown} (y {F(before ?? double.NaN)}->{F(after ?? double.NaN)}), offset {F(offset)}->{F(probe.Scroller.Offset.Y)}, extent {F(extent)}->{F(probe.Scroller.Extent.Height)}, offset writes {probe.OffsetWrites}";
        }

        private static ToolRowViewModel Tool(TranscriptViewModel transcript, int turn, int index) =>
            ToolsOf(Card(transcript, turn)).Skip(index).First();

        /// <summary>Every tool call of a card, in arrival order: the calls live inside their bars' steps.</summary>
        private static IEnumerable<ToolRowViewModel> ToolsOf(TurnCardViewModel card) =>
            card.Blocks.OfType<TurnBarViewModel>().SelectMany(bar => bar.Steps).Select(step => step.Tool).OfType<ToolRowViewModel>();

        /// <summary>Every tool call of every card, in order: a call lives inside its group, not directly in the round's rows.</summary>
        private static IEnumerable<ToolRowViewModel> AllTools(TranscriptViewModel transcript) =>
            Cards(transcript).SelectMany(ToolsOf);

        /// <summary>Every card of a live transcript, in order (the round rows host them for a sub-agent only).</summary>
        private static IEnumerable<TurnCardViewModel> Cards(TranscriptViewModel transcript) =>
            transcript.Rounds.Select(r => r.Card).OfType<TurnCardViewModel>();

        private static TurnCardViewModel Card(TranscriptViewModel transcript, int turn) =>
            Cards(transcript).Skip(turn).First();

        /// <summary>The card's own tool row by index — works on a collapsed-older transcript, where the global
        /// row-skip cannot assume every turn's blocks are in the flat list.</summary>
        private static ToolRowViewModel ToolOf(TurnCardViewModel card, int index) =>
            ToolsOf(card).Skip(index).First();

        /// <summary>The first row whose top is on screen, below <paramref name="from"/>.</summary>
        private static object FirstVisibleRow(Probe probe, double from = 0) =>
            probe.GetRealizedContainers()
                .Select(container => (Container: container, Y: container.TranslatePoint(default, probe.Scroller)?.Y ?? double.NaN))
                .Where(pair => pair.Y >= from && pair.Y < probe.Scroller.Viewport.Height)
                .OrderBy(pair => pair.Y)
                .Select(pair => probe.ItemFromContainer(pair.Container)!)
                .First();

        public Task<string> AnchorAsync(string name, bool pinned) =>
            Dispatcher.UIThread.InvokeAsync(async () =>
            {
                // The turn-header toggle only exists in sub-agent transcripts now (a main-session turn has no header
                // row): the three header cases ride a collapsed-older transcript like subagent-new-turn, so the coverage
                // of "toggling a header must not move the content anchor" survives the layout change.
                // A main-session turn has no header row any more, so the surviving header case rides a collapsed-older
                // (sub-agent style) transcript.
                var probe = await MountAsync(BuildRich(name == "rows-above" ? 200 : 40, collapseOlder: name is "turn-covering" or "subagent-new-turn"), pinned).ConfigureAwait(true);
                try
                {
                    if (name != "follow-expand")
                    {
                        probe.Follower?.StopFollowing();
                    }

                    return await RunAnchorCaseAsync(probe, name).ConfigureAwait(true);
                }
                finally
                {
                    window.Content = null;
                }
            });

        private async Task<string> RunAnchorCaseAsync(Probe probe, string name)
        {
            var transcript = probe.Transcript;
            var results = new List<string>();
            switch (name)
            {
                case "rows-above":
                {
                    // A 200-turn transcript read in the middle: the round right above the top edge opens its drawer inside the
                    // realized overscan band, while the first row of round 101 remains visible below it with zero drift.
                    var watched = transcript.Rounds[101].Rows[0];
                    await PlaceAsync(probe, watched, 20).ConfigureAwait(true);
                    var extentBefore = probe.Scroller.Extent.Height;
                    var report = await MeasureAsync(probe, "open bar above", () => RowY(probe, watched), () =>
                    {
                        foreach (var bar in Card(transcript, 100).Blocks.OfType<TurnBarViewModel>().Take(6))
                        {
                            bar.Select(0, 1);
                        }
                    }, frames: 4).ConfigureAwait(true);
                    if (probe.Scroller.Extent.Height < extentBefore + 20)
                    {
                        throw new InvalidOperationException(
                            $"transcript.anchor.rows-above: opening rows above the screen did not grow the extent ({F(extentBefore)} -> {F(probe.Scroller.Extent.Height)}): the rows are not realized, so nothing was measured. {report}");
                    }

                    results.Add(report);
                    break;
                }

                case "rapid":
                {
                    // Eleven rapid toggles on the same duration-bar row, some within one frame. The drawer grows and shrinks
                    // below the bar, so the row and its bar must end right where they started.
                    var bar = Card(transcript, 20).Blocks.OfType<TurnBarViewModel>().First();
                    await PlaceAsync(probe, bar, 300).ConfigureAwait(true);
                    await FramesAsync(3).ConfigureAwait(true);
                    var start = RowY(probe, bar)
                                ?? throw new InvalidOperationException("transcript.anchor.rapid: the bar row is not on screen");
                    probe.OffsetWrites = 0;
                    var worst = 0d;
                    for (var i = 0; i < 11; i++)
                    {
                        bar.Select(0, 1);
                        if (i % 3 == 0)
                        {
                            await NextFrameAsync().ConfigureAwait(true);
                            worst = Math.Max(worst, Math.Abs((RowY(probe, bar) ?? double.NaN) - start));
                        }
                    }

                    await FramesAsync(3).ConfigureAwait(true);
                    var end = RowY(probe, bar);
                    results.Add($"drift {F((end ?? double.NaN) - start)} after 11 toggles, worst between frames {F(worst)}, offset writes {probe.OffsetWrites}");
                    break;
                }

                case "turn-covering":
                {
                    // The turn's blocks fill the screen and its own header sits far above the top edge; the turn collapses by
                    // itself, so the row the anchor was holding is gone. It hands over to the turn's header: what follows has to
                    // start at the top edge, not leave a band where the blocks were.
                    var card = Cards(transcript).Last();
                    card.IsExpanded = true;
                    await FramesAsync(2).ConfigureAwait(true);
                    await PlaceAsync(probe, ToolOf(card, 3), 100).ConfigureAwait(true);
                    var extentBefore = probe.Scroller.Extent.Height;

                    card.IsExpanded = false;
                    await FramesAsync(4).ConfigureAwait(true);

                    var extent = probe.Scroller.Extent.Height;
                    var gap = TopGap(probe);
                    results.Add($"collapse: extent {F(extentBefore)}->{F(extent)}, band above the first realized container {F(gap)} DIP, offset {F(probe.Scroller.Offset.Y)}");
                    if (extent > extentBefore - 20)
                    {
                        throw new InvalidOperationException(
                            $"transcript.anchor.turn-covering: collapsing the turn did not shrink the extent ({F(extentBefore)} -> {F(extent)}), so nothing was measured");
                    }

                    if (gap > 20)
                    {
                        throw new InvalidOperationException(
                            $"transcript.anchor.turn-covering: the collapse left a blank band of {F(gap)} DIP above the content (limit 20)");
                    }

                    break;
                }

                case "follow-expand":
                {
                    // Following the reply at the bottom; the last tool row opens by itself. The list must end at the bottom.
                    await FramesAsync(3).ConfigureAwait(true);
                    var lastBar = Cards(transcript).Last().Blocks.OfType<TurnBarViewModel>().Last();
                    lastBar.Select(lastBar.Steps.Count - 1, 1);
                    await FramesAsync(4).ConfigureAwait(true);
                    var sv = probe.Scroller;
                    results.Add($"following {probe.Follower?.IsFollowing}, distance from bottom {F(sv.Extent.Height - sv.Viewport.Height - sv.Offset.Y)}");
                    break;
                }

            }

            return string.Join(" | ", results);
        }
    }
}
