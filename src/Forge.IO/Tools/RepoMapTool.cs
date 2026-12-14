using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.IO.Tools;

/// <summary>
/// <c>repo_map</c>: the shape of a repository in one answer — its directory skeleton with the number of files sitting
/// directly in each directory, the build entry points (solution, project and manifest files), and how many files each
/// extension accounts for. It replaces the several <c>ls</c> / <c>find</c> round trips a model spends orienting itself
/// before it can name a path; it is a map, so it carries no file contents and no convention files (AGENTS.md and the
/// spec graph are answered by the prompt and the <c>spec_*</c> tools, and repeating them here would be a second copy).
/// <para>One walk produces all three sections, with the same ignore rule the file tools use
/// (<see cref="SearchFilter"/>: the workspace <c>.gitignore</c> plus the build-output directory list), so a map never
/// claims <c>bin/</c> or <c>node_modules/</c> is part of the project. The walk is bounded
/// (<see cref="MaxWalkedEntries"/>), every section is bounded, and each cut says what it left out.</para>
/// </summary>
public sealed class RepoMapTool : ToolBase
{
    /// <summary>The tool's name where something else needs the same spelling (the direct surface, the script surface).</summary>
    public const string Name = "repo_map";

    private const int DefaultDepth = 2;
    private const int MaxDepth = 4;

    /// <summary>Directories one answer names. A skeleton past this is no longer a map but a listing, which <c>ls</c> does.</summary>
    private const int MaxSkeletonDirectories = 300;

    /// <summary>Build entry points named: a monorepo has dozens of project files and the map's job is to point, not enumerate.</summary>
    private const int MaxBuildEntries = 40;

    private const int MaxExtensions = 12;

    /// <summary>
    /// Entries the walk visits before it stops. A repository larger than this is not one a map can describe usefully, and
    /// the tool must not become the slowest call in a turn; the answer says it stopped.
    /// </summary>
    private const int MaxWalkedEntries = 200_000;

    /// <summary>File names that mark a build entry point, by name; matched case-insensitively against the file name alone.</summary>
    private static readonly string[] BuildFileNames =
    [
        "package.json", "Cargo.toml", "go.mod", "go.work", "pyproject.toml", "setup.py", "pom.xml",
        "build.gradle", "build.gradle.kts", "CMakeLists.txt", "Makefile",
    ];

    /// <summary>Extensions that mark a project or solution file, whatever the build system calls it.</summary>
    private static readonly string[] BuildExtensions = [".slnx", ".sln", ".csproj", ".fsproj", ".vbproj", ".vcxproj"];

    private const string Schema =
        """{"type":"object","properties":{"path":{"type":"string","description":"Directory to map: workspace-relative, absolute (inside or outside the workspace), or `~/…`; default the root."},"depth":{"type":"integer","description":"Directory levels shown in the skeleton: 1 is the direct children, default 2, at most 4 (a larger value is capped, and the answer says so). Ignore rules and the statistics cover the whole tree, not just these levels.","minimum":1}},"additionalProperties":false}""";

    private readonly Func<ToolOptions> options;

    public RepoMapTool()
        : this(ToolOptions.Default)
    {
    }

    public RepoMapTool(ToolOptions options)
        : this(Fixed(options))
    {
    }

