using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using Forge.App.Editing;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Editor.Lsp;

namespace Forge.Bench;

/// <summary>
/// The <c>editor</c> command: what one click on a file in the file tree costs the UI thread. The click reads the file, builds
/// a <see cref="FileDocumentView"/> (XAML plus the editor bridge: TextMate grammar and theme installation, folding, the
/// review overlay) and lays it out once for the first frame - all of it on the UI thread except the read itself.
/// <para>Each iteration is a cold open: a fresh document view model and a fresh view, exactly like a first click after
/// start-up. The phases are printed per iteration, so a cost that is paid again for every document instead of once per
/// process is visible as a number that does not settle.</para>
/// </summary>
internal static class EditorScenarios
{
    /// <summary>A realistic source file: a type with forty members, about two thousand lines and 64 KiB of text.</summary>
    private const int CSharpMembers = 240;

    /// <summary>The same byte count as plain text, where no grammar is installed: the control case.</summary>
    private const int PlainBytes = 64 * 1024;

    public static IEnumerable<BenchScenario> Create(Fixtures fixtures)
    {
        yield return Open(fixtures, "cs-4KiB", ".cs", CSharpSource(15));
        yield return Open(fixtures, "cs-64KiB", ".cs", CSharpSource());
        yield return Open(fixtures, "txt-64KiB", ".txt", Fixtures.MakeText(PlainBytes));
        yield return Open(fixtures, "cs-64KiB-second", ".cs", CSharpSource(), second: true);
        yield return Hover(card: true);
        // The same measurement with the old path on the measured side, so its own allocation line exists beside the card's:
        // the comparison table only carries latency, and "how much did a hover allocate before" is part of the answer.
        yield return Hover(card: false);
        yield return HoverOpen(longAnswer: false);
        yield return HoverOpen(longAnswer: true);
        yield return HoverOpenCold();
        yield return InlayHitTest();
    }

    /// <summary>One inlay hit-test burst's budget: 10,000 queries p95 ≤ 5 ms (&lt; 0.5 µs per pointer move).</summary>
    private static Verdict? InlayHitTestBudget(Comparison comparison) => new(
        "10,000 次内联提示命中测试 p95 ≤ 5 ms",
        string.Create(CultureInfo.InvariantCulture, $"p95={comparison.Implementation.P95Ms:F2} ms"),
        comparison.Implementation.P95Ms <= 5.0);

    private static BenchScenario InlayHitTest() => new(
        "editor.inlay-hit-test",
        "editor",
        Heavy: false,
        PrepareAsync: async cancellationToken =>
        {
            var rig = await EditorRig.GetAsync(cancellationToken).ConfigureAwait(false);
            await rig.PrepareInlayHintsAsync().ConfigureAwait(false);
            return new BenchCase
            {
                Warmup = 4,
                Iterations = 25,
                ProcessWideAllocation = true,
                Note = "10,000 inlay hit-test queries (hits, padding misses, code misses, empty lines), UI thread",
                Check = InlayHitTestBudget,
                Run = async _ =>
                {
                    var (ms, hits) = await rig.RunInlayHitTestsAsync(cached: true).ConfigureAwait(false);
                    return new OpResult(Items: 10_000, Signature: hits, Observation: string.Create(CultureInfo.InvariantCulture, $"{ms:F2} ms, {hits} hits"));
                },
                Baseline = async _ =>
                {
                    var (ms, hits) = await rig.RunInlayHitTestsAsync(cached: false).ConfigureAwait(false);
                    return new OpResult(Items: 10_000, Signature: hits, Observation: string.Create(CultureInfo.InvariantCulture, $"{ms:F2} ms, {hits} hits"));
                },
                BaselineName = "uncached visual-line walk (before)",
            };
        });

    /// <summary>One hover's complete UI-thread cost, measured against the one-frame budget.</summary>
    private static Verdict? HoverBudget(Comparison comparison) => new(
        "一次悬停打开/换内容 p95 ≤ 16 ms",
        string.Create(CultureInfo.InvariantCulture, $"p95={comparison.Implementation.P95Ms:F2} ms"),
        comparison.Implementation.P95Ms <= 16.0);

