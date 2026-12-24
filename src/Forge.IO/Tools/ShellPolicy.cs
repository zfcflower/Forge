using Forge.Abstractions;

namespace Forge.IO.Tools;

/// <summary>
/// What <c>shell</c> may not do, and what it should not need to. Reading is open to every caller - files, git, gh - and so is
/// the network, receiving and sending (forge-app "全局档位与调用边界"). Refused is only a missing write capability - no write tool, no write, so <c>shell</c> is
/// never a way around the tool whitelist - plus the git changes whose tools carry safety the raw command lacks, and a git
/// subcommand git does not ship (an alias or add-on could stand for anything). A command that does what a tool the caller
/// holds does runs, and its result carries a note naming that tool: guidance costs no turn, a refusal costs one (and inside
/// <c>run_code</c> it ends the whole script).
/// <para>Writing files through the shell's file writers (<c>tee</c>, <c>Set-Content</c>, <c>sed -i</c>, ...) needs
/// <c>write</c>/<c>edit</c>/<c>patch</c>; copy/move/delete commands need their own <c>copy</c>/<c>move</c>/<c>delete</c> tools and
/// are refused without them. Changing the repository needs a git tool, and never the branch switches and
/// pull/push/rebase/merge the git tools own. Changing a pull request or CI through <c>gh</c> is refused
/// for every caller: Forge has no tool that does it, so the shell does not become the way around that (reading stays open).</para>
/// <para><see cref="IsReadOnly"/> separately tells a line that only reads, which is approved like the read tools.</para>
/// <para>This is a guard rail on the command text, not a sandbox: what a script or a build tool runs inside is not seen.</para>
/// </summary>
internal static class ShellPolicy
{
    private static readonly string[] GitTools =
        ["git_status", "git_log", "git_diff", "git_fetch", "git_branch", "git_sync", GitToolNames.Commit];

    private static readonly Dictionary<string, string> FileOwners = BuildFileOwners();

    /// <summary>The copy, move and delete commands and the tool that owns each.</summary>
    private static readonly Dictionary<string, string> FileOperationOwners = new(StringComparer.Ordinal)
    {
        ["cp"] = "copy", ["copy"] = "copy", ["copy-item"] = "copy", ["cpi"] = "copy",
        ["mv"] = "move", ["move"] = "move", ["move-item"] = "move", ["mi"] = "move", ["ren"] = "move", ["rename"] = "move", ["rename-item"] = "move",
        ["rm"] = "delete", ["del"] = "delete", ["erase"] = "delete", ["rmdir"] = "delete", ["rd"] = "delete", ["remove-item"] = "delete",
        ["ri"] = "delete", ["unlink"] = "delete",
    };

    private static readonly HashSet<string> WebCommands = new(StringComparer.Ordinal)
    {
        "curl", "wget", "invoke-webrequest", "iwr", "invoke-restmethod", "irm",
    };

    /// <summary>Commands that finish in milliseconds and touch nothing a build reads: they do not wait for the workspace lock.</summary>
    private static readonly HashSet<string> CheapCommands = new(StringComparer.Ordinal)
    {
        "echo", "pwd", "cd", "whoami", "hostname", "date", "which", "where", "true", "false", "printenv",
    };

    /// <summary>The git subcommands that only read (and are cheap): no tool owns them, so any git tool unlocks them, and they skip the workspace lock.</summary>
    private static readonly HashSet<string> ReadOnlyGit = new(StringComparer.Ordinal)
    {
        string.Empty, "show", "blame", "rev-parse", "rev-list", "ls-files", "ls-tree", "describe", "shortlog", "cat-file", "reflog",
        "version", "help", "branch",
    };

    private static readonly string[] WriteGitTools = ["git_branch", "git_sync"];

    /// <summary>Options that take the next word as their value, so that word is not a URL (case-sensitive: curl's <c>-O</c> takes none, wget's does).</summary>
    private static readonly HashSet<string> WebValueFlags = new(StringComparer.Ordinal)
    {
        "-o", "-H", "-d", "-X", "-A", "-u", "-b", "-c", "-e", "-F", "-T", "-m", "-w", "-K", "-x", "-r", "-C", "-E", "-D", "-P",
        "--output", "--header", "--data", "--data-raw", "--data-binary", "--data-urlencode", "--request", "--user-agent", "--user",
        "--cookie", "--cookie-jar", "--referer", "--form", "--upload-file", "--max-time", "--connect-timeout", "--proxy", "--retry",
        "--output-dir", "--config", "--write-out", "--cacert", "--cert", "--key", "--limit-rate",
    };

    /// <summary>The PowerShell web cmdlets' value parameters (their names are case-insensitive); <c>-Uri</c> is deliberately absent, its value is a URL.</summary>
    private static readonly HashSet<string> PowerShellValueFlags = new(StringComparer.Ordinal)
    {
        "-outfile", "-method", "-body", "-headers", "-contenttype", "-timeoutsec", "-useragent", "-credential", "-websession",
        "-maximumredirection", "-infile", "-proxy",
    };

    private static readonly HashSet<string> CheapDotnetArguments = new(StringComparer.Ordinal)
    {
        "--version", "--info", "--list-sdks", "--list-runtimes", "-h", "--help",
    };

    /// <summary>
    /// The only flags a listing <c>git branch</c> may carry; anything else - including an abbreviated long option
    /// (<c>--unset</c>, <c>--edit</c>) or an attached short value (<c>-uorigin/x</c>) - may change a branch.
    /// </summary>
    private static readonly HashSet<string> BranchListingFlags = new(StringComparer.Ordinal)
    {
        "--list", "-l", "-a", "--all", "-r", "--remotes", "-v", "-vv", "--verbose", "--show-current", "-i", "--ignore-case",
        "--column", "--no-column", "--color", "--no-color", "--abbrev", "--no-abbrev", "--omit-empty", "--contains",
        "--no-contains", "--merged", "--no-merged", "--points-at", "--sort", "--format",
    };

    /// <summary>The listing flags that strictly require the next argument as their value when written without <c>=</c>.</summary>
    private static readonly HashSet<string> BranchValueFlags = new(StringComparer.Ordinal)
    {
        "--format", "--sort",
    };

