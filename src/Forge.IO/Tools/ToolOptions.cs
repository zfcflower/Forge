using Forge.Abstractions;

namespace Forge.IO.Tools;

/// <summary>
/// The resource bounds of the file and shell tools. Every value has a hard upper bound here (a preference cannot raise
/// it), because these numbers are what keeps one runaway call from eating the session's memory or an hour of wall clock.
/// Reading them per call is cheap; the tools take a factory so a preference change applies without a restart.
/// </summary>
public sealed record ToolOptions
{
    public const int DefaultReadMaxLines = 2000;
    public const int MaxReadMaxLines = 20000;
    public const int DefaultReadLineOffset = 1;

    /// <summary>
    /// The inline text one tool answer may carry. It is also the loop's spill threshold
    /// (<c>AgentOptions.ArtifactThresholdChars</c>): the same number the user edits in settings governs how much a read, a
    /// listing or a command prints into the conversation before the rest moves to an artifact.
    /// </summary>
    public const int DefaultReadMaxChars = OutputBudget.DefaultInlineChars;
    public const int MinReadMaxChars = 4_000;
    public const int MaxReadMaxChars = 256_000;

    /// <summary>An <c>edit</c> reads and rewrites the whole file; past this size it refuses instead of doubling memory.</summary>
    public const int DefaultEditMaxFileBytes = 8 * 1024 * 1024;
    public const int MaxEditMaxFileBytes = 32 * 1024 * 1024;

    public const int DefaultShellCaptureBytes = 512 * 1024;
    public const int MaxShellCaptureBytes = 4 * 1024 * 1024;
    public const int DefaultShellTimeoutSeconds = 120;
    public const int MinShellTimeoutSeconds = 1;
    public const int MaxShellTimeoutSeconds = 600;
    public const int DefaultMaxConcurrentProcesses = 8;

    /// <summary>
    /// The matching lines one <c>grep</c> answer lists unless the caller names a larger <c>limit</c>. A constant, not a
    /// preference: the character budget is what decides how much context a search may cost, and this only shapes the answer.
    /// </summary>
    public const int DefaultGrepMaxResults = 100;
    public const int MinGrepMaxResults = 1;
    public const int MaxGrepMaxResults = 10000;

    /// <summary>
    /// The longest piece of one matching line a <c>grep</c> answer carries, in code points. A line longer than this (a minified
    /// bundle, a one-line JSON dump) is cut and the answer ends with the <c>read</c> call that continues inside it, so the line is
    /// bounded without ever becoming unreadable. Code points, not UTF-16 units: <c>read</c>'s <c>column</c> counts them, and a cut
    /// inside a surrogate pair would hand the model half a character.</summary>
    /// </summary>
    public const int MaxGrepLineChars = 500;

    public const int DefaultGrepMaxFileBytes = 8 * 1024 * 1024;
    public const int DefaultGrepContextLines = 0;
    public const int MaxGrepContextLines = 5;
    public const int DefaultSearchConcurrency = 8;

    /// <summary>
    /// Directory names a search never descends into: the conventional build outputs of the common toolchains (.NET, JS,
    /// Rust, Gradle, Python, Dart). A preference carries the live value, so a project whose output directory is named
    /// otherwise can add it. Applied to every directory below the search start and never to the start itself, so naming
    /// <c>obj</c> still searches it.
    /// </summary>
    /// <summary>
    /// The directory names a walk never descends into, on top of the workspace's own <c>.gitignore</c> (see
    /// <see cref="SearchFilter"/>). Build output, editor state, and the product's own folders: <c>.forge</c> holds the
    /// agent's deliverables and <c>.forge-worktrees</c> the worktrees when they are not siblings of the repository.
    /// </summary>
    public const string DefaultIgnoredDirectoryText =
        "bin, obj, .vs, node_modules, target, .gradle, .venv, venv, __pycache__, .pytest_cache, .mypy_cache, .ruff_cache, "
        + ".tox, .turbo, .next, .nuxt, .dart_tool, .zig-cache, .idea, .forge, .forge-worktrees";

    /// <summary>
    /// Entries one <c>find</c> names before it stops and says how many are left. Measured against the inline budget (32k
    /// chars): short paths still fit at 700 entries (29.8k) and spill at 1000 (43.4k); a long-path tree (93 chars a line,
    /// the .NET SDK directory) reaches 30.6k at 400 and spills from 500 (41.8k). The cross-tree ceiling is therefore 400, and
    /// the default stays below it because a listing is a glance - a caller that wants to harvest passes a larger
    /// <c>limit</c>, and the truncated listing says so.
    /// </summary>
    public const int DefaultFindMaxResults = 200;
    public const int MaxFindMaxResults = 10000;
    public const int DefaultListMaxEntries = 10000;
    public const int MaxListMaxEntries = 50000;
    public const int DefaultWalkDepth = 16;
    public const int MaxWalkDepth = 64;

    /// <summary>The built-in directory list, parsed once from <see cref="DefaultIgnoredDirectoryText"/>.</summary>
    public static IReadOnlyList<string> DefaultIgnoredDirectories { get; } = ParseIgnoredDirectories(DefaultIgnoredDirectoryText);

    public static ToolOptions Default { get; } = new();

    public int ReadMaxLines { get; init; } = DefaultReadMaxLines;

    /// <summary>The character budget of one read answer; see <see cref="DefaultReadMaxChars"/>.</summary>
    public int ReadMaxChars { get; init; } = DefaultReadMaxChars;

    public int EditMaxFileBytes { get; init; } = DefaultEditMaxFileBytes;

    public int ShellCaptureBytes { get; init; } = DefaultShellCaptureBytes;

    public int ShellTimeoutSeconds { get; init; } = DefaultShellTimeoutSeconds;

    public int MaxConcurrentProcesses { get; init; } = DefaultMaxConcurrentProcesses;

    public int GrepMaxResults { get; init; } = DefaultGrepMaxResults;

    public int GrepMaxFileBytes { get; init; } = DefaultGrepMaxFileBytes;

    /// <summary>Directory names a search skips below the path it was given; the start itself is searched even when named.</summary>
    public IReadOnlyList<string> IgnoredDirectories { get; init; } = DefaultIgnoredDirectories;

    public int FindMaxResults { get; init; } = DefaultFindMaxResults;

    public int ListMaxEntries { get; init; } = DefaultListMaxEntries;

    /// <summary>File reads <c>grep</c> runs at once; clamped to <c>[1, DefaultSearchConcurrency]</c> by the engine.</summary>
    public int SearchConcurrency { get; init; } = DefaultSearchConcurrency;

    /// <summary>
    /// An optional ripgrep executable. Empty or missing means the managed search engine is used; the tool never falls
    /// back to an <c>rg</c> found inside the workspace.
    /// </summary>
    public string? RipgrepPath { get; init; }

    /// <summary>An optional shell for script-mode commands; empty means the platform default is resolved.</summary>
    public string? ShellPath { get; init; }

    /// <summary>Splits a comma, semicolon or whitespace separated list of directory names, dropping blanks and duplicates.</summary>
    public static IReadOnlyList<string> ParseIgnoredDirectories(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in text.Split(
            [',', ';', ' ', '\t', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (seen.Add(part))
            {
                names.Add(part);
            }
        }

        return names;
    }
}