    /// <summary>
    /// The full hover-open path on a card hosted in a layer: content replaced, the card measured at the view's size and
    /// arranged once, exactly what happens when the card appears or re-points at the next symbol. Answers alternate so no
    /// measured call hits a same-text shortcut; the long row uses a near-limit answer with several blocks. These rows time
    /// the UI-thread open path only - compositor paint and wheel-triggered lazy builds are not part of the measurement.
    /// </summary>
    private static BenchScenario HoverOpen(bool longAnswer) => new(
        longAnswer ? "editor.hover-open-long" : "editor.hover-open",
        "editor",
        Heavy: false,
        PrepareAsync: async cancellationToken =>
        {
            var rig = await EditorRig.GetAsync(cancellationToken).ConfigureAwait(false);
            await rig.PrepareHoverCardAsync().ConfigureAwait(false);
            return new BenchCase
            {
                Warmup = 4,
                Iterations = 30,
                ProcessWideAllocation = true,
                Note = longAnswer
                    ? "one hover open: long answer, Show + Measure + Arrange, UI thread"
                    : "one hover open: Show + Measure + Arrange, UI thread",
                Check = HoverBudget,
                Run = async _ =>
                {
                    var ms = await rig.ShowHoverCardOpenAsync(longAnswer).ConfigureAwait(false);
                    return new OpResult(Items: 1, Signature: (long)ms, Observation: string.Create(CultureInfo.InvariantCulture, $"{ms:F2} ms"));
                },
            };
        });

    /// <summary>A fresh card per iteration: the first hover in a view pays construction, attachment and first layout.</summary>
    private static BenchScenario HoverOpenCold() => new(
        "editor.hover-open-cold",
        "editor",
        Heavy: false,
        PrepareAsync: async cancellationToken =>
        {
            var rig = await EditorRig.GetAsync(cancellationToken).ConfigureAwait(false);
            await rig.PrepareHoverCardAsync().ConfigureAwait(false);
            return new BenchCase
            {
                Warmup = 4,
                Iterations = 30,
                ProcessWideAllocation = true,
                Note = "first hover on a fresh card: construction + Show + Measure + Arrange, UI thread",
                Check = HoverBudget,
                Run = async _ =>
                {
                    var ms = await rig.ShowHoverCardOpenColdAsync().ConfigureAwait(false);
                    return new OpResult(Items: 1, Signature: (long)ms, Observation: string.Create(CultureInfo.InvariantCulture, $"{ms:F2} ms"));
                },
            };
        });

    /// <summary>
    /// One hover, new path against old: the Markdown card (<see cref="EditorHoverCard"/>) versus the plain-text tooltip content
    /// it replaced (<see cref="EditorLspMarkup.ToPlain"/> plus a wrapped <see cref="TextBlock"/>). Both are measured on the UI
    /// thread with the same two answers alternating, so neither side hits a "same text as last time, nothing to do" shortcut.
    /// The card also lays out - a card the reader never sees is not a hover - while the old content is only built, because the
    /// tooltip it went into was Avalonia's own and its layout was never Forge's to time.
    /// </summary>
    private static BenchScenario Hover(bool card) => new(
        card ? "editor.hover-card" : "editor.hover-tip",
        "editor",
        Heavy: false,
        PrepareAsync: async cancellationToken =>
        {
            var rig = await EditorRig.GetAsync(cancellationToken).ConfigureAwait(false);
            await rig.PrepareHoverAsync().ConfigureAwait(false);
            return new BenchCase
            {
                Warmup = 4,
                Iterations = 30,
                ProcessWideAllocation = true,
                Note = "one hover: fenced C# signature + two paragraphs, UI thread",
                Run = async _ =>
                {
                    var ms = await rig.ShowHoverAsync(card).ConfigureAwait(false);
                    return new OpResult(Items: 1, Signature: (long)ms, Observation: $"{ms:F2} ms");
                },
                Baseline = card
                    ? async _ =>
                    {
                        var ms = await rig.ShowHoverAsync(card: false).ConfigureAwait(false);
                        return new OpResult(Items: 1, Signature: (long)ms, Observation: $"{ms:F2} ms");
                    }
                    : null,
                BaselineName = card ? "plain-text tooltip (before)" : null,
            };
        });

