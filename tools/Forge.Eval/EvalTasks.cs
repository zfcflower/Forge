using System.Text.RegularExpressions;

namespace Forge.Eval;

/// <summary>One evaluation task: what the agent is asked, and how its result is judged from the workspace and its answer.</summary>
internal sealed record EvalTask(
    string Id,
    string Category,
    string Prompt,
    Func<string, string, Task<(bool Ok, string Detail)>> Check);

/// <summary>
/// The task set (reports/codemode-plan.md, item 1): single-point edits, cross-file changes, search-then-filter questions
/// and heavy scans, all on a clone of this repository's HEAD and all judged mechanically - a file's content, a build, or
/// a fact the harness computes itself from the clone.
/// </summary>
internal static partial class EvalTasks
{
    private const string Rules =
        "\n\nDo exactly what is asked and nothing more: change no other file, and do not update docs or tests or run builds, "
        + "tests or benchmarks unless the task itself asks for it. Work only inside the workspace. Do not ask questions and do "
        + "not start sub-agents. When you are done, reply with one short line.";

    public static IReadOnlyList<EvalTask> All { get; } =
    [
        new("T1", "single-edit",
            "In src/Forge.IO/Tools/ReadTool.cs change the value of the constant MaxWindowBytes from 4 * 1024 * 1024 to 3 * 1024 * 1024." + Rules,
            (root, _) => Contains(root, "src/Forge.IO/Tools/ReadTool.cs", "MaxWindowBytes = 3 * 1024 * 1024;", "MaxWindowBytes = 4 * 1024 * 1024;")),
        new("T2", "single-edit",
            "In src/Forge.Core/Agents/CompactionPolicy.cs change MaxFruitlessAttempts from 2 to 3." + Rules,
            (root, _) => Contains(root, "src/Forge.Core/Agents/CompactionPolicy.cs", "MaxFruitlessAttempts = 3;", "MaxFruitlessAttempts = 2;")),
        new("T3", "single-edit",
            "In src/Forge.App/Preferences/AppPreferences.cs change DefaultCodeScriptMaxConcurrentCalls from 8 to 6." + Rules,
            (root, _) => Contains(root, "src/Forge.App/Preferences/AppPreferences.cs", "DefaultCodeScriptMaxConcurrentCalls = 6;", "DefaultCodeScriptMaxConcurrentCalls = 8;")),
        new("T4", "single-edit",
            "Append the line `Evaluation marker.` as the new last line of README.md." + Rules,
            async (root, _) =>
            {
                var lines = (await File.ReadAllTextAsync(Path.Combine(root, "README.md"))).TrimEnd('\r', '\n').Split('\n');
                return (lines[^1].Trim() == "Evaluation marker.", "last line: " + lines[^1].Trim());
            }),
        new("T5", "cross-file",
            "Rename the method ShellPolicy.FileAppPath to FileAppWord everywhere it is declared or called in src/, then make sure `dotnet build src/Forge.IO` succeeds." + Rules,
            async (root, _) =>
            {
                var old = CountIn(root, "src", "*.cs", @"\bFileAppPath\b");
                var renamed = CountIn(root, "src", "*.cs", @"\bFileAppWord\b");
                var build = await Build(root, "src/Forge.IO");
                return (old == 0 && renamed == 3 && build.Ok, $"old={old} new={renamed} build={build.Ok}");
            }),
        new("T6", "cross-file",
            "In src/Forge.App/Composition/AppComposition.cs rename the constant ScriptWorkerGcHeapLimitBytes to ScriptWorkerHeapLimitBytes, including every use." + Rules,
            (root, _) =>
            {
                var old = CountIn(root, "src", "*.cs", @"\bScriptWorkerGcHeapLimitBytes\b");
                var renamed = CountIn(root, "src", "*.cs", @"\bScriptWorkerHeapLimitBytes\b");
                return Task.FromResult((old == 0 && renamed == 2, $"old={old} new={renamed}"));
            }),
        new("T7", "search",
            "Which tools in src/Forge.IO/Tools declare ToolSideEffect.Write as their side effect? Answer with the tool names (the names the model calls them by), comma-separated, nothing else." + Rules,
            (_, answer) =>
            {
                string[] expected = ["write", "edit", "copy", "move", "delete"];
                var missing = expected.Where(name => !Regex.IsMatch(answer, $@"\b{name}\b", RegexOptions.IgnoreCase)).ToArray();
                return Task.FromResult((missing.Length == 0, missing.Length == 0 ? "all five" : "missing " + string.Join(',', missing)));
            }),
        new("T8", "search",
            "List every C# file under src/ that mentions IBoundedOutputTool. Answer with the workspace-relative paths, one per line, nothing else." + Rules,
            (root, answer) =>
            {
                var expected = FilesIn(root, "src", "*.cs", @"IBoundedOutputTool");
                var normalized = answer.Replace('\\', '/');
                var missing = expected.Where(path => !normalized.Contains(path, StringComparison.OrdinalIgnoreCase)).ToArray();
                return Task.FromResult((missing.Length == 0, $"expected {expected.Count}, missing {missing.Length}"));
            }),
        new("T9", "edit-build",
            "In src/Forge.IO/Tools/ReadTool.cs add the line `internal const int EvalProbe = 42;` right after the MaxWindowBytes constant, then run `dotnet build src/Forge.IO` and make sure it succeeds." + Rules,
            async (root, _) =>
            {
                var text = await File.ReadAllTextAsync(Path.Combine(root, "src/Forge.IO/Tools/ReadTool.cs"));
                var build = await Build(root, "src/Forge.IO");
                return (text.Contains("internal const int EvalProbe = 42;", StringComparison.Ordinal) && build.Ok, $"build={build.Ok}");
            }),
        new("T10", "heavy",
            "Count how many times the attribute `[Fact]` appears in the C# files under tests/Forge.App.Tests and write just that number to the file eval/fact-count.txt." + Rules,
            async (root, _) =>
            {
                var expected = CountIn(root, "tests/Forge.App.Tests", "*.cs", @"\[Fact\]");
                var path = Path.Combine(root, "eval", "fact-count.txt");
                var written = File.Exists(path) ? (await File.ReadAllTextAsync(path)).Trim() : "(missing)";
                return (written == expected.ToString(System.Globalization.CultureInfo.InvariantCulture), $"expected {expected}, wrote {written}");
            }),
    ];

