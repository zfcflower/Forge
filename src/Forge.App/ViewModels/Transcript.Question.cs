using System.Text.Json;
using Forge.App.Localization;

namespace Forge.App.ViewModels;

/// <summary>One option of an <c>ask_user</c> question: what it says, whether the user picked it, and the note they added to it.</summary>
internal sealed record QuestionOptionItem(string Label, string Description, bool IsChosen, string Note = "")
{
    public bool HasDescription => Description.Length > 0;

    public bool HasNote => Note.Length > 0;
}

/// <summary>One question of an <c>ask_user</c> call as the transcript shows it: header, prompt, what it is about, the options and the answer.</summary>
internal sealed record QuestionCardItem(string Header, string Prompt, string About, string Answer, IReadOnlyList<QuestionOptionItem> Options)
{
    public bool HasAbout => About.Length > 0;

    public bool HasAnswer => Answer.Length > 0;

    public bool HasOptions => Options.Count > 0;
}

// The Q&A card of an ask_user call. It is stateless: everything comes from the call's arguments and result text, so it looks
// the same live and when a stored transcript is replayed.
internal sealed partial class ToolRowViewModel
{
    private const string SkippedMarker = "(skipped)";
    private const string NoAnswerMarker = "(no answer)";
    private const string DiscussionMarker = "(discussion requested";
    private const string DismissedPrefix = "The user dismissed";
    private const string NotePrefix = "  note ";

    private IReadOnlyList<QuestionCardItem>? questionItems;

    /// <summary>True for an <c>ask_user</c> call: the row draws as a question-and-answer card instead of a plain tool row.</summary>
    /// <summary>A failed call (invalid arguments, handler error) keeps the plain tool row so its error text stays visible.</summary>
    public bool IsQuestionCard => IsAskUser && !IsError;

    /// <summary>The row itself for an <c>ask_user</c> card, null for every other row: the slot the card's controls are built in, so a tool row does not build them hidden.</summary>
    public object? QuestionBody => IsQuestionCard ? this : null;

    private bool IsAskUser => string.Equals(Name, Forge.Core.Agents.AskUserTool.Name, StringComparison.Ordinal);

    public IReadOnlyList<QuestionCardItem> QuestionItems => questionItems ??= BuildQuestionItems();

    /// <summary>Waiting / answered / dismissed / cancelled / discussing, in the current language.</summary>
    public string QuestionStatusText
    {
        get
        {
            if (!HasResult)
            {
                return QuestionsStrings.QuestionsTranscriptPending;
            }

            var text = Result ?? string.Empty;
            if (string.Equals(text, "cancelled", StringComparison.Ordinal))
            {
                return QuestionsStrings.QuestionsTranscriptCancelled;
            }

            if (text.StartsWith(DismissedPrefix, StringComparison.Ordinal))
            {
                return QuestionsStrings.QuestionsTranscriptDismissed;
            }

            return text.Contains(DiscussionMarker, StringComparison.Ordinal)
                ? QuestionsStrings.QuestionsTranscriptDiscussing
                : QuestionsStrings.QuestionsTranscriptAnswered;
        }
    }

    private void RaiseQuestionCard()
    {
        if (!IsAskUser)
        {
            return;
        }

        questionItems = null;
        OnPropertyChanged(nameof(IsQuestionCard));
        OnPropertyChanged(nameof(QuestionBody));
        OnPropertyChanged(nameof(QuestionItems));
        OnPropertyChanged(nameof(QuestionStatusText));
        OnPropertyChanged(nameof(CardBody));
    }

    /// <summary>
    /// The choices the user made, in the user's language. A question the card still hides (never answered, or skipped by an
    /// older build) has no answer text, and the card leaves it out: the transcript records what was decided, not what was
    /// asked.
    /// </summary>
    private static string Describe(string raw)
    {
        if (raw.StartsWith(DiscussionMarker, StringComparison.Ordinal))
        {
            var close = raw.IndexOf(')', StringComparison.Ordinal);
            var note = close >= 0 ? raw[(close + 1)..].Trim() : string.Empty;
            var label = QuestionsStrings.QuestionsTranscriptDiscussing;
            return note.Length > 0 ? label + ": " + note : label;
        }

        // "other: text" is the model-facing tag of a typed answer, possibly after chosen options ("A; other: text").
        const string OtherTag = "other: ";
        if (raw.StartsWith(OtherTag, StringComparison.Ordinal))
        {
            return raw[OtherTag.Length..];
        }

        return raw.Replace("; " + OtherTag, "; ", StringComparison.Ordinal);
    }