    /// <summary>
    /// The same open a second time in a process that already opened this language: if the grammar or the theme is installed
    /// per document, this row costs what the first one did.
    /// </summary>
    private static BenchScenario Open(Fixtures fixtures, string label, string extension, string content, bool second = false)
    {
        return new BenchScenario(
            $"editor.preview-open.{label}",
            "editor",
            Heavy: false,
            PrepareAsync: async cancellationToken =>
            {
                var path = fixtures.Workspace.WriteTextFile($"editor/preview-{label}{extension}", content);
                var rig = await EditorRig.GetAsync(cancellationToken).ConfigureAwait(false);
                if (second)
                {
                    // Warm the language once outside the timed iterations.
                    await rig.OpenAsync(path, cancellationToken).ConfigureAwait(false);
                }

                return new BenchCase
                {
                    Warmup = 1,
                    Iterations = 5,
                    ProcessWideAllocation = true,
                    Note = $"{content.Length / 1024} KiB, {extension.TrimStart('.')}, UI thread",
                    Run = async cancellationToken =>
                    {
                        var report = await rig.OpenAsync(path, cancellationToken).ConfigureAwait(false);
                        Console.Error.WriteLine($"editor.preview-open.{label}: {report}");
                        return new OpResult(Items: 1, Signature: (long)report.ClickMs, Observation: report.Line);
                    },
                };
            });
    }

