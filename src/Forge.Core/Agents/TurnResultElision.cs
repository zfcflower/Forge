using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>What <see cref="TurnResultElision.Collapse"/> moved out of a turn so far: its seq range, how many messages, and the highest seq whose overflow drop cleared protections.</summary>
internal readonly record struct CollapsedRange(long From, long To, int Messages, long DroppedProtectionThroughSeq = 0);

/// <summary>
/// What shrinks the turn in flight once folding has nothing left: folding only ever removes finished turns, and a turn has no
/// request cap, so a long one keeps growing until this moves its old parts out. Three steps, each in the instance's memory
/// only - the stored messages are untouched, so nothing is lost, no model is called and nothing is summarized, the same rule
/// the fold follows:
/// <list type="number">
/// <item><see cref="ApplyStale"/>: deterministically superseded old results and inputs move out first (a <c>read</c> whose
/// file was later edited or re-read, a failed <c>shell</c> whose command was later re-run), skipping pinned seqs.</item>
/// <item><see cref="Apply"/>: every remaining old big tool result (or one with an image) becomes a compact summary header
/// plus the call that reads it back, and every old big tool-call input (a long script, a whole file written) becomes a note
/// naming the same call, skipping pinned seqs within budget.</item>
/// <item><see cref="Collapse"/>: when that is not enough, the oldest unpinned part of the turn's exchange - its assistant and
/// tool messages - becomes one note naming the seq range that reads it back. The user's own messages (the task, a steer, an
/// interjection, a delivery) and pinned call+result pairs stay.</item>
/// </list>
/// <para>The newest batches stay verbatim - they are what the model is working from: <see cref="Ladder"/> says how many, four
/// first, then fewer only when the newest four alone are still over the line. Each step rewrites the request prefix from its
/// first change on, which is why it runs only past the line (or after the provider refused the request), and takes every
/// eligible part in one go rather than a little per request. All steps are idempotent on what they already moved.</para>
/// </summary>
internal static class TurnResultElision
{
    /// <summary>How many of the turn's newest tool messages (one per batch) stay verbatim while that is enough.</summary>
    public const int KeepNewestBatches = 4;

    /// <summary>
    /// The batches kept verbatim, step by step: each step is tried in full (<see cref="ApplyStale"/>, <see cref="Apply"/>,
    /// then <see cref="Collapse"/>) before the next keeps fewer. The newest batch always stays - it holds the results the next
    /// request answers.
    /// </summary>
    public static ReadOnlySpan<int> Ladder => [KeepNewestBatches, 2, 1];

    /// <summary>A result or an input with less text than this costs less than its own note is worth.</summary>
    public const int MinElidedChars = 4_000;

    /// <summary>Total characters of pinned messages exempted from in-turn elision and collapse.</summary>
    public const int MaxPinnedExemptChars = TurnPins.MaxExemptChars;

    private const int MaxHeadChars = 160;
    private const int ImageWeightChars = 6_400;
    private const int FileWeightChars = 4_000;

    /// <summary>
    /// First-pass elision: replaces only deterministically superseded old big results and inputs before <paramref name="keep"/>
    /// newest batches, skipping pinned seqs within budget. Returns null when nothing stale could be moved.
    /// </summary>
    public static List<AgentMessage>? ApplyStale(
        IReadOnlyList<AgentMessage> history,
        int firstInFlight,
        int keep,
        out int elidedCount,
        IReadOnlySet<long>? pinnedSeqs = null)
    {
        ArgumentNullException.ThrowIfNull(history);
        var start = Math.Max(0, firstInFlight);
        var kept = KeptFrom(history, firstInFlight, keep);
        if (kept <= start)
        {
            elidedCount = 0;
            return null;
        }

        var staleCallIds = FindStaleCallIds(history, start);
        if (staleCallIds is null || staleCallIds.Count == 0)
        {
            elidedCount = 0;
            return null;
        }

        return ApplyCore(history, start, kept, ResolvePinned(history, start, pinnedSeqs), staleCallIds, protectAskUser: true, out elidedCount);
    }

    /// <summary>
    /// The history with the old big tool results and tool-call inputs of the turn in flight (everything from
    /// <paramref name="firstInFlight"/> on, but its newest <paramref name="keep"/> batches) replaced by notes, or null when
    /// there was nothing to replace. Messages the store never numbered, <c>ask_user</c> exchanges when protected, and
    /// messages pinned within budget, keep their text.
    /// </summary>
    public static List<AgentMessage>? Apply(
        IReadOnlyList<AgentMessage> history,
        int firstInFlight,
        int keep,
        out int elidedCount,
        IReadOnlySet<long>? pinnedSeqs = null,
        bool protectAskUser = true)
    {
        ArgumentNullException.ThrowIfNull(history);
        var start = Math.Max(0, firstInFlight);
        var kept = KeptFrom(history, firstInFlight, keep);
        if (kept <= start)
        {
            elidedCount = 0;
            return null;
        }

        return ApplyCore(history, start, kept, ResolvePinned(history, start, pinnedSeqs), onlyCallIds: null, protectAskUser, out elidedCount);
    }

