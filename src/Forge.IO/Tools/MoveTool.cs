using System.Globalization;
using System.Text.Json;
using Forge.Abstractions;
using Forge.IO.Paths;

namespace Forge.IO.Tools;

/// <summary>
/// <c>move</c>: renames or moves files and directories inside the workspace, the whole of what <c>mv</c> does, each as one
/// rename (not a copy and delete). One source without a pattern goes to the exact path <c>to</c>, except a file whose <c>to</c>
/// is an existing directory; several sources, a pattern or a trailing separator make <c>to</c> the directory they go into. Missing parent directories are created. A link
/// is moved as the link. Everything is checked before anything moves. An existing destination is an error unless
/// <c>overwrite</c> is set, which replaces an existing file only.
/// </summary>
public sealed class MoveTool() : ToolBase("move", Description, Schema, ToolSideEffect.Write), IToolCallScope, IToolCallRefusal
{
    private const string Schema =
        """{"type":"object","properties":{"from":{"description":"What to move: a path, a glob pattern (* ? [a-z] ** {a,b}) or an array of them; workspace-relative, absolute, or `~/…`.","anyOf":[{"type":"string"},{"type":"array","items":{"type":"string"}}]},"to":{"type":"string","description":"The new name, or the directory to move into: a trailing /, several sources, a pattern, or a file whose destination is an existing directory all mean the latter (each source keeps its own name). Parent directories are created; `~/…` is your home directory."},"overwrite":{"type":"boolean","description":"Replace an existing destination file; default false. A destination directory is never replaced."}},"required":["from","to"],"additionalProperties":false}""";

    private const string Description =
        "Move or rename files and directories (mv). `from` takes paths, glob patterns, or an array: a single plain file moves to the exact path `to` unless `to` is an existing directory (then moved inside); a single plain directory targets exact path `to`; multiple sources, patterns, or trailing `/` move into directory `to`. "
        + "Workspace paths run straight away; paths outside ask the user, and OS temp destinations are refused. Existing destinations fail unless `overwrite: true`; an existing directory is never replaced. "
        + "A pattern skips dot-names unless its segment starts with a dot, and matching nothing is an error.";

    public ToolCallScope ScopeOf(ToolCall call, string workingDirectory) =>
        CallScope.Of(workingDirectory, call, "from", "to");

    /// <summary>
    /// See <see cref="RefusalPreflight"/>: the same temp-destination refusal, before the card instead of after. The source is
    /// deliberately not pre-checked - taking a file out of a temp folder is a rescue, and the tool allows it.
    /// </summary>
    public string? RefusalOf(ToolCall call, ToolContext context)
    {
        var root = Root(context);
        var target = RefusalPreflight.Resolve(
            call.ArgumentsJson,
            arguments => FileOps.ResolveTarget(root, ToolJson.RequiredString(arguments, "to"), allowOutside: true));
        return RefusalPreflight.TempTarget(Definition.Name, root, target);
    }

