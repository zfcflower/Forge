using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using Forge.App.Editing;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.App.Views;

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
    }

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
    private sealed class EditorRig
    {
        private static Task<EditorRig>? starting;
        private Window window = null!;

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

        private TextEditor? hoverEditor;
        private EditorHoverCard? hoverCard;
        private TextBlock? hoverTip;
        private int variant;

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
