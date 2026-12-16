using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Workspace;

/// <summary>Shows what the branch changes against its base plus everything not committed yet, for self-review.</summary>
internal sealed class GitDiffTool(GitCli git, Func<int> inlineChars) : GitToolBase(
    git,
    GitTools.DiffName,
    "Show branch diff (`git diff <base>...HEAD`) plus uncommitted working-tree diff and untracked files (`base` defaults to repo's default branch). " +
    "Stops at session inline budget and lists omitted files (read them with `paths`); pass `statOnly: true` for file counts only.",
    """
    {"type":"object","properties":{"base":{"type":"string","description":"Base commit/ref (default: repo's default branch)."},"paths":{"type":"array","items":{"type":"string"},"description":"Limit diff to these paths."},"statOnly":{"type":"boolean","description":"Return per-file line counts instead of diff text (default false)."}},"additionalProperties":false}
    """,
    ToolSideEffect.ReadOnly)
{
    /// <summary>
    /// The session's inline answer budget, read per call: the most diff text one read shows. The git tools have no number of
    /// their own - a read that showed more than one answer holds would hand the model text the loop then has to move out.
    /// </summary>
    private readonly Func<int> inlineChars = inlineChars;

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

        string text;
        try
        {
            text = statOnly
                ? await StatAsync(directory, range, paths, head, ct).ConfigureAwait(false)
                : await TextAsync(directory, range, paths, head, ct).ConfigureAwait(false);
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
            : text);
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

        // One number for the whole call: the answer budget of this session, read now so a settings change reaches the next read.
        var budget = Math.Max(1, inlineChars());
        var blocks = new List<string>(units.Count);
        var used = 0;
        var fit = 0;
        for (; fit < units.Count; fit++)
        {
            var block = RenderUnit(units[fit], range);
            if (fit > 0 && used + block.Length > budget)
            {
                break;
            }

            blocks.Add(block);
            used += block.Length;
        }

        // The "not shown" footer counts against the cap too: give up the last shown files until both fit (the first stays).
        var footer = new StringBuilder();
        while (fit < units.Count)
        {
            footer.Clear();
            AppendLeftOut(footer, fit, units.Count, units.GetRange(fit, units.Count - fit), budget);
            if (fit <= 1 || used + footer.Length <= budget)
            {
                break;
            }

            fit--;
            used -= blocks[fit].Length;
            blocks.RemoveAt(fit);
        }

        var text = new StringBuilder(used + footer.Length);
        for (var i = 0; i < fit; i++)
        {
            if (blocks[i].Length > budget)
            {
                text.Append(HarnessMarkers.Fact(
                    units[i].Path
                    + ": this diff is longer than "
                    + budget.ToString(CultureInfo.InvariantCulture)
                    + " characters · it may arrive as a preview with an artifact id · read the whole artifact with read_artifact")).Append('\n');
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

    private static void AppendLeftOut(StringBuilder text, int shownCount, int totalCount, List<Unit> left, int budget)
    {
        if (text.Length > 0 && text[^1] != '\n')
        {
            text.Append('\n');
        }

        text.Append('\n').Append(HarnessMarkers.FactJoin(
            shownCount.ToString(CultureInfo.InvariantCulture) + " of " + totalCount.ToString(CultureInfo.InvariantCulture) + " files shown",
            "this read is capped at about " + budget.ToString(CultureInfo.InvariantCulture) + " characters",
            "not shown yet: read them with git_diff and paths")).Append('\n');
        var listed = 0;
        foreach (var unit in left)
        {
            if (listed == MaxListed)
            {
                text.Append("  ... and ").Append((left.Count - listed).ToString(CultureInfo.InvariantCulture))
                    .Append(" more; use statOnly for the whole list.\n");
                break;
            }

            var added = 0;
            var removed = 0;
            var binary = false;
            foreach (var (_, file) in unit.Pieces)
            {
                added += file.AddedLineCount;
                removed += file.RemovedLineCount;
                binary |= file.IsBinary;
            }

            text.Append("  ").Append(unit.Path).Append(" | ");
            if (binary)
            {
                text.Append("binary");
            }
            else
            {
                text.Append('+').Append(added.ToString(CultureInfo.InvariantCulture))
                    .Append(" -").Append(removed.ToString(CultureInfo.InvariantCulture));
            }

            text.Append('\n');
            listed++;
        }
    }

    private async Task<string> StatAsync(
        string directory,
        string? range,
        IReadOnlyList<string> paths,
        string? head,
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

        return text.ToString();
    }
}
