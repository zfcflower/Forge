using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.Core.Agents;

namespace Forge.App.ViewModels;

/// <summary>One option row of a receipt's expanded Options list, marked when the user picked it.</summary>
internal sealed record QuestionReceiptOption(string Label, string Description, bool IsChosen, bool IsCustom)
{
    public bool HasDescription => Description.Length > 0;
}

/// <summary>One question → answer pair of a receipt; the Options fold lives on the pair itself.</summary>
internal sealed class QuestionReceiptPairViewModel : NotifyingObject
{
    private bool optionsOpen;

    public QuestionReceiptPairViewModel(
        string header,
        string prompt,
        bool isDeclined,
        bool isDiscuss,
        string selectedText,
        string ownAnswer,
        string reasonText,
        string note,
        IReadOnlyList<QuestionReceiptOption> options)
    {
        Header = header;
        Prompt = prompt;
        IsDeclined = isDeclined;
        IsDiscuss = isDiscuss;
        SelectedText = selectedText;
        OwnAnswer = ownAnswer;
        ReasonText = reasonText;
        Note = note;
        Options = options;
        ToggleOptionsCommand = new RelayCommand(() => IsOptionsOpen = !IsOptionsOpen);
    }

    public string Header { get; }

    public string Prompt { get; }

    public bool IsDeclined { get; }

    public bool IsDiscuss { get; }

    public bool IsAnswered => !IsDeclined && !IsDiscuss;

    public string SelectedText { get; }

    public bool HasSelectedText => SelectedText.Length > 0;

    public string OwnAnswer { get; }

    public bool HasOwnAnswer => OwnAnswer.Length > 0;

    public string ReasonText { get; }

    public bool HasReasonText => ReasonText.Length > 0;

    public bool HasNote => Note.Length > 0;

    public string Note { get; }

    public string DiscussText => HasReasonText
        ? QuestionsStrings.QuestionsReceiptDiscussFirst + " · " + ReasonText
        : QuestionsStrings.QuestionsReceiptDiscussFirst;

    public string DeclinedText => QuestionsStrings.QuestionsReceiptDeclinedQuestion;

    public bool HasOptions => Options.Count > 0;

    public IReadOnlyList<QuestionReceiptOption> Options { get; }

    public RelayCommand ToggleOptionsCommand { get; }

    public bool IsOptionsOpen
    {
        get => optionsOpen;
        set => Set(ref optionsOpen, value);
    }

    public string Summary
    {
        get
        {
            if (IsDeclined)
            {
                return QuestionsStrings.QuestionsReceiptDeclinedQuestion;
            }

            if (IsDiscuss)
            {
                return QuestionsStrings.QuestionsReceiptDiscussFirst;
            }

            var parts = new List<string>(2);
            if (SelectedText.Length > 0)
            {
                parts.Add(SelectedText);
            }

            if (OwnAnswer.Length > 0)
            {
                parts.Add(OwnAnswer);
            }

            return string.Join(", ", parts);
        }
    }
}

// The question card/receipt of an ask_user_question call. It is stateless: everything comes from the call's arguments and
// result text, so it looks the same live and when a stored transcript is replayed.
internal sealed partial class ToolRowViewModel
{
    private IReadOnlyList<QuestionReceiptPairViewModel>? questionPairs;
    private bool questionReceiptExpanded = true;
    private RelayCommand? openQuestionCommand;

    /// <summary>Set by the live session: expands and focuses its docked question card when the stub is clicked.</summary>
    public Action? OpenQuestionDock { get; set; }

    public RelayCommand OpenQuestionCommand => openQuestionCommand ??= new RelayCommand(() => OpenQuestionDock?.Invoke());

    /// <summary>True for an ask_user_question call: the row draws as a question stub/receipt instead of a plain tool row.</summary>
    /// <summary>A failed call (invalid arguments, handler error) keeps the plain tool row so its error text stays visible.</summary>
    public bool IsQuestionCard => IsAskUser && !IsError;

    private bool IsAskUser => string.Equals(Name, AskUserTool.Name, StringComparison.Ordinal);

    private bool IsSupersededResult => Result is { } text
        && text.StartsWith("The user chose to discuss these questions in chat", StringComparison.Ordinal);

