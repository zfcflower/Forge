using System.Globalization;
using System.Text;
using Forge.Abstractions;

namespace Forge.Eval;

/// <summary>The summary table: per task and mode, the success rate and the medians the plan's gate is judged on.</summary>
internal static class Report
{
    public static string Build(IReadOnlyList<RunResult> results, EvalOptions options, ModelPricing? pricing)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"# Code Mode evaluation — {options.Provider}/{options.Model} ({options.Thinking})\n\n");
        text.Append(CultureInfo.InvariantCulture, $"{results.Count} runs, {options.Reps} per task and mode. Medians over all runs of a cell; cost from the catalog's prices{(pricing is null ? " (unknown: shown as —)" : string.Empty)}.\n\n");
        text.Append("| task | category | mode | ok | requests | input tok | output tok | cache read | cost $ | seconds | tools | inner | tool defs chars |\n");
        text.Append("|---|---|---|---|---|---|---|---|---|---|---|---|---|\n");
        foreach (var cell in results.GroupBy(result => (result.Task, result.Mode)).OrderBy(cell => TaskOrder(cell.Key.Task)).ThenBy(cell => cell.Key.Mode))
        {
            var runs = cell.ToList();
            text.Append(CultureInfo.InvariantCulture,
                $"| {cell.Key.Task} | {runs[0].Category} | {cell.Key.Mode} | {runs.Count(run => run.Ok)}/{runs.Count} | " +
                $"{Median(runs, run => run.Requests)} | {Median(runs, run => run.InputTokens)} | {Median(runs, run => run.OutputTokens)} | " +
                $"{Median(runs, run => run.CacheReadTokens)} | {Cost(runs, pricing)} | {Median(runs, run => run.Seconds):F0} | " +
                $"{Median(runs, run => run.ToolCalls)} | {Median(runs, run => run.InnerCalls)} | {Median(runs, run => run.ToolDefinitionChars)} |\n");
        }

        text.Append("\n## By mode\n\n| mode | ok | median requests | total input tok | total output tok | total cost $ | median seconds |\n|---|---|---|---|---|---|---|\n");
        foreach (var mode in results.GroupBy(result => result.Mode).OrderBy(mode => mode.Key))
        {
            var runs = mode.ToList();
            text.Append(CultureInfo.InvariantCulture,
                $"| {mode.Key} | {runs.Count(run => run.Ok)}/{runs.Count} | {Median(runs, run => run.Requests)} | {runs.Sum(run => run.InputTokens)} | " +
                $"{runs.Sum(run => run.OutputTokens)} | {TotalCost(runs, pricing)} | {Median(runs, run => run.Seconds):F0} |\n");
        }

        return text.ToString();
    }

    private static int TaskOrder(string id) => int.Parse(id.AsSpan(1), CultureInfo.InvariantCulture);

    private static double Median(List<RunResult> runs, Func<RunResult, double> value)
    {
        var sorted = runs.Select(value).Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) / 2;
    }

    private static double RunCost(RunResult run, ModelPricing pricing) =>
        ((Math.Max(0, run.InputTokens - run.CacheReadTokens - run.CacheWriteTokens) * pricing.Input)
         + (run.CacheReadTokens * pricing.CacheRead)
         + (run.CacheWriteTokens * pricing.CacheWrite)
         + (run.OutputTokens * pricing.Output)) / 1_000_000d;

    private static string Cost(List<RunResult> runs, ModelPricing? pricing) =>
        pricing is null ? "—" : Median(runs, run => RunCost(run, pricing)).ToString("F4", CultureInfo.InvariantCulture);

    private static string TotalCost(List<RunResult> runs, ModelPricing? pricing) =>
        pricing is null ? "—" : runs.Sum(run => RunCost(run, pricing)).ToString("F4", CultureInfo.InvariantCulture);
}
