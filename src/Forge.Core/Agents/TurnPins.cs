using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// Per-turn pinned context held in memory on one <see cref="AgentInstance"/>: concise working notes rendered into the
/// transient <c>&lt;forge-context&gt;</c> tail (after <see cref="AgentLoop.ContextCarrier"/>, so mutating them never breaks
/// the cached prefix), plus stored message sequence numbers of the current turn exempted from
/// <see cref="TurnResultElision"/> within a character budget. Cleared unconditionally when the turn ends, never persisted,
/// and never carried across turns as an implicit memory layer.
/// </summary>
internal sealed class TurnPins
{
    public const int MaxNotes = 8;

    public const int MaxNoteChars = 8_000;

    public const int MaxExemptSeqs = 8;

    public const int MaxExemptChars = 24_000;

    private readonly Lock gate = new();
    private readonly List<PinNote> notes = [];
    private readonly List<long> exemptSeqs = [];
    private int totalNoteChars;

    public bool HasNotes
    {
        get
        {
            lock (gate)
            {
                return notes.Count > 0;
            }
        }
    }

    public bool HasExemptSeqs
    {
        get
        {
            lock (gate)
            {
                return exemptSeqs.Count > 0;
            }
        }
    }

    public (bool Ok, string Message) SetNote(string key, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        var trimmedKey = key.Trim();
        var trimmedContent = content.Trim();
        lock (gate)
        {
            if (ValidateNoteLocked(trimmedKey, trimmedContent, out var existingIndex, out var nextTotal) is { } error)
            {
                return (false, error);
            }

            if (existingIndex >= 0)
            {
                notes[existingIndex] = new PinNote(trimmedKey, trimmedContent);
            }
            else
            {
                notes.Add(new PinNote(trimmedKey, trimmedContent));
            }

            totalNoteChars = nextTotal;
            return (
                true,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Pinned note '{trimmedKey}' ({trimmedContent.Length:N0} chars; {notes.Count}/{MaxNotes} notes, {totalNoteChars:N0}/{MaxNoteChars:N0} chars used)."));
        }
    }

    /// <summary>Validates and applies a note and/or an exempt seq atomically under one lock so a failing half never mutates state.</summary>
    public (bool Ok, string Message) PinAtomic(string? key, string? content, long? exemptSeq)
    {
        var hasNote = key is not null && content is not null;
        var trimmedKey = hasNote ? key!.Trim() : null;
        var trimmedContent = hasNote ? content!.Trim() : null;
        lock (gate)
        {
            var existingIndex = -1;
            var nextTotal = totalNoteChars;
            if (hasNote && ValidateNoteLocked(trimmedKey!, trimmedContent!, out existingIndex, out nextTotal) is { } noteError)
            {
                return (false, noteError);
            }

            if (exemptSeq is { } seq)
            {
                if (seq <= 0)
                {
                    return (false, "seq must be a positive stored message sequence number from this turn.");
                }

                if (!exemptSeqs.Contains(seq) && exemptSeqs.Count >= MaxExemptSeqs)
                {
                    return (false, $"Pin limit reached: at most {MaxExemptSeqs} message seqs per turn. Unpin an older seq first.");
                }
            }

            var outcomes = new List<string>(2);
            if (hasNote)
            {
                if (existingIndex >= 0)
                {
                    notes[existingIndex] = new PinNote(trimmedKey!, trimmedContent!);
                }
                else
                {
                    notes.Add(new PinNote(trimmedKey!, trimmedContent!));
                }

                totalNoteChars = nextTotal;
                outcomes.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Pinned note '{trimmedKey}' ({trimmedContent!.Length:N0} chars; {notes.Count}/{MaxNotes} notes, {totalNoteChars:N0}/{MaxNoteChars:N0} chars used)."));
            }

            if (exemptSeq is { } seqToAdd)
            {
                if (exemptSeqs.Contains(seqToAdd))
                {
                    outcomes.Add(string.Create(
                        CultureInfo.InvariantCulture,
                        $"Message seq {seqToAdd} is already pinned against in-turn elision ({exemptSeqs.Count}/{MaxExemptSeqs})."));
                }
                else
                {
                    exemptSeqs.Add(seqToAdd);
                    outcomes.Add(string.Create(
                        CultureInfo.InvariantCulture,
                        $"Pinned message seq {seqToAdd} against in-turn elision ({exemptSeqs.Count}/{MaxExemptSeqs}, up to {MaxExemptChars:N0} chars protected)."));
                }
            }

            return (true, string.Join('\n', outcomes));
        }
    }

    private string? ValidateNoteLocked(string trimmedKey, string trimmedContent, out int existingIndex, out int nextTotal)
    {
        existingIndex = FindNoteIndex(trimmedKey);
        var existingLength = existingIndex >= 0 ? notes[existingIndex].Content.Length : 0;
        if (existingIndex < 0 && notes.Count >= MaxNotes)
        {
            nextTotal = totalNoteChars;
            return $"Pin limit reached: at most {MaxNotes} notes per turn. Unpin or replace an existing key first.";
        }

        nextTotal = totalNoteChars - existingLength + trimmedContent.Length;
        if (nextTotal > MaxNoteChars)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"Pinned notes would be {nextTotal:N0} characters, over the {MaxNoteChars:N0}-character turn budget. Shorten the note or unpin an existing key first.");
        }

