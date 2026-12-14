using System.Globalization;
using System.Text;
using Forge.App.Changes.Markdown;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.ViewModels.Preview;
using Forge.Editor.Diff;
using Forge.Editor.Text;
using Forge.Workspace;

namespace Forge.Bench;

/// <summary>
/// Benchmarks for the sidebar tree collections, changed-file tree, Markdown parser/streaming,
/// diff anchor/line diff, and table/palette preview hot paths.
/// </summary>
internal static class UiPerfScenarios
{
    public static IEnumerable<BenchScenario> Create(Fixtures fixtures)
    {
        yield return SidebarCollections();
        yield return ChangedTree();
        yield return MarkdownParse();
        yield return MarkdownStream();
        yield return DiffAnchorReanchor();
        yield return DiffLineCompute();
        yield return PreviewTable(fixtures);
        yield return PreviewPalette(fixtures);
    }

    private static BenchScenario SidebarCollections() =>
        new(
            "sidebar.collections",
            "sidebar",
            Heavy: false,
            PrepareAsync: _ =>
            {
                const int total = 2000;
                const int batch = 250;
                var baseItems = new int[total];
                var syncedTarget = new int[total];
                var insertItems = new int[batch];
                for (var i = 0; i < total; i++)
                {
                    baseItems[i] = i;
                    syncedTarget[i] = (i & 3) == 0 ? i + 100_000 : i;
                }

                for (var i = 0; i < batch; i++)
                {
                    insertItems[i] = 50_000 + i;
                }

                var range = new RangeObservableCollection<int>();
                var syncList = new RangeObservableCollection<int>();

                return Task.FromResult(new BenchCase
                {
                    Warmup = 10,
                    Iterations = 100,
                    Note = $"{total} items, InsertRange/RemoveRange({batch}) + CollectionSync.Sync",
                    Run = _ =>
                    {
                        range.ReplaceAll(baseItems);
                        range.InsertRange(10, insertItems);
                        range.RemoveRange(10, batch);

                        syncList.ReplaceAll(baseItems);
                        CollectionSync.Sync(syncList, syncedTarget);
                        return Task.FromResult(new OpResult(Items: total, Signature: range.Count + syncList.Count));
                    },
                });
            });

    private static BenchScenario ChangedTree() =>
        new(
            "sidebar.changed-tree",
            "sidebar",
            Heavy: false,
            PrepareAsync: _ =>
            {
                const int fileCount = 400;
                var hunks = new[]
                {
                    new Forge.Workspace.DiffHunk(1, 5, 1, 8,
                    [
                        new Forge.Workspace.DiffLine(Forge.Workspace.DiffLineKind.Removed, 1, 0, "old"),
                        new Forge.Workspace.DiffLine(Forge.Workspace.DiffLineKind.Added, 0, 1, "new1"),
                        new Forge.Workspace.DiffLine(Forge.Workspace.DiffLineKind.Added, 0, 2, "new2"),
                    ]),
                };
                var diffs = new FileDiffViewModel[fileCount];
                for (var i = 0; i < fileCount; i++)
                {
                    var d1 = i / 80;
                    var d2 = (i / 16) % 5;
                    var d3 = (i / 4) % 4;
                    var path = $"src/Mod{d1}/Sub{d2}/Area{d3}/File{i:D4}.cs";
                    diffs[i] = new FileDiffViewModel(new FileDiff(path, path, FileDiffStatus.Modified, IsBinary: false, hunks));
                }

                var tree = new ChangedFileTree(static _ => { });
                tree.Replace(diffs);
                var pickTargets = tree.Rows.Where(static n => !n.IsDirectory).Take(100).Select(static n => n.Key!).ToArray();

                return Task.FromResult(new BenchCase
                {
                    Warmup = 5,
                    Iterations = 50,
                    Note = $"{fileCount} changed files in 4-level tree: Replace + PickViewed + Prune",
                    Run = _ =>
                    {
                        tree.Replace(diffs);
                        tree.PickViewed(false);
                        tree.Prune(true);
                        var count = tree.Rows.Count + pickTargets.Length;
                        return Task.FromResult(new OpResult(Items: fileCount, Signature: count));
                    },
                });
            });