    protected override async ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
    {
        var froms = ToolJson.RequiredStrings(arguments, "from");
        var to = ToolJson.RequiredString(arguments, "to");
        var overwrite = ToolJson.OptionalBool(arguments, "overwrite", false);
        var root = Root(context);
        var allowOutside = context.OutOfWorkspaceAllowed;
        var sources = PathPatterns.Expand(
            root,
            froms,
            plain => FileOps.ResolveEntry(root, plain, allowOutside),
            includeLinks: true,
            ct,
            allowOutside);
        var destination = FileOps.ResolveTarget(root, to, allowOutside);
        if (TemporaryFolders.Swallows(destination, root))
        {
            return new ToolResult(TemporaryRefusal.Text(Definition.Name, FileOps.Display(root, destination)), IsError: true);
        }

        // When `to` is the directory rather than the new name: a trailing separator, several sources (each keeps its own
        // name), or a file whose destination is an existing directory - which is what cp/mv do, and what a model that wrote
        // "to": "src" for a folder meant. A directory source keeps the exact-path reading, so a merge with overwrite stays
        // the merge it always was.
        var several = sources.Count > 1 || froms.Any(PathPatterns.IsPattern);
        var into = to[^1] is '/' or '\\' || several || (File.Exists(sources[0]) && Directory.Exists(destination));
        var pairs = new List<(string Source, string Target)>();
        if (into)
        {
            if (File.Exists(destination))
            {
                return new ToolResult($"move: '{FileOps.Display(root, destination)}' is a file, not a directory to move into.", IsError: true);
            }

            var names = new HashSet<string>(WorkspacePath.Comparer);
            foreach (var source in sources)
            {
                var name = Path.GetFileName(source);
                if (!names.Add(name))
                {
                    return new ToolResult($"move: two sources are both named '{name}'.", IsError: true);
                }

                pairs.Add((source, Path.Combine(destination, name)));
            }
        }
        else
        {
            pairs.Add((sources[0], destination));
        }

        foreach (var (source, target) in pairs)
        {
            if (Check(root, source, target, overwrite) is { } problem)
            {
                return new ToolResult(problem, IsError: true);
            }
        }

        using (await FileOps.AcquireAllAsync(pairs.SelectMany(pair => new[] { pair.Source, pair.Target }), ct).ConfigureAwait(false))
        {
            foreach (var (source, target) in pairs)
            {
                ct.ThrowIfCancellationRequested();
                WorkspaceSeed.EnsureContextIgnoreForPath(root, target);
                if (Path.GetDirectoryName(target) is { Length: > 0 } parent)
                {
                    Directory.CreateDirectory(parent);
                }

                if (Directory.Exists(source) && !FileOps.IsLink(source))
                {
                    Directory.Move(source, target);
                }
                else
                {
                    File.Move(source, target, overwrite);
                }

                // The old path no longer exists and the new one holds bytes the agent supplied: a later write over it needs no
                // read, and a record left behind at the old path would refuse a file that is simply new.
                FileVersionCheck.RememberGone(context, source);
                FileVersionCheck.RememberWrite(context, target);
            }
        }

        return new ToolResult(
            pairs.Count == 1
                ? $"moved {FileOps.Display(root, pairs[0].Source)} to {FileOps.Display(root, pairs[0].Target)}"
                : $"moved {pairs.Count.ToString(CultureInfo.InvariantCulture)} items into {FileOps.Display(root, destination)}");
    }

    private static string? Check(string root, string source, string destination, bool overwrite)
    {
        var sourceIsDirectory = Directory.Exists(source) && !FileOps.IsLink(source);
        if (!sourceIsDirectory && !File.Exists(source) && !Directory.Exists(source))
        {
            return $"move: '{FileOps.Display(root, source)}' does not exist.";
        }

        if (FileOps.IsInsideGit(root, source) || FileOps.IsInsideGit(root, destination))
        {
            return "move: the .git directory is not a move source or target.";
        }

        var sameEntry = string.Equals(source, destination, WorkspacePath.Comparison);
        if (sameEntry && string.Equals(source, destination, StringComparison.Ordinal))
        {
            return "move: the destination is the source.";
        }

        if (sourceIsDirectory && !sameEntry && WorkspacePath.IsUnder(destination, source))
        {
            return "move: a directory cannot move into itself.";
        }

        if (!sameEntry)
        {
            var destinationIsDirectory = Directory.Exists(destination);
            if (destinationIsDirectory || (File.Exists(destination) && (sourceIsDirectory || !overwrite)))
            {
                var kind = destinationIsDirectory ? "directory" : "file";
                var hint = destinationIsDirectory || sourceIsDirectory ? string.Empty : "; pass overwrite to replace it";
                return $"move: '{FileOps.Display(root, destination)}' already exists as a {kind}{hint}.";
            }
        }

        return null;
    }
}