    /// <summary>A C# file with the shapes the grammar has to tokenize: types, attributes, generics, strings, comments.</summary>
    private static string CSharpSource(int members = CSharpMembers)
    {
        var builder = new StringBuilder(64 * 1024);
        builder.AppendLine("using System;");
        builder.AppendLine("using System.Collections.Generic;");
        builder.AppendLine();
        builder.AppendLine("namespace Forge.Bench.Fixture;");
        builder.AppendLine();
        builder.AppendLine("/// <summary>A generated type: the grammar has to see the same tokens real code has.</summary>");
        builder.AppendLine("internal sealed class FixtureType");
        builder.AppendLine("{");
        for (var member = 0; member < members; member++)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"    /// <summary>Member {member}: a doc comment.</summary>");
            builder.AppendLine(CultureInfo.InvariantCulture, $"    [Obsolete(\"member {member}\")]");
            builder.AppendLine(CultureInfo.InvariantCulture, $"    public int Member{member}(string input, IReadOnlyList<int> values)");
            builder.AppendLine("    {");
            builder.AppendLine(CultureInfo.InvariantCulture, $"        var name = $\"member {member}: {{input}}\";");
            builder.AppendLine("        var total = 0;");
            builder.AppendLine("        foreach (var value in values)");
            builder.AppendLine("        {");
            builder.AppendLine("            total += value * 2;");
            builder.AppendLine("        }");
            builder.AppendLine();
            builder.AppendLine("        // A trailing comment with a path: src/Forge.Bench/Fixture.cs.");
            builder.AppendLine(CultureInfo.InvariantCulture, $"        return total + name.Length + {member};");
            builder.AppendLine("    }");
            builder.AppendLine();
        }

        builder.AppendLine("}");
        return builder.ToString();
    }

    /// <summary>
    /// One open, phase by phase: the read, the view's XAML, the bare editor template and its first layout, then the document
    /// binding that builds the editor bridge (highlighting, folding, adornments) and the layout that follows it. The totals
    /// are the UI thread's share of the click.
    /// </summary>
    private sealed record OpenReport(double LoadMs, double ViewMs, double TemplateMs, double BridgeMs, double DeferredMs)
    {
        public double ClickMs => LoadMs + ViewMs + TemplateMs + BridgeMs;

        public string Line => string.Create(
            CultureInfo.InvariantCulture,
            $"load {LoadMs:F1} · xaml {ViewMs:F1} · template {TemplateMs:F1} · bridge {BridgeMs:F1} · [click {ClickMs:F1}] · deferred {DeferredMs:F1} ms");
    }

    /// <summary>The Avalonia UI thread the views are built on; one per process, shared by every case of this family.</summary>
    private sealed class EditorRig : IDisposable
    {
        private static Task<EditorRig>? starting;
        private Window window = null!;

        public void Dispose()
        {
            inlayHints?.Dispose();
            inlayHints = null;
        }

        public static Task<EditorRig> GetAsync(CancellationToken cancellationToken) => starting ??= StartAsync(cancellationToken);

        private static async Task<EditorRig> StartAsync(CancellationToken cancellationToken)
        {
            // Another family may already own the process-wide setup (the transcript rig does). Then its thread is the UI
            // thread and this family only posts to it.
            if (Application.Current is not null)
            {
                var existing = new EditorRig();
                await existing.CreateWindowAsync().ConfigureAwait(false);
                return existing;
            }

            var ready = new TaskCompletionSource<EditorRig>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    Forge.App.Program.BuildAvaloniaApp().SetupWithoutStarting();
                    var rig = new EditorRig();
                    rig.window = new Window { Width = 1200, Height = 800, ShowInTaskbar = false, Title = "forge-bench editor" };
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

        private Task CreateWindowAsync() => Dispatcher.UIThread.InvokeAsync(() =>
        {
            window = new Window { Width = 1200, Height = 800, ShowInTaskbar = false, Title = "forge-bench editor" };
            window.Show();
            Dispatcher.UIThread.RunJobs();
        }).GetTask();

        /// <summary>An editor in the rig's window plus one built card, so iterations measure a hover and not a start-up.</summary>
        public Task PrepareHoverAsync() => Dispatcher.UIThread.InvokeAsync(() =>
        {
            hoverEditor = new TextEditor
            {
                Document = new TextDocument(HoverDocument),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 13,
            };
            window.Content = hoverEditor;
            window.UpdateLayout();
            hoverCard = new EditorHoverCard(hoverEditor);
            hoverCard.Show(HoverMarkdown(0));
            hoverCard.Show(HoverMarkdown(1));
            window.UpdateLayout();
        }).GetTask();

        /// <summary>The card hosted in an overlay layer over the editor, with both answers already warmed through it.</summary>
        public Task PrepareHoverCardAsync() => Dispatcher.UIThread.InvokeAsync(() =>
        {
            hoverEditor = new TextEditor
            {
                Document = new TextDocument(HoverDocument),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 13,
            };
            hoverCardLayer = new Canvas { Width = 900, Height = 700 };
            var root = new Grid();
            root.Children.Add(hoverEditor);
            root.Children.Add(hoverCardLayer);
            window.Content = root;
            window.UpdateLayout();
            hoverCard = new EditorHoverCard(hoverEditor);
            hoverCardLayer.Children.Add(hoverCard);
            hoverCard.Show(HoverMarkdown(0));
            hoverCard.Measure(HoverMeasureSize);
            hoverCard.Arrange(new Rect(hoverCard.DesiredSize));
            hoverCard.Show(HoverMarkdown(1));
            hoverCard.Measure(HoverMeasureSize);
            hoverCard.Arrange(new Rect(hoverCard.DesiredSize));
            window.UpdateLayout();
        }).GetTask();

        /// <summary>One full hover open on the hosted card: Show, Measure at the view's size, Arrange.</summary>
        public Task<double> ShowHoverCardOpenAsync(bool longAnswer) =>
            Dispatcher.UIThread.InvokeAsync<double>(() =>
            {
                variant = 1 - variant;
                var watch = Stopwatch.StartNew();
                hoverCard!.Show(longAnswer ? HoverLong(variant) : HoverMarkdown(variant));
                hoverCard.Measure(HoverMeasureSize);
                hoverCard.Arrange(new Rect(hoverCard.DesiredSize));
                return watch.Elapsed.TotalMilliseconds;
            }).GetTask();

        /// <summary>One full hover open on a fresh card (first hover in a view): construction, attach, Show, layout.</summary>
        public Task<double> ShowHoverCardOpenColdAsync() =>
            Dispatcher.UIThread.InvokeAsync<double>(() =>
            {
                variant = 1 - variant;
                var watch = Stopwatch.StartNew();
                var card = new EditorHoverCard(hoverEditor!);
                hoverCardLayer!.Children.Add(card);
                card.Show(HoverMarkdown(variant));
                card.Measure(HoverMeasureSize);
                card.Arrange(new Rect(card.DesiredSize));
                var ms = watch.Elapsed.TotalMilliseconds;
                hoverCardLayer.Children.Remove(card);
                return ms;
            }).GetTask();

        /// <summary>One hover on the UI thread; returns the milliseconds that thread spent making it visible.</summary>
        public Task<double> ShowHoverAsync(bool card) =>
            Dispatcher.UIThread.InvokeAsync<double>(() =>
            {
                // Alternating answers: two symbols in one file, which is what moving along a line does.
                variant = 1 - variant;
                var watch = Stopwatch.StartNew();
                if (card)
                {
                    hoverCard!.Show(HoverMarkdown(variant));
                    window.UpdateLayout();
                }
                else
                {
                    // The old path's whole content work: strip the Markdown, wrap it as one tip block.
                    var text = EditorLspMarkup.ToPlain(HoverMarkdown(variant).Markup, 4000, 40);
                    hoverTip = ToolTipText.Wrap(text);
                }

                return watch.Elapsed.TotalMilliseconds;
            }).GetTask();

        /// <summary>What Roslyn answers for a method: a fenced signature, its summary, and the parameter's own words.</summary>
        private static EditorLspHoverContent HoverMarkdown(int variant) => new(
            [],
            variant == 0 ? HoverAnswerA : HoverAnswerB,
            IsMarkdown: true);

        private const string HoverAnswerA =
            """
            ```csharp
            Task<IReadOnlyList<InlayHint>?> RequestInlayHintsAsync(TextDocument document, LspRange range, CancellationToken ct = default)
            ```

            Inline hints for `range`, or `null` when the session is not ready or the server declares no `inlayHintProvider`.

            - The answer is bucketed per line before it reaches the renderer.
            - Offsets are mapped against the snapshot the answer belongs to.
            """;

        private const string HoverAnswerB =
            """
            ```csharp
            void SetIndex(InlayHintLineIndex next)
            ```

            Publishes a new index and redraws what is on screen; the caller posts this to the UI thread.

            The index is kept whole between answers, so switching the hints off and on is a redraw and not a refetch.
            """;

        private const string HoverDocument = "var total = Add(1, 2);\nConsole.WriteLine(total);\n";

        private static readonly Size HoverMeasureSize = new(900, 700);

        /// <summary>A near-limit Roslyn-style answer: two fences, a list and several paragraphs.</summary>
        private static EditorLspHoverContent HoverLong(int variant) => new([], LongHoverMarkdown(variant), IsMarkdown: true);

        private static string LongHoverMarkdown(int variant)
        {
            var name = variant == 0 ? "RequestInlayHintsAsync" : "PublishInlayHints";
            var builder = new StringBuilder(4096);
            builder.AppendLine("```csharp");
            builder.AppendLine(CultureInfo.InvariantCulture, $"public async Task<IReadOnlyList<InlayHint>?> {name}(TextDocument document, LspRange range, CancellationToken cancellationToken = default, bool includeResolved = true)");
            builder.AppendLine("```");
            builder.AppendLine();
            builder.AppendLine(CultureInfo.InvariantCulture, $"Inline hints for `range`, or `null` when the session is not ready or the server declares no `inlayHintProvider` ({name}).");
            builder.AppendLine();
            builder.AppendLine("- `document` — the snapshot the offsets belong to; never mutated here.");
            builder.AppendLine("- `range` — the visible viewport with a buffer above and below.");
            builder.AppendLine("- `cancellationToken` — cancelled when the view scrolls or the binding generation moves on.");
            builder.AppendLine("- `includeResolved` — resolve empty-label hints through `inlayHint/resolve`, capped at thirty-two.");
            builder.AppendLine("- The index is kept whole between answers, so switching the hints off and on is a redraw, not a refetch.");
            builder.AppendLine("- Answers that outlive their document version are dropped before they touch the editor.");
            builder.AppendLine();
            builder.AppendLine("```csharp");
            builder.AppendLine("var hints = await session.RequestInlayHintsAsync(document, visibleRange, token);");
            builder.AppendLine("index.Publish(hints);");
            builder.AppendLine("textView.InvalidateVisual();");
            builder.AppendLine("```");
            builder.AppendLine();
            for (var paragraph = 0; paragraph < 4; paragraph++)
            {
                builder.AppendLine(CultureInfo.InvariantCulture, $"Paragraph {paragraph}: the answer is bucketed per line before it reaches the renderer, and offsets are mapped against the snapshot the answer belongs to, so an edit that lands while the request is in flight invalidates the response instead of painting hints on the wrong columns. `includeResolved` asks the server to resolve the labels of hints whose label is a tooltip-only string before returning them.");
                builder.AppendLine();
            }

            return builder.ToString(0, Math.Min(builder.Length, 4000));
        }

        private TextEditor? hoverEditor;
        private EditorHoverCard? hoverCard;
        private Canvas? hoverCardLayer;
        private TextBlock? hoverTip;
        private int variant;
        private TextEditor? inlayEditor;
        private EditorInlayHints? inlayHints;
        private Point[] inlayQueryPoints = [];
        private readonly Dictionary<int, (bool Left, bool Right)> inlayPaddingByOffset = [];
        private const int InlayHitTestCount = 10_000;

        public Task PrepareInlayHintsAsync() => Dispatcher.UIThread.InvokeAsync(() =>
        {
            var source = new StringBuilder(2048);
            var hints = new List<EditorInlayHint>(64);
            var target = new EditorLspDefinitionTarget("Sample.cs", new LspPosition(0, 0), Forge.Editor.Text.PositionEncoding.Utf16);
            var offset = 0;
            for (var line = 0; line < 40; line++)
            {
                if (line % 2 == 0)
                {
                    var text = $"var item{line:D2} = Combine(left, right);\n";
                    var varEnd = offset + 10;
                    var leftArg = offset + text.IndexOf("left", StringComparison.Ordinal);
                    var rightArg = offset + text.IndexOf("right", StringComparison.Ordinal);
                    source.Append(text);
                    hints.Add(new EditorInlayHint(
                        line,
                        varEnd,
                        ": List<string>",
                        InlayHintKind.Type,
                        PaddingLeft: false,
                        PaddingRight: false,
                        Tooltip: "Inferred return type",
                        Parts:
                        [
                            new EditorInlayHintPart(": ", null, null),
                            new EditorInlayHintPart("List", "System.Collections.Generic.List<T>", target),
                            new EditorInlayHintPart("<", null, null),
                            new EditorInlayHintPart("string", "System.String", target),
                            new EditorInlayHintPart(">", null, null),
                        ]));
                    hints.Add(new EditorInlayHint(
                        line,
                        leftArg,
                        "first:",
                        InlayHintKind.Parameter,
                        PaddingLeft: false,
                        PaddingRight: true,
                        Tooltip: "First operand"));
                    hints.Add(new EditorInlayHint(
                        line,
                        rightArg,
                        "second:",
                        InlayHintKind.Parameter,
                        PaddingLeft: true,
                        PaddingRight: true,
                        Tooltip: "Second operand"));
                    offset += text.Length;
                }
                else
                {
                    var text = $"    // spacer line {line:D2} with no inlay hints\n";
                    source.Append(text);
                    offset += text.Length;
                }
            }

            var doc = new TextDocument(source.ToString());
            inlayHints?.Dispose();
            inlayEditor = new TextEditor
            {
                Document = doc,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 13,
            };
            inlayHints = new EditorInlayHints(inlayEditor, doc);
            inlayEditor.TextArea.TextView.ElementGenerators.Add(inlayHints);
            window.Content = inlayEditor;
            window.UpdateLayout();
            var index = InlayHintLineIndex.Build(hints, doc.LineCount, doc.Version.GetHashCode());
            inlayPaddingByOffset.Clear();
            foreach (var h in hints)
            {
                inlayPaddingByOffset[h.Offset] = (h.PaddingLeft, h.PaddingRight);
            }

            inlayHints.SetIndex(index);
            window.UpdateLayout();

            var textView = inlayEditor.TextArea.TextView;
            var points = new List<Point>(64);
            for (var i = 0; i < hints.Count && points.Count < 40; i++)
            {
                var h = hints[i];
                if (inlayHints.TryGetHintRect(h.Offset, h.Parts is { Count: > 1 } ? 1 : 0, out var rect))
                {
                    points.Add(new Point(rect.Center.X, rect.Center.Y));
                    points.Add(new Point(Math.Max(0, rect.Left - 2), rect.Center.Y));
                    points.Add(new Point(rect.Right + 10, rect.Center.Y));
                }
            }

            var maxY = textView.VisualLines.Count > 0 ? textView.VisualLines[^1].VisualTop + textView.VisualLines[^1].Height : 100;
            while (points.Count < 64)
            {
                var lineIndex = points.Count % Math.Max(1, textView.VisualLines.Count);
                var visualLine = textView.VisualLines[lineIndex];
                points.Add(new Point(20 + (points.Count * 7 % 200), Math.Min(maxY - 1, visualLine.VisualTop + (visualLine.Height * 0.5))));
            }

            inlayQueryPoints = [.. points.Take(64)];
            // Warm the hit cache before timing.
            inlayHints.HitTest(inlayQueryPoints[0], out _);
        }).GetTask();

        public Task<(double Ms, long Hits)> RunInlayHitTestsAsync(bool cached) =>
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                var hints = inlayHints!;
                var view = inlayEditor!.TextArea.TextView;
                var points = inlayQueryPoints;
                var hits = 0L;
                var watch = Stopwatch.StartNew();
                if (cached)
                {
                    for (var i = 0; i < InlayHitTestCount; i++)
                    {
                        if (hints.HitTest(points[i & 63], out _))
                        {
                            hits++;
                        }
                    }
                }
                else
                {
                    for (var i = 0; i < InlayHitTestCount; i++)
                    {
                        if (HitTestUncached(view, points[i & 63], inlayPaddingByOffset))
                        {
                            hits++;
                        }
                    }
                }

                return (watch.Elapsed.TotalMilliseconds, hits);
            }).GetTask();

        private static bool HitTestUncached(TextView textView, Point documentPoint, Dictionary<int, (bool Left, bool Right)> paddingByOffset)
        {
            var visualLines = textView.VisualLines;
            for (var l = 0; l < visualLines.Count; l++)
            {
                var visualLine = visualLines[l];
                var top = visualLine.VisualTop;
                if (documentPoint.Y < top || documentPoint.Y > top + visualLine.Height)
                {
                    continue;
                }

                var elements = visualLine.Elements;
                for (var e = 0; e < elements.Count; e++)
                {
                    var element = elements[e];
                    if (element.DocumentLength != 0 || element.VisualLength == 0)
                    {
                        continue;
                    }

                    var offset = visualLine.StartOffset + element.RelativeTextOffset;
                    var (padLeft, padRight) = paddingByOffset.TryGetValue(offset, out var padding) ? padding : default;
                    var startCol = element.VisualColumn + (padLeft ? 1 : 0);
                    var endCol = element.VisualColumn + element.VisualLength - (padRight ? 1 : 0);
                    if (endCol <= startCol)
                    {
                        continue;
                    }

                    var textLines = visualLine.TextLines;
                    for (var t = 0; t < textLines.Count; t++)
                    {
                        var textLine = textLines[t];
                        var lineStart = visualLine.GetTextLineVisualStartColumn(textLine);
                        var lineEnd = lineStart + textLine.Length;
                        var segStart = Math.Max(startCol, lineStart);
                        var segEnd = Math.Min(endCol, lineEnd);
                        if (segEnd <= segStart)
                        {
                            continue;
                        }

                        var x1 = visualLine.GetTextLineVisualXPosition(textLine, segStart);
                        var x2 = visualLine.GetTextLineVisualXPosition(textLine, segEnd);
                        var y1 = visualLine.GetTextLineVisualYPosition(textLine, VisualYPosition.LineTop);
                        var y2 = visualLine.GetTextLineVisualYPosition(textLine, VisualYPosition.LineBottom);
                        if (documentPoint.X >= Math.Min(x1, x2) && documentPoint.X < Math.Max(x1, x2) &&
                            documentPoint.Y >= y1 && documentPoint.Y <= y2)
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        public Task<OpenReport> OpenAsync(string path, CancellationToken cancellationToken) =>
            Dispatcher.UIThread.InvokeAsync(async () =>
            {
                var watch = Stopwatch.StartNew();
                var model = FileDocumentViewModel.Create();
                await model.LoadAsync(path, cancellationToken).ConfigureAwait(true);
                var loadMs = watch.Elapsed.TotalMilliseconds;

                watch.Restart();
                var view = new FileDocumentView();
                var viewMs = watch.Elapsed.TotalMilliseconds;

                // The editor's own template and first layout, without a document: what the shell pays for the empty view.
                watch.Restart();
                window.Content = view;
                window.UpdateLayout();
                var templateMs = watch.Elapsed.TotalMilliseconds;

                // Binding the document builds the bridge: folding, adornments, the review overlay, highlighting.
                watch.Restart();
                view.DataContext = model;
                window.UpdateLayout();
                var bridgeMs = watch.Elapsed.TotalMilliseconds;

                // Everything the click does not wait for: queued work at the frame's own priority and later.
                watch.Restart();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var deferredMs = watch.Elapsed.TotalMilliseconds;

                window.Content = null;
                Dispatcher.UIThread.RunJobs();
                await model.ReleaseDocumentAsync().ConfigureAwait(true);
                return new OpenReport(loadMs, viewMs, templateMs, bridgeMs, deferredMs);
            });
    }
}
