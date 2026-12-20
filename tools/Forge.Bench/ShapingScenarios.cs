using Forge.Abstractions;
using Forge.IO.Tools;

namespace Forge.Bench;

/// <summary>
/// The shaped <c>grep</c> (wave W1): one query whose answer is capped per file and in total, against the same query
/// uncapped. Its <see cref="OpResult.Signature"/> is the UTF-8 byte count of the answer — the tool's own cost is
/// microseconds either way, and what the model pays is what comes back.
/// </summary>
internal static class ShapingScenarios
{
    /// <summary>Files in the grep fixture, matching lines per file, and the line count that makes the total bite.</summary>
    private const int GrepFiles = 20;
    private const int GrepHitsPerFile = 40;

    public static IEnumerable<BenchScenario> Create(Fixtures fixtures)
    {
        yield return GrepShaped(fixtures);
    }

    /// <summary>Writes one fixture file, creating its directory: the workspace's FileAt only maps the name.</summary>
    private static void Write(Fixtures fixtures, string relative, string content)
    {
        var path = fixtures.Workspace.FileAt(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>One <c>grep</c> held to a UTF-8 byte budget against the same query uncapped.</summary>
    private static BenchScenario GrepShaped(Fixtures fixtures) =>
        new(
            "shaping.grep.totalBytes",
            "grep",
            Heavy: false,
            PrepareAsync: _ =>
            {
                for (var index = 0; index < GrepFiles; index++)
                {
                    var lines = new List<string>(GrepHitsPerFile);
                    for (var hit = 0; hit < GrepHitsPerFile; hit++)
                    {
                        lines.Add(string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"const int Value{index:D2}_{hit:D3} = Compute(ApprovalRequest, {hit});"));
                    }

                    Write(fixtures, $"shaping/grep/f{index:D2}.cs", string.Join('\n', lines) + "\n");
                }

                var root = fixtures.Workspace.Root;
                var tool = new GrepTool(new ToolOptions { RipgrepPath = null });
                const string plain = """{"pattern":"ApprovalRequest","path":"shaping/grep"}""";
                const string shaped =
                    """{"pattern":"ApprovalRequest","path":"shaping/grep","totalBytes":4000}""";

                return Task.FromResult(new BenchCase
                {
                    Run = async ct =>
                    {
                        var result = await tool
                            .InvokeAsync(new ToolCall("call", "grep", shaped), new ToolContext("bench", root), ct)
                            .ConfigureAwait(false);
                        var bytes = OutputText.ByteCount(result.Content);
                        return new OpResult(bytes, GrepFiles, bytes, $"bytes={bytes}");
                    },
                    Baseline = async ct =>
                    {
                        var result = await tool
                            .InvokeAsync(new ToolCall("call", "grep", plain), new ToolContext("bench", root), ct)
                            .ConfigureAwait(false);
                        var bytes = OutputText.ByteCount(result.Content);
                        return new OpResult(bytes, GrepFiles, bytes, $"bytes={bytes}");
                    },
                    BaselineName = "uncapped grep",
                    ProcessWideAllocation = true,
                    Check = comparison => comparison.Implementation.Signature <= 4_600
                        ? new Verdict("shaped grep stays inside totalBytes", $"{comparison.Implementation.Signature} bytes", true)
                        : new Verdict("shaped grep stays inside totalBytes", $"{comparison.Implementation.Signature} bytes", false),
                });
            });
}