    private List<QuestionCardItem> BuildQuestionItems()
    {
        var items = new List<QuestionCardItem>();
        if (!IsQuestionCard)
        {
            return items;
        }

        var lines = (Result ?? string.Empty).Split('\n');
        var cursor = 0;
        var answered = HasResult
            && !string.Equals(Result, "cancelled", StringComparison.Ordinal)
            && Result?.StartsWith(DismissedPrefix, StringComparison.Ordinal) != true;
        try
        {
            using var document = JsonDocument.Parse(Arguments);
            if (!document.RootElement.TryGetProperty("questions", out var array) || array.ValueKind != JsonValueKind.Array)
            {
                return items;
            }

            foreach (var element in array.EnumerateArray())
            {
                var header = element.TryGetProperty("header", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() ?? string.Empty : string.Empty;
                var prompt = element.TryGetProperty("question", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString() ?? string.Empty : string.Empty;
                var about = element.TryGetProperty("about", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? string.Empty : string.Empty;
                var answer = string.Empty;
                if (answered)
                {
                    // The tool writes one "header: answer" line per question, in order and with the trimmed header; walking
                    // forward keeps two questions with the same header apart (a free-text answer may add lines of its own).
                    var prefix = header.Trim() + ": ";
                    for (; cursor < lines.Length; cursor++)
                    {
                        if (lines[cursor].StartsWith(prefix, StringComparison.Ordinal))
                        {
                            var raw = lines[cursor][prefix.Length..].TrimEnd('\r').Trim();
                            cursor++;
                            if (!string.Equals(raw, SkippedMarker, StringComparison.Ordinal)
                                && !string.Equals(raw, NoAnswerMarker, StringComparison.Ordinal))
                            {
                                answer = Describe(raw);
                            }

                            break;
                        }
                    }
                }

                // The answer lists the picked labels separated by ", " (free text rides along as "; other: …"); every reader
                // below - which options are picked, and which labels a note may name - reads that one split.
                var chosen = answer.Split([", ", "; "], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                // Each note the user added to a pick is its own "  note <label>: text" line right after the answer, so it
                // can be handed back to the option it belongs to instead of becoming part of the answer text. Only a picked
                // label may own one, which is also what keeps a note on "A" from landing on an offered "A: B".
                var notes = new List<(string Label, string Text)>();
                while (answered && cursor < lines.Length && lines[cursor].StartsWith(NotePrefix, StringComparison.Ordinal))
                {
                    if (NoteOf(element, lines[cursor][NotePrefix.Length..].TrimEnd('\r'), chosen) is { } note)
                    {
                        notes.Add(note);
                    }

                    cursor++;
                }

                // A settled card keeps only what the user decided: a question nobody answered is not part of the record,
                // while a pending card still lists every question it is asking.
                if (HasResult && answer.Length == 0)
                {
                    continue;
                }

                items.Add(new QuestionCardItem(header, prompt, about, answer, OptionsOf(element, chosen, notes)));
            }
        }
        catch (JsonException)
        {
            // Malformed arguments (the call failed validation): the card then shows no items and only the status.
        }

        return items;
    }

    /// <summary>
    /// Reads one note line (the text after "  note ") against the labels the answer picked. The label must be one of the
    /// picks, so a longer offered label the line also starts with can never capture the note; among the picks the longest
    /// match wins.
    /// </summary>
    private static (string Label, string Text)? NoteOf(JsonElement question, string rest, IReadOnlyList<string> chosen)
    {
        if (!question.TryGetProperty("options", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? bestLabel = null;
        string? bestText = null;
        foreach (var element in array.EnumerateArray())
        {
            var label = element.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() ?? string.Empty : string.Empty;
            if (label.Length == 0
                || (bestLabel is not null && label.Length <= bestLabel.Length)
                || !chosen.Contains(label, StringComparer.Ordinal))
            {
                continue;
            }

            if (rest.StartsWith(label + ": ", StringComparison.Ordinal))
            {
                bestLabel = label;
                bestText = rest[(label.Length + 2)..].Trim();
            }
        }

        return bestLabel is null || string.IsNullOrEmpty(bestText) ? null : (bestLabel, bestText);
    }

    /// <summary>
    /// The options the call offered, each marked with whether the answer picked it. The model-facing answer lists the chosen
    /// labels separated by "; " (free text rides along as "other: …"), so a segment that equals a label is a pick.
    /// </summary>
    private static IReadOnlyList<QuestionOptionItem> OptionsOf(JsonElement question, IReadOnlyList<string> chosen, IReadOnlyList<(string Label, string Text)> notes)
    {
        if (!question.TryGetProperty("options", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var options = new List<QuestionOptionItem>(array.GetArrayLength() + 1);
        foreach (var element in array.EnumerateArray())
        {
            var label = element.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() ?? string.Empty : string.Empty;
            if (label.Length == 0)
            {
                continue;
            }

            var description = element.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? string.Empty : string.Empty;
            options.Add(new QuestionOptionItem(label, description, chosen.Contains(label, StringComparer.Ordinal), NoteFor(notes, label)));
        }

        // A typed answer is a pick too, and it gets a card of its own: the answer text has already been stripped of its
        // "other: " tag, so anything in it that is not one of the declared labels is what the user typed.
        foreach (var pick in chosen)
        {
            var declared = false;
            for (var i = 0; i < options.Count; i++)
            {
                if (string.Equals(options[i].Label, pick, StringComparison.Ordinal))
                {
                    declared = true;
                    break;
                }
            }

            if (!declared)
            {
                options.Add(new QuestionOptionItem(pick, string.Empty, true));
            }
        }

        return options;
    }

    private static string NoteFor(IReadOnlyList<(string Label, string Text)> notes, string label)
    {
        for (var i = 0; i < notes.Count; i++)
        {
            if (string.Equals(notes[i].Label, label, StringComparison.Ordinal))
            {
                return notes[i].Text;
            }
        }

        return string.Empty;
    }
}
