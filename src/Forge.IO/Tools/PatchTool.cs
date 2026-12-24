using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Forge.Abstractions;
using Forge.IO.Paths;

namespace Forge.IO.Tools;

/// <summary>
/// OpenCode's <c>patch</c> tool: applies a <c>*** Begin Patch</c> ... <c>*** End Patch</c> V4A patch with
/// <c>Add File</c>, <c>Delete File</c> and <c>Update File</c> (optionally <c>Move to</c>) operations. Parsing, matching
/// (context, end-of-file and fuzzy whitespace/punctuation matching) and verification run in memory under one path lock
/// per target before any file is touched; writes preserve each file's encoding and BOM.
/// </summary>
public sealed class PatchTool : ToolBase, IToolCallScope, IToolCallRefusal
{
    private const string Schema =
        """{"type":"object","properties":{"patchText":{"type":"string","description":"The full patch text describing add, update, and delete operations"}},"required":["patchText"],"additionalProperties":false}""";

    private const string Description =
        """
        Use the `patch` tool to edit files. Your patch language is a stripped-down, file-oriented diff format designed to be easy to parse and safe to apply. You can think of it as a high-level envelope:

        *** Begin Patch
        [ one or more file sections ]
        *** End Patch

        Within that envelope, you get a sequence of file operations.
        You MUST include a header to specify the action you are taking.
        Each operation starts with one of three headers:

        *** Add File: <path> - create a new file. Every following line is a + line (the initial contents).
        *** Delete File: <path> - remove an existing file. Nothing follows.
        *** Update File: <path> - patch an existing file in place (optionally with a rename).

        Example patch:

        ```
        *** Begin Patch
        *** Add File: hello.txt
        +Hello world
        *** Update File: src/app.py
        *** Move to: src/main.py
        @@ def greet():
        -print("Hi")
        +print("Hello, world!")
        *** Delete File: obsolete.txt
        *** End Patch
        ```

        It is important to remember:

        - You must include a header with your intended action (Add/Delete/Update)
        - You must prefix new lines with `+` even when creating a new file
        - A file inside the OS temp folder is refused
        """;

    private static readonly Regex HeredocPattern = new(
        @"^(?:cat\s+)?<<(['""]?)(\w+)\1\s*\n([\s\S]*?)\n\2\s*\z",
        RegexOptions.CultureInvariant);

    private static readonly Func<string, string, bool>[] Comparers =
    [
        static (left, right) => string.Equals(left, right, StringComparison.Ordinal),
        static (left, right) => string.Equals(left.TrimEnd(), right.TrimEnd(), StringComparison.Ordinal),
        static (left, right) => string.Equals(left.Trim(), right.Trim(), StringComparison.Ordinal),
        static (left, right) => string.Equals(NormalizeForMatch(left.Trim()), NormalizeForMatch(right.Trim()), StringComparison.Ordinal),
    ];

    private readonly Func<ToolOptions> options;

    public PatchTool()
        : this(static () => ToolOptions.Default)
    {
    }