    private static BenchScenario MarkdownParse() =>
        new(
            "markdown.parse",
            "markdown",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var lines = BuildMarkdownLines(600);
                return Task.FromResult(new BenchCase
                {
                    Warmup = 10,
                    Iterations = 120,
                    Note = $"{lines.Length} lines: plain paragraphs, inline code, links, lists, tables, HTML",
                    Run = _ =>
                    {
                        var blocks = MarkdownBlockParser.Parse(lines, final: true);
                        return Task.FromResult(new OpResult(Items: blocks.Count, Signature: blocks.Count));
                    },
                });
            });

    private static BenchScenario MarkdownStream() =>
        new(
            "markdown.stream",
            "markdown",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var text = string.Join('\n', BuildMarkdownLines(300));
                var chunks = new List<string>(text.Length / 48 + 1);
                for (var i = 0; i < text.Length; i += 48)
                {
                    chunks.Add(text.Substring(i, Math.Min(48, text.Length - i)));
                }

                return Task.FromResult(new BenchCase
                {
                    Warmup = 5,
                    Iterations = 40,
                    Note = $"{chunks.Count} streamed chunks (48 chars each) + Complete()",
                    Run = _ =>
                    {
                        var doc = new StreamingMarkdown();
                        foreach (var chunk in chunks)
                        {
                            doc.Append(chunk);
                        }

                        doc.Complete();
                        return Task.FromResult(new OpResult(Items: doc.Stable.Count, Signature: doc.Revision));
                    },
                });
            });

    private static BenchScenario DiffAnchorReanchor() =>
        new(
            "diff.anchor",
            "diff",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var oldText = BuildCodeText(2000, shiftHeader: false);
                var newText = BuildCodeText(2000, shiftHeader: true);
                var oldSnap = new TextDocument(oldText).Snapshot;
                var newSnap = new TextDocument(newText).Snapshot;
                var anchor = CommentAnchor.Create("src/Sample.cs", oldSnap, 1100, 1105);

                return Task.FromResult(new BenchCase
                {
                    Warmup = 3,
                    Iterations = 25,
                    Note = "2,000-line file, fuzzy reanchor after edit/shift",
                    Run = _ =>
                    {
                        var result = CommentAnchorSearch.Reanchor(anchor, newSnap);
                        return Task.FromResult(new OpResult(Items: 1, Signature: result.StartLine));
                    },
                });
            });

    private static BenchScenario DiffLineCompute() =>
        new(
            "diff.linediff",
            "diff",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var oldSnap = new TextDocument(BuildCodeText(2000, shiftHeader: false)).Snapshot;
                var newSnap = new TextDocument(BuildCodeText(2000, shiftHeader: true)).Snapshot;
                var options = new DiffOptions { IgnoreWhitespace = true, IgnoreLineEndings = true };

                return Task.FromResult(new BenchCase
                {
                    Warmup = 5,
                    Iterations = 50,
                    Note = "2,000-line TextSnapshot diff with IgnoreWhitespace + IgnoreLineEndings",
                    Run = _ =>
                    {
                        var result = LineDiff.Compute(oldSnap, newSnap, options);
                        return Task.FromResult(new OpResult(Items: result.Lines.Count, Signature: result.ChangedCount));
                    },
                });
            });

    private static BenchScenario PreviewTable(Fixtures fixtures) =>
        new(
            "preview.table",
            "preview",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var sb = new StringBuilder(20_000 * 64);
                sb.AppendLine("id,name,status,duration_ms,notes");
                for (var i = 0; i < 20_000; i++)
                {
                    sb.Append(CultureInfo.InvariantCulture, $"{i},\"item-{i}\",ok,{i % 97}.5,\"plain row {i} with sample text\"\n");
                }

                var payload = sb.ToString();
                var path = fixtures.Workspace.WriteTextFile("preview/sample.csv", payload);

                return Task.FromResult(new BenchCase
                {
                    Warmup = 3,
                    Iterations = 20,
                    Note = "20,000-row CSV parsed to maxRows=500 + count skipped rows",
                    Run = ct =>
                    {
                        using var reader = new StreamReader(path);
                        var parsed = TablePreviewReader.Parse(reader, 500, ',', ct);
                        return Task.FromResult(new OpResult(Items: parsed.TotalRows, Signature: parsed.SkippedRows));
                    },
                });
            });

    private static BenchScenario PreviewPalette(Fixtures fixtures) =>
        new(
            "preview.palette",
            "preview",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var payload = Fixtures.MakeText(256 * 1024);
                var path = fixtures.Workspace.WriteTextFile("preview/palette-256k.txt", payload);
                var preview = new PalettePreview();

                return Task.FromResult(new BenchCase
                {
                    Warmup = 5,
                    Iterations = 40,
                    Note = "256 KiB file head-40 preview (cold read each call)",
                    Run = async ct =>
                    {
                        preview.Clear();
                        var text = await preview.ReadAsync(path, line: 1, ct).ConfigureAwait(false);
                        return new OpResult(Items: 1, Signature: text?.Length ?? 0);
                    },
                });
            });

    private static string[] BuildMarkdownLines(int count)
    {
        var lines = new string[count];
        for (var i = 0; i < count; i++)
        {
            lines[i] = (i % 12) switch
            {
                0 => $"## Section {i}",
                1 => "Plain narrative text with normal words and no special markup characters at all for fast path.",
                2 => "Text with `src/Forge.App/Program.cs` inline code and a [link](https://example.com) inside sentence.",
                3 => "",
                4 => "- bullet item one with **bold** and *italic* words",
                5 => "- bullet item two with `Console.WriteLine()` snippet",
                6 => "",
                7 => "| Column A | Column B | Column C |",
                8 => "| :--- | :---: | ---: |",
                9 => $"| value-{i} | `code-{i}` | 123.45 |",
                10 => "```csharp",
                _ => "var sum = a + b;",
            };
            if (i % 12 == 11 && i + 1 < count)
            {
                lines[++i] = "```";
            }
        }

        return lines;
    }

    private static string BuildCodeText(int lines, bool shiftHeader)
    {
        var sb = new StringBuilder(lines * 48);
        if (shiftHeader)
        {
            sb.AppendLine("// inserted header line 1");
            sb.AppendLine("// inserted header line 2");
            sb.AppendLine("// inserted header line 3");
        }

        for (var i = 0; i < lines; i++)
        {
            if (shiftHeader && i == 1102)
            {
                sb.AppendLine($"    var value_{i} = ComputeModified({i}, input);");
            }
            else
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"    var value_{i} = ComputeValue({i}, input);");
            }
        }

        return sb.ToString();
    }
}