    /// <summary>The listing flags that make a name after them a filter rather than a branch to create.</summary>
    private static readonly HashSet<string> BranchFilterFlags = new(StringComparer.Ordinal)
    {
        "--list", "-l", "--contains", "--no-contains", "--merged", "--no-merged", "--points-at",
    };

    /// <summary>
    /// A refusal text (an error result for the model), or null when every command in the line may run. A command that does
    /// what a tool the caller holds does runs anyway; <paramref name="note"/> then says which tool to prefer, for the result.
    /// </summary>
    public static string? Check(IReadOnlyList<ShellCommand> commands, IToolRegistry? tools, string? workspace, out string? note)
    {
        note = null;
        string? firstOwner = null;
        string? firstWhat = null;
        var hasNonTrivialShellCommand = false;
        foreach (var command in commands)
        {
            var (refusal, owner) = CheckOne(command, tools, workspace);
            if (refusal is not null)
            {
                note = null;
                return refusal;
            }

            if (owner is null)
            {
                if (!command.FromPipe && !string.Equals(command.Name, "echo", StringComparison.Ordinal))
                {
                    hasNonTrivialShellCommand = true;
                }
            }
            else if (firstOwner is null)
            {
                firstOwner = owner;
                firstWhat = LabelOf(command);
            }
        }

        if (firstOwner is not null
            && !(commands.Count > 1 && hasNonTrivialShellCommand && string.Equals(firstOwner, "read", StringComparison.Ordinal)))
        {
            note = Prefer(firstWhat!, firstOwner, tools is not null && tools.IsScriptOnly(firstOwner));
        }

        return null;
    }

    /// <summary>The note a result carries when a command did a held tool's job: guidance, never a refusal.</summary>
    private static string Prefer(string what, string owner, bool scriptOnly) =>
        scriptOnly
            ? $"'{what}' is the {owner} tool's job; prefer {owner} inside run_code next time ({ScriptCallHint(owner)}) - its output is bounded and its call is what the harness records."
            : $"'{what}' is the {owner} tool's job; prefer {owner} next time - its output is bounded and its call is what the "
              + "harness records.";

    private static string ScriptCallHint(string toolName) =>
        ScriptToolNaming.TryToPascalRequest(toolName, out var request)
            ? $"new {request}(...)"
            : $"Tools.CallExternalAsync(\"{toolName}\", new {{ ... }})";

    /// <summary>
    /// The command as the note names it. Git is named by its subcommand, because what a tool covers is <c>git status</c>, not
    /// git as a whole: the bare program name would tell a <c>git log</c> reader about <c>git_status</c>.
    /// </summary>
    private static string LabelOf(ShellCommand command) =>
        string.Equals(command.Name, "git", StringComparison.Ordinal) && Subcommand(command.Arguments, out _) is { Length: > 0 } sub
            ? "git " + sub
            : command.Name;

    /// <summary>The arguments that hand an interpreter its script on the command line or on stdin.</summary>
    private static readonly HashSet<string> InlineScriptFlags = new(StringComparer.Ordinal)
    {
        "-c", "-e", "-p", "--eval", "--print", "-",
    };

    private const string ScriptingNote =
        "a throwaway program is C# here: to compute over files, read them with `read` inside `run_code` and compute in C#; for heavier work "
        + "write a one-file C# app and run it with `dotnet run --file` (skill csharp-file-apps).";

    /// <summary>Words that make a shell text of several lines a program rather than a list of commands.</summary>
    private static readonly string[] ProgramWords = ["function ", "foreach", "for ", "for(", "while ", "while(", "param("];

    /// <summary>
    /// A note to put in a result when the line ran a throwaway python or node script inline (<c>python -c</c>, <c>node -e</c>,
    /// a script fed on stdin, <c>deno eval</c>), or null. It steers and never refuses: a Python or JavaScript project has every
    /// right to run its own tooling. Only the interpreter's own options are read: a module (<c>-m</c>) or the first script file
    /// is the project's code, and what follows belongs to it (<c>python -m pytest -p no:cache</c>, <c>node build.js -e prod</c>).
    /// </summary>
    public static string? ScriptingHint(IReadOnlyList<ShellCommand> commands, string commandText)
    {
        ArgumentNullException.ThrowIfNull(commandText);
        if (IsShellProgram(commandText))
        {
            return ScriptingNote;
        }

        foreach (var command in commands)
        {
            var name = command.Name;
            if (name == "deno")
            {
                if (command.Arguments.Count > 0 && command.Arguments[0] == "eval")
                {
                    return ScriptingNote;
                }

                continue;
            }

            if (name is not ("py" or "node" or "nodejs" or "bun") && !name.StartsWith("python", StringComparison.Ordinal))
            {
                continue;
            }

            var ownCode = false;
            foreach (var argument in command.Arguments)
            {
                if (InlineScriptFlags.Contains(argument))
                {
                    return ScriptingNote;
                }

                if (argument == "-m" || !argument.StartsWith('-'))
                {
                    ownCode = true;
                    break;
                }
            }

            if (!ownCode && (command.FromPipe || command.HasHeredoc))
            {
                return ScriptingNote;
            }
        }

        return null;
    }

    /// <summary>
    /// A shell program: three or more lines with a function, loop or parameter block (the PowerShell statistics function a
    /// model wrote inside <c>Sh</c>). It is the same throwaway program a python one is, only in the shell's language.
    /// </summary>
    private static bool IsShellProgram(string text)
    {
        var lines = 0;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            if (!line.IsWhiteSpace())
            {
                lines++;
            }
        }