    public PatchTool(Func<ToolOptions> options)
        : base("patch", Description, Schema, ToolSideEffect.Write)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.options = options;
    }

    public ToolCallScope ScopeOf(ToolCall call, string workingDirectory)
    {
        var text = PatchTextOf(call.ArgumentsJson);
        var paths = ExtractPaths(text);
        return paths.Count == 0 ? ToolCallScope.OutsideWorkspace : CallScope.Of(workingDirectory, paths);
    }

    public string? RefusalOf(ToolCall call, ToolContext context)
    {
        var text = PatchTextOf(call.ArgumentsJson);
        var root = Root(context);
        foreach (var requested in ExtractPaths(text))
        {
            try
            {
                var target = FileOps.ResolveTarget(root, requested, allowOutside: true);
                if (TemporaryFolders.Swallows(target, root))
                {
                    return TemporaryRefusal.Text(Definition.Name, FileOps.Display(root, target));
                }
            }
            catch (Exception exception) when (exception is ToolArgumentException or WorkspacePathException)
            {
                return null;
            }
        }

        return null;
    }

    protected override async ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
    {
        var patchText = ToolJson.RequiredString(arguments, "patchText");
        var hunks = Parse(patchText);
        if (hunks.Count == 0)
        {
            throw new ToolArgumentException("patch rejected: empty patch");
        }

        var root = Root(context);
        var limit = Math.Clamp(options().EditMaxFileBytes, 1, ToolOptions.MaxEditMaxFileBytes);
        var resolved = new List<ResolvedHunk>(hunks.Count);
        var lockTargets = new List<string>(hunks.Count * 2);
        foreach (var hunk in hunks)
        {
            var target = Resolve(root, hunk.Path, context);
            var move = hunk is UpdateHunk { MoveTo: { } requestedMove } ? Resolve(root, requestedMove, context) : null;
            resolved.Add(new ResolvedHunk(hunk, target, move));
            lockTargets.Add(target);
            if (move is not null)
            {
                lockTargets.Add(move);
            }
        }

        using (await FileOps.AcquireAllAsync(lockTargets, ct).ConfigureAwait(false))
        {
            var active = new Dictionary<string, ActiveFile>(WorkspacePath.Comparer);
            var changes = new List<Change>(resolved.Count);
            foreach (var entry in resolved)
            {
                ct.ThrowIfCancellationRequested();
                var key = WorkspacePath.Normalize(entry.Target);
                var display = FileOps.Display(root, entry.Target);
                switch (entry.Hunk)
                {
                    case AddHunk add:
                        active[key] = new ActiveFile(add.Content, TextFileEncoding.Utf8, HasUtf8Bom: false, Exists: true);
                        changes.Add(new Change(ChangeKind.Add, entry.Target, null, add.Content, TextFileEncoding.Utf8, HasUtf8Bom: false));
                        break;
                    case DeleteHunk:
                        if (active.TryGetValue(key, out var tracked))
                        {
                            if (!tracked.Exists)
                            {
                                throw new ToolArgumentException($"Failed to delete {display}: file does not exist");
                            }
                        }
                        else if (Directory.Exists(entry.Target))
                        {
                            throw new ToolArgumentException($"Failed to delete {display}: path is a directory");
                        }
                        else if (!EntryExists(entry.Target))
                        {
                            throw new ToolArgumentException($"Failed to delete {display}: file does not exist");
                        }

                        active[key] = ActiveFile.Deleted;
                        changes.Add(new Change(ChangeKind.Delete, entry.Target, null, string.Empty, TextFileEncoding.Utf8, HasUtf8Bom: false));
                        break;
                    case UpdateHunk update:
                        ActiveFile current;
                        if (active.TryGetValue(key, out var existing))
                        {
                            if (!existing.Exists)
                            {
                                throw new ToolArgumentException($"Failed to read file to update {display}: file does not exist");
                            }

                            current = existing;
                        }
                        else
                        {
                            current = await ReadAsync(entry.Target, display, limit, ct).ConfigureAwait(false);
                        }

                        var derived = Derive(update.Path, update.Chunks, current.Text);
                        var next = current with { Text = derived, Exists = true };
                        string? moveTarget = entry.Move is { } requestedMove && !string.Equals(requestedMove, entry.Target, StringComparison.Ordinal)
                            ? requestedMove
                            : null;
                        if (moveTarget is null)
                        {
                            active[key] = next;
                        }
                        else if (WorkspacePath.Comparer.Equals(moveTarget, entry.Target))
                        {
                            active[key] = next;
                        }
                        else
                        {
                            active[key] = ActiveFile.Deleted;
                            active[WorkspacePath.Normalize(moveTarget)] = next;
                        }

                        changes.Add(new Change(ChangeKind.Update, entry.Target, moveTarget, derived, current.Encoding, current.HasUtf8Bom));
                        break;
                }
            }

            var completed = new List<string>(changes.Count);
            foreach (var change in changes)
            {
                ct.ThrowIfCancellationRequested();
                if (change.Kind == ChangeKind.Delete)
                {
                    var display = FileOps.Display(root, change.Target);
                    if (Directory.Exists(change.Target))
                    {
                        return Error($"Failed to delete {display}: path is a directory" + CompletedSuffix(completed));
                    }

                    if (EntryExists(change.Target))
                    {
                        try
                        {
                            File.Delete(change.Target);
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                        {
                            return Error($"Failed to delete {display}: {exception.Message}" + CompletedSuffix(completed));
                        }
                    }

                    FileVersionCheck.RememberGone(context, change.Target);
                    completed.Add("D " + display);
                    continue;
                }

                var writePath = change.MoveTarget ?? change.Target;
                var writeDisplay = FileOps.Display(root, writePath);
                if (Directory.Exists(writePath))
                {
                    return Error($"Failed to write {writeDisplay}: path is a directory" + CompletedSuffix(completed));
                }

                try
                {
                    var recased = change.Kind == ChangeKind.Update
                        && change.MoveTarget is { } rename
                        && !string.Equals(change.Target, rename, StringComparison.Ordinal)
                        && WorkspacePath.Comparer.Equals(change.Target, rename);
                    if (recased)
                    {
                        try
                        {
                            await WriteRecasedAsync(
                                change.Target,
                                writePath,
                                change.Content,
                                change.Encoding,
                                change.HasUtf8Bom,
                                ct).ConfigureAwait(false);
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                        {
                            return Error(
                                $"Failed to rename {FileOps.Display(root, change.Target)} to {writeDisplay}: {exception.Message}"
                                + CompletedSuffix(completed));
                        }

                        FileVersionCheck.RememberGone(context, change.Target);
                        FileVersionCheck.RememberWrite(context, writePath);
                    }
                    else
                    {
                        await TextFileWriter.WriteAsync(writePath, change.Content, change.Encoding, change.HasUtf8Bom, ct).ConfigureAwait(false);
                        if (change.Kind == ChangeKind.Update && change.MoveTarget is not null)
                        {
                            if (EntryExists(change.Target))
                            {
                                try
                                {
                                    File.Delete(change.Target);
                                }
                                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                                {
                                    return Error(
                                        $"Wrote {writeDisplay} but failed to remove {FileOps.Display(root, change.Target)}: {exception.Message}"
                                        + CompletedSuffix(completed));
                                }
                            }

                            FileVersionCheck.RememberGone(context, change.Target);
                            FileVersionCheck.RememberWrite(context, writePath);
                        }
                        else if (change.Kind == ChangeKind.Add)
                        {
                            FileVersionCheck.RememberWrite(context, writePath);
                        }
                        else if (context.FileVersions is { } ledger)
                        {
                            FileVersionCheck.Record(ledger, writePath);
                        }
                    }
                }
                catch (TextNotEncodableException exception)
                {
                    return Error($"Failed to write {writeDisplay}: content {exception.Message}" + CompletedSuffix(completed));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return Error($"Failed to write {writeDisplay}: {exception.Message}" + CompletedSuffix(completed));
                }

                var status = change.Kind == ChangeKind.Add ? "A " : "M ";
                completed.Add(status + writeDisplay);
            }

            return new ToolResult("Success. Updated the following files:\n" + string.Join("\n", completed));
        }
    }

    private static string PatchTextOf(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            return ToolJson.OptionalString(document.RootElement, "patchText") ?? string.Empty;
        }
        catch (Exception exception) when (exception is JsonException or ToolArgumentException)
        {
            return string.Empty;
        }
    }

    private static ToolResult Error(string message) => new(message, IsError: true);

    private static string CompletedSuffix(List<string> completed) =>
        completed.Count == 0 ? string.Empty : ". Completed before failure: " + string.Join(", ", completed);

    private static string Resolve(string root, string requested, ToolContext context)
    {
        var path = FileOps.ResolveTarget(root, requested, context.OutOfWorkspaceAllowed);
        if (TemporaryFolders.Swallows(path, root))
        {
            throw new ToolArgumentException(TemporaryRefusal.Text("patch", FileOps.Display(root, path)));
        }

        return path;
    }

    private static async ValueTask<ActiveFile> ReadAsync(string path, string display, int limit, CancellationToken ct)
    {
        if (Directory.Exists(path))
        {
            throw new ToolArgumentException($"Failed to read file to update {display}: path is a directory");
        }

        if (!File.Exists(path))
        {
            throw new ToolArgumentException($"Failed to read file to update {display}: file does not exist");
        }

        var info = new FileInfo(path);
        if (info.Length > limit)
        {
            throw new ToolArgumentException(
                $"Failed to read file to update {display}: file is {info.Length} bytes, over the {limit}-byte edit limit");
        }

        try
        {
            var content = await TextFileReader.ReadAllTextWithBomAsync(path, limit, ct).ConfigureAwait(false);
            return new ActiveFile(content.Text, content.Encoding, content.HasUtf8Bom, Exists: true);
        }
        catch (NotTextFileException exception)
        {
            throw new ToolArgumentException($"Failed to read file to update {display}: {exception.Message}");
        }
    }

    private static bool EntryExists(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
        {
            return true;
        }

        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static async Task WriteRecasedAsync(
        string source,
        string target,
        string content,
        TextFileEncoding encoding,
        bool hasUtf8Bom,
        CancellationToken ct)
    {
        if (!FileOps.IsLink(source))
        {
            // A case-only rename on a case-insensitive filesystem: an explicit intermediate name makes the new casing
            // take effect on every platform (and leaves the old spelling absent).
            await TextFileWriter.WriteAsync(source, content, encoding, hasUtf8Bom, ct).ConfigureAwait(false);
            var directory = Path.GetDirectoryName(target) ?? string.Empty;
            var temporary = Path.Combine(directory, "." + Path.GetFileName(target) + ".forge-rename-" + Guid.NewGuid().ToString("N"));
            File.Move(source, temporary);
            try
            {
                File.Move(temporary, target);
            }
            catch
            {
                if (File.Exists(temporary) && !File.Exists(source))
                {
                    File.Move(temporary, source);
                }

                throw;
            }

            return;
        }

        // A symlink is replaced by a regular file at the new casing; the link target must stay untouched.
        var staged = Path.Combine(
            Path.GetDirectoryName(target) ?? string.Empty,
            "." + Path.GetFileName(target) + ".forge-new-" + Guid.NewGuid().ToString("N"));
        try
        {
            await TextFileWriter.WriteAsync(staged, content, encoding, hasUtf8Bom, ct).ConfigureAwait(false);
            File.Delete(source);
            try
            {
                File.Move(staged, target);
            }
            catch
            {
                if (File.Exists(staged) && !File.Exists(source))
                {
                    File.Move(staged, source);
                }

                throw;
            }
        }
        finally
        {
            if (File.Exists(staged))
            {
                File.Delete(staged);
            }
        }
    }

    internal static IReadOnlyList<string> ExtractPaths(string patchText)
    {
        List<Hunk> hunks;
        try
        {
            hunks = Parse(patchText);
        }
        catch (ToolArgumentException)
        {
            return [];
        }

        var paths = new List<string>(hunks.Count);
        foreach (var hunk in hunks)
        {
            paths.Add(hunk.Path);
            if (hunk is UpdateHunk { MoveTo: { } move })
            {
                paths.Add(move);
            }
        }

        return paths;
    }

    private static List<Hunk> Parse(string patchText)
    {
        var trimmed = patchText.Trim();
        var heredoc = HeredocPattern.Match(trimmed);
        if (heredoc.Success)
        {
            trimmed = heredoc.Groups[3].Value;
        }

        var raw = trimmed.Split('\n');
        var lines = new string[raw.Length];
        for (var offset = 0; offset < raw.Length; offset++)
        {
            lines[offset] = raw[offset].EndsWith('\r') ? raw[offset][..^1] : raw[offset];
        }

        var begin = lines.Length > 0 && lines[0].Trim() == "*** Begin Patch" ? 0 : -1;
        var end = lines.Length > 0 && lines[^1].Trim() == "*** End Patch" ? lines.Length - 1 : -1;
        if (begin == -1)
        {
            throw new ToolArgumentException("The first line of the patch must be '*** Begin Patch'");
        }

        if (end == -1 || begin >= end)
        {
            throw new ToolArgumentException("The last line of the patch must be '*** End Patch'");
        }

        var hunks = new List<Hunk>();
        var index = begin + 1;
        while (index < end)
        {
            var line = lines[index];
            var header = line.Trim();
            if (index == begin + 1
                && header.StartsWith("*** Environment ID:", StringComparison.Ordinal)
                && header["*** Environment ID:".Length..].Trim().Length > 0)
            {
                index++;
                continue;
            }

            if (header.StartsWith("*** Add File: ", StringComparison.Ordinal))
            {
                var path = header["*** Add File: ".Length..].Trim();
                var content = new StringBuilder();
                var next = index + 1;
                while (next < end && !IsBoundary(lines[next].Trim()))
                {
                    if (!lines[next].StartsWith('+'))
                    {
                        var bad = lines[next].Trim();
                        throw InvalidHunk(next + 1, bad, $"Invalid Add File line for '{path}': expected a line starting with '+', got '{bad}'");
                    }

                    content.Append(lines[next], 1, lines[next].Length - 1).Append('\n');
                    next++;
                }

                hunks.Add(new AddHunk(path, content.ToString()));
                index = next;
                continue;
            }

            if (header.StartsWith("*** Delete File: ", StringComparison.Ordinal))
            {
                var path = header["*** Delete File: ".Length..].Trim();
                var nextIndex = index + 1;
                var next = nextIndex < end ? lines[nextIndex].Trim() : null;
                if (nextIndex < end && next is not null && !IsBoundary(next))
                {
                    if (next.StartsWith("*** ", StringComparison.Ordinal))
                    {
                        throw InvalidHunk(nextIndex + 1, next, reason: null);
                    }

                    throw InvalidHunk(
                        nextIndex + 1,
                        next,
                        $"Unexpected line after Delete File '{path}': '{next}'. Delete hunks do not contain body lines");
                }

                hunks.Add(new DeleteHunk(path));
                index++;
                continue;
            }

            if (header.StartsWith("*** Update File: ", StringComparison.Ordinal))
            {
                var path = header["*** Update File: ".Length..].Trim();
                var next = index + 1;
                while (next < lines.Length && lines[next].TrimEnd() == "*** End of File")
                {
                    next++;
                }

                string? movePath = null;
                var move = next < lines.Length ? lines[next].TrimEnd() : null;
                if (move == "*** Move to:" || (move is not null && move.StartsWith("*** Move to: ", StringComparison.Ordinal)))
                {
                    movePath = move.Length > "*** Move to: ".Length ? move["*** Move to: ".Length..].Trim() : string.Empty;
                    if (movePath.Length == 0)
                    {
                        throw InvalidHunk(next + 1, lines[next].Trim(), $"Move destination for '{path}' must not be empty");
                    }

                    next++;
                }

                var parsed = ParseUpdate(lines, next, end, path, index);
                hunks.Add(new UpdateHunk(path, movePath, parsed.Chunks));
                index = parsed.Next;
                continue;
            }

            throw InvalidHunk(index + 1, header, reason: null);
        }

        return hunks;
    }

    private static (List<UpdateChunk> Chunks, int Next) ParseUpdate(string[] lines, int start, int end, string path, int hunk)
    {
        var chunks = new List<UpdateChunk>();
        var index = start;
        var afterEndOfFile = false;
        while (index < end)
        {
            var line = lines[index];
            var updateLine = line.TrimEnd();
            if (afterEndOfFile)
            {
                if (updateLine.Length == 0)
                {
                    index++;
                    continue;
                }

                if (updateLine == "@@" || updateLine.StartsWith("@@ ", StringComparison.Ordinal))
                {
                    afterEndOfFile = false;
                }
                else if (IsBoundary(updateLine))
                {
                    break;
                }
                else
                {
                    throw InvalidHunk(index + 1, line, $"Expected update hunk to start with a @@ context marker, got: '{line}'");
                }
            }

            if (updateLine == "*** End of File")
            {
                var previous = chunks.Count > 0 ? chunks[^1] : null;
                if (previous is not null && previous.OldLines.Count == 0 && previous.NewLines.Count == 0)
                {
                    throw InvalidHunk(index + 1, updateLine, "Update hunk does not contain any lines");
                }

                if (previous is not null)
                {
                    previous.EndOfFile = true;
                    afterEndOfFile = true;
                }

                index++;
                continue;
            }

            if (IsBoundary(updateLine))
            {
                break;
            }

            if (updateLine == "@@" || updateLine.StartsWith("@@ ", StringComparison.Ordinal))
            {
                var previous = chunks.Count > 0 ? chunks[^1] : null;
                if (previous is not null && previous.OldLines.Count == 0 && previous.NewLines.Count == 0)
                {
                    throw InvalidHunk(
                        index + 1,
                        line,
                        $"Unexpected line found in update hunk: '{line}'. Every line should start with ' ' (context line), '+' (added line), or '-' (removed line)");
                }

                chunks.Add(new UpdateChunk { ChangeContext = updateLine == "@@" ? null : updateLine[3..] });
                index++;
                continue;
            }

            if (chunks.Count == 0)
            {
                chunks.Add(new UpdateChunk());
            }

            var chunk = chunks[^1];
            if (line.Length == 0)
            {
                chunk.OldLines.Add(string.Empty);
                chunk.NewLines.Add(string.Empty);
                index++;
                continue;
            }

            if (line[0] == ' ')
            {
                var text = line[1..];
                chunk.OldLines.Add(text);
                chunk.NewLines.Add(text);
                index++;
                continue;
            }

            if (line[0] == '-')
            {
                chunk.OldLines.Add(line[1..]);
                index++;
                continue;
            }

            if (line[0] == '+')
            {
                chunk.NewLines.Add(line[1..]);
                index++;
                continue;
            }

            var populated = chunk.OldLines.Count > 0 || chunk.NewLines.Count > 0;
            throw InvalidHunk(
                index + 1,
                line,
                populated
                    ? $"Expected update hunk to start with a @@ context marker, got: '{line}'"
                    : $"Unexpected line found in update hunk: '{line}'. Every line should start with ' ' (context line), '+' (added line), or '-' (removed line)");
        }

        if (chunks.Count == 0)
        {
            throw InvalidHunk(hunk + 1, lines[hunk].Trim(), $"Update file hunk for path '{path}' is empty");
        }

        var last = chunks[^1];
        if (last.OldLines.Count == 0 && last.NewLines.Count == 0)
        {
            var line = index < lines.Length ? lines[index].Trim() : string.Empty;
            var reason = line == "*** End Patch"
                ? "Update hunk does not contain any lines"
                : $"Unexpected line found in update hunk: '{line}'. Every line should start with ' ' (context line), '+' (added line), or '-' (removed line)";
            throw InvalidHunk(index + 1, line, reason);
        }

        return (chunks, index);
    }

    private static ToolArgumentException InvalidHunk(int lineNumber, string line, string? reason)
    {
        var message = reason
                      ?? $"'{line}' is not a valid hunk header. Valid hunk headers: '*** Add File: {{path}}', '*** Delete File: {{path}}', '*** Update File: {{path}}'";
        return new ToolArgumentException($"Invalid hunk at line {lineNumber}: {message}");
    }

    private static bool IsBoundary(string line) =>
        line == "*** End Patch"
        || line.StartsWith("*** Add File: ", StringComparison.Ordinal)
        || line.StartsWith("*** Delete File: ", StringComparison.Ordinal)
        || line.StartsWith("*** Update File: ", StringComparison.Ordinal);

    private static string Derive(string path, IReadOnlyList<UpdateChunk> chunks, string original)
    {
        SplitLines(original, out var lines, out var endings, out var defaultEnding);
        var replacements = new List<Replacement>(chunks.Count);
        var lineIndex = 0;
        foreach (var chunk in chunks)
        {
            if (chunk.ChangeContext is { } context)
            {
                var contextIndex = Seek(lines, [context], lineIndex, eof: false);
                if (contextIndex < 0)
                {
                    throw new ToolArgumentException($"Failed to find context '{context}' in {path}");
                }

                lineIndex = contextIndex + 1;
            }

            if (chunk.OldLines.Count == 0)
            {
                replacements.Add(new Replacement(lines.Count, 0, chunk.NewLines));
                continue;
            }

            var oldLines = new List<string>(chunk.OldLines);
            var newLines = new List<string>(chunk.NewLines);
            var found = Seek(lines, oldLines, lineIndex, chunk.EndOfFile);
            if (found < 0 && oldLines[^1].Length == 0)
            {
                oldLines.RemoveAt(oldLines.Count - 1);
                if (newLines.Count > 0 && newLines[^1].Length == 0)
                {
                    newLines.RemoveAt(newLines.Count - 1);
                }

                found = Seek(lines, oldLines, lineIndex, chunk.EndOfFile);
            }

            if (found < 0 && oldLines.All(static line => line.Length == 0))
            {
                var expected = chunk.OldLines.Count == 1
                    ? "an expected blank line"
                    : $"{chunk.OldLines.Count} consecutive blank lines";
                throw new ToolArgumentException($"Failed to find {expected} in {path}");
            }

            if (found < 0)
            {
                throw new ToolArgumentException($"Failed to find expected lines in {path}:\n{string.Join("\n", chunk.OldLines)}");
            }

            replacements.Add(new Replacement(found, oldLines.Count, newLines));
            lineIndex = found + oldLines.Count;
        }

        var ordered = replacements.OrderBy(static replacement => replacement.Start).ToArray();
        for (var index = ordered.Length - 1; index >= 0; index--)
        {
            var replacement = ordered[index];
            var start = Math.Min(replacement.Start, lines.Count);
            var remove = Math.Min(replacement.Remove, lines.Count - start);
            var removedEndings = new string[remove];
            for (var removed = 0; removed < remove; removed++)
            {
                removedEndings[removed] = endings[start + removed];
            }

            if (remove > 0)
            {
                lines.RemoveRange(start, remove);
                endings.RemoveRange(start, remove);
            }

            lines.InsertRange(start, replacement.Insert);
            var insertedEndings = new string[replacement.Insert.Count];
            for (var inserted = 0; inserted < insertedEndings.Length; inserted++)
            {
                insertedEndings[inserted] = inserted < removedEndings.Length ? removedEndings[inserted] : defaultEnding;
            }

            endings.InsertRange(start, insertedEndings);
        }

        var builder = new StringBuilder(original.Length + 16);
        for (var index = 0; index < lines.Count; index++)
        {
            var ending = endings[index].Length > 0 ? endings[index] : defaultEnding;
            builder.Append(lines[index]).Append(ending);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Splits <paramref name="original"/> into line content and each line's own ending, so an untouched line keeps its
    /// exact CRLF/LF/CR bytes while rewritten lines inherit the ending of the line they replace (a pure insertion uses
    /// the file's dominant ending). The last line without a terminator still gets one on derive, as OpenCode does.
    /// </summary>
    private static void SplitLines(string original, out List<string> lines, out List<string> endings, out string defaultEnding)
    {
        defaultEnding = LineEndings.Detect(original) switch
        {
            TextLineEnding.CrLf => "\r\n",
            TextLineEnding.Cr => "\r",
            _ => "\n",
        };
        lines = [];
        endings = [];
        var position = 0;
        while (position < original.Length)
        {
            var contentStart = position;
            var ending = string.Empty;
            while (position < original.Length)
            {
                var character = original[position];
                if (character == '\r')
                {
                    ending = position + 1 < original.Length && original[position + 1] == '\n' ? "\r\n" : "\r";
                    position += ending.Length;
                    break;
                }

                if (character == '\n')
                {
                    ending = "\n";
                    position++;
                    break;
                }

                position++;
            }

            lines.Add(original[contentStart..(position - ending.Length)]);
            endings.Add(ending);
        }
    }

    private static int Seek(List<string> lines, IReadOnlyList<string> pattern, int start, bool eof)
    {
        if (pattern.Count == 0)
        {
            return -1;
        }

        if (eof)
        {
            var offset = lines.Count - pattern.Count;
            if (offset < start)
            {
                return -1;
            }

            foreach (var compare in Comparers)
            {
                if (Matches(lines, pattern, offset, compare))
                {
                    return offset;
                }
            }

            return -1;
        }

        foreach (var compare in Comparers)
        {
            for (var offset = Math.Max(0, start); offset <= lines.Count - pattern.Count; offset++)
            {
                if (Matches(lines, pattern, offset, compare))
                {
                    return offset;
                }
            }
        }

        return -1;
    }

    private static bool Matches(List<string> lines, IReadOnlyList<string> pattern, int offset, Func<string, string, bool> compare)
    {
        for (var index = 0; index < pattern.Count; index++)
        {
            if (!compare(lines[offset + index], pattern[index]))
            {
                return false;
            }
        }

        return true;
    }

    private static string NormalizeForMatch(string value)
    {
        var normalized = value.Normalize(NormalizationForm.FormC);
        var builder = new StringBuilder(normalized.Length);
        foreach (var character in normalized)
        {
            builder.Append(character switch
            {
                '\u2018' or '\u2019' or '\u201A' or '\u201B' => '\'',
                '\u201C' or '\u201D' or '\u201E' or '\u201F' => '"',
                '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2015' or '\u2212' => '-',
                '\u00A0' or '\u2002' or '\u2003' or '\u2004' or '\u2005' or '\u2006' or '\u2007' or '\u2008' or '\u2009'
                    or '\u200A' or '\u202F' or '\u205F' or '\u3000' => ' ',
                _ => character,
            });
        }

        return builder.ToString();
    }

    private enum ChangeKind
    {
        Add,
        Delete,
        Update,
    }

    private sealed record ResolvedHunk(Hunk Hunk, string Target, string? Move);

    private sealed record Change(
        ChangeKind Kind,
        string Target,
        string? MoveTarget,
        string Content,
        TextFileEncoding Encoding,
        bool HasUtf8Bom);

    private sealed record ActiveFile(string Text, TextFileEncoding Encoding, bool HasUtf8Bom, bool Exists)
    {
        public static ActiveFile Deleted { get; } = new(string.Empty, TextFileEncoding.Utf8, HasUtf8Bom: false, Exists: false);
    }

    private sealed record Replacement(int Start, int Remove, IReadOnlyList<string> Insert);

    private abstract record Hunk(string Path);

    private sealed record AddHunk(string Path, string Content) : Hunk(Path);

    private sealed record DeleteHunk(string Path) : Hunk(Path);

    private sealed record UpdateHunk(string Path, string? MoveTo, List<UpdateChunk> Chunks) : Hunk(Path);

    private sealed class UpdateChunk
    {
        public List<string> OldLines { get; } = [];

        public List<string> NewLines { get; } = [];

        public string? ChangeContext { get; init; }

        public bool EndOfFile { get; set; }
    }
}