    /// <summary>
    /// The history with the unpinned assistant and tool messages of the turn in flight that come before its newest
    /// <paramref name="keep"/> batches moved out, or null when there is nothing new to move (too few batches, or a message
    /// there the store never numbered). The cut ends right before the call that opened the oldest kept batch, so every call
    /// still in the request keeps its result. Pinned call+result pairs, <c>ask_user</c> pairs, and text-only assistant
    /// messages stay intact when protected. A turn carries one note however often it collapses: <paramref name="previous"/> is
    /// what earlier collapses of it moved, and <paramref name="range"/> answers the whole of it, which the one note names.
    /// </summary>
    public static List<AgentMessage>? Collapse(
        IReadOnlyList<AgentMessage> history,
        int firstInFlight,
        int keep,
        CollapsedRange? previous,
        out CollapsedRange range,
        out int elidedCount,
        IReadOnlySet<long>? pinnedSeqs = null,
        bool protectAskUser = true)
    {
        ArgumentNullException.ThrowIfNull(history);
        range = previous ?? default;
        elidedCount = 0;
        var start = Math.Max(0, firstInFlight);
        var end = KeptFrom(history, firstInFlight, keep);
        var effectivePinned = ResolvePinned(history, start, pinnedSeqs);
        var from = previous?.From ?? long.MaxValue;
        var to = previous?.To ?? 0;
        var moved = 0;
        for (var index = start; index < end; index++)
        {
            var held = history[index];
            if (held.Message.Role == MessageRole.User || IsCollapseProtected(history, index, effectivePinned, protectAskUser))
            {
                continue;
            }

            if (held.Seq <= 0)
            {
                return null;
            }

            from = Math.Min(from, held.Seq);
            to = Math.Max(to, held.Seq);
            moved++;
        }

        if (moved == 0)
        {
            return null;
        }

        elidedCount = moved;
        var droppedThrough = !protectAskUser
            ? Math.Max(previous?.DroppedProtectionThroughSeq ?? 0, to)
            : (previous?.DroppedProtectionThroughSeq ?? 0);
        range = new CollapsedRange(
            from,
            to,
            (previous?.Messages ?? 0) + moved,
            droppedThrough);
        // The earlier note is the one unnumbered user message in the range (every message the store numbered carries a seq):
        // it gives way to the note that names the whole range.
        return Moved(
            history,
            (index, held) => index >= start && index < end
                && !IsCollapseProtected(history, index, effectivePinned, protectAskUser)
                && (held.Message.Role != MessageRole.User || (previous is not null && held.Seq <= 0)),
            range);
    }

    /// <summary>
    /// A reloaded history with what <see cref="Collapse"/> already moved out of the turn moved out again, under the same one
    /// note: the reload reads the store, which still holds every message, and without this the next request would carry the
    /// whole range back and collapse it a second time. Protected pairs stay intact above <see cref="CollapsedRange.DroppedProtectionThroughSeq"/>,
    /// and <paramref name="reconciled"/> returns the range actually moved out of <paramref name="history"/>.
    /// </summary>
    public static List<AgentMessage> Restore(
        List<AgentMessage> history,
        CollapsedRange range,
        out CollapsedRange? reconciled,
        IReadOnlySet<long>? pinnedSeqs = null)
    {
        ArgumentNullException.ThrowIfNull(history);
        var effectivePinned = ResolvePinned(history, 0, pinnedSeqs);
        bool Moves(int index, AgentMessage held)
        {
            if (held.Message.Role == MessageRole.User || held.Seq < range.From || held.Seq > range.To)
            {
                return false;
            }

            if (held.Seq <= range.DroppedProtectionThroughSeq)
            {
                return true;
            }

            return !IsCollapseProtected(history, index, effectivePinned, protectAskUser: true);
        }

        var minMovedSeq = long.MaxValue;
        var maxMovedSeq = 0L;
        var moved = 0;
        for (var index = 0; index < history.Count; index++)
        {
            var held = history[index];
            if (Moves(index, held))
            {
                minMovedSeq = Math.Min(minMovedSeq, held.Seq);
                maxMovedSeq = Math.Max(maxMovedSeq, held.Seq);
                moved++;
            }
        }

        if (moved == 0)
        {
            reconciled = null;
            return history;
        }

        var droppedThrough = range.DroppedProtectionThroughSeq >= minMovedSeq
            ? Math.Min(range.DroppedProtectionThroughSeq, maxMovedSeq)
            : 0;
        reconciled = new CollapsedRange(minMovedSeq, maxMovedSeq, moved, droppedThrough);
        return Moved(history, Moves, reconciled.Value);
    }