        return null;
    }

    public bool RemoveNote(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var trimmedKey = key.Trim();
        lock (gate)
        {
            var index = FindNoteIndex(trimmedKey);
            if (index < 0)
            {
                return false;
            }

            totalNoteChars -= notes[index].Content.Length;
            notes.RemoveAt(index);
            return true;
        }
    }

    public (bool Ok, string Message) AddExemptSeq(long seq)
    {
        if (seq <= 0)
        {
            return (false, "seq must be a positive stored message sequence number from this turn.");
        }

        lock (gate)
        {
            if (exemptSeqs.Contains(seq))
            {
                return (
                    true,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Message seq {seq} is already pinned against in-turn elision ({exemptSeqs.Count}/{MaxExemptSeqs})."));
            }

            if (exemptSeqs.Count >= MaxExemptSeqs)
            {
                return (false, $"Pin limit reached: at most {MaxExemptSeqs} message seqs per turn. Unpin an older seq first.");
            }

            exemptSeqs.Add(seq);
            return (
                true,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Pinned message seq {seq} against in-turn elision ({exemptSeqs.Count}/{MaxExemptSeqs}, up to {MaxExemptChars:N0} chars protected)."));
        }
    }

    public bool RemoveExemptSeq(long seq)
    {
        lock (gate)
        {
            return exemptSeqs.Remove(seq);
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            notes.Clear();
            exemptSeqs.Clear();
            totalNoteChars = 0;
        }
    }

    public IReadOnlySet<long>? SnapshotExemptSeqs()
    {
        lock (gate)
        {
            return exemptSeqs.Count == 0 ? null : new HashSet<long>(exemptSeqs);
        }
    }

    public string RenderDynamicBlock()
    {
        lock (gate)
        {
            if (notes.Count == 0)
            {
                return string.Empty;
            }

            var builder = new StringBuilder(totalNoteChars + (notes.Count * 24) + 32);
            builder.Append(HarnessMarkers.Fact("pinned for this turn"));
            for (var index = 0; index < notes.Count; index++)
            {
                var note = notes[index];
                builder.Append("\n- ").Append(note.Key).Append(':');
                if (note.Content.Contains('\n', StringComparison.Ordinal))
                {
                    builder.Append('\n').Append(note.Content);
                }
                else
                {
                    builder.Append(' ').Append(note.Content);
                }
            }

            return builder.ToString();
        }
    }

    public string FormatList()
    {
        lock (gate)
        {
            if (notes.Count == 0 && exemptSeqs.Count == 0)
            {
                return "No context pinned in this turn.";
            }

            var builder = new StringBuilder(256);
            if (notes.Count > 0)
            {
                builder.Append("Pinned notes (")
                    .Append(notes.Count.ToString(CultureInfo.InvariantCulture)).Append('/')
                    .Append(MaxNotes.ToString(CultureInfo.InvariantCulture)).Append(", ")
                    .Append(totalNoteChars.ToString("N0", CultureInfo.InvariantCulture)).Append('/')
                    .Append(MaxNoteChars.ToString("N0", CultureInfo.InvariantCulture)).Append(" chars):");
                foreach (var note in notes)
                {
                    builder.Append("\n- ").Append(note.Key)
                        .Append(" (").Append(note.Content.Length.ToString("N0", CultureInfo.InvariantCulture)).Append(" chars)");
                }
            }

            if (exemptSeqs.Count > 0)
            {
                if (builder.Length > 0)
                {
                    builder.Append('\n');
                }

                builder.Append("Pinned message seqs (")
                    .Append(exemptSeqs.Count.ToString(CultureInfo.InvariantCulture)).Append('/')
                    .Append(MaxExemptSeqs.ToString(CultureInfo.InvariantCulture)).Append("): ");
                for (var index = 0; index < exemptSeqs.Count; index++)
                {
                    if (index > 0)
                    {
                        builder.Append(", ");
                    }

                    builder.Append(exemptSeqs[index].ToString(CultureInfo.InvariantCulture));
                }
            }

            return builder.ToString();
        }
    }

    private int FindNoteIndex(string key)
    {
        for (var index = 0; index < notes.Count; index++)
        {
            if (string.Equals(notes[index].Key, key, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    private readonly record struct PinNote(string Key, string Content);
}

/// <summary>
/// Pins critical working context for the duration of the current turn: concise working notes carried in the transient
/// dynamic tail (always at the recency edge, zero prefix-cache impact), or in-turn tool results (by <c>callId</c> or
/// <c>seq</c>) exempted from <see cref="TurnResultElision"/>. Turn-scoped only: everything clears when the turn ends.
/// </summary>
public sealed class PinContextTool : ITool
{
    public const string Name = "pin_context";

    private const string SchemaJson =
        """{"type":"object","properties":{"operation":{"type":"string","enum":["pin","unpin","clear","list"],"description":"Operation: pin (default), unpin, clear (remove all pins of this turn), or list."},"key":{"type":"string","description":"Short label for a working note pinned in the live tail for this turn (or to unpin). Updating an existing key replaces it."},"content":{"type":"string","description":"Concise text to keep pinned in view for this turn (at most 8 notes, 8,000 characters total across all notes)."},"seq":{"type":"integer","description":"Stored message sequence number from this turn to exempt from in-turn elision/collapse (or to unpin)."},"callId":{"type":"string","description":"Tool call id from this turn whose tool result message should be exempted from in-turn elision/collapse (or unpinned)."}},"additionalProperties":false}""";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Pin critical working context for the current turn only (cleared when the turn ends, never persisted). " +
        "Use `key` + `content` to keep a concise fact, constraint or table pinned in view at the end of every request in this turn " +
        "(up to 8 notes, 8,000 chars total), or pass `callId` / `seq` from this turn to exempt a key tool result from in-turn " +
        "elision and collapse (up to 8 seqs, 24,000 chars protected; hard window overflow still wins if needed).",
        SchemaJson);

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        if (AgentScope.Current?.Instance is not { } instance)
        {
            return ValueTask.FromResult(new ToolResult("pin_context can only be used during an active agent turn.", IsError: true));
        }

        string action;
        string? key;
        string? content;
        long? seq;
        string? callId;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return ValueTask.FromResult(new ToolResult("pin_context arguments must be a JSON object.", IsError: true));
            }

            action = JsonArguments.OptionalText(root, "operation") ?? "pin";
            key = JsonArguments.OptionalText(root, "key");
            content = JsonArguments.OptionalText(root, "content");
            seq = null;
            if (root.TryGetProperty("seq", out var seqElement) && seqElement.ValueKind != JsonValueKind.Null)
            {
                if (seqElement.ValueKind != JsonValueKind.Number || !seqElement.TryGetInt64(out var parsedSeq))
                {
                    return ValueTask.FromResult(new ToolResult("pin_context 'seq' must be an integer.", IsError: true));
                }

                seq = parsedSeq;
            }

            callId = JsonArguments.OptionalText(root, "callId");
        }
        catch (Exception exception) when (exception is JsonException or OverflowException or FormatException or InvalidOperationException)
        {
            return ValueTask.FromResult(new ToolResult($"pin_context arguments are invalid: {exception.Message}", IsError: true));
        }

        return ValueTask.FromResult(action switch
        {
            "list" => new ToolResult(instance.TryTurnPins?.FormatList() ?? "No context pinned in this turn."),
            "clear" => Clear(instance),
            "unpin" => Unpin(instance, key, seq, callId),
            "pin" => Pin(instance, key, content, seq, callId),
            _ => new ToolResult($"Unknown pin_context action '{action}'. Expected pin, unpin, clear, or list.", IsError: true),
        });
    }

    private static ToolResult Clear(AgentInstance instance)
    {
        instance.ClearTurnPins();
        return new ToolResult("Cleared all pins for this turn.");
    }

    private static ToolResult Unpin(AgentInstance instance, string? key, long? seq, string? callId)
    {
        if (key is null && seq is null && callId is null)
        {
            return new ToolResult("pin_context unpin requires 'key', 'seq', or 'callId'.", IsError: true);
        }

        var pins = instance.TryTurnPins;
        if (pins is null)
        {
            return new ToolResult("Nothing is pinned in this turn.");
        }

        var resolvedSeq = seq;
        string? callIdOutcome = null;
        if (callId is not null)
        {
            var found = instance.FindToolResultSeq(callId);
            if (found is null)
            {
                callIdOutcome = $"No tool result with callId '{callId}' exists in this turn.";
            }
            else if (found.Value <= 0)
            {
                callIdOutcome = $"Tool result '{callId}' has no stored sequence number.";
            }
            else if (resolvedSeq is { } explicitSeq && explicitSeq != found.Value)
            {
                return new ToolResult(
                    string.Create(CultureInfo.InvariantCulture, $"Conflicting targets: callId '{callId}' has seq {found.Value}, not {explicitSeq}."),
                    IsError: true);
            }
            else
            {
                resolvedSeq = found.Value;
            }
        }

        var outcomes = new List<string>(2);
        if (key is not null)
        {
            outcomes.Add(pins.RemoveNote(key) ? $"Unpinned note '{key}'." : $"Note '{key}' was not pinned.");
        }

        if (callIdOutcome is not null)
        {
            outcomes.Add(callIdOutcome);
        }

        if (resolvedSeq is { } target)
        {
            outcomes.Add(pins.RemoveExemptSeq(target)
                ? string.Create(CultureInfo.InvariantCulture, $"Unpinned message seq {target}.")
                : string.Create(CultureInfo.InvariantCulture, $"Message seq {target} was not pinned."));
        }

        return new ToolResult(string.Join('\n', outcomes));
    }

    private static ToolResult Pin(AgentInstance instance, string? key, string? content, long? seq, string? callId)
    {
        var hasNote = key is not null || content is not null;
        if (hasNote && (key is null || content is null))
        {
            return new ToolResult("Pinning a note requires both non-empty 'key' and 'content'.", IsError: true);
        }

        if (!hasNote && seq is null && callId is null)
        {
            return new ToolResult("pin_context requires either 'key' + 'content', or 'seq' / 'callId'.", IsError: true);
        }

        long? targetSeq = seq;
        if (callId is not null)
        {
            var found = instance.FindToolResultSeq(callId);
            if (found is null)
            {
                return new ToolResult($"No tool result with callId '{callId}' exists in this turn.", IsError: true);
            }

            if (found.Value <= 0)
            {
                return new ToolResult(
                    $"Tool result '{callId}' has no stored sequence number and cannot be pinned by seq; pin a concise note with 'key' and 'content' instead.",
                    IsError: true);
            }

            if (targetSeq is { } explicitSeq && explicitSeq != found.Value)
            {
                return new ToolResult(
                    string.Create(CultureInfo.InvariantCulture, $"Conflicting targets: callId '{callId}' has seq {found.Value}, not {explicitSeq}."),
                    IsError: true);
            }

            targetSeq = found.Value;
        }

        if (targetSeq is { } messageSeq && (messageSeq <= 0 || !instance.ContainsInFlightSeq(messageSeq)))
        {
            return new ToolResult(
                string.Create(CultureInfo.InvariantCulture, $"Message seq {messageSeq} is not a stored message of the current turn."),
                IsError: true);
        }

        var (ok, message) = instance.GetOrCreateTurnPins().PinAtomic(
            hasNote ? key : null,
            hasNote ? content : null,
            targetSeq);
        return new ToolResult(message, IsError: !ok);
    }
}
