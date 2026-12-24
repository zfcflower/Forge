using System.Text.Json;
using Forge.Abstractions;
using Forge.IO.Paths;

namespace Forge.IO.Tools;

/// <summary>
/// Writes a workspace text file, atomically by default and by appending when asked. A whole-file write over an existing
/// file is the one place a stale context can destroy somebody else's work, so it is refused until this agent has read the
/// file and while the file no longer matches that read (see <see cref="IFileVersionLedger"/>); the append adds text
/// instead of replacing it and is never refused.
/// </summary>
public sealed class WriteTool() : ToolBase("write", Description, Schema, ToolSideEffect.Write), IToolCallScope, IToolCallRefusal
{
    private const string Schema =
        """{"type":"object","properties":{"path":{"type":"string","description":"Target file path."},"content":{"type":"string","description":"Text to write (UTF-8 for a new file; an existing file keeps its own encoding)."},"append":{"type":"boolean","description":"Append instead of replacing (default false)."}},"required":["path","content"],"additionalProperties":false}""";

    private const string Description =
        "Write text to a file: UTF-8 for a new file, an existing file is written in its own encoding and unencodable text is refused (atomic replace by default; `append: true` appends, non-atomic). "
        + "Overwrite guard: replacing an existing file fails unless this agent read the entire file and it has not changed on disk since (use `edit` for partial reads, or finish reading first). "
        + "A target inside the OS temp folder is refused.";

    public ToolCallScope ScopeOf(ToolCall call, string workingDirectory) =>
        CallScope.Of(workingDirectory, call, "path");

    /// <summary>See <see cref="RefusalPreflight"/>: the same temp-folder refusal, before the card instead of after.</summary>
    public string? RefusalOf(ToolCall call, ToolContext context)
    {
        var root = Root(context);
        var target = RefusalPreflight.Resolve(
            call.ArgumentsJson,
            arguments => FileOps.ResolveTarget(root, ToolJson.RequiredString(arguments, "path"), allowOutside: true));
        return RefusalPreflight.TempTarget(Definition.Name, root, target);
    }

    protected override async ValueTask<ToolResult> InvokeCoreAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {
        var requested = ToolJson.RequiredString(arguments, "path");
        if (ToolJson.OptionalString(arguments, "content") is not { } content)
        {
            throw ToolArgumentException.Missing("content");
        }

        var append = ToolJson.OptionalBool(arguments, "append", false);
        var root = Root(context);
        var path = FileOps.ResolveTarget(root, requested, context.OutOfWorkspaceAllowed);
        var display = FileOps.Display(root, path);
        if (Directory.Exists(path))
        {
            return new ToolResult($"{Definition.Name}: '{display}' is a directory.", IsError: true);
        }

        // The one accident worth refusing outright: a file written into a temporary folder is gone when the process is, and the
        // user never sees it. A workspace that itself lives under a temp folder (an automation run) is not this case.
        if (TemporaryFolders.Swallows(path, root))
        {
            return new ToolResult(TemporaryRefusal.Text(Definition.Name, display), IsError: true);
        }

        long written;
        using (await PathGate.Shared.AcquireAsync(path, ct).ConfigureAwait(false))
        {
            // The stat and the comparison share the lease with the write, so the file cannot be replaced between them.
            var ledger = context.FileVersions;
            var before = ledger is null ? null : FileVersionCheck.Stat(path);
            if (!append && ledger is not null && before is { } current)
            {
                if (!ledger.TryGet(path, out var seen))
                {
                    return new ToolResult(
                        $"{Definition.Name}: '{display}' exists and this agent has not read it; read it before overwriting it.",
                        IsError: true);
                }

                if (!seen.SameFileAs(current))
                {
                    // The cheap identity moved, but not necessarily the content: `git checkout` of the same bytes, `cp -p`, an
                    // editor re-saving, a build rewriting an identical file. Re-reading the bytes decides it - this is the rare
                    // path, a matching identity never costs a byte - and a match means the record simply moves forward.
                    if (seen.ContentHash == 0 || FileContentHash.OfFile(path) != seen.ContentHash)
                    {
                        return new ToolResult(
                            $"{Definition.Name}: '{display}' was changed after this agent read it; read it again before " +
                            "overwriting it.",
                            IsError: true);
                    }

                    ledger.Record(path, current with { ContentHash = seen.ContentHash });
                }

                if (!seen.Complete)
                {
                    // A page out of the middle of a file says nothing about the rest of it, so replacing all of it is a loss
                    // nobody asked for. `edit` is the tool for changing what was read; the missing lines come with the exact
                    // calls that read them.
                    return new ToolResult(
                        $"{Definition.Name}: '{display}' was read only in part. Use `edit` to change what you read, or read "
                        + "the rest first: " + FileVersionCheck.Unread(context, display, path) + "."
                        + "\n" + HarnessMarkers.Reminder(
                            $"'{display}' was read only in part · read the rest, or change what you read with `edit` · do not overwrite it wholesale"),
                        IsError: true);
                }
            }

            var exists = before is not null || (ledger is null && File.Exists(path));
            var format = exists
                ? await TextFileReader.ProbeFormatAsync(path, ct).ConfigureAwait(false)
                : new TextFileFormatInfo(HasUtf8Bom: false, TextLineEnding.Lf);
            WorkspaceSeed.EnsureContextIgnoreForPath(root, path);
            try
            {
                written = append
                    ? await TextFileWriter.AppendAsync(path, content, format.Encoding, ct).ConfigureAwait(false)
                    : await TextFileWriter.WriteAsync(path, content, format.Encoding, format.HasUtf8Bom, ct).ConfigureAwait(false);
            }
            catch (TextNotEncodableException exception)
            {
                // The text cannot be stored as the file's encoding: refuse rather than substitute or switch encodings.
                return new ToolResult(
                    $"{Definition.Name}: '{display}' was not written: content {exception.Message}.",
                    IsError: true);
            }

            // A whole-file write leaves the file in the state just written, and a new file is recorded the same way. An
            // append only moves the record forward when what it appended to was still the version this agent read;
            // otherwise the old record has to stand, or the next whole-file write would overwrite that change with the
            // agent's older text.
            if (ledger is not null && (!append || FileVersionCheck.Matches(ledger, path, before)))
            {
                // A whole file now holds exactly what was written, so its lines are all known; an append only moves the
                // identity forward when what it appended to was still the state this agent had read.
                if (append)
                {
                    FileVersionCheck.Record(ledger, path);
                }
                else
                {
                    FileVersionCheck.RecordWrite(ledger, path);
                }
            }
        }

        return new ToolResult($"{(append ? "appended" : "wrote")} {written} bytes to {display}");
    }
}