    private static async Task<(bool Ok, string Detail)> Contains(string root, string relative, string wanted, string gone)
    {
        var text = await File.ReadAllTextAsync(Path.Combine(root, relative));
        var ok = text.Contains(wanted, StringComparison.Ordinal) && !text.Contains(gone, StringComparison.Ordinal);
        return (ok, ok ? "changed" : "not changed as asked");
    }

    private static int CountIn(string root, string directory, string pattern, string regex)
    {
        var expression = new Regex(regex);
        return Directory.EnumerateFiles(Path.Combine(root, directory), pattern, SearchOption.AllDirectories)
            .Where(path => !IsBuildOutput(path))
            .Sum(path => expression.Count(File.ReadAllText(path)));
    }

    private static List<string> FilesIn(string root, string directory, string pattern, string regex)
    {
        var expression = new Regex(regex);
        return [.. Directory.EnumerateFiles(Path.Combine(root, directory), pattern, SearchOption.AllDirectories)
            .Where(path => !IsBuildOutput(path) && expression.IsMatch(File.ReadAllText(path)))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))];
    }

    private static bool IsBuildOutput(string path) =>
        path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        || path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal);

    private static async Task<(bool Ok, string Output)> Build(string root, string project)
    {
        var (exit, output) = await Shell.RunAsync("dotnet", ["build", project, "-nologo", "-v:q"], root, TimeSpan.FromMinutes(10));
        return (exit == 0, output);
    }
}