    /// <summary>
    /// True when the in-flight range contains an <c>ask_user</c> call or a text-only assistant reply whose protection can be
    /// dropped during a hard 413 overflow fallback.
    /// </summary>
    internal static bool HasProtectedExchange(IReadOnlyList<AgentMessage> history, int firstInFlight)
    {
        var start = Math.Max(0, firstInFlight);
        for (var index = start; index < history.Count; index++)
        {
            var message = history[index].Message;
            if (message.Role == MessageRole.Assistant && (ContainsAskUserCall(message) || !ContainsToolCall(message)))
            {
                return true;
            }
        }

        return false;
    }

    private static List<AgentMessage>? ApplyCore(
        IReadOnlyList<AgentMessage> history,
        int start,
        int kept,
        HashSet<long>? effectivePinned,
        HashSet<string>? onlyCallIds,
        bool protectAskUser,
        out int elidedCount)
    {
        List<AgentMessage>? result = null;
        elidedCount = 0;
        for (var index = start; index < kept; index++)
        {
            var held = history[index];
            if (held.Seq <= 0 || (effectivePinned is not null && effectivePinned.Contains(held.Seq)))
            {
                continue;
            }

            int count;
            AgentMessage? replaced = held.Message.Role switch
            {
                MessageRole.Tool => ElideResults(history, index, held, onlyCallIds, protectAskUser, out count),
                MessageRole.Assistant => ElideInputs(held, onlyCallIds, protectAskUser, out count),
                _ => Zero(out count),
            };
            if (replaced is null)
            {
                continue;
            }

            elidedCount += count;
            result ??= [.. history];
            result[index] = replaced.Value;
        }

        return result;
    }

    private static AgentMessage? Zero(out int count)
    {
        count = 0;
        return null;
    }

    /// <summary>
    /// Resolves which pinned seqs fit inside <see cref="MaxPinnedExemptChars"/>, walking newest-first so more recent pins
    /// take priority when the total pinned payload exceeds the cap.
    /// </summary>
    private static HashSet<long>? ResolvePinned(IReadOnlyList<AgentMessage> history, int start, IReadOnlySet<long>? pinnedSeqs)
    {
        if (pinnedSeqs is null || pinnedSeqs.Count == 0)
        {
            return null;
        }

        HashSet<long>? effective = null;
        var used = 0;
        for (var index = history.Count - 1; index >= start; index--)
        {
            var held = history[index];
            if (held.Seq <= 0 || held.Message.Role == MessageRole.User || !pinnedSeqs.Contains(held.Seq))
            {
                continue;
            }

            var chars = MessageChars(held.Message);
            if (used + chars > MaxPinnedExemptChars)
            {
                continue;
            }

            used += chars;
            (effective ??= []).Add(held.Seq);
        }

        return effective;
    }

    private static bool IsCollapseProtected(
        IReadOnlyList<AgentMessage> history,
        int index,
        HashSet<long>? effectivePinned,
        bool protectAskUser)
    {
        var held = history[index];
        if (protectAskUser && held.Message.Role == MessageRole.Assistant
            && (ContainsAskUserCall(held.Message) || !ContainsToolCall(held.Message)))
        {
            return true;
        }

        if (protectAskUser && held.Message.Role == MessageRole.Tool
            && index > 0
            && history[index - 1].Message.Role == MessageRole.Assistant
            && ContainsAskUserCall(history[index - 1].Message))
        {
            return true;
        }

        if (effectivePinned is null)
        {
            return false;
        }

        if (held.Seq > 0 && effectivePinned.Contains(held.Seq))
        {
            return true;
        }

        // Keep the paired assistant call whenever its tool result is pinned, and vice versa, so tool_use/tool_result pairing
        // always stays legal for every provider.
        if (held.Message.Role == MessageRole.Assistant
            && index + 1 < history.Count
            && history[index + 1].Message.Role == MessageRole.Tool
            && history[index + 1].Seq > 0
            && effectivePinned.Contains(history[index + 1].Seq))
        {
            return true;
        }

        if (held.Message.Role == MessageRole.Tool
            && index > 0
            && history[index - 1].Message.Role == MessageRole.Assistant
            && history[index - 1].Seq > 0
            && effectivePinned.Contains(history[index - 1].Seq))
        {
            return true;
        }

        return false;
    }

