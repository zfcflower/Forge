using System.Text;
using Forge.Workspace;

namespace Forge.Bench;

/// <summary>
/// Spec search index construction and ranked querying over a realistic multi-module spec tree:
/// <c>specsearch.build</c> measures cold index construction (section splitting, tokenization, stemming, flattening);
/// <c>specsearch.query</c> measures steady-state multi-phrasing BM25+RRF querying and snippet extraction on a warm index.
/// </summary>
internal static class SpecSearchScenarios
{
    private const int SpecCount = 40;

    public static IEnumerable<BenchScenario> Create(Fixtures fixtures)
    {
        yield return Build(fixtures);
        yield return Query(fixtures);
    }

    private static BenchScenario Build(Fixtures fixtures) =>
        new(
            "specsearch.build",
            "specsearch",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var root = PrepareSpecTree(fixtures.Workspace.Root);
                var query = new SpecSearchQuery(["renameSession archive_thread", "eviction cache ledger"], Limit: 10);
                return Task.FromResult(new BenchCase
                {
                    Warmup = 2,
                    Iterations = 20,
                    ProcessWideAllocation = true,
                    Note = $"{SpecCount} active specs; cold SpecGraph refresh + SpecSearchIndex.Build + first query",
                    Run = async ct =>
                    {
                        var graph = new SpecGraph(root);
                        var result = await graph.SearchAsync(query, ct).ConfigureAwait(false);
                        return new OpResult(Items: SpecCount, Signature: result.Total, Observation: $"hits={result.Hits.Count} total={result.Total}");
                    },
                });
            });

    private static BenchScenario Query(Fixtures fixtures) =>
        new(
            "specsearch.query",
            "specsearch",
            Heavy: false,
            PrepareAsync: async ct =>
            {
                var root = PrepareSpecTree(fixtures.Workspace.Root);
                var graph = new SpecGraph(root);
                var query = new SpecSearchQuery(["renameSession archive_thread", "authentication routing ledger"], Limit: 10);
                await graph.SearchAsync(query, ct).ConfigureAwait(false);
                return new BenchCase
                {
                    Warmup = 5,
                    Iterations = 100,
                    Note = $"{SpecCount} active specs; warm index multi-phrasing BM25+RRF query + snippet extraction",
                    Run = async token =>
                    {
                        var result = await graph.SearchAsync(query, token).ConfigureAwait(false);
                        return new OpResult(Items: 1, Signature: result.Total, Observation: $"hits={result.Hits.Count} total={result.Total}");
                    },
                };
            });

    private static string PrepareSpecTree(string workspaceRoot)
    {
        var root = Path.Combine(workspaceRoot, "spec-search-bench");
        if (Directory.Exists(root))
        {
            return root;
        }

        Directory.CreateDirectory(root);
        for (var i = 0; i < SpecCount; i++)
        {
            var dir = Path.Combine(root, "src", $"Module{i:D2}");
            Directory.CreateDirectory(dir);
            var sb = new StringBuilder(4096);
            sb.AppendLine("---");
            sb.AppendLine($"id: module-{i:D2}");
            sb.AppendLine("type: module-design");
            sb.AppendLine($"title: Module {i:D2} Session & Ledger Engine");
            sb.AppendLine("status: active");
            sb.AppendLine($"tags: [core, tier-{i % 4}]");
            sb.AppendLine("---");
            sb.AppendLine();
            sb.AppendLine($"# Module {i:D2}");
            sb.AppendLine();
            for (var s = 0; s < 6; s++)
            {
                sb.AppendLine($"## Section {s}: `renameSession` and `archive_thread` workflow");
                sb.AppendLine();
                sb.AppendLine($"- Renaming a session keeps its history and updates `sessionStoreKey` before posting journal entries to the ledger.");
                sb.AppendLine($"> Authentication runs before routing; eviction drops the coldest cache entries when `maxCacheEntries` is exceeded.");
                sb.AppendLine($"See [[module-{(i + 1) % SpecCount:D2}]] and [design notes](https://example.invalid/spec/{i}/{s}) for **deterministic** behavior.");
                sb.AppendLine();
                sb.AppendLine("```csharp");
                sb.AppendLine("var result = await handler.ExecuteAsync(request, cancellationToken);");
                sb.AppendLine("```");
                sb.AppendLine();
            }

            File.WriteAllText(Path.Combine(dir, "SPEC.md"), sb.ToString());
        }

        return root;
    }
}