    private bool IsStoppedResult => Result is { } text
        && (string.Equals(text, AskUserTool.AskStoppedError, StringComparison.Ordinal)
            || string.Equals(text, "cancelled", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Question cancelled", StringComparison.Ordinal));

    private bool IsDeclinedResult => Result is { } text
        && (string.Equals(text, AskUserTool.DeclinedText, StringComparison.Ordinal)
            || text.StartsWith("The user dismissed", StringComparison.Ordinal)
            || text.StartsWith("User declined to answer", StringComparison.Ordinal));

    private bool IsAnsweredResult => Result is { } text
        && text.StartsWith(AskUserTool.EnvelopePrefix, StringComparison.Ordinal);

    public bool IsQuestionStub => IsQuestionCard && !HasResult;

    public bool IsQuestionAnsweredReceipt => IsQuestionCard && HasResult && IsAnsweredResult;

    public bool IsQuestionRecord => IsQuestionCard && HasResult && !IsAnsweredResult;

    public bool IsQuestionSuperseded => IsSupersededResult;

    public string QuestionStubText
    {
        get
        {
            var count = ParsedQuestions().Count;
            return QuestionsStrings.QuestionsReceiptStub(count);
        }
    }

    public string QuestionRecordText
    {
        get
        {
            if (IsSupersededResult)
            {
                return QuestionsStrings.QuestionsReceiptSuperseded;
            }

            if (IsStoppedResult)
            {
                return QuestionsStrings.QuestionsTranscriptCancelled;
            }

            if (IsDeclinedResult)
            {
                return QuestionsStrings.QuestionsReceiptDeclinedAll;
            }

            return Result ?? QuestionsStrings.QuestionsReceiptClosed;
        }
    }

    public bool IsQuestionReceiptExpanded
    {
        get => questionReceiptExpanded;
        set => Set(ref questionReceiptExpanded, value);
    }

    public RelayCommand ToggleQuestionReceiptCommand => questionReceiptToggle ??= new RelayCommand(() => IsQuestionReceiptExpanded = !IsQuestionReceiptExpanded);

    private RelayCommand? questionReceiptToggle;

    public string QuestionReceiptHeadline
    {
        get
        {
            var pairs = QuestionPairs;
            var discuss = pairs.Count(static pair => pair.IsDiscuss);
            var answered = pairs.Count(static pair => !pair.IsDiscuss && !pair.IsDeclined);
            if (answered == 0 && discuss > 0)
            {
                return QuestionsStrings.QuestionsReceiptAllDiscuss(discuss);
            }

            if (discuss == 0 && answered >= pairs.Count && pairs.Count > 0)
            {
                return QuestionsStrings.QuestionsReceiptAnswered(answered);
            }

            return QuestionsStrings.QuestionsReceiptAnsweredOf(answered, pairs.Count);
        }
    }

    public bool HasQuestionReceiptDiscuss
    {
        get
        {
            var pairs = QuestionPairs;
            var discuss = pairs.Count(static pair => pair.IsDiscuss);
            var answered = pairs.Count(static pair => !pair.IsDiscuss && !pair.IsDeclined);
            return discuss > 0 && answered > 0;
        }
    }

    public string QuestionReceiptDiscussText
    {
        get
        {
            var discuss = QuestionPairs.Count(static pair => pair.IsDiscuss);
            return QuestionsStrings.QuestionsReceiptToDiscuss(discuss);
        }
    }

    public string QuestionReceiptSummary
    {
        get
        {
            var summary = string.Join(" · ", QuestionPairs.Select(static pair => pair.Summary));
            return QuestionsStrings.QuestionsReceiptSummary(summary);
        }
    }

    public IReadOnlyList<QuestionReceiptPairViewModel> QuestionPairs => questionPairs ??= BuildQuestionPairs();

    private void RaiseQuestionCard()
    {
        if (!IsAskUser)
        {
            return;
        }

        questionPairs = null;
        OnPropertyChanged(nameof(IsQuestionCard));
        OnPropertyChanged(nameof(IsQuestionStub));
        OnPropertyChanged(nameof(IsQuestionAnsweredReceipt));
        OnPropertyChanged(nameof(IsQuestionRecord));
        OnPropertyChanged(nameof(QuestionStubText));
        OnPropertyChanged(nameof(QuestionRecordText));
        OnPropertyChanged(nameof(QuestionPairs));
        OnPropertyChanged(nameof(QuestionReceiptHeadline));
        OnPropertyChanged(nameof(HasQuestionReceiptDiscuss));
        OnPropertyChanged(nameof(QuestionReceiptDiscussText));
        OnPropertyChanged(nameof(QuestionReceiptSummary));
    }

    private sealed record ParsedQuestion(
        string Header,
        string Prompt,
        IReadOnlyList<UserQuestionOption> Options,
        bool MultiSelect);

    private IReadOnlyList<ParsedQuestion> ParsedQuestions()
    {
        var list = new List<ParsedQuestion>();
        if (!IsAskUser)
        {
            return list;
        }

        try
        {
            using var document = JsonDocument.Parse(Arguments);
            if (!document.RootElement.TryGetProperty("questions", out var array) || array.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            foreach (var element in array.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var header = StringOf(element, "header");
                var prompt = StringOf(element, "question");
                var multi = element.TryGetProperty("multiSelect", out var multiElement) && multiElement.ValueKind == JsonValueKind.True;
                var options = new List<UserQuestionOption>();
                if (element.TryGetProperty("options", out var optionsElement) && optionsElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var option in optionsElement.EnumerateArray())
                    {
                        if (option.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        var label = StringOf(option, "label");
                        if (label.Length == 0)
                        {
                            continue;
                        }

                        options.Add(new UserQuestionOption(
                            label,
                            StringOf(option, "description"),
                            OptionalStringOf(option, "preview"),
                            OptionalStringOf(option, "previewFile"),
                            OptionalStringOf(option, "previewBefore"),
                            OptionalStringOf(option, "recommendedReason")));
                    }
                }

                list.Add(new ParsedQuestion(header, prompt, options, multi));
            }
        }
        catch (JsonException)
        {
            // Malformed arguments (the call failed validation): the card then shows no items and only the status.
        }

        return list;
    }

    private List<QuestionReceiptPairViewModel> BuildQuestionPairs()
    {
        var pairs = new List<QuestionReceiptPairViewModel>();
        if (!IsQuestionAnsweredReceipt)
        {
            return pairs;
        }

        var questions = ParsedQuestions();
        var body = StripDeclinedNote(StripEnvelopeTail(Result ?? string.Empty));
        var cursor = 0;
        for (var index = 0; index < questions.Count; index++)
        {
            var question = questions[index];
            while (cursor < body.Length && body[cursor] == ' ')
            {
                cursor++;
            }

            var needle = "\"" + question.Prompt + "\"=";
            if (cursor >= body.Length || !body.AsSpan(cursor).StartsWith(needle, StringComparison.Ordinal))
            {
                pairs.Add(DeclinedPair(question));
                continue;
            }

            var valueStart = cursor + needle.Length;
            var valueEnd = FindSegmentEnd(body, valueStart, questions, index);
            pairs.Add(ParsePair(question, body[valueStart..valueEnd].TrimEnd()));
            cursor = valueEnd + 1;
        }

        return pairs;
    }

    private static string StripEnvelopeTail(string text)
    {
        var body = text.StartsWith(AskUserTool.EnvelopePrefix, StringComparison.Ordinal)
            ? text[AskUserTool.EnvelopePrefix.Length..].TrimStart()
            : text;
        body = StripTrailingMarker(body, AskUserTool.EnvelopeSuffix);
        return StripTrailingMarker(body, AskUserTool.DiscussInstruction);
    }

    private static string StripTrailingMarker(string text, string marker) =>
        text.Length > marker.Length && text.EndsWith(" " + marker, StringComparison.Ordinal)
            ? text[..^(marker.Length + 1)]
            : text;

    private static string StripDeclinedNote(string body)
    {
        const string Marker = " The user declined to answer: ";
        var at = body.LastIndexOf(Marker, StringComparison.Ordinal);
        if (at < 0 || !body.EndsWith('.'))
        {
            return body;
        }

        var list = body[(at + Marker.Length)..^1];
        return list.Length >= 2 && list[0] == '"' && list[^1] == '"' ? body[..at] : body;
    }

    private static int FindSegmentEnd(string body, int valueStart, IReadOnlyList<ParsedQuestion> questions, int index)
    {
        var end = body.Length;
        for (var next = index + 1; next < questions.Count; next++)
        {
            var needle = " \"" + questions[next].Prompt + "\"=";
            var at = body.IndexOf(needle, valueStart, StringComparison.Ordinal);
            if (at >= 0 && at < end)
            {
                end = at;
            }
        }

        return end;
    }

    private static QuestionReceiptPairViewModel DeclinedPair(ParsedQuestion question) =>
        new(
            question.Header,
            question.Prompt,
            isDeclined: true,
            isDiscuss: false,
            selectedText: string.Empty,
            ownAnswer: string.Empty,
            reasonText: string.Empty,
            note: string.Empty,
            OptionsOf(question, []));

    private static QuestionReceiptPairViewModel ParsePair(ParsedQuestion question, string segment)
    {
        if (segment.StartsWith('('))
        {
            var close = segment.IndexOf(')', StringComparison.Ordinal);
            var reason = string.Empty;
            var rest = string.Empty;
            if (close > 0)
            {
                var inside = segment[1..close];
                var first = inside.IndexOf("first:", StringComparison.Ordinal);
                if (first >= 0)
                {
                    reason = inside[(first + "first:".Length)..].Trim() switch
                    {
                        "the question is unclear to them" => QuestionsStrings.QuestionsDiscussReasonUnclear,
                        "the question seems not relevant to them" => QuestionsStrings.QuestionsDiscussReasonIrrelevant,
                        "they need more context" => QuestionsStrings.QuestionsDiscussReasonContext,
                        var other => other,
                    };
                }

                rest = StripFieldPrefix(segment[(close + 1)..]);
            }

            var discussNote = rest.StartsWith("user notes: ", StringComparison.Ordinal)
                ? TrimTrailingPeriod(rest["user notes: ".Length..])
                : string.Empty;
            return new QuestionReceiptPairViewModel(
                question.Header,
                question.Prompt,
                isDeclined: false,
                isDiscuss: true,
                selectedText: string.Empty,
                ownAnswer: string.Empty,
                reasonText: reason,
                note: discussNote,
                OptionsOf(question, []));
        }

        var scalar = string.Empty;
        var fields = string.Empty;
        if (segment.StartsWith('"'))
        {
            var end = FindScalarEnd(segment);
            if (end > 0)
            {
                scalar = segment[1..end];
                fields = StripFieldPrefix(segment[(end + 1)..]);
            }
            else
            {
                scalar = segment.Trim('"');
            }
        }
        else
        {
            scalar = segment;
        }

        var own = string.Empty;
        var notes = string.Empty;
        if (question.MultiSelect && fields.StartsWith("user's own answer: \"", StringComparison.Ordinal))
        {
            var end = FindFieldQuoteEnd(fields, "user's own answer: ".Length, ["selected preview: ", "user notes: "]);
            if (end > 0)
            {
                own = fields[("user's own answer: ".Length + 1)..end];
                fields = StripFieldPrefix(fields[(end + 1)..]);
            }
        }

        if (fields.StartsWith("selected preview: ", StringComparison.Ordinal))
        {
            const string Next = ". user notes: ";
            var at = fields.LastIndexOf(Next, StringComparison.Ordinal);
            fields = at >= 0 ? fields[(at + 2)..] : string.Empty;
        }

        if (fields.StartsWith("user notes: ", StringComparison.Ordinal))
        {
            notes = TrimTrailingPeriod(fields["user notes: ".Length..]);
        }

        if (question.MultiSelect)
        {
            var selectedLabels = SplitMultiLabels(scalar, question);
            var chosen = new HashSet<string>(selectedLabels, StringComparer.Ordinal);
            var optionRows = OptionsOf(question, chosen);
            if (own.Length > 0)
            {
                optionRows = [.. optionRows, new QuestionReceiptOption(own, string.Empty, IsChosen: true, IsCustom: true)];
            }

            var display = string.Join(", ", selectedLabels.Select(DisplayLabel));
            return new QuestionReceiptPairViewModel(
                question.Header,
                question.Prompt,
                isDeclined: false,
                isDiscuss: false,
                selectedText: display,
                ownAnswer: own,
                reasonText: string.Empty,
                note: notes,
                optionRows);
        }

        var option = question.Options.FirstOrDefault(candidate => string.Equals(candidate.Label, scalar, StringComparison.Ordinal));
        if (option is not null)
        {
            var chosen = new HashSet<string>(StringComparer.Ordinal) { option.Label };
            return new QuestionReceiptPairViewModel(
                question.Header,
                question.Prompt,
                isDeclined: false,
                isDiscuss: false,
                selectedText: DisplayLabel(option.Label),
                ownAnswer: string.Empty,
                reasonText: string.Empty,
                note: notes,
                OptionsOf(question, chosen));
        }

        var customOptions = OptionsOf(question, []);
        if (scalar.Length > 0)
        {
            customOptions = [.. customOptions, new QuestionReceiptOption(scalar, string.Empty, IsChosen: true, IsCustom: true)];
        }

        return new QuestionReceiptPairViewModel(
            question.Header,
            question.Prompt,
            isDeclined: false,
            isDiscuss: false,
            selectedText: string.Empty,
            ownAnswer: scalar,
            reasonText: string.Empty,
            note: notes,
            customOptions);
    }

    private static string StripFieldPrefix(string text)
    {
        if (text.StartsWith('.'))
        {
            text = text[1..];
        }

        return text.TrimStart();
    }

    private static string TrimTrailingPeriod(string value) =>
        value.EndsWith('.') ? value[..^1] : value;

    private static List<string> SplitMultiLabels(string scalar, ParsedQuestion question)
    {
        if (scalar.Length == 0)
        {
            return [];
        }

        var selected = new List<string>();
        if (Match(0, 0))
        {
            return selected;
        }

        return [.. scalar.Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

        bool Match(int optionIndex, int position)
        {
            if (position == scalar.Length)
            {
                return true;
            }

            for (var index = optionIndex; index < question.Options.Count; index++)
            {
                var label = question.Options[index].Label;
                if (!scalar.AsSpan(position).StartsWith(label, StringComparison.Ordinal))
                {
                    continue;
                }

                var end = position + label.Length;
                selected.Add(label);
                if (end == scalar.Length)
                {
                    return true;
                }

                if (end + 2 <= scalar.Length
                    && scalar[end] == ','
                    && scalar[end + 1] == ' '
                    && Match(index + 1, end + 2))
                {
                    return true;
                }

                selected.RemoveAt(selected.Count - 1);
            }

            return false;
        }
    }

    private static List<QuestionReceiptOption> OptionsOf(ParsedQuestion question, HashSet<string> chosen)
    {
        var list = new List<QuestionReceiptOption>(question.Options.Count);
        foreach (var option in question.Options)
        {
            list.Add(new QuestionReceiptOption(DisplayLabel(option.Label), option.Description ?? string.Empty, chosen.Contains(option.Label), IsCustom: false));
        }

        return list;
    }

    private static int FindScalarEnd(string segment)
    {
        for (var index = 1; index + 1 < segment.Length; index++)
        {
            if (segment[index] != '"' || segment[index + 1] != '.')
            {
                continue;
            }

            if (index + 2 == segment.Length)
            {
                return index;
            }

            if (segment[index + 2] != ' ')
            {
                continue;
            }

            var rest = segment[(index + 3)..];
            if (rest.StartsWith("user's own answer: \"", StringComparison.Ordinal)
                || rest.StartsWith("selected preview: ", StringComparison.Ordinal)
                || rest.StartsWith("user notes: ", StringComparison.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    private static int FindFieldQuoteEnd(string fields, int startQuote, string[] nextMarkers)
    {
        if (startQuote >= fields.Length || fields[startQuote] != '"')
        {
            return -1;
        }

        for (var index = startQuote + 1; index + 1 < fields.Length; index++)
        {
            if (fields[index] != '"' || fields[index + 1] != '.')
            {
                continue;
            }

            if (index + 2 == fields.Length)
            {
                return index;
            }

            if (fields[index + 2] != ' ')
            {
                continue;
            }

            var rest = fields[(index + 3)..];
            if (nextMarkers.Any(marker => rest.StartsWith(marker, StringComparison.Ordinal)))
            {
                return index;
            }
        }

        return -1;
    }

    private static string DisplayLabel(string label)
    {
        var trimmed = label.TrimEnd();
        const string Suffix = "(recommended)";
        return trimmed.Length >= Suffix.Length
            && trimmed.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase)
            && trimmed[..^Suffix.Length].TrimEnd() is { Length: > 0 } text
            ? text
            : label;
    }

    private static string StringOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string? OptionalStringOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
