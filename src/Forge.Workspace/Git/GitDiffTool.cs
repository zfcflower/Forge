using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Workspace;

/// <summary>Shows what the branch changes against its base plus everything not committed yet, for self-review.</summary>
internal sealed class GitDiffTool(GitCli git, Func<int> inlineBytes, Func<int> maxLines) : GitToolBase(
    git,
    GitTools.DiffName,
    "Show branch diff (`git diff <base>...HEAD`) plus uncommitted working-tree diff and untracked files (`base` defaults to repo's default branch). " +
    "Stops at session inline byte and line budgets and lists omitted files (read them with `paths`); pass `statOnly: true` for file counts only.",
    """
    {"type":"object","properties":{"base":{"type":"string","description":"Base commit/ref (default: repo's default branch)."},"paths":{"type":"array","items":{"type":"string"},"description":"Limit diff to these paths."},"statOnly":{"type":"boolean","description":"Return per-file line counts instead of diff text (default false)."}},"additionalProperties":false}
    """,
    ToolSideEffect.ReadOnly)
{
    /// <summary>
    /// The session's inline answer budget, read per call: the most diff text one read shows, in UTF-8 bytes. The git tools
    /// have no number of their own - a read that showed more than one answer holds would hand the model text the loop then
    /// has to move out.
    /// </summary>
    private readonly Func<int> inlineBytes = inlineBytes;

    private readonly Func<int> maxLines = maxLines;

    private const int MaxListed = 100;

    protected override async ValueTask<ToolResult> InvokeCoreAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {
        GitToolJson.EnsureObject(arguments, "base", "paths", "statOnly");

        var directory = context.WorkingDirectory;
        var paths = GitToolJson.Strings(arguments, "paths");
        var statOnly = GitToolJson.Boolean(arguments, "statOnly", false);
        var requested = GitToolJson.String(arguments, "base");
        var usedDefaultBase = string.IsNullOrWhiteSpace(requested);
        var baseName = usedDefaultBase
            ? await Git.GetDefaultBranchAsync(directory, ct).ConfigureAwait(false)
            : requested;
        var head = await Git.RevParseAsync(directory, "HEAD", ct).ConfigureAwait(false);

        string? range = null;
        if (baseName is null)
        {
            // A repository without commits has no base to compare with; the uncommitted tree is the whole change.
            if (head is not null)
            {
                return new ToolResult(
                    "No default branch could be resolved (no origin/HEAD, main, master or trunk); pass base explicitly.",
                    IsError: true);
            }
        }
        else
        {
            if (baseName[0] == '-')
            {
                return new ToolResult(
                    $"Base '{baseName}' is not a revision: a leading '-' would be read as a git option.",
                    IsError: true);
            }

            if (await Git.RevParseAsync(directory, baseName, ct).ConfigureAwait(false) is null)
            {
                return new ToolResult(
                    $"Base '{baseName}' does not resolve in this repository; fetch first, or pass base explicitly.",
                    IsError: true);
            }

            range = baseName + "...HEAD";
        }

        var active = context.Budget is { Spills: true } loopBudget
            ? loopBudget
            : OutputBudget.Create(Math.Max(1, inlineBytes()), Math.Max(1, maxLines()));
        var limit = Math.Max(1, active.InlineBytes);
        var lineCeiling = Math.Max(1, active.MaxLines);
        string text;
        try
        {
            text = statOnly
                ? await StatAsync(directory, range, paths, head, limit, lineCeiling, ct).ConfigureAwait(false)
                : await TextAsync(directory, range, paths, head, limit, lineCeiling, ct).ConfigureAwait(false);
        }
        catch (GitOutputTruncatedException)
        {
            return new ToolResult(
                $"The diff against {baseName ?? "the working tree"} is larger than git's capture limit; narrow it with " +
                "paths, or read statOnly first.",
                IsError: true);
        }

        return new ToolResult(text.Length == 0
            ? baseName is null
                ? "No commits yet, and nothing uncommitted."
                : $"No changes against {baseName} and nothing uncommitted."
            : text)
        {
            // A single file larger than the budget is left whole for the loop to save and preview; everything else this tool
            // built already fits the loop's own byte and line bounds and must not be cut or saved a second time.
            SelfBounded = !OutputText.Exceeds(text, limit, lineCeiling),
        };
    }

    private sealed class Unit(string path)
    {
        public string Path { get; } = path;

        public List<(bool Committed, FileDiff File)> Pieces { get; } = [];
    }

    private async Task<string> TextAsync(
        string directory,
        string? range,
        IReadOnlyList<string> paths,
        string? head,
        int budget,
        int lineCeiling,
        CancellationToken ct)
    {
        // The file lists are independent git calls, so they run side by side; untracked files come with the uncommitted one.
        var committedTask = range is null
            ? Task.FromResult<IReadOnlyList<FileDiff>>([])
            : Git.GetDiffAsync(directory, new GitDiffOptions { From = range, Paths = paths }, ct);
        var stagedTask = head is null
            ? Git.GetDiffAsync(directory, new GitDiffOptions { Staged = true, Paths = paths }, ct)
            : Task.FromResult<IReadOnlyList<FileDiff>>([]);
        var uncommittedTask = Git.GetDiffAsync(
            directory,
            new GitDiffOptions { From = head, Paths = paths, IncludeUntracked = true },
            ct);
        await Task.WhenAll(committedTask, stagedTask, uncommittedTask).ConfigureAwait(false);

        // One unit per path: a file changed both in commits and in the worktree is shown (or left out) as a whole, so
        // "shown" means every change of that file was shown.
        var units = new List<Unit>();
        var byPath = new Dictionary<string, Unit>(StringComparer.Ordinal);
        void Add(bool committed, IReadOnlyList<FileDiff> files)
        {
            foreach (var file in files)
            {
                if (!byPath.TryGetValue(file.Path, out var unit))
                {
                    unit = new Unit(file.Path);
                    byPath[file.Path] = unit;
                    units.Add(unit);
                }

                unit.Pieces.Add((committed, file));
            }
        }

        Add(true, committedTask.Result);
        Add(false, stagedTask.Result);
        Add(false, uncommittedTask.Result);

        // One byte and line budget for the whole call: the loop's own when inside an agent loop, else the configured
        // defaults. Counts are UTF-8 bytes and lines, so CJK paths and diff text weigh what the loop sees.
        var blocks = new List<string>(units.Count);
        var blockBytes = new List<int>(units.Count);
        var blockLines = new List<int>(units.Count);
        var usedBytes = 0;
        var usedLines = 0;
        var fit = 0;
        for (; fit < units.Count; fit++)
        {
            var block = RenderUnit(units[fit], range);
            var bytes = OutputText.ByteCount(block);
            var lines = OutputText.LineCount(block);
            if (fit > 0 && (usedBytes + bytes > budget || usedLines + lines > lineCeiling))
            {
                break;
            }

            blocks.Add(block);
            blockBytes.Add(bytes);
            blockLines.Add(lines);
            usedBytes += bytes;
            usedLines += lines;
        }

        // The "not shown" footer counts against both caps too: give up the last shown files until the whole answer fits.
        // A single file larger than either cap is left whole for the loop's spill/preview; if no normal file fits with the
        // footer, the footer alone stays and names the budget, with its own list bounded by the same caps.
        var footer = string.Empty;
        while (fit < units.Count)
        {
            var builder = new StringBuilder();
            AppendLeftOut(
                builder,
                fit,
                units.Count,
                units.GetRange(fit, units.Count - fit),
                budget,
                lineCeiling,
                fit == 0 ? budget - usedBytes : int.MaxValue,
                fit == 0 ? lineCeiling - usedLines : int.MaxValue);
            var candidate = builder.ToString();
            var firstOversized = fit == 1 && (blockBytes[0] > budget || blockLines[0] > lineCeiling);
            if (fit == 0
                || firstOversized
                || (usedBytes + OutputText.ByteCount(candidate) <= budget
                    && usedLines + OutputText.LineCount(candidate) <= lineCeiling))
            {
                footer = candidate;
                break;
            }

            fit--;
            usedBytes -= blockBytes[fit];
            usedLines -= blockLines[fit];
            blocks.RemoveAt(fit);
            blockBytes.RemoveAt(fit);
            blockLines.RemoveAt(fit);
        }

        var text = new StringBuilder(usedBytes + footer.Length);
        for (var i = 0; i < fit; i++)
        {
            if (blockBytes[i] > budget || blockLines[i] > lineCeiling)
            {
                var reason = blockBytes[i] > budget
                    ? "this diff is longer than " + budget.ToString(CultureInfo.InvariantCulture) + " bytes"
                    : "this diff is longer than " + lineCeiling.ToString(CultureInfo.InvariantCulture) + " lines";
                text.Append(HarnessMarkers.Fact(
                    units[i].Path
                    + ": "
                    + reason
                    + " · it may arrive as a preview; full output is saved to a file when over budget")).Append('\n');
            }

            text.Append(blocks[i]);
        }

        text.Append(footer);

        return text.ToString();
    }

    private static string RenderUnit(Unit unit, string? range)
    {
        var block = new StringBuilder(512);
        foreach (var (committed, file) in unit.Pieces)
        {
            block.Append(committed ? "# committed, " + range : "# uncommitted").Append('\n').Append(UnifiedDiffText.Render(file));
        }

        return block.ToString();
    }

    private static void AppendLeftOut(
        StringBuilder text,
        int shownCount,
        int totalCount,
        List<Unit> left,
        int budget,
        int maxLines,
        int remainingBytes,
        int remainingLines)
    {
        var header = HarnessMarkers.FactJoin(
            shownCount.ToString(CultureInfo.InvariantCulture) + " of " + totalCount.ToString(CultureInfo.InvariantCulture) + " files shown",
            "this read is capped at about " + budget.ToString(CultureInfo.InvariantCulture) + " bytes and "
                + maxLines.ToString(CultureInfo.InvariantCulture) + " lines",
            "not shown yet: read them with git_diff and paths");
        var lead = shownCount > 0;
        text.Append(lead ? "\n" : string.Empty).Append(header).Append('\n');
        var usedBytes = OutputText.ByteCount(header) + 1 + (lead ? 1 : 0);
        var usedLines = 2 - (lead ? 0 : 1);
        var listed = 0;
        foreach (var unit in left)
        {
            if (listed == MaxListed)
            {
                break;
            }

            var line = LeftOutLine(unit);
            var remaining = left.Count - listed - 1;
            var ellipsis = remaining > 0 ? LeftOutMore(remaining) : null;
            var costBytes = OutputText.ByteCount(line) + 1
                + (ellipsis is null ? 0 : OutputText.ByteCount(ellipsis) + 1);
            var costLines = 1 + (ellipsis is null ? 0 : 1);
            if (usedBytes + costBytes > remainingBytes || usedLines + costLines > remainingLines)
            {
                break;
            }

            text.Append(line).Append('\n');
            usedBytes += OutputText.ByteCount(line) + 1;
            usedLines++;
            listed++;
        }

        if (listed < left.Count)
        {
            var ellipsis = LeftOutMore(left.Count - listed);
            if (usedBytes + OutputText.ByteCount(ellipsis) + 1 <= remainingBytes
                && usedLines + 1 <= remainingLines)
            {
                text.Append(ellipsis).Append('\n');
            }
        }
    }

    private static string LeftOutLine(Unit unit)
    {
        var added = 0;
        var removed = 0;
        var binary = false;
        foreach (var (_, file) in unit.Pieces)
        {
            added += file.AddedLineCount;
            removed += file.RemovedLineCount;
            binary |= file.IsBinary;
        }

        return "  " + unit.Path + " | " + (binary
            ? "binary"
            : "+" + added.ToString(CultureInfo.InvariantCulture) + " -" + removed.ToString(CultureInfo.InvariantCulture));
    }

    private static string LeftOutMore(int count) =>
        "  ... and " + count.ToString(CultureInfo.InvariantCulture) + " more; use statOnly for the whole list.";

    private async Task<string> StatAsync(
        string directory,
        string? range,
        IReadOnlyList<string> paths,
        string? head,
        int budget,
        int lineCeiling,
        CancellationToken ct)
    {
        var text = new StringBuilder(512);
        if (range is not null)
        {
            text.Append("# committed, ").Append(range).Append('\n');
            UnifiedDiffText.AppendStat(text, await Git.GetDiffAsync(
                directory,
                new GitDiffOptions { From = range, Paths = paths },
                ct).ConfigureAwait(false));
        }

        text.Append(head is null ? "# uncommitted\n" : "# uncommitted, against HEAD\n");
        UnifiedDiffText.AppendStat(text, await Git.GetDiffAsync(
            directory,
            new GitDiffOptions { From = head, Paths = paths, IncludeUntracked = true },
            ct).ConfigureAwait(false));

        return BoundStat(text.ToString(), budget, lineCeiling);
    }

    private static string BoundStat(string text, int budget, int lineCeiling)
    {
        if (!OutputText.Exceeds(text, budget, lineCeiling))
        {
            return text;
        }

        var lines = text.Split('\n');
        var count = lines.Length;
        if (count > 0 && lines[^1].Length == 0)
        {
            count--;
        }

        var reserve = OutputText.ByteCount(HarnessMarkers.FactJoin(
            "truncated",
            $"showing {count.ToString(CultureInfo.InvariantCulture)} of {count.ToString(CultureInfo.InvariantCulture)} stat lines",
            "narrow with paths"));
        var maxShown = Math.Min(count, Math.Max(0, lineCeiling - 1));
        var used = 0;
        var shown = 0;
        while (shown < maxShown)
        {
            var cost = OutputText.ByteCount(lines[shown]) + 1;
            if (used + cost + reserve > budget)
            {
                break;
            }

            used += cost;
            shown++;
        }

        var note = HarnessMarkers.FactJoin(
            "truncated",
            $"showing {shown.ToString(CultureInfo.InvariantCulture)} of {count.ToString(CultureInfo.InvariantCulture)} stat lines",
            "narrow with paths");
        var bounded = new StringBuilder(used + note.Length);
        for (var index = 0; index < shown; index++)
        {
            if (index > 0)
            {
                bounded.Append('\n');
            }

            bounded.Append(lines[index]);
        }

        if (shown > 0)
        {
            bounded.Append('\n');
        }

        return bounded.Append(note).ToString();
    }
}
