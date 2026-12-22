using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Forge.Core.Prompts.Templates;

/// <summary>One editable placeholder in a parsed prompt template, as a range in <see cref="ParsedPromptTemplate.Text"/>.</summary>
public sealed record TemplateSlot(int Start, int End, int Group, bool Filled, bool Edited = false);

/// <summary>A template body with its placeholders replaced by visible markers or defaults.</summary>
public sealed record ParsedPromptTemplate(string Text, IReadOnlyList<TemplateSlot> Slots);

/// <summary>The interactive placeholder session of the composer: the current slots and the one selected.</summary>
public sealed record TemplateSlotSession(IReadOnlyList<TemplateSlot> Slots, int ActiveIndex);

/// <summary>The text, session and selected range after a template insertion or slot step.</summary>
public sealed record TemplateSlotTransition(string Value, TemplateSlotSession? Session, int SelectionStart, int SelectionEnd);

/// <summary>A text whose slots were re-tracked after an edit.</summary>
public sealed record TemplateText(string Value, IReadOnlyList<TemplateSlot> Slots);

/// <summary>The visual role of one template segment in the highlight backdrop.</summary>
public enum TemplateSlotVisualState
{
    Plain,
    Unfilled,
    Filled,
    Active,
}

/// <summary>One contiguous run of the draft text and its slot highlight state.</summary>
public sealed record TemplateSlotSegment(string Text, TemplateSlotVisualState State);

internal static partial class TemplatePlaceholderPattern
{
    /// <summary>The PI template placeholder grammar: <c>${N:-default}</c>, <c>${@:N[:L]}</c>, <c>$ARGUMENTS</c>, <c>$@</c> and <c>$N</c>.</summary>
    [GeneratedRegex(@"\$\{([0-9]+):-([^}]*)\}|\$\{@:([0-9]+)(?::([0-9]+))?\}|\$(ARGUMENTS|@|[0-9]+)", RegexOptions.CultureInvariant)]
    internal static partial Regex Regex();

    [GeneratedRegex(@"[ \t]{2,}", RegexOptions.CultureInvariant)]
    internal static partial Regex HorizontalWhitespaceRun();
}

/// <summary>
/// Pure template-slot behavior shared by template selection, placeholder editing and send finalization. Ported from
/// ThinkRail's <c>prompt/slotSession</c>: repeated placeholders share a group and mirror on leaving an edited slot, and
/// untouched markers are stripped before the message is sent.
/// </summary>
public static class TemplateSlots
{
    private const string ArgumentsMarker = "arguments";

    public static ParsedPromptTemplate Parse(string body, string? argumentHint = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        var text = new StringBuilder(body.Length + 32);
        var slots = new List<TemplateSlot>();
        var groups = new Dictionary<string, int>(StringComparer.Ordinal);
        var cursor = 0;
        foreach (Match match in TemplatePlaceholderPattern.Regex().Matches(body))
        {
            text.Append(body, cursor, match.Index - cursor);
            cursor = match.Index + match.Length;

            if (match.Groups[1].Success)
            {
                var defaultValue = match.Groups[2].Value;
                var start = text.Length;
                text.Append(defaultValue);
                slots.Add(new TemplateSlot(
                    start,
                    start + defaultValue.Length,
                    GroupFor("pos:" + match.Groups[1].Value, groups),
                    Filled: true));
            }
            else if (match.Groups[3].Success)
            {
                var start = text.Length;
                text.Append(ArgumentsMarker);
                var rangeN = match.Groups[3].Value;
                var rangeL = match.Groups[4].Success ? match.Groups[4].Value : null;
                slots.Add(new TemplateSlot(
                    start,
                    start + ArgumentsMarker.Length,
                    GroupFor(RangeKey(rangeN, rangeL), groups),
                    Filled: false));
            }
            else if (match.Groups[5].Success)
            {
                var simple = match.Groups[5].Value;
                var marker = simple is "ARGUMENTS" or "@"
                    ? ArgumentsMarker
                    : HintMarkerWord(argumentHint, simple);
                var start = text.Length;
                text.Append(marker);
                var key = simple is "ARGUMENTS" or "@" ? "args" : "pos:" + simple;
                slots.Add(new TemplateSlot(start, start + marker.Length, GroupFor(key, groups), Filled: false));
            }
        }

        text.Append(body, cursor, body.Length - cursor);
        return new ParsedPromptTemplate(text.ToString(), slots);
    }

