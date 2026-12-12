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

    /// <summary>
    /// The smallest <c>totalChars</c> an answer budget may be. A request under it is raised to it and reported, never refused:
    /// the tool can lift the number itself, so failing the call would only spend one of the model's turns (see
    /// <c>ToolNumber.Bounded</c>).
    /// </summary>
    public const int MinAnswerChars = 1_000;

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
    /// The directory names a walk never descends into, on top of the workspace's own <c>.gitignore</c> (see
    /// <see cref="SearchFilter"/>). Build output, editor state, and the product's own folders: <c>.forge</c> holds the
    /// agent's deliverables and <c>.forge-worktrees</c> the worktrees when they are not siblings of the repository. Applied
    /// to every directory below the search start and never to the start itself, so naming <c>obj</c> still searches it; a
    /// preference carries the live value, so a project whose output directory is named otherwise can add it.
    /// </summary>
    public const string DefaultIgnoredDirectoryText =
        "bin, obj, .vs, node_modules, target, .gradle, .venv, venv, __pycache__, .pytest_cache, .mypy_cache, .ruff_cache, "
        + ".tox, .turbo, .next, .nuxt, .dart_tool, .zig-cache, .idea, .forge, .forge-worktrees";

    /// <summary>
    /// The hard ceiling on entries one <c>find</c> may name, and also its default: how many are shown is decided by the
    /// answer's character budget (<c>totalChars</c>), because one entry here can be three times as long as another - a fixed
    /// count of 200 used 21% of the budget on short paths and 42% on long ones, while 700 overflowed the long ones.
    /// </summary>
    public const int DefaultFindMaxResults = 10000;
    public const int MaxFindMaxResults = 10000;
    /// <summary>The hard ceiling on entries one <c>ls</c> may name; as with <c>find</c>, the character budget decides what is shown.</summary>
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
