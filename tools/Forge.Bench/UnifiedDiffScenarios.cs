using System.Text;
using Forge.Workspace;

namespace Forge.Bench;

/// <summary>
/// Unified diff parsing over a realistic multi-file git diff (~600 KiB, 50 files x 4 hunks):
/// <c>diffparse.string</c> measures <see cref="UnifiedDiffParser.ParseDetailed(string)"/>;
/// <c>diffparse.stream</c> measures <see cref="UnifiedDiffParser.ParseAsync(TextReader, CancellationToken)"/> over a streaming reader.
/// </summary>
internal static class UnifiedDiffScenarios
{
    private const int FileCount = 50;
    private const int HunksPerFile = 4;

    public static IEnumerable<BenchScenario> Create(Fixtures fixtures)
    {
        yield return ParseString();
        yield return ParseStream();
    }

    private static BenchScenario ParseString() =>
        new(
            "diffparse.string",
            "diffparse",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var diff = BuildSampleDiff();
                return Task.FromResult(new BenchCase
                {
                    Warmup = 5,
                    Iterations = 50,
                    Note = $"{FileCount} files x {HunksPerFile} hunks ({diff.Length / 1024} KiB); UnifiedDiffParser.ParseDetailed(string)",
                    Run = _ =>
                    {
                        var result = UnifiedDiffParser.ParseDetailed(diff);
                        var totalLines = 0;
                        for (var f = 0; f < result.Files.Count; f++)
                        {
                            var hunks = result.Files[f].Hunks;
                            for (var h = 0; h < hunks.Count; h++)
                            {
                                totalLines += hunks[h].Lines.Count;
                            }
                        }

                        return Task.FromResult(new OpResult(Items: result.Files.Count, Signature: totalLines, Observation: $"files={result.Files.Count} lines={totalLines} issues={result.Issues.Count}"));
                    },
                });
            });

    private static BenchScenario ParseStream() =>
        new(
            "diffparse.stream",
            "diffparse",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var bytes = Encoding.UTF8.GetBytes(BuildSampleDiff());
                return Task.FromResult(new BenchCase
                {
                    Warmup = 5,
                    Iterations = 40,
                    ProcessWideAllocation = true,
                    Note = $"{FileCount} files x {HunksPerFile} hunks ({bytes.Length / 1024} KiB UTF-8); UnifiedDiffParser.ParseAsync(StreamReader)",
                    Run = async ct =>
                    {
                        using var stream = new MemoryStream(bytes, writable: false);
                        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                        var files = await UnifiedDiffParser.ParseAsync(reader, ct).ConfigureAwait(false);
                        var totalLines = 0;
                        for (var f = 0; f < files.Count; f++)
                        {
                            var hunks = files[f].Hunks;
                            for (var h = 0; h < hunks.Count; h++)
                            {
                                totalLines += hunks[h].Lines.Count;
                            }
                        }

                        return new OpResult(Items: files.Count, Signature: totalLines, Observation: $"files={files.Count} lines={totalLines}");
                    },
                });
            });

    private static string BuildSampleDiff()
    {
        var sb = new StringBuilder(640 * 1024);
        for (var f = 0; f < FileCount; f++)
        {
            var path = $"src/Forge.Module{f:D2}/Services/Processor{f:D2}.cs";
            sb.Append("diff --git a/").Append(path).Append(" b/").Append(path).Append('\n');
            sb.Append("index 1234567..89abcdef 100644\n");
            sb.Append("--- a/").Append(path).Append('\n');
            sb.Append("+++ b/").Append(path).Append('\n');
            for (var h = 0; h < HunksPerFile; h++)
            {
                var start = (h * 60) + 10;
                sb.Append("@@ -").Append(start).Append(",24 +").Append(start).Append(",26 @@ public sealed class Processor").Append(f).Append('\n');
                for (var c = 0; c < 6; c++)
                {
                    sb.Append("         var state").Append(c).Append(" = ComputeTransition(input, context, cancellationToken);\n");
                }

                for (var r = 0; r < 12; r++)
                {
                    sb.Append("-        var legacyValue").Append(r).Append(" = OldPipeline.ExecuteStep(state0, ").Append(r).Append(", options);\n");
                }

                for (var a = 0; a < 14; a++)
                {
                    sb.Append("+        var optimizedValue").Append(a).Append(" = SpanPipeline.ExecuteStep(state0.AsSpan(), ").Append(a).Append(", options);\n");
                }

                for (var c = 0; c < 6; c++)
                {
                    sb.Append("         RecordCheckpoint(state").Append(c).Append(", metrics, stopwatch.Elapsed);\n");
                }
            }
        }

        return sb.ToString();
    }
}