/// <summary>
/// The filesystem half of the overwrite check, shared by <c>read</c>, <c>write</c> and <c>edit</c>: what a path says right
/// now, whether this agent's record still describes it, and moving the record forward after a write. <c>edit</c> and
/// <c>append</c> take the last step only when the state they wrote over was still the one the agent read, so an edit over
/// somebody else's change cannot launder a stale record into a fresh one - the agent would then whole-write its older text
/// over that change and pass the check.
/// </summary>
internal static class FileVersionCheck
{
    /// <summary>The state of <paramref name="path"/> right now; null when there is no such file (a directory reads as absent).</summary>
    public static FileVersion? Stat(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? new FileVersion(info.Length, info.LastWriteTimeUtc.Ticks) : null;
    }

    /// <summary>True when this agent's record for <paramref name="path"/> still describes <paramref name="before"/>.</summary>
    public static bool Matches(IFileVersionLedger ledger, string path, FileVersion? before) =>
        before is { } version && ledger.TryGet(path, out var seen) && seen.SameFileAs(version);

    /// <summary>
    /// Records what <paramref name="path"/> says now; only a caller whose write was safe may call this. The content hash is
    /// taken from the file as it has just been written - one extra read on the write path buys the property that a later
    /// touch of that same content is not mistaken for somebody else's edit.
    /// </summary>
    public static void Record(IFileVersionLedger ledger, string path)
    {
        if (Stat(path) is { } version)
        {
            ledger.Record(path, version with { ContentHash = Hash(path) });
        }
    }

    /// <summary>
    /// Marks a file this tool itself produced (a copy, a move destination) as wholly known: the agent supplied the bytes, so
    /// no read is needed before a later overwrite. Does nothing without a ledger.
    /// </summary>
    public static void RememberWrite(ToolContext context, string path)
    {
        if (context.FileVersions is { } ledger)
        {
            // Through the shared recorder, so a copy's destination carries the same content hash a write's does.
            RecordWrite(ledger, path);
        }
    }

    /// <summary>Drops the record of a path this tool removed or moved away; does nothing without a ledger.</summary>
    public static void RememberGone(ToolContext context, string path) => context.FileVersions?.Forget(path);

    /// <summary>The same, for a file the caller wrote whole: every line of it is known.</summary>
    public static void RecordWrite(IFileVersionLedger ledger, string path)
    {
        if (Stat(path) is { } version)
        {
            ledger.RecordWrite(path, version with { ContentHash = Hash(path) });
        }
    }

    /// <summary>The hash of the file just written; 0 when it cannot be read, which only means "not comparable".</summary>
    private static ulong Hash(string path)
    {
        try
        {
            return FileContentHash.OfFile(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>
    /// The calls that read what this agent has not: the unread line ranges come from the ledger, so the model copies a call
    /// instead of working out which offsets it is missing.
    /// </summary>
    public static string Unread(ToolContext context, string display, string path)
    {
        if (context.FileVersions is not { } ledger)
        {
            return "read it once to see the whole file";
        }

        var gaps = ledger.UnreadLines(path);
        if (gaps.Count == 0)
        {
            return "read it once to see the whole file";
        }

        var calls = new List<string>(gaps.Count);
        foreach (var (first, last) in gaps)
        {
            calls.Add(last == int.MaxValue
                ? Continuation.Next("read", Continuation.Arguments(
                    Continuation.Json("path", display),
                    Continuation.Json("offset", first)))
                : Continuation.Next("read", Continuation.Arguments(
                    Continuation.Json("path", display),
                    Continuation.Json("offset", first),
                    Continuation.Json("limit", last - first + 1))));
        }

        return string.Join("; ", calls);
    }
}