        return lines >= 3 && ProgramWords.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The <c>.cs</c> word of the first file-app run (<c>dotnet run --file x.cs</c>, <c>dotnet run x.cs</c>, <c>dotnet x.cs</c>, or
    /// the <c>.cs</c> file itself; a project run, a build of the file and an argument after <c>--</c> that merely ends in
    /// <c>.cs</c> are not file apps) in <paramref name="commands"/> as it was written (empty when the run names no
    /// file the line can show, such as <c>./a.cs</c>, whose directory the analyzer drops), or null when none runs one. What follows
    /// a redirection or <c>--</c> belongs to the shell or to the app, not to dotnet.
    /// </summary>
    public static string? FileAppPath(IReadOnlyList<ShellCommand> commands)
    {
        foreach (var command in commands)
        {
            if (command.Name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            if (command.Name != "dotnet")
            {
                continue;
            }

            var arguments = command.Arguments;
            var first = arguments.Count > 0 ? arguments[0] : string.Empty;
            if (first.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                return first;
            }

            if (first != "run")
            {
                continue;
            }

            for (var index = 1; index < arguments.Count && arguments[index] != "--"; index++)
            {
                if (arguments[index] == "--file")
                {
                    return index + 1 < arguments.Count ? arguments[index + 1] : string.Empty;
                }

                if (arguments[index].EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                {
                    return arguments[index];
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Programs that only print what they read, as a bare name run directly: none of them writes a file, runs another
    /// program, loads configuration from where it runs, or reaches the network through its options, except the <c>find</c>
    /// actions <see cref="ActingOptions"/> rules out. The PowerShell read cmdlets are here too: on Windows the model writes
    /// <c>Get-ChildItem</c>/<c>Select-String</c>, not <c>ls</c>/<c>grep</c>, and a read of a path outside the workspace must not
    /// ask. Their transforming neighbours (<c>ForEach-Object</c>, <c>Where-Object</c>) are deliberately absent: a script block
    /// runs whatever it names. <c>git</c> and <c>dotnet</c> are deliberately absent too: a repository's config runs programs
    /// (<c>core.fsmonitor</c>, diff drivers, filters), <c>status</c> rewrites the index, and the dotnet host runs the SDK a
    /// <c>global.json</c> picks. Compared lower-cased, so every entry is lower case.
    /// </summary>
    private static readonly HashSet<string> Readers = new(StringComparer.Ordinal)
    {
        "cat", "head", "tail", "ls", "wc", "stat", "du", "df", "diff", "cmp", "md5sum", "sha1sum", "sha256sum", "realpath",
        "readlink", "basename", "dirname", "grep", "egrep", "fgrep", "find", "findstr", "echo", "pwd", "whoami", "which", "where",
        "printenv",
        "get-childitem", "get-content", "get-item", "get-itemproperty", "get-member", "get-command", "get-psdrive", "resolve-path",
        "test-path", "select-string", "measure-object", "sort-object", "select-object", "format-table", "format-list", "format-wide",
        "out-string", "compare-object",
    };

    /// <summary>The <c>find</c> actions that delete, write or run a program.</summary>
    private static readonly string[] ActingOptions = ["-exec", "-ok", "-delete", "-fprint", "-fls"];

    /// <summary>
    /// Readers whose options act on files, so an unquoted wildcard could expand into one: <c>find . -delete</c> deletes
    /// because a file named <c>-delete</c> exists in the directory the glob covers. A line of these keeps asking while it
    /// carries a wildcard (Claude Code reaches the same conclusion for find, sort, sed and git).
    /// </summary>
    private static readonly HashSet<string> GlobRiskyReaders = new(StringComparer.Ordinal) { "find" };

    /// <summary>
    /// True when the call only reads, judged as strictly as it can be: every <c>|</c>-separated stage of the line is a simple
    /// command (<see cref="CommandLine.TryParseSimple"/> - no other shell syntax at all: no redirection, substitution,
    /// <c>~</c>, <c>;</c>/<c>&amp;</c>, braces or leading assignment; a glob word is allowed, because a pattern is how a reader
    /// names its files and expanding one only picks names, except on a <see cref="GlobRiskyReaders"/> program), each program
    /// is a bare name on <see cref="Readers"/> (no path, no extension: a file named <c>cat.ps1</c> is not <c>cat</c>), no
    /// argument is an acting <c>find</c> option, and nothing names a network share: no <c>//</c> or <c>\\</c> anywhere in
    /// the text (inside an option too, and as the shell sees it - a pipeline is not parsed by <see cref="CommandLine"/>) and a
    /// <paramref name="workdir"/> that is not one. Opening a share is a connection, on Windows an authenticated one. Such a call is
    /// approved like the read tools (forge-io "<c>shell</c> 的只读行"); anything else is an execution and keeps its boundary
    /// check, so the judgment can only err towards asking.
    /// </summary>
    public static bool IsReadOnly(string commandText, string? workdir = null)
    {
        ArgumentNullException.ThrowIfNull(commandText);
        return !IsShare(workdir) && commandText.Split('|').All(static stage => ReadsOnly(stage));
    }

    private static bool ReadsOnly(string stage)
    {
        if (stage.Contains("//", StringComparison.Ordinal) || stage.Contains("\\\\", StringComparison.Ordinal))
        {
            return false;
        }

        if (!CommandLine.TryParseSimple(stage, out var argv, allowGlobs: true))
        {
            return false;
        }

        var name = argv[0];
        return name.IndexOfAny(['/', '\\', '.']) < 0
               && Readers.Contains(name.ToLowerInvariant())
               && !(GlobRiskyReaders.Contains(name.ToLowerInvariant()) && stage.AsSpan().IndexOfAny("*?[") >= 0)
               && !argv.Skip(1).Any(static argument => ActingOptions.Any(option => argument.StartsWith(option, StringComparison.Ordinal)));
    }

    private static bool IsShare(string? path) =>
        path is { Length: > 1 } && path[0] is '/' or '\\' && path[1] is '/' or '\\';

    /// <summary>True when every command is on the short list of trivially cheap ones; an empty or unrecognised line is not.</summary>
    public static bool IsCheap(IReadOnlyList<ShellCommand> commands)
    {
        if (commands.Count == 0)
        {
            return false;
        }

        foreach (var command in commands)
        {
            if (CheapCommands.Contains(command.Name))
            {
                continue;
            }

            if (command.Name == "dotnet" && command.Arguments.Count > 0 && command.Arguments.All(CheapDotnetArguments.Contains))
            {
                continue;
            }

            // Only the reading git subcommands are cheap: stash, reset, restore, clean … rewrite sources a build reads.
            if (command.Name == "git")
            {
                var subcommand = Subcommand(command.Arguments, out var gitRest);
                if (ReadOnlyGit.Contains(subcommand) && ReadsGit(subcommand, gitRest))
                {
                    continue;
                }
            }

            return false;
        }

        return true;
    }

    /// <summary>
    /// One command's verdict: a refusal, or the held tool it duplicates (null when it duplicates none). Reading is open to
    /// every caller - files, git, the network - so only a missing write capability is refused (a write tool the caller does
    /// not hold), plus the git commands whose tools carry safety the raw command does not (see <see cref="CheckGit"/>).
    /// </summary>
    private static (string? Refusal, string? Owner) CheckOne(ShellCommand command, IToolRegistry? tools, string? workspace)
    {
        if (FileOperationOwners.TryGetValue(command.Name, out var operationOwner))
        {
            if (!Holds(tools, operationOwner))
            {
                return (Lacks(command.Name, operationOwner), null);
            }

            return (null, DuplicatesFileOperationTool(command, operationOwner, tools, workspace) ? operationOwner : null);
        }

        if (FileOwners.TryGetValue(command.Name, out var owner))
        {
            if (command.FromPipe && ReadsOnlyStdin(command))
            {
                return (null, null);
            }

            if (owner == "ls" && IsRecursiveList(command))
            {
                owner = "find";
            }

            return Holds(tools, owner)
                ? (null, owner)
                : WriteOwners.Contains(owner)
                    ? (Holds(tools, "patch") ? (null, "patch") : (Lacks(command.Name, owner), null))
                    : (null, null);
        }

        if (command.Name == "sed" && IsInPlaceSed(command.Arguments))
        {
            return Holds(tools, "edit") ? (null, "edit")
                : Holds(tools, "patch") ? (null, "patch")
                : (Lacks("sed -i", "edit"), null);
        }

        // The network is open to every caller, receiving and sending alike (forge-app "全局档位与调用边界"): a fetch beyond
        // this machine only earns the note pointing at web_fetch.
        if (WebCommands.Contains(command.Name))
        {
            return (null, !IsLoopbackOnly(command.Arguments) && Holds(tools, WebFetchName) ? WebFetchName : null);
        }

        return command.Name switch
        {
            "git" => CheckGit(command.Arguments, tools),
            "gh" => (CheckGh(command.Arguments, tools), null),
            // GitLab's CLI is a hosting platform too, and the dock opens merge requests with it: the same rule has to cover it,
            // or the rule holds for one platform and shell walks around it on the other.
            "glab" => (CheckGlab(command.Arguments), null),
            _ => (null, null),
        };
    }

    /// <summary>
    /// <c>gh pr</c>, <c>gh run</c>, <c>gh workflow</c>, <c>gh release</c>, <c>gh api</c> (which reaches the same endpoints)
    /// and <c>gh alias</c> (an alias can stand for any of them) change things on a hosting platform. Forge has no tool that
    /// does that — shipping is an app action, merging is a person's, and a release is published by the workflow a tag push
    /// triggers — so shell does not become the way around it. Reading is open: the agent is meant to read a pull request, its
    /// checks, a release and the alias list with <c>gh</c>. <c>gh repo sync</c> is a git sync and follows the git rule; every
    /// other <c>gh</c> command is unrestricted.
    /// </summary>
    private static readonly HashSet<string> GhRepositoryCommands = new(["pr", "run", "workflow", "release", "alias", "api"], StringComparer.OrdinalIgnoreCase);

    private static string? CheckGh(IReadOnlyList<string> arguments, IToolRegistry? tools)
    {
        // The command is found by name, not by position: `gh -R owner/repo pr merge` and `gh --hostname h pr merge` are the same
        // command as `gh pr merge`, and a positional read would let a global flag shift the subcommand out of the check.
        if (RepositoryCommandOf(arguments, GhRepositoryCommands) is not { } subcommand)
        {
            return CheckGhRepo(arguments, tools);
        }

        if (!GhReads(subcommand, VerbAfter(arguments, subcommand), arguments))
        {
            return $"shell does not run 'gh {subcommand}' to change anything: Forge has no tool that changes a pull request, CI " +
                "or a release (shipping is the app's Open PR row, merging is a person's, and a release is published by the " +
                "workflow a tag push triggers), and shell does not replace one. Reading (gh pr view/list/diff/checks, " +
                "gh run list/view, gh workflow list/view, gh release view/list, gh alias list, a GET through gh api) is open.";
        }

        return null;
    }

    /// <summary>
    /// <c>gh repo sync</c> is a git sync and follows the git rule; it is the one <c>repo</c> form that is not merely a read.
    /// </summary>
    private static string? CheckGhRepo(IReadOnlyList<string> arguments, IToolRegistry? tools) =>
        RepositoryCommandOf(arguments, GhRepoCommands) is "repo"
        && string.Equals(VerbAfter(arguments, "repo"), "sync", StringComparison.OrdinalIgnoreCase)
        && !HoldsAnyGitTool(tools)
            ? "shell does not run 'gh repo sync': this agent holds no git tool, and shell is not a way around that."
            : null;

    /// <summary>
    /// The command of a <c>gh</c>/<c>glab</c> invocation, wherever a global flag put it: the first bare word that is not the value
    /// of one of the root flags that take one. The scan stops at that word either way - a bare <c>pr</c> appearing later is an
    /// argument (<c>gh issue list --label pr</c>), not a command, and reading it as one would refuse an honest read.
    /// </summary>
    private static string? RepositoryCommandOf(IReadOnlyList<string> arguments, HashSet<string> commands)
    {
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (argument.StartsWith('-'))
            {
                if (FlagTakesValue(argument))
                {
                    index++;
                }

                continue;
            }

            return commands.Contains(argument) ? argument : null;
        }

        return null;
    }

    /// <summary>The bare word after <paramref name="command"/>: the verb of that subcommand, or empty.</summary>
    private static string VerbAfter(IReadOnlyList<string> arguments, string command)
    {
        var seen = false;
        foreach (var argument in arguments)
        {
            if (argument.StartsWith('-'))
            {
                continue;
            }

            if (!seen)
            {
                seen = string.Equals(argument, command, StringComparison.Ordinal);
                continue;
            }

            return argument;
        }

        return string.Empty;
    }

    /// <summary>
    /// The root flags of <c>gh</c>/<c>glab</c> that consume the next argument. Only the ones that really do: a name invented here
    /// would skip the word after it, and a skipped word is how a write subcommand hides.
    /// </summary>
    private static bool FlagTakesValue(string argument) =>
        argument is "-R" or "--repo" or "--hostname" or "--config";

    /// <summary>
    /// The <c>glab</c> subcommands that change something on a GitLab host: merge requests, issues, releases, the raw API
    /// (which reaches the same endpoints) and aliases (which can stand for any of them). Reading is open, exactly like
    /// <c>gh</c>; a merge, a comment, an issue edit, a release upload and an alias write are refused to every caller.
    /// </summary>
    private static readonly HashSet<string> GlabWritingCommands = new(["mr", "issue", "release", "alias", "ci", "api"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The <c>gh repo</c> forms this policy classifies: only <c>sync</c> is not a plain read.</summary>
    private static readonly HashSet<string> GhRepoCommands = new(["repo"], StringComparer.OrdinalIgnoreCase);

    private static string? CheckGlab(IReadOnlyList<string> arguments)
    {
        // Found by name for the same reason as `gh`: `glab -R owner/repo api -XPOST …` is the same command as `glab api …`.
        if (RepositoryCommandOf(arguments, GlabWritingCommands) is not { } command)
        {
            return null;
        }

        if (command.Equals("api", StringComparison.OrdinalIgnoreCase))
        {
            // A GET through the raw API is a read; a body or a method that is not a read is not. The method is read the way the
            // `gh` rule reads it, because pflag accepts the attached short form (`-XPOST`) as well.
            var read = Method(arguments, "-X", "--method") is null or "GET" or "HEAD";
            return SendsBody(arguments) || !read
                ? "shell does not run 'glab api' to change anything: that reaches the same endpoints as the merge-request commands, and shell is not the way around Forge's own actions. A GET is open."
                : null;
        }

        var verb = VerbAfter(arguments, command);
        return GlabReads(command, verb)
            ? null
            : $"shell does not run 'glab {command} {verb}' to change anything: shipping is the app's own row, merging is a person's " +
              "and a release is published by the workflow a tag push triggers; shell does not replace one. " +
              "Reading (glab mr view/list/diff, glab ci status/view, glab issue view/list, glab release view/list, glab alias list) is open.";
    }

    /// <summary>The reading <c>glab</c> calls, open like any other read.</summary>
    private static bool GlabReads(string command, string verb) => command.ToLowerInvariant() switch
    {
        "mr" => verb is "view" or "list" or "diff" or "show",
        "issue" => verb is "view" or "list" or "show",
        "release" => verb is "view" or "list",
        "alias" => verb is "list",
        "ci" => verb is "status" or "view" or "list" or "trace",
        _ => false,
    };

    /// <summary>The reading <c>gh</c> calls: open to every caller, like any other read.</summary>
    private static bool GhReads(string subcommand, string verb, IReadOnlyList<string> arguments) =>
        subcommand.ToLowerInvariant() switch
        {
            "pr" => verb is "view" or "list" or "diff" or "checks" or "status",
            "run" => verb is "list" or "view" or "watch",
            "workflow" => verb is "list" or "view",
            "release" => verb is "view" or "list",
            "alias" => verb is "list",
            "api" => !SendsBody(arguments) && Method(arguments, "-X", "--method") is null or "GET" or "HEAD",
            _ => false,
        };

    /// <summary>
    /// Whether an <c>api</c> invocation sends a body (fields or an input file), which turns the request into a write whatever
    /// the method says. pflag accepts the short forms attached (<c>-fkey=v</c>, <c>-Fkey=v</c>) as well as separate, so the
    /// bare word alone is not enough.
    /// </summary>
    private static bool SendsBody(IReadOnlyList<string> arguments) =>
        arguments.Any(static argument =>
            argument is "--input"
            || argument.StartsWith("--input=", StringComparison.Ordinal)
            || argument.StartsWith("--field", StringComparison.Ordinal)
            || argument.StartsWith("--raw-field", StringComparison.Ordinal)
            || (argument.Length >= 2 && argument[0] == '-' && argument[1] is 'f' or 'F'));

    /// <summary>The value of a method option (<c>-X POST</c>, <c>-XPOST</c>, <c>--method=POST</c>), upper-cased; null when absent.</summary>
    private static string? Method(IReadOnlyList<string> arguments, string shortName, string longName)
    {
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (argument == shortName || argument == longName)
            {
                return index + 1 < arguments.Count ? arguments[index + 1].ToUpperInvariant() : string.Empty;
            }

            if (argument.StartsWith(longName + "=", StringComparison.Ordinal))
            {
                return argument[(longName.Length + 1)..].ToUpperInvariant();
            }

            if (argument.StartsWith(shortName, StringComparison.Ordinal) && !argument.StartsWith("--", StringComparison.Ordinal))
            {
                return argument[shortName.Length..].ToUpperInvariant();
            }
        }

        return null;
    }

    private const string WebFetchName = "web_fetch";

    /// <summary>The tools whose shell equivalents write: without the tool, the command is refused (a missing write capability).</summary>
    private static readonly HashSet<string> WriteOwners = new(["write", "edit"], StringComparer.Ordinal);

    private static bool Holds(IToolRegistry? tools, string name) => tools is not null && tools.TryGet(name, out _);

    private static string Lacks(string what, string owner) =>
        $"shell does not run '{what}': that is the '{owner}' tool's job, which this agent does not hold, and shell does not replace it.";

    /// <summary>
    /// Git through shell. A subcommand git does not ship is refused for everyone: it is an alias or an add-on, and what it
    /// stands for is unknown here - <c>git -c alias.p=push p</c> would otherwise push past <c>git_sync</c> (git never lets an
    /// alias shadow a built-in, so a known name is the command it says). Reading git is open to every caller, with a note
    /// naming the git tool that covers it when the caller holds one. Changing the repository needs a git tool; the changes
    /// a tool covers stay with it, because the tool carries what the raw command does not: the pull strategy the user set,
    /// the lease every push takes, the branch a delete may not remove.
    /// </summary>
    private static (string? Refusal, string? Owner) CheckGit(IReadOnlyList<string> arguments, IToolRegistry? tools)
    {
        if (UnknownGlobal(arguments, out var configured) is { } global)
        {
            return ($"shell does not run git with the global option '{global}': it changes what git runs or which command it " +
                "takes the next word for, beyond what this policy can judge.", null);
        }

        var subcommand = Subcommand(arguments, out var rest);
        if (!KnownGit.Contains(subcommand))
        {
            return ($"shell does not run 'git {subcommand}': it is not a command git ships but an alias or an add-on, and what it " +
                "stands for is not known here. Run the git command it stands for.", null);
        }

        // A -c setting can name a program git runs (diff.external, core.fsmonitor, core.sshCommand): not a read.
        if (!configured && ReadsGit(subcommand, rest))
        {
            var owner = subcommand switch
            {
                "status" when !HasIgnoredFlag(rest) => "git_status",
                "log" => "git_log",
                "diff" => "git_diff",
                "fetch" => "git_fetch",
                _ => null,
            };
            return (null, owner is not null && Holds(tools, owner) ? owner : null);
        }

        if (!HoldsAnyGitTool(tools))
        {
            return ($"shell does not run 'git {subcommand}' for this agent: it holds no git tool, and changing the repository through " +
                "shell is not a way around that. Reading git (status, log, diff, show, ...) is open.", null);
        }

        switch (subcommand)
        {
            case "switch" or "symbolic-ref" or "update-ref" or "branch":
                return (Owned(subcommand, "git_branch", tools), null);
            case "checkout":
                return (Owned(subcommand, "git_branch", tools, "To restore files from a commit use 'git restore'."), null);
            case "pull" or "push" or "rebase" or "merge" or "send-pack" or "http-push":
                return (Owned(subcommand, "git_sync", tools), null);
            case "lfs" when rest.Contains("push"):
                return (Owned("lfs push", "git_sync", tools), null);
            case "commit" when Holds(tools, GitToolNames.Commit):
                // The commit tool carries the session's own path list and stages only what it commits; the raw command would
                // take whatever else is staged in the shared worktree. `git add` only stages what a conflict resolution or a
                // later commit needs, so it stays allowed below.
                return ($"shell does not run 'git {subcommand}': use the {GitToolNames.Commit} tool, which commits only the paths this session's own turns changed.", null);
            default:
                // What no tool covers (add, stash, reset, restore, ...) needs a write tool.
                return (HoldsWriteGitTool(tools)
                    ? null
                    : $"shell does not run 'git {subcommand}': this agent holds only read-only git tools (git_branch or git_sync are what allow changing the repository), " +
                        "and shell is not a way around that.", null);
        }
    }

    /// <summary>
    /// The git commands that only read the repository: a reading subcommand with no option that runs a program or writes a
    /// file (<c>-O</c>/<c>--open-files-in-pager</c>, <c>--upload-pack</c>, <c>--ext-diff</c>, <c>--output</c>, ...), a listing
    /// <c>branch</c>, a showing <c>reflog</c>, the one-argument <c>symbolic-ref</c> query, and a <c>fetch</c>/<c>ls-remote</c>
    /// without a refspec that names a local ref (<c>a:b</c>) or <c>--update-head-ok</c> - plain <c>fetch</c> reads the remote
    /// and moves only remote-tracking refs.
    /// </summary>
    private static bool ReadsGit(string subcommand, IReadOnlyList<string> rest)
    {
        if (rest.Any(static argument => GitActingOptions.Any(option => argument.StartsWith(option, StringComparison.Ordinal))))
        {
            return false;
        }

        return subcommand switch
        {
            "branch" => BranchLists(rest),
            "reflog" => rest.Count == 0 || rest[0] == "show",
            "symbolic-ref" => rest.All(static argument => argument is "--short" or "-q" or "--quiet" || !argument.StartsWith('-'))
                && rest.Count(static argument => !argument.StartsWith('-')) <= 1,
            "fetch" or "ls-remote" => !rest.Any(static argument => argument is "-u" or "--update-head-ok"
                    || argument.StartsWith("--refmap", StringComparison.Ordinal))
                && rest.Where(static argument => !argument.StartsWith('-')).Skip(1).All(static refspec => !refspec.Contains(':')),
            _ => ReadingGit.Contains(subcommand),
        };
    }

    private static readonly string[] GitActingOptions =
        ["-O", "--open-files-in-pager", "--upload-pack", "--receive-pack", "--ext-diff", "--output", "--exec"];

    /// <summary>
    /// The global options git takes before its subcommand that this policy can read past. An unknown one is refused: it could
    /// take the next word as its value (<c>--attr-source push</c> would make the real command look like a read) or change what
    /// git runs (<c>--exec-path=dir</c>, <c>--config-env</c>). <paramref name="configured"/> is set by a <c>-c</c> setting.
    /// </summary>
    private static string? UnknownGlobal(IReadOnlyList<string> arguments, out bool configured)
    {
        configured = false;
        for (var index = 0; index < arguments.Count && arguments[index].StartsWith('-'); index++)
        {
            var argument = arguments[index];
            if (argument is "-C" or "-c" or "--git-dir" or "--work-tree" or "--namespace")
            {
                configured |= argument == "-c";
                index++;
                continue;
            }

            if (argument.StartsWith("--exec-path=", StringComparison.Ordinal) || !KnownGlobals.Contains(argument.Split('=')[0]))
            {
                return argument;
            }
        }

        return null;
    }

    private static readonly HashSet<string> KnownGlobals = new(StringComparer.Ordinal)
    {
        "--git-dir", "--work-tree", "--namespace", "--no-pager", "-P", "-p", "--paginate", "--bare", "--no-replace-objects",
        "--literal-pathspecs", "--glob-pathspecs", "--noglob-pathspecs", "--icase-pathspecs", "--no-optional-locks",
        "--no-advice", "--version", "--help", "-h", "-v", "--exec-path", "--html-path", "--man-path", "--info-path",
    };

    private static readonly HashSet<string> ReadingGit = new(StringComparer.Ordinal)
    {
        string.Empty, "status", "log", "diff", "fetch", "show", "blame", "annotate", "rev-parse", "rev-list", "ls-files", "ls-tree",
        "ls-remote", "describe", "shortlog", "cat-file", "version", "grep", "show-ref", "show-branch", "for-each-ref",
        "merge-base", "name-rev", "check-ignore", "check-attr", "check-mailmap", "check-ref-format", "count-objects",
        "whatchanged", "range-diff", "cherry", "diff-files", "diff-index", "diff-tree", "var", "verify-commit", "verify-tag",
        "verify-pack",
    };

    /// <summary>
    /// The commands git itself ships (porcelain and the plumbing an agent might reach for), plus <c>lfs</c>. Anything else
    /// after <c>git</c> is an alias or an add-on.
    /// </summary>
    private static readonly HashSet<string> KnownGit = new(ReadingGit, StringComparer.Ordinal)
    {
        "add", "am", "apply", "archive", "bisect", "branch", "bundle", "checkout", "checkout-index", "cherry-pick", "clean",
        "clone", "column", "commit", "commit-graph", "commit-tree", "config", "difftool", "format-patch", "fsck", "gc",
        "hash-object", "init", "interpret-trailers", "maintenance", "merge", "merge-file", "merge-tree", "mergetool", "mktag",
        "mktree", "mv", "notes", "prune", "pull", "push", "read-tree", "rebase", "reflog", "remote", "repack", "replace",
        "rerere", "reset", "restore", "revert", "rm", "send-pack", "http-push", "sparse-checkout", "stash", "submodule",
        "switch", "symbolic-ref", "tag", "update-index", "update-ref", "worktree", "write-tree", "lfs", "help",
    };

    private static string Owned(string subcommand, string tool, IToolRegistry? tools, string? addendum = null)
    {
        var held = tools is not null && tools.TryGet(tool, out _);
        var text = held
            ? tools!.IsScriptOnly(tool)
                ? $"shell does not run 'git {subcommand}': use the {tool} tool inside run_code ({ScriptCallHint(tool)})."
                : $"shell does not run 'git {subcommand}': use the {tool} tool."
            : $"shell does not run 'git {subcommand}': that belongs to the {tool} tool, which this agent does not hold, and shell does not replace it.";
        return addendum is null ? text : text + " " + addendum;
    }

    private static bool HoldsWriteGitTool(IToolRegistry? tools)
    {
        if (tools is null)
        {
            return false;
        }

        foreach (var name in WriteGitTools)
        {
            if (tools.TryGet(name, out _))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HoldsAnyGitTool(IToolRegistry? tools)
    {
        if (tools is null)
        {
            return false;
        }

        foreach (var name in GitTools)
        {
            if (tools.TryGet(name, out _))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The git subcommand after the global options (<c>-C dir</c>, <c>-c k=v</c>, <c>--no-pager</c>, …) and the words after it.</summary>
    private static string Subcommand(IReadOnlyList<string> arguments, out IReadOnlyList<string> rest)
    {
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (argument is "-C" or "-c" or "--git-dir" or "--work-tree" or "--namespace")
            {
                index++;
                continue;
            }

            if (argument.StartsWith('-'))
            {
                continue;
            }

            rest = [.. arguments.Skip(index + 1)];
            return argument.ToLowerInvariant();
        }

        rest = [];
        return string.Empty;
    }

    /// <summary>
    /// <c>git branch</c> that only lists: every flag is a listing flag (<see cref="BranchListingFlags"/>, a value attached with
    /// <c>=</c>), and a bare word appears only after a filter flag, where it is a pattern or a commit, not a branch to create.
    /// </summary>
    private static bool BranchLists(IReadOnlyList<string> rest)
    {
        var filtered = false;
        for (var index = 0; index < rest.Count; index++)
        {
            var argument = rest[index];
            if (!argument.StartsWith('-'))
            {
                if (!filtered)
                {
                    return false;
                }

                continue;
            }

            var equals = argument.IndexOf('=');
            var name = equals >= 0 ? argument[..equals] : argument;
            if (!BranchListingFlags.Contains(name))
            {
                return false;
            }

            if (equals < 0 && BranchValueFlags.Contains(name))
            {
                index++;
                continue;
            }

            filtered |= BranchFilterFlags.Contains(name);
        }

        return true;
    }

    private static bool IsInPlaceSed(IReadOnlyList<string> arguments)
    {
        foreach (var argument in arguments)
        {
            if (argument == "--in-place" || argument.StartsWith("--in-place=", StringComparison.Ordinal))
            {
                return true;
            }

            // -i, -i.bak, and clusters such as -ni or -Ei.
            if (argument.Length > 1 && argument[0] == '-' && argument[1] != '-' && argument.Contains('i'))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when the command names at least one URL and every URL it names is a loopback host. Every word that is not an option or an option's value counts as a URL, scheme or not.</summary>
    private static bool IsLoopbackOnly(IReadOnlyList<string> arguments)
    {
        var urls = 0;
        var skipNext = false;
        foreach (var argument in arguments)
        {
            if (skipNext)
            {
                skipNext = false;
                if (!argument.Contains("://", StringComparison.Ordinal))
                {
                    continue;
                }
            }

            if (argument.StartsWith('-'))
            {
                skipNext = WebValueFlags.Contains(argument) || PowerShellValueFlags.Contains(argument.ToLowerInvariant());
                continue;
            }

            urls++;
            string host;
            if (argument.Contains("://", StringComparison.Ordinal))
            {
                if (!Uri.TryCreate(argument, UriKind.Absolute, out var uri))
                {
                    return false;
                }

                host = uri.Host;
            }
            else
            {
                host = argument.StartsWith('[') ? argument[..(argument.IndexOf(']') + 1)] : argument.Split(':', '/')[0];
            }

            if (!IsLoopbackHost(host))
            {
                return false;
            }
        }

        return urls > 0;
    }

    /// <summary>
    /// True for a search or paging command that only filters its input pipe: no file operand, no recursion, so it reads
    /// <c>dotnet build | grep error</c>'s output and no file. The file tools cannot see process output, which is why this is allowed.
    /// </summary>
    private static bool ReadsOnlyStdin(ShellCommand command)
    {
        var arguments = command.Arguments;
        switch (command.Name)
        {
            case "head" or "tail":
                return arguments.All(argument => argument.StartsWith('-') || IsNumber(argument));
            case "grep" or "egrep" or "fgrep" or "rg" or "ag" or "ack":
                return FilterOperandsOk(arguments, '-');
            case "findstr":
                return FilterOperandsOk(arguments, '/');
            case "select-string" or "sls":
                return FilterOperandsOk(arguments, '-');
            default:
                return false;
        }
    }

    private static bool FilterOperandsOk(IReadOnlyList<string> arguments, char optionPrefix)
    {
        var patternGiven = false;
        var operands = 0;
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (argument.Length > 1 && argument[0] == optionPrefix)
            {
                var name = argument.TrimStart(optionPrefix).ToLowerInvariant();
                if (name is "path" or "literalpath" or "recursive" or "dereference-recursive"
                    || (optionPrefix == '/' && name == "s") || (optionPrefix == '-' && name == "r")
                    || name.StartsWith("include", StringComparison.Ordinal))
                {
                    return false;
                }

                if (name is "pattern" or "regexp" or "file" or "e" or "f")
                {
                    patternGiven = true;
                    index++;
                }
                else if (name.StartsWith("regexp=", StringComparison.Ordinal)
                    || name.StartsWith("file=", StringComparison.Ordinal) || name.StartsWith("c:", StringComparison.Ordinal)
                    || name.StartsWith("g:", StringComparison.Ordinal))
                {
                    patternGiven = true;
                }
                else if (optionPrefix == '-' && argument[1] != '-' && argument.Length > 2)
                {
                    // A short-option cluster such as -rn, -ie, -Hn.
                    if (argument.Contains('r') || argument.Contains('R'))
                    {
                        return false;
                    }

                    var patternFlag = argument.AsSpan(1).IndexOfAny('e', 'f');
                    if (patternFlag >= 0)
                    {
                        patternGiven = true;
                        if (patternFlag == argument.Length - 2)
                        {
                            index++;
                        }
                    }
                }

                continue;
            }

            if (!IsNumber(argument))
            {
                operands++;
            }
        }

        return operands <= (patternGiven ? 0 : 1);
    }

    private static bool HasIgnoredFlag(IReadOnlyList<string> rest) =>
        rest.Any(static argument =>
            string.Equals(argument, "--ignored", StringComparison.Ordinal)
            || argument.StartsWith("--ignored=", StringComparison.Ordinal));

    private static bool IsRecursiveList(ShellCommand command)
    {
        foreach (var argument in command.Arguments)
        {
            if (command.Name is "get-childitem" or "gci")
            {
                if (argument.Equals("-recurse", StringComparison.OrdinalIgnoreCase)
                    || argument.Equals("-r", StringComparison.OrdinalIgnoreCase)
                    || argument.Equals("-depth", StringComparison.OrdinalIgnoreCase)
                    || argument.StartsWith("-depth:", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (command.Name == "ls")
            {
                if (argument == "--recursive"
                    || argument.Equals("-recurse", StringComparison.OrdinalIgnoreCase)
                    || argument.Equals("-depth", StringComparison.OrdinalIgnoreCase)
                    || argument.StartsWith("-depth:", StringComparison.OrdinalIgnoreCase)
                    || (argument.Length > 1 && argument[0] == '-' && argument[1] != '-' && argument.AsSpan(1).Contains('R')))
                {
                    return true;
                }
            }
            else if (command.Name == "dir")
            {
                if (argument.Equals("/s", StringComparison.OrdinalIgnoreCase)
                    || argument.Equals("-recurse", StringComparison.OrdinalIgnoreCase)
                    || argument.Equals("-r", StringComparison.OrdinalIgnoreCase)
                    || argument.Equals("-depth", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsNumber(string argument) => argument.Length > 0 && argument.All(char.IsAsciiDigit);

    private static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host is "[::1]" or "::1"
        || (host.StartsWith("127.", StringComparison.Ordinal) && Uri.CheckHostName(host) == UriHostNameType.IPv4);

    /// <summary>
    /// True when the command does what the owning tool does. Not a duplicate: a caller that holds no such tool, a shell
    /// expansion the tools do not do (<c>$VAR</c>, a command substitution), a command fed by a pipe, or a path outside the
    /// workspace - the file tools would ask for approval there (or, for a `shell` workdir, have been approved already), so this
    /// line is not the back door around them.
    /// </summary>
    private static bool DuplicatesFileOperationTool(ShellCommand command, string owner, IToolRegistry? tools, string? workspace)
    {
        if (command.FromPipe || (tools is not null && !tools.TryGet(owner, out _)))
        {
            return false;
        }

        var paths = 0;
        foreach (var argument in command.Arguments)
        {
            if (argument.Length == 0 || argument[0] == '-' || (argument[0] == '/' && command.Name is "del" or "rd" or "rmdir" or "copy" or "move" or "ren"))
            {
                continue;
            }

            if (argument.AsSpan().IndexOfAny("$`") >= 0 || (workspace is not null && !InsideWorkspace(argument, workspace)))
            {
                return false;
            }

            paths++;
        }

        return paths > 0;
    }

    private static bool InsideWorkspace(string argument, string workspace)
    {
        if (argument[0] == '~')
        {
            return false;
        }

        try
        {
            return WorkspacePath.IsUnder(
                Path.IsPathRooted(argument) ? argument : Path.Combine(workspace, argument),
                workspace);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static Dictionary<string, string> BuildFileOwners()
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        Add("read", "cat", "head", "tail", "get-content", "gc");
        Add("ls", "ls", "dir", "get-childitem", "gci");
        Add("find", "find", "fd", "fdfind");
        Add("grep", "grep", "egrep", "fgrep", "rg", "ag", "ack", "findstr", "select-string", "sls");
        Add("write", "tee", "tee-object", "set-content", "add-content", "out-file");
        if (OperatingSystem.IsWindows())
        {
            // `type` is a file reader in cmd and PowerShell but a harmless builtin in shell, so it is only refused where it reads files.
            Add("read", "type");
        }

        return owners;

        void Add(string owner, params string[] names)
        {
            foreach (var name in names)
            {
                owners[name] = owner;
            }
        }
    }
}