    public static string StripUntouched(string text, IReadOnlyList<TemplateSlot> slots)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(slots);
        var cuts = slots.Where(static slot => !slot.Filled).OrderBy(static slot => slot.Start).ToArray();
        var builder = new StringBuilder(text.Length);
        var cursor = 0;
        foreach (var cut in cuts)
        {
            if (cut.Start < cursor)
            {
                continue;
            }

            builder.Append(text, cursor, cut.Start - cursor);
            cursor = Math.Max(cursor, cut.End);
        }

        builder.Append(text, cursor, text.Length - cursor);
        return CollapseHorizontalWhitespace(builder.ToString());
    }

    public static IReadOnlyList<TemplateSlot> Shift(IReadOnlyList<TemplateSlot> slots, int editStart, int removedLen, int insertedLen)
    {
        ArgumentNullException.ThrowIfNull(slots);
        var editEnd = editStart + removedLen;
        var result = new TemplateSlot[slots.Count];
        for (var index = 0; index < slots.Count; index++)
        {
            var slot = slots[index];
            if (slot.Start == slot.End)
            {
                var position = removedLen == 0 && insertedLen > 0 && slot.Start == editStart
                    ? editStart + insertedLen
                    : MapPoint(slot.Start, editStart, editEnd, insertedLen);
                result[index] = slot with { Start = position, End = position };
                continue;
            }

            result[index] = slot with
            {
                Start = MapOffset(slot.Start, editStart, editEnd, insertedLen, isSlotStart: true),
                End = MapOffset(slot.End, editStart, editEnd, insertedLen, isSlotStart: false),
            };
        }

        return result;
    }

    public static TemplateText MirrorSlotGroup(string value, IReadOnlyList<TemplateSlot> slots, int sourceIndex)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(slots);
        if (sourceIndex < 0 || sourceIndex >= slots.Count)
        {
            return new TemplateText(value, slots);
        }

        var source = slots[sourceIndex];
        var replacement = value[source.Start..source.End];
        var nextValue = value;
        var nextSlots = slots;
        var changed = false;
        for (var index = 0; index < nextSlots.Count; index++)
        {
            if (index == sourceIndex)
            {
                continue;
            }

            var sibling = nextSlots[index];
            if (sibling.Group != source.Group)
            {
                continue;
            }

            if (string.Equals(nextValue[sibling.Start..sibling.End], replacement, StringComparison.Ordinal))
            {
                if (!sibling.Filled)
                {
                    var filledSiblings = new TemplateSlot[nextSlots.Count];
                    for (var slotIndex = 0; slotIndex < nextSlots.Count; slotIndex++)
                    {
                        filledSiblings[slotIndex] = slotIndex == index
                            ? nextSlots[slotIndex] with { Filled = true }
                            : nextSlots[slotIndex];
                    }

                    nextSlots = filledSiblings;
                    changed = true;
                }

                continue;
            }

            nextValue = string.Concat(nextValue.AsSpan(0, sibling.Start), replacement, nextValue.AsSpan(sibling.End));
            var shifted = Shift(nextSlots, sibling.Start, sibling.End - sibling.Start, replacement.Length);
            var filled = new TemplateSlot[shifted.Count];
            for (var slotIndex = 0; slotIndex < shifted.Count; slotIndex++)
            {
                filled[slotIndex] = slotIndex == index
                    ? shifted[slotIndex] with
                    {
                        Start = sibling.Start,
                        End = sibling.Start + replacement.Length,
                        Filled = true,
                    }
                    : shifted[slotIndex];
            }

            nextSlots = filled;
            changed = true;
        }

        return changed ? new TemplateText(nextValue, nextSlots) : new TemplateText(value, slots);
    }

    public static TemplateText MirrorAllGroups(string value, IReadOnlyList<TemplateSlot> slots)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(slots);
        var nextValue = value;
        var nextSlots = slots;
        for (var index = 0; index < nextSlots.Count; index++)
        {
            if (!nextSlots[index].Edited)
            {
                continue;
            }

            var mirrored = MirrorSlotGroup(nextValue, nextSlots, index);
            nextValue = mirrored.Value;
            nextSlots = mirrored.Slots;
        }

        return new TemplateText(nextValue, nextSlots);
    }

    public static TemplateSlotTransition Begin(ParsedPromptTemplate parsed)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        if (parsed.Slots.Count == 0)
        {
            return new TemplateSlotTransition(parsed.Text, null, parsed.Text.Length, parsed.Text.Length);
        }

        var first = parsed.Slots[0];
        return new TemplateSlotTransition(parsed.Text, new TemplateSlotSession(parsed.Slots, 0), first.Start, first.End);
    }

    public static TemplateSlotSession? ApplyEdit(
        string oldValue,
        string newValue,
        int newCaret,
        TemplateSlotSession session)
    {
        ArgumentNullException.ThrowIfNull(oldValue);
        ArgumentNullException.ThrowIfNull(newValue);
        ArgumentNullException.ThrowIfNull(session);
        var (editStart, removedLen, insertedLen) = DiffValues(oldValue, newValue, newCaret);
        if (oldValue.Length > 0 && editStart == 0 && removedLen == oldValue.Length)
        {
            return null;
        }

        var editEnd = editStart + removedLen;
        var active = session.ActiveIndex >= 0 && session.ActiveIndex < session.Slots.Count
            ? session.Slots[session.ActiveIndex]
            : null;
        var activeEmpty = active is not null && active.Start == active.End;
        var growing = removedLen == 0 && insertedLen > 0 && active is not null && active.End == editStart;
        var shifted = Shift(session.Slots, editStart, removedLen, insertedLen);
        var slots = new TemplateSlot[shifted.Count];
        for (var index = 0; index < shifted.Count; index++)
        {
            var slot = shifted[index];
            if (growing && index == session.ActiveIndex)
            {
                slot = activeEmpty
                    ? slot with { Start = editStart, End = editStart + insertedLen, Filled = true, Edited = true }
                    : slot with { End = slot.End + insertedLen, Filled = true, Edited = true };
            }

            var original = session.Slots[index];
            if (original is not null && original.End > editStart && original.Start < editEnd)
            {
                slot = slot with { Filled = true, Edited = true };
            }

            slots[index] = slot;
        }

        return session with { Slots = slots };
    }

    public static TemplateSlotTransition Step(string value, TemplateSlotSession session, int direction)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(session);
        if (session.Slots.Count == 0)
        {
            return new TemplateSlotTransition(value, session, value.Length, value.Length);
        }

        var current = session.ActiveIndex >= 0 && session.ActiveIndex < session.Slots.Count
            ? session.Slots[session.ActiveIndex]
            : null;
        var mirrored = current is { Edited: true }
            ? MirrorSlotGroup(value, session.Slots, session.ActiveIndex)
            : new TemplateText(value, session.Slots);
        var count = mirrored.Slots.Count;
        var step = direction < 0 ? -1 : 1;
        var activeIndex = (((session.ActiveIndex + step) % count) + count) % count;
        var target = mirrored.Slots[activeIndex];
        return new TemplateSlotTransition(
            mirrored.Value,
            new TemplateSlotSession(mirrored.Slots, activeIndex),
            target.Start,
            target.End);
    }

    public static string Finalize(string value, TemplateSlotSession? session)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (session is null)
        {
            return value;
        }

        var mirrored = MirrorAllGroups(value, session.Slots);
        return StripUntouched(mirrored.Value, mirrored.Slots);
    }

    /// <summary>
    /// Splits the draft into ordered plain, unfilled, filled and active runs for the highlight backdrop. Adjacent slots
    /// produce no empty plain segment, and the segments always concatenate back to <paramref name="value"/>.
    /// </summary>
    public static IReadOnlyList<TemplateSlotSegment> Highlight(string value, IReadOnlyList<TemplateSlot> slots, int activeIndex)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(slots);
        var ordered = slots
            .Select((slot, index) => (Slot: slot, Index: index))
            .OrderBy(static item => item.Slot.Start)
            .ToArray();
        var segments = new List<TemplateSlotSegment>();
        var cursor = 0;
        foreach (var (slot, index) in ordered)
        {
            if (slot.Start > cursor)
            {
                segments.Add(new TemplateSlotSegment(value[cursor..slot.Start], TemplateSlotVisualState.Plain));
            }

            var state = index == activeIndex
                ? TemplateSlotVisualState.Active
                : slot.Filled ? TemplateSlotVisualState.Filled : TemplateSlotVisualState.Unfilled;
            segments.Add(new TemplateSlotSegment(value[slot.Start..slot.End], state));
            cursor = Math.Max(cursor, slot.End);
        }

        if (cursor < value.Length || segments.Count == 0)
        {
            segments.Add(new TemplateSlotSegment(value[cursor..], TemplateSlotVisualState.Plain));
        }

        return segments;
    }

    private static int GroupFor(string key, Dictionary<string, int> groups)
    {
        if (groups.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var group = groups.Count;
        groups[key] = group;
        return group;
    }

    private static string RangeKey(string rangeN, string? rangeL)
    {
        if (rangeL is not null)
        {
            return $"args:{rangeN}:{rangeL}";
        }

        return int.TryParse(rangeN, out var number) && number <= 1 ? "args" : "args:" + rangeN;
    }

    private static string HintMarkerWord(string? argumentHint, string rawNumber)
    {
        var parsed = int.TryParse(rawNumber, NumberStyles.None, CultureInfo.InvariantCulture, out var number);
        string? word = null;
        if (parsed && !string.IsNullOrWhiteSpace(argumentHint))
        {
            var words = argumentHint.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (number >= 1 && number <= words.Length)
            {
                word = words[number - 1];
            }
        }

        var stripped = word?.Replace("[", string.Empty, StringComparison.Ordinal)
            .Replace("]", string.Empty, StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(stripped))
        {
            return stripped;
        }

        return "arg" + (parsed ? number.ToString(CultureInfo.InvariantCulture) : rawNumber);
    }

    private static int MapOffset(int position, int editStart, int editEnd, int insertedLen, bool isSlotStart)
    {
        if (isSlotStart && position == editStart && editStart == editEnd && insertedLen > 0)
        {
            return position + insertedLen;
        }

        return MapPoint(position, editStart, editEnd, insertedLen);
    }

    private static int MapPoint(int position, int editStart, int editEnd, int insertedLen)
    {
        if (position <= editStart)
        {
            return position;
        }

        if (position >= editEnd)
        {
            return position + insertedLen - (editEnd - editStart);
        }

        return editStart + insertedLen;
    }

    private static (int EditStart, int RemovedLen, int InsertedLen) DiffValues(string oldValue, string newValue, int newCaret)
    {
        var maxPrefix = Math.Min(Math.Min(Math.Max(newCaret, 0), oldValue.Length), newValue.Length);
        var prefix = 0;
        while (prefix < maxPrefix && oldValue[prefix] == newValue[prefix])
        {
            prefix++;
        }

        var maxSuffix = Math.Min(oldValue.Length - prefix, newValue.Length - prefix);
        var suffix = 0;
        while (suffix < maxSuffix &&
               oldValue[oldValue.Length - 1 - suffix] == newValue[newValue.Length - 1 - suffix])
        {
            suffix++;
        }

        return (prefix, oldValue.Length - prefix - suffix, newValue.Length - prefix - suffix);
    }

    private static string CollapseHorizontalWhitespace(string value) =>
        TemplatePlaceholderPattern.HorizontalWhitespaceRun().Replace(value, " ");
}