    private static bool ContainsAskUserCall(ChatMessage message)
    {
        foreach (var block in message.Content)
        {
            if (block is ToolCallBlock call && string.Equals(call.Name, AskUserTool.Name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsToolCall(ChatMessage message)
    {
        foreach (var block in message.Content)
        {
            if (block is ToolCallBlock)
            {
                return true;
            }
        }

        return false;
    }

    private static int MessageChars(ChatMessage message)
    {
        var total = 0;
        foreach (var block in message.Content)
        {
            total += block switch
            {
                TextBlock text => text.Text.Length,
                ToolCallBlock call => call.ArgumentsJson.Length,
                ToolResultBlock result => result.Text.Length + (result.HasImages ? ImageWeightChars : 0),
                ImageBlock => ImageWeightChars,
                FileBlock => FileWeightChars,
                _ => 0,
            };
        }

        return total;
    }

    /// <summary>
    /// Scans the in-flight turn backwards to find calls deterministically superseded by a later call in the same turn:
    /// a <c>read</c> whose file was later written/edited/deleted/moved or re-read, and a failed <c>shell</c> whose exact
    /// command was later re-run.
    /// </summary>
    private static HashSet<string>? FindStaleCallIds(IReadOnlyList<AgentMessage> history, int start)
    {
        HashSet<string>? stale = null;
        HashSet<string>? laterModifiedPaths = null;
        HashSet<string>? laterFullReadPaths = null;
        HashSet<string>? laterExactReads = null;
        HashSet<string>? laterShellCommands = null;

        for (var index = history.Count - 1; index >= start; index--)
        {
            var held = history[index];
            if (held.Message.Role != MessageRole.Assistant)
            {
                continue;
            }

            var toolMessage = index + 1 < history.Count && history[index + 1].Message.Role == MessageRole.Tool
                ? history[index + 1].Message
                : null;

            List<string>? batchModified = null;
            List<string>? batchFullReads = null;
            List<string>? batchExactReads = null;
            List<string>? batchShellCommands = null;

            foreach (var block in held.Message.Content)
            {
                if (block is not ToolCallBlock call)
                {
                    continue;
                }

                var result = FindResult(toolMessage, call.Id);
                var succeeded = result is { IsError: false };
                if (string.Equals(call.Name, "read", StringComparison.Ordinal))
                {
                    InspectReadCall(
                        call,
                        result,
                        succeeded,
                        laterModifiedPaths,
                        laterFullReadPaths,
                        laterExactReads,
                        ref stale,
                        ref batchFullReads,
                        ref batchExactReads);
                }
                else if (string.Equals(call.Name, "shell", StringComparison.Ordinal))
                {
                    if (BuildShellKey(call.ArgumentsJson) is { } shellKey)
                    {
                        if (laterShellCommands is not null
                            && laterShellCommands.Contains(shellKey)
                            && result is not null
                            && (result.IsError || IsFailedShellOutput(result.Text)))
                        {
                            (stale ??= new HashSet<string>(StringComparer.Ordinal)).Add(call.Id);
                        }

                        // Only a shell call that actually executed (not denied/refused/bad-workdir) supersedes an earlier failed run.
                        if (succeeded)
                        {
                            (batchShellCommands ??= []).Add(shellKey);
                        }
                    }
                }
                else if (succeeded)
                {
                    CollectModifiedPaths(call, ref batchModified);
                }
            }

            if (batchModified is not null)
            {
                laterModifiedPaths ??= new HashSet<string>(StringComparer.Ordinal);
                foreach (var path in batchModified)
                {
                    laterModifiedPaths.Add(path);
                }
            }

            if (batchFullReads is not null)
            {
                laterFullReadPaths ??= new HashSet<string>(StringComparer.Ordinal);
                foreach (var path in batchFullReads)
                {
                    laterFullReadPaths.Add(path);
                }
            }

            if (batchExactReads is not null)
            {
                laterExactReads ??= new HashSet<string>(StringComparer.Ordinal);
                foreach (var readKey in batchExactReads)
                {
                    laterExactReads.Add(readKey);
                }
            }

            if (batchShellCommands is not null)
            {
                laterShellCommands ??= new HashSet<string>(StringComparer.Ordinal);
                foreach (var command in batchShellCommands)
                {
                    laterShellCommands.Add(command);
                }
            }
        }

        return stale;
    }

    private static void InspectReadCall(
        ToolCallBlock call,
        ToolResultBlock? result,
        bool succeeded,
        HashSet<string>? laterModifiedPaths,
        HashSet<string>? laterFullReadPaths,
        HashSet<string>? laterExactReads,
        ref HashSet<string>? stale,
        ref List<string>? batchFullReads,
        ref List<string>? batchExactReads)
    {
        if (string.IsNullOrWhiteSpace(call.ArgumentsJson))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var hasRange = HasNonNullProperty(root, "offset") || HasNonNullProperty(root, "limit");
            var completeFullRead = succeeded && !hasRange && result is not null && !IsTruncatedReadOutput(result.Text);

            if (root.TryGetProperty("path", out var pathProp)
                && pathProp.ValueKind == JsonValueKind.String
                && NormalizePath(pathProp.GetString()) is { } path)
            {
                var readKey = hasRange ? BuildReadKey(path, root) : null;
                var superseded = (laterModifiedPaths is not null && laterModifiedPaths.Contains(path))
                    || (laterFullReadPaths is not null && laterFullReadPaths.Contains(path))
                    || (readKey is not null && laterExactReads is not null && laterExactReads.Contains(readKey));
                if (superseded)
                {
                    (stale ??= new HashSet<string>(StringComparer.Ordinal)).Add(call.Id);
                }

                if (completeFullRead)
                {
                    (batchFullReads ??= []).Add(path);
                }
                else if (succeeded && readKey is not null)
                {
                    (batchExactReads ??= []).Add(readKey);
                }

                return;
            }

        }
        catch (JsonException)
        {
            // Malformed tool arguments cannot be matched to a path; leave the result un-elided by the stale pass.
        }
    }

    private static bool IsTruncatedReadOutput(string text) =>
        // The one pointer the current `read` prints after a cut answer (<see cref="Forge.Abstractions.Continuation.Next"/>); an
        // explicit offset/limit range is the `hasRange` signal, and a file shorter than the budget carries neither. A spill
        // receipt's `next: read_artifact {` does not match: only `read`'s tool name is followed by a space.
        text.Contains("next: read {", StringComparison.Ordinal);

    private static string BuildReadKey(string normalizedPath, JsonElement root)
    {
        var offset = root.TryGetProperty("offset", out var o) ? o.GetRawText() : string.Empty;
        var limit = root.TryGetProperty("limit", out var l) ? l.GetRawText() : string.Empty;
        return string.Concat(normalizedPath, "", offset, "", limit);
    }

    private static string? BuildShellKey(string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("command", out var cmdProp)
                || cmdProp.ValueKind != JsonValueKind.String
                || cmdProp.GetString()?.Trim() is not { Length: > 0 } command)
            {
                return null;
            }

            var workdir = root.TryGetProperty("workdir", out var dirProp) && dirProp.ValueKind == JsonValueKind.String
                ? NormalizePath(dirProp.GetString()) ?? string.Empty
                : string.Empty;
            return string.Concat(workdir, "\u001f", command);
        }
        catch (JsonException)
        {
            // Malformed arguments carry no usable command for supersession tracking.
            return null;
        }
    }

    private static bool HasNonNullProperty(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value)
        && value.ValueKind != JsonValueKind.Null
        && (value.ValueKind != JsonValueKind.String || !string.IsNullOrWhiteSpace(value.GetString()));

    private static void CollectModifiedPaths(ToolCallBlock call, ref List<string>? into)
    {
        switch (call.Name)
        {
            case "edit":
            case "write":
                AddPathProperty(call.ArgumentsJson, "path", ref into);
                break;
            case "delete":
                AddPathProperty(call.ArgumentsJson, "path", ref into);
                AddPathProperty(call.ArgumentsJson, "paths", ref into);
                break;
            case "copy":
                AddPathProperty(call.ArgumentsJson, "to", ref into);
                break;
            case "move":
                AddPathProperty(call.ArgumentsJson, "from", ref into);
                AddPathProperty(call.ArgumentsJson, "to", ref into);
                break;
        }
    }

    private static void AddPathProperty(string argumentsJson, string propertyName, ref List<string>? into)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(propertyName, out var value))
            {
                return;
            }