    public RepoMapTool(Func<ToolOptions> options)
        : base(
            Name,
            "Map a repository's shape in one call: its directory skeleton with the file count of each directory, the build "
            + "entry points (solution, project and manifest files), and the file count per extension. Use to orient in an "
            + "unfamiliar repository, then read specific files (not a content search; use `grep` for text, `ls` for one level, `find` for a glob). "
            + "Applies .gitignore and the build-output directory list, so generated output is not part of the skeleton. Every "
            + "section is bounded and says what it left out.",
            Schema,
            ToolSideEffect.ReadOnly)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.options = options;
    }

    protected override ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
    {
        var bounds = options();
        var requested = ToolJson.OptionalPath(arguments, "path");
        // A budget, not a fact: the tree can be deeper than any answer, so a larger request is clamped and reported.
        var depth = ToolNumber.Capped(
            "depth",
            ToolJson.OptionalInt(arguments, "depth", DefaultDepth, 1, int.MaxValue),
            MaxDepth);

        var root = WorkspacePath.ResolveRealPath(Root(context));
        var start = WorkspacePath.ResolveReadable(root, requested);
        if (!Directory.Exists(start))
        {
            return new ValueTask<ToolResult>(new ToolResult(
                File.Exists(start)
                    ? $"repo_map: '{requested}' is a file; map the directory that holds it."
                    : $"repo_map: '{requested}' does not exist.",
                IsError: true));
        }

        var (anchor, absolute) = FileOps.ReadFrame(root, start);
        var ignore = SearchFilter.ForSearch(anchor, start, bounds.IgnoredDirectories, includeIgnored: false);

        // The walker reports every path relative to the root it was given, which is the workspace even when the map starts
        // lower down. The map is about the start, so that prefix is stripped here: otherwise mapping `src` would indent its
        // directories by the workspace's depth and report the workspace's files as the start's own.
        var startRelative = WorkspacePath.IsUnder(start, anchor) ? WorkspacePath.RelativeTo(anchor, start) : string.Empty;
        string BelowStart(string relativePath) => startRelative.Length == 0
            ? relativePath
            : string.Equals(relativePath, startRelative, StringComparison.Ordinal)
                ? string.Empty
                : relativePath.StartsWith(startRelative + "/", StringComparison.Ordinal)
                    ? relativePath[(startRelative.Length + 1)..]
                    : relativePath;

        // One walk feeds all three sections. Keys are the walker's own relative form (forward slashes), so grouping and the
        // tree order are the same on every platform; only the printed paths differ when the start lies outside the workspace.
        var directories = new HashSet<string>(StringComparer.Ordinal);
        var filesIn = new Dictionary<string, int>(StringComparer.Ordinal);
        var byExtension = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var builds = new List<string>();
        var walked = 0;
        var walkCapped = false;

        foreach (var entry in FileWalker.Walk(anchor, start, ToolOptions.MaxWalkDepth, ignore, ct))
        {
            if (walked == MaxWalkedEntries)
            {
                walkCapped = true;
                break;
            }

            walked++;
            var path = BelowStart(entry.RelativePath);
            if (entry.IsDirectory)
            {
                directories.Add(path);
                continue;
            }

            var slash = path.LastIndexOf('/');
            var parent = slash < 0 ? string.Empty : path[..slash];
            filesIn[parent] = filesIn.TryGetValue(parent, out var existing) ? existing + 1 : 1;

            var name = slash < 0 ? path : path[(slash + 1)..];
            var extension = Path.GetExtension(name);
            var key = extension.Length == 0 ? "(none)" : extension.ToLowerInvariant();
            byExtension[key] = byExtension.TryGetValue(key, out var counted) ? counted + 1 : 1;

            if (IsBuildEntry(name))
            {
                // Build entries stay workspace-relative: the path is what a `read` call takes back, and a map of a
                // subdirectory is still read from the workspace.
                builds.Add(entry.RelativePath);
            }
        }

        var files = 0;
        foreach (var count in filesIn.Values)
        {
            files += count;
        }

        // The start is the skeleton's own root line, so the files sitting directly in it are counted like every other
        // directory's: a map whose top level reports no count reads as "nothing here" on a flat repository.
        var rootFiles = filesIn.TryGetValue(string.Empty, out var atRoot) ? atRoot : 0;
        var startLabel = startRelative.Length == 0 ? "." : startRelative + "/";
        var lines = new List<string>(MaxSkeletonDirectories + MaxBuildEntries + MaxExtensions + 6)
        {
            $"{startLabel}  "
            + $"({Count(rootFiles, "file")} here; depth {depth.Value}; .gitignore and build-output directories applied)",
        };

        // A directory's depth is its number of separators plus one, so the start itself is level 0 and "depth 1" means its
        // direct children - the same reading `ls` and `find` give the number.
        var shown = 0;
        var cutByCap = 0;
        var belowDepth = 0;
        foreach (var directory in directories.Order(StringComparer.Ordinal))
        {
            if (Levels(directory) > depth.Value)
            {
                // Counted, not just skipped: "there is more than this depth shows" is a different fact from "this depth
                // shows more than one answer names", and the two take opposite advice (see below).
                belowDepth++;
                continue;
            }

            if (shown == MaxSkeletonDirectories)
            {
                cutByCap++;
                continue;
            }

            shown++;
            var nameAt = directory.LastIndexOf('/') + 1;
            var count = filesIn.TryGetValue(directory, out var direct) ? direct : 0;
            lines.Add($"{new string(' ', Levels(directory) * 2)}{directory[nameAt..]}/  ({count})");
        }

        // Two cuts, two different sentences, because their advice is opposite. A directory dropped by the cap is one the
        // requested depth already covers, so a larger `depth` cannot bring it back - it only adds directories that are then
        // dropped by the same cap, and a model told to raise the number spends turns climbing to the same cut. The only
        // answer that recovers it is a narrower `path`. Directories the depth itself left out are the case where raising the
        // number does help... until the ceiling, where it cannot.
        if (cutByCap > 0)
        {
            lines.Add(HarnessMarkers.FactJoin(
                $"{Count(cutByCap, "more directory", "more directories")} this map does not name",
                "narrow path instead"));
        }

        if (belowDepth > 0)
        {
            lines.Add(HarnessMarkers.FactJoin(
                $"{Count(belowDepth, "more directory", "more directories")} below this depth",
                depth.Value >= MaxDepth ? "depth is already at its ceiling · narrow path instead" : "raise depth to see them"));
        }

        if (shown == 0)
        {
            lines.Add("(no directories)");
        }

        lines.Add(string.Empty);
        if (builds.Count == 0)
        {
            lines.Add("build entries: none found");
        }
        else
        {
            lines.Add("build entries:");
            builds.Sort(StringComparer.Ordinal);
            for (var index = 0; index < builds.Count && index < MaxBuildEntries; index++)
            {
                lines.Add("  " + Show(anchor, builds[index], absolute));
            }

            if (builds.Count > MaxBuildEntries)
            {
                lines.Add(HarnessMarkers.Fact($"{builds.Count - MaxBuildEntries} more project or manifest files not listed"));
            }
        }

        lines.Add(string.Empty);
        if (byExtension.Count == 0)
        {
            lines.Add("files by extension: none");
        }
        else
        {
            lines.Add("files by extension:");
            var ordered = new List<KeyValuePair<string, int>>(byExtension);
            ordered.Sort(static (left, right) =>
            {
                var byCount = right.Value.CompareTo(left.Value);
                return byCount != 0 ? byCount : string.CompareOrdinal(left.Key, right.Key);
            });

            // One column width for the whole table: the counts line up, so a column can be read down instead of parsed.
            var width = 0;
            for (var index = 0; index < ordered.Count && index < MaxExtensions; index++)
            {
                width = Math.Max(width, ordered[index].Key.Length);
            }

            for (var index = 0; index < ordered.Count && index < MaxExtensions; index++)
            {
                var entry = ordered[index];
                lines.Add($"  {entry.Key.PadRight(width)}  {entry.Value}");
            }

            if (ordered.Count > MaxExtensions)
            {
                lines.Add(HarnessMarkers.Fact($"{ordered.Count - MaxExtensions} more extensions not listed"));
            }
        }

        lines.Add($"total: {Count(files, "file")}, {Count(directories.Count, "directory", "directories")}");

        if (walkCapped)
        {
            lines.Add(HarnessMarkers.Fact($"walk stopped at {MaxWalkedEntries} entries · the counts above cover part of the tree"));
        }

        if (depth.Note is { } depthNote)
        {
            lines.Add(HarnessMarkers.Fact(depthNote));
        }

        return new ValueTask<ToolResult>(new ToolResult(string.Join('\n', lines)));
    }

    /// <summary>
    /// A counted noun with its number, so an answer reads "1 file" and "2 files" rather than "1 files": the map is prose a
    /// model reads, and a number that disagrees with its noun is the kind of noise that makes a longer answer harder to trust.
    /// The plural is given for a noun that does not take a bare <c>s</c>.
    /// </summary>
    private static string Count(int count, string singular, string? plural = null) =>
        $"{count} {(count == 1 ? singular : plural ?? singular + "s")}";

    /// <summary>How deep a start-relative directory path sits: its children are 1, their children 2.</summary>
    private static int Levels(string directory)
    {
        var levels = 1;
        foreach (var character in directory)
        {
            if (character == '/')
            {
                levels++;
            }
        }

        return levels;
    }

    /// <summary>
    /// The printable form of a start-relative path: the walker's own spelling inside the workspace, and the real path (the one
    /// every other tool can take back) when the start lies outside it.
    /// </summary>
    private static string Show(string anchor, string relativePath, bool absolute) =>
        absolute
            ? relativePath.Length == 0 ? anchor : Path.Combine(anchor, relativePath.Replace('/', Path.DirectorySeparatorChar))
            : relativePath.Length == 0 ? "." : relativePath;

    /// <summary>
    /// Whether a file name marks a build entry point: a solution or project file, or one of the manifests above. The map
    /// lists what this returns true for, and the shell asks the same question about a workspace's root to decide whether it
    /// is looking at a code project — one list, so the two cannot drift.
    /// </summary>
    public static bool IsBuildEntry(string fileName)
    {
        foreach (var known in BuildFileNames)
        {
            if (fileName.Equals(known, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var extension = Path.GetExtension(fileName);
        foreach (var known in BuildExtensions)
        {
            if (extension.Equals(known, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static Func<ToolOptions> Fixed(ToolOptions options) => () => options;
}