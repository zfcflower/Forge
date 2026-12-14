using System.Globalization;
using System.Text.Json;
using Forge.Abstractions;
using Forge.IO.Paths;

namespace Forge.IO.Tools;

/// <summary>
/// <c>copy</c>: files and directories (with everything below them) to a new place inside the workspace, the whole of what
/// <c>cp</c> does. One source without a pattern goes to the exact path <c>to</c>, except a file whose <c>to</c> is an existing
/// directory; several sources, a pattern or a trailing separator make <c>to</c> the directory they go <i>into</i>, each under
/// its own name. Missing parent
/// directories are created. Everything is checked before anything is copied. An existing destination is an error unless
/// <c>overwrite</c> is set, which replaces files and merges into directories.
/// </summary>
public sealed class CopyTool() : ToolBase("copy", Description, Schema, ToolSideEffect.Write), IToolCallScope, IToolCallRefusal
{
    private const string Schema =
        """{"type":"object","properties":{"from":{"description":"What to copy: a path, a glob pattern (* ? [a-z] ** {a,b}) or an array of them; workspace-relative, absolute, or `~/…`.","anyOf":[{"type":"string"},{"type":"array","items":{"type":"string"}}]},"to":{"type":"string","description":"The new name, or the directory to copy into: a trailing /, several sources, a pattern, or a file whose destination is an existing directory all mean the latter (each source keeps its own name). Parent directories are created; `~/…` is your home directory."},"overwrite":{"type":"boolean","description":"Replace existing files and merge into existing directories; default false."}},"required":["from","to"],"additionalProperties":false}""";

    private const string Description =
        "Copy files and directories (cp -r). `from` takes paths, glob patterns, or an array: a single plain file copies to the exact path `to` unless `to` is an existing directory (then copied inside); a single plain directory targets exact path `to` (merging into an existing directory when `overwrite: true`); multiple sources, patterns, or trailing `/` copy into directory `to`. "
        + "Sources may be anywhere (reading never asks); a destination outside the workspace asks the user, and OS temp destinations are refused. Existing destinations fail unless `overwrite: true`. "
        + "Symbolic links and `.git` inside a copied directory are skipped and counted. A pattern skips dot-names unless its segment starts with a dot, and matching nothing is an error.";

    /// <summary>Only the destination is a boundary: copying reads its sources, and reading is open wherever they are.</summary>
    public ToolCallScope ScopeOf(ToolCall call, string workingDirectory) =>
        CallScope.Of(workingDirectory, call, "to");

    /// <summary>See <see cref="RefusalPreflight"/>: the same temp-destination refusal, before the card instead of after.</summary>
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
        var sources = PathPatterns.Expand(
            root,
            froms,
            plain => WorkspacePath.Resolve(root, plain, rootIsReal: true, allowOutside: true),
            includeLinks: false,
            ct,
            allowOutside: true);
        var destination = FileOps.ResolveTarget(root, to, context.OutOfWorkspaceAllowed);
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
                return new ToolResult($"copy: '{FileOps.Display(root, destination)}' is a file, not a directory to copy into.", IsError: true);
            }

            var names = new HashSet<string>(WorkspacePath.Comparer);
            foreach (var source in sources)
            {
                var name = Path.GetFileName(source);
                if (!names.Add(name))
                {
                    return new ToolResult($"copy: two sources are both named '{name}'.", IsError: true);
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

        using (await FileOps.AcquireAllAsync(pairs.Select(pair => pair.Target), ct).ConfigureAwait(false))
        {
            var total = new TreeStats(0, 0, 0, 0);
            foreach (var (source, target) in pairs)
            {
                ct.ThrowIfCancellationRequested();
                WorkspaceSeed.EnsureContextIgnoreForPath(root, target);
                if (Directory.Exists(source))
                {
                    var part = FileOps.CopyTree(source, target, overwrite, ct);
                    total = new TreeStats(total.Files + part.Files, total.Directories + part.Directories, total.Bytes + part.Bytes, total.Skipped + part.Skipped);
                    continue;
                }

                if (Path.GetDirectoryName(target) is { Length: > 0 } parent)
                {
                    Directory.CreateDirectory(parent);
                }

                File.Copy(source, target, overwrite);
                FileVersionCheck.RememberWrite(context, target);
                total = new TreeStats(total.Files + 1, total.Directories, total.Bytes + new FileInfo(target).Length, total.Skipped);
            }

            var shown = FileOps.Display(root, pairs.Count == 1 ? pairs[0].Target : destination);
            var skipped = total.Skipped > 0 ? $", skipped {total.Skipped.ToString(CultureInfo.InvariantCulture)} link/.git entries" : string.Empty;
            var directories = total.Directories > 0 ? $" in {total.Directories.ToString(CultureInfo.InvariantCulture)} directories" : string.Empty;
            return new ToolResult(
                $"copied {total.Files.ToString(CultureInfo.InvariantCulture)} files ({total.Bytes.ToString(CultureInfo.InvariantCulture)} bytes){directories} to {shown}{skipped}");
        }
    }

    private static string? Check(string root, string source, string destination, bool overwrite)
    {
        var sourceIsDirectory = Directory.Exists(source);
        if (!sourceIsDirectory && !File.Exists(source))
        {
            return $"copy: '{FileOps.Display(root, source)}' does not exist.";
        }

        if (FileOps.IsInsideGit(root, destination) || FileOps.IsInsideGit(root, source))
        {
            return "copy: the .git directory is not a copy source or target.";
        }

        if (string.Equals(source, destination, WorkspacePath.Comparison) || (sourceIsDirectory && WorkspacePath.IsUnder(destination, source)))
        {
            return "copy: the destination is the source or lies inside it.";
        }

        var destinationIsDirectory = Directory.Exists(destination);
        var destinationExists = destinationIsDirectory || File.Exists(destination);
        if (destinationExists && sourceIsDirectory != destinationIsDirectory)
        {
            return $"copy: '{FileOps.Display(root, destination)}' exists and is a {(destinationIsDirectory ? "directory" : "file")}.";
        }

        return destinationExists && !overwrite
            ? $"copy: '{FileOps.Display(root, destination)}' already exists; pass overwrite to replace it."
            : null;
    }
}