            if (value.ValueKind == JsonValueKind.String && NormalizePath(value.GetString()) is { } single)
            {
                (into ??= []).Add(single);
            }
            else if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && NormalizePath(item.GetString()) is { } path)
                    {
                        (into ??= []).Add(path);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Malformed arguments carry no usable path for supersession tracking.
        }
    }

    private static string? ExtractStringProperty(string argumentsJson, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty(propertyName, out var value)
                && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            // Malformed arguments carry no parseable string property.
            return null;
        }
    }

    private static string? NormalizePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var slashed = raw.Trim().Replace('\\', '/');
        return slashed.StartsWith("./", StringComparison.Ordinal) ? slashed[2..] : slashed;
    }

    private static ToolResultBlock? FindResult(ChatMessage? toolMessage, string callId)
    {
        if (toolMessage is null)
        {
            return null;
        }

        foreach (var block in toolMessage.Content)
        {
            if (block is ToolResultBlock result && string.Equals(result.CallId, callId, StringComparison.Ordinal))
            {
                return result;
            }
        }

        return null;
    }

    private static ToolCallBlock? FindCall(IReadOnlyList<AgentMessage> history, int toolMessageIndex, string callId)
    {
        if (toolMessageIndex <= 0 || history[toolMessageIndex - 1].Message.Role != MessageRole.Assistant)
        {
            return null;
        }

        foreach (var block in history[toolMessageIndex - 1].Message.Content)
        {
            if (block is ToolCallBlock call && string.Equals(call.Id, callId, StringComparison.Ordinal))
            {
                return call;
            }
        }

        return null;
    }

    internal static bool IsFailedShellOutput(string text)
    {
        // The exit line is now a fact marker; its content, not the marker, holds the code.
        if (FactContent(FindExitLine(text)) is not { } content)
        {
            return false;
        }

        var rest = content.AsSpan("exit: ".Length);
        if (rest.Length == 0)
        {
            return false;
        }

        // "exit: 0" or "exit: 0 · duration: …" means exit code 0; anything else (non-zero or "timed out") failed.
        return !(rest[0] == '0' && (rest.Length == 1 || rest[1] is ' ' or '\u00B7'));
    }

    /// <summary>The history without the messages <paramref name="moves"/> picks, and the one note standing where the first was.</summary>
    private static List<AgentMessage> Moved(
        IReadOnlyList<AgentMessage> history, Func<int, AgentMessage, bool> moves, CollapsedRange range)
    {
        var result = new List<AgentMessage>(history.Count);
        var noted = false;
        for (var index = 0; index < history.Count; index++)
        {
            var held = history[index];
            if (!moves(index, held))
            {
                result.Add(held);
                continue;
            }

            if (!noted)
            {
                result.Add(new AgentMessage(ChatMessage.User(CollapseNote(range.Messages, range.From, range.To)), 0));
                noted = true;
            }
        }

        return result;
    }

    /// <summary>
    /// Where the part that stays verbatim begins: the call that opened the oldest of the turn's newest <paramref name="keep"/>
    /// batches. A turn with fewer batches keeps them all, and one with none keeps everything.
    /// </summary>
    private static int KeptFrom(IReadOnlyList<AgentMessage> history, int firstInFlight, int keep)
    {
        var start = Math.Max(0, firstInFlight);
        var batches = 0;
        var from = start;
        for (var index = history.Count - 1; index >= start && batches < keep; index--)
        {
            if (history[index].Message.Role == MessageRole.Tool)
            {
                batches++;
                from = index > start && history[index - 1].Message.Role == MessageRole.Assistant ? index - 1 : index;
            }
        }

        return batches < keep ? start : from;
    }

    private static AgentMessage? ElideResults(
        IReadOnlyList<AgentMessage> history,
        int index,
        AgentMessage held,
        HashSet<string>? onlyCallIds,
        bool protectAskUser,
        out int elidedCount)
    {
        List<ContentBlock>? content = null;
        elidedCount = 0;
        for (var blockIndex = 0; blockIndex < held.Message.Content.Count; blockIndex++)
        {
            if (held.Message.Content[blockIndex] is not ToolResultBlock result)
            {
                continue;
            }

            if (onlyCallIds is not null && !onlyCallIds.Contains(result.CallId))
            {
                continue;
            }

            var text = result.Text;
            if (text.Length < MinElidedChars && !result.HasImages)
            {
                continue;
            }

            var call = FindCall(history, index, result.CallId);
            if (protectAskUser && call is not null && string.Equals(call.Name, AskUserTool.Name, StringComparison.Ordinal))
            {
                continue;
            }

            content ??= [.. held.Message.Content];
            content[blockIndex] = new ToolResultBlock(result.CallId, ResultNote(text, held.Seq, call), result.IsError);
            elidedCount++;
        }

        return content is null ? null : held with { Message = held.Message with { Content = content } };
    }

    /// <summary>A call keeps its id and name - its result still answers it - and its long input becomes a JSON note.</summary>
    private static AgentMessage? ElideInputs(AgentMessage held, HashSet<string>? onlyCallIds, bool protectAskUser, out int elidedCount)
    {
        List<ContentBlock>? content = null;
        elidedCount = 0;
        for (var index = 0; index < held.Message.Content.Count; index++)
        {
            if (held.Message.Content[index] is not ToolCallBlock call || call.ArgumentsJson.Length < MinElidedChars)
            {
                continue;
            }

            if (protectAskUser && string.Equals(call.Name, AskUserTool.Name, StringComparison.Ordinal))
            {
                continue;
            }

            if (onlyCallIds is not null && !onlyCallIds.Contains(call.Id))
            {
                continue;
            }

            content ??= [.. held.Message.Content];
            content[index] = call with
            {
                ArgumentsJson = string.Concat(
                    "{\"moved_out_of_context\":\"",
                    call.ArgumentsJson.Length.ToString("N0", CultureInfo.InvariantCulture),
                    " characters of input · ",
                    ReadBack(held.Seq, held.Seq).Replace("\"", "\\\"", StringComparison.Ordinal),
                    "\"}"),
                // The provider's signature certifies the call as it was sent; these arguments are not that call any more,
                // so the receipt goes with them and the replay falls back to the endpoint's placeholder.
                Signature = null,
            };
            elidedCount++;
        }

        return content is null ? null : held with { Message = held.Message with { Content = content } };
    }

    /// <summary>A compact summary header of the original and the exact call that returns the whole of it.</summary>
    private static string ResultNote(string text, long seq, ToolCallBlock? call)
    {
        var head = SummaryHead(text, call);
        return new StringBuilder(head.Length + 176)
            .Append(head.Length == 0 ? "(no text)" : head)
            .Append('\n')
            .Append(HarnessMarkers.FactJoin(
                "result moved out of context",
                text.Length.ToString("N0", CultureInfo.InvariantCulture) + " characters",
                ReadBack(seq, seq)))
            .ToString();
    }

    private static string SummaryHead(string text, ToolCallBlock? call)
    {
        if (call is { Name: "shell" } || text.StartsWith("$ ", StringComparison.Ordinal))
        {
            return ShellSummaryHead(text);
        }

        if (call is { Name: "grep" })
        {
            return GrepSummaryHead(text, call.ArgumentsJson);
        }

        // A read's first line is file content now, not a `path: N lines` header; the call is the only place the file's name
        // lives, and the note's job is to say what was moved out, not to quote it.
        if (call is { Name: "read" })
        {
            return ReadSummaryHead(call.ArgumentsJson);
        }

        return FirstLine(text);
    }

    private static string ReadSummaryHead(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("path", out var path)
                && path.ValueKind == JsonValueKind.String
                && path.GetString() is { Length: > 0 } name)
            {
                return name;
            }
        }
        catch (JsonException)
        {
            // Malformed arguments name nothing; the note still has the character count and the read-back pointer.
        }

        return "read";
    }

    private static string ShellSummaryHead(string text)
    {
        var first = FirstLine(text);
        var exitLine = FindExitLine(text);
        var tailLine = FindShellTailLine(text, first, exitLine);

        var builder = new StringBuilder(first.Length + 192);
        builder.Append(first);
        if (exitLine.Length > 0 && !string.Equals(exitLine, first, StringComparison.Ordinal))
        {
            builder.Append('\n').Append(exitLine);
        }

        if (tailLine.Length > 0)
        {
            builder.Append('\n').Append(tailLine);
        }

        return builder.ToString();
    }

    private static string GrepSummaryHead(string text, string argumentsJson)
    {
        var first = FirstLine(text);
        var pattern = ExtractStringProperty(argumentsJson, "pattern");
        var lines = SpillNote.LineCount(text);
        var summary = new StringBuilder(128);
        summary.Append("grep");
        if (!string.IsNullOrWhiteSpace(pattern))
        {
            summary.Append(" \"").Append(Clamp(pattern.Trim().AsSpan(), 80)).Append('"');
        }

        summary.Append(HarnessMarkers.FactSeparator).Append(lines.ToString("N0", CultureInfo.InvariantCulture)).Append(" lines");
        var tail = LastNonEmptyLine(text);
        // The answer's own cut note is now a fact marker, so it is recognized as one rather than by an old literal prefix.
        if (FactContent(tail) is { } truncated && truncated.StartsWith("truncated", StringComparison.Ordinal))
        {
            summary.Append(HarnessMarkers.FactSeparator).Append(Clamp(truncated.AsSpan(), MaxHeadChars));
        }

        return first.Length == 0 ? summary.ToString() : string.Concat(first, "\n", summary.ToString());
    }

    private static string FindExitLine(string text)
    {
        var span = text.AsSpan();
        var pos = 0;
        for (var lineIndex = 0; lineIndex < 64 && pos < span.Length; lineIndex++)
        {
            var nl = span[pos..].IndexOf('\n');
            var line = nl < 0 ? span[pos..] : span[pos..(pos + nl)];
            pos = nl < 0 ? span.Length : pos + nl + 1;
            if (FactContent(line.Trim()) is not { } fact)
            {
                continue;
            }

            if (fact.StartsWith("stdout", StringComparison.Ordinal)
                || fact.StartsWith("stderr", StringComparison.Ordinal))
            {
                break;
            }

            if (fact.StartsWith("exit: ", StringComparison.Ordinal))
            {
                // The whole marker line, not just its content: a kept summary says the exit code is metadata, the same way
                // the original result did - a bare `exit: 1 · duration: …` reads like the command's own output.
                return Clamp(line.Trim(), MaxHeadChars);
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// What a one-line fact marker holds, or null when the line is not one: the one place that knows the marker's own shape,
    /// so every reader here that has to tell harness metadata from a command's output asks the same question.
    /// </summary>
    private static string? FactContent(ReadOnlySpan<char> line)
    {
        var start = HarnessMarkers.FactStart.Length;
        var end = HarnessMarkers.FactEnd.Length;
        if (line.Length < start + end
            || !line.StartsWith(HarnessMarkers.FactStart, StringComparison.Ordinal)
            || !line.EndsWith(HarnessMarkers.FactEnd, StringComparison.Ordinal))
        {
            return null;
        }

        return line[start..^end].ToString();
    }

    private static string FindShellTailLine(string text, string first, string exitLine)
    {
        var span = text.AsSpan();
        // Exclude trailing harness footers (spill receipt and changed-file list) so the diagnostic line comes from the
        // command's own output rather than harness metadata. Every footer is a fact marker, so the marker itself is the
        // boundary - but the spill receipt is located by its own whole opening (`[--- truncated · kept `), not by the bare
        // word `truncated`: a nested answer inside the command's output carries cut notes of its own, and one of those
        // would otherwise win the last-match search and hand back the wrong tail.
        var spillAt = span.LastIndexOf(SpillNote.Prefix.AsSpan(), StringComparison.Ordinal);
        if (spillAt >= 0)
        {
            var lineStart = span[..spillAt].LastIndexOf('\n');
            span = span[..(lineStart < 0 ? spillAt : lineStart)];
        }

        var changedAt = span.LastIndexOf((HarnessMarkers.FactStart + "changed ").AsSpan(), StringComparison.Ordinal);
        var callsAt = span.LastIndexOf((HarnessMarkers.FactStart + "calls ").AsSpan(), StringComparison.Ordinal);
        // Both harness footers sit at the tail, in whichever order the layers added them; the first of the two is where the
        // command's own output ends.
        var footerAt = changedAt < 0 ? callsAt : callsAt < 0 ? changedAt : Math.Min(changedAt, callsAt);
        if (footerAt >= 0)
        {
            var lineStart = span[..footerAt].LastIndexOf('\n');
            span = span[..(lineStart < 0 ? footerAt : lineStart)];
        }

        var end = span.Length;
        while (end > 0)
        {
            var nl = span[..end].LastIndexOf('\n');
            var raw = nl < 0 ? span[..end] : span[(nl + 1)..end];
            end = nl < 0 ? 0 : nl;
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            // Every framework line of a shell result is a fact marker, so one test covers the stream headers, the mode, the
            // queue note, the cap and the cut marker alike: none of them is the command's own diagnostic line.
            if (FactContent(line) is not null)
            {
                continue;
            }

            var candidate = Clamp(line, MaxHeadChars);
            if (string.Equals(candidate, first, StringComparison.Ordinal)
                || string.Equals(candidate, exitLine, StringComparison.Ordinal))
            {
                continue;
            }

            return candidate;
        }

        return string.Empty;
    }

    private static string LastNonEmptyLine(string text)
    {
        var span = text.AsSpan();
        var end = span.Length;
        while (end > 0)
        {
            var nl = span[..end].LastIndexOf('\n');
            var raw = nl < 0 ? span[..end] : span[(nl + 1)..end];
            end = nl < 0 ? 0 : nl;
            var line = raw.Trim();
            if (line.Length > 0)
            {
                return line.ToString();
            }
        }

        return string.Empty;
    }

    private static string CollapseNote(int messages, long from, long to) =>
        HarnessMarkers.FactJoin(
            "earlier part of this turn moved out of context",
            messages.ToString(CultureInfo.InvariantCulture) + " tool-call and result messages",
            ReadBack(from, to));

    private static string ReadBack(long from, long to) => ReadSessionTool.MessagesCall(from, to);

    private static string FirstLine(string text)
    {
        var span = text.AsSpan().TrimStart();
        var end = span.IndexOf('\n');
        if (end >= 0)
        {
            span = span[..end];
        }

        return Clamp(span.TrimEnd(), MaxHeadChars);
    }

    private static string Clamp(ReadOnlySpan<char> span, int maxChars)
    {
        if (span.Length <= maxChars)
        {
            return span.ToString();
        }

        // No trailing ellipsis: the note this excerpt feeds already says how many characters the original had, and an
        // ellipsis outside a marker is the one shape a reader cannot tell from the payload's own punctuation.
        var cut = maxChars;
        if (char.IsHighSurrogate(span[cut - 1]))
        {
            cut--;
        }

        return span[..cut].ToString();
    }
}
