using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Models;
using Forge.Core.Agents;

using Forge.App.Localization;

namespace Forge.App.Backend;

/// <summary>
/// Parses the <c>ask_user_question</c> tool arguments into <see cref="UserQuestion"/> records for the transcript
/// card and question dock, and classifies a stored tool result into the receipt state.
/// </summary>
internal static class ForgeQuestionParser
{
    public static IReadOnlyList<UserQuestion> ParseQuestions(string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("questions", out var array)
                || array.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var list = new List<UserQuestion>();
            foreach (var element in array.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var header = StringOf(element, "header");
                var prompt = StringOf(element, "question");
                if (prompt.Length == 0)
                {
                    continue;
                }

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

                list.Add(new UserQuestion(
                    header,
                    prompt,
                    options,
                    OptionalStringOf(element, "preview"),
                    OptionalStringOf(element, "previewFile"),
                    OptionalStringOf(element, "previewBefore"),
                    multi));
            }

            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static ForgeQuestionPrompt? TryCreatePrompt(
        string requestId,
        string sessionId,
        string argumentsJson,
        string workingDirectory,
        long messageSeq)
    {
        var questions = ParseQuestions(argumentsJson);
        if (questions.Count == 0)
        {
            return null;
        }

        return ForgeQuestionPrompt.Create(
            new UserQuestionRequest(sessionId, null, null, questions)
            {
                WorkingDirectory = workingDirectory,
                MessageSeq = messageSeq,
            },
            requestId);
    }

    public static bool IsTerminalDeferredResult(string resultText) =>
        resultText.Contains(AskUserTool.ChatText, StringComparison.Ordinal)
        || resultText.Contains("chose to discuss", StringComparison.OrdinalIgnoreCase);

    public static bool IsTerminalCancelledResult(string resultText) =>
        resultText.Contains(AskUserTool.AskStoppedError, StringComparison.Ordinal)
        || resultText.Contains("Question cancelled", StringComparison.OrdinalIgnoreCase);

    public static bool IsDeclinedResult(string resultText) =>
        resultText.Contains(AskUserTool.DeclinedText, StringComparison.Ordinal)
        || resultText.StartsWith("The user dismissed", StringComparison.Ordinal)
        || resultText.StartsWith("User declined to answer", StringComparison.Ordinal)
        || resultText.Contains("declined to answer", StringComparison.OrdinalIgnoreCase);

    public static string SummarizeReceipt(string resultText, bool isError)
    {
        if (isError)
        {
            return ForgeQuestionPrompt.SingleLine(resultText, 160);
        }

        if (IsTerminalCancelledResult(resultText))
        {
            return Loc.Instance["questions.transcript.cancelled"];
        }

        if (IsTerminalDeferredResult(resultText))
        {
            return Loc.Instance["questions.receipt.deferredSummary"];
        }

        if (IsDeclinedResult(resultText))
        {
            return Loc.Instance["questions.receipt.declinedAnswer"];
        }

        var body = resultText;
        var prefixAt = body.IndexOf(AskUserTool.EnvelopePrefix, StringComparison.Ordinal);
        if (prefixAt >= 0)
        {
            body = body[(prefixAt + AskUserTool.EnvelopePrefix.Length)..];
        }

        var suffixAt = body.IndexOf(AskUserTool.EnvelopeSuffix, StringComparison.Ordinal);
        if (suffixAt >= 0)
        {
            body = body[..suffixAt];
        }

        return ForgeQuestionPrompt.SingleLine(body.Trim(), 160);
    }

    public static void ApplyReceipt(ForgeQuestionPrompt prompt, string resultText)
    {
        if (string.IsNullOrEmpty(resultText) || prompt.Questions.Count == 0)
        {
            return;
        }

        var body = StripEnvelopeTail(resultText);
        if (!resultText.StartsWith(AskUserTool.EnvelopePrefix, StringComparison.Ordinal))
        {
            return;
        }

        body = StripDeclinedNote(body);
        var cursor = 0;
        for (var q = 0; q < prompt.Questions.Count; q++)
        {
            var question = prompt.Questions[q];
            while (cursor < body.Length && body[cursor] == ' ')
            {
                cursor++;
            }

            var needle = "\"" + question.Question + "\"=";
            if (cursor >= body.Length || !body.AsSpan(cursor).StartsWith(needle, StringComparison.Ordinal))
            {
                if (q < prompt.ReceiptQuestionDeclined.Length)
                {
                    prompt.ReceiptQuestionDeclined[q] = true;
                }

                continue;
            }

            var valueStart = cursor + needle.Length;
            var valueEnd = FindSegmentEnd(body, valueStart, prompt.Questions, q);
            var segment = body[valueStart..valueEnd].TrimEnd();
            ApplyReceiptSegment(prompt, q, question, segment);
            cursor = Math.Min(body.Length, valueEnd + 1);
        }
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
        const string marker = " The user declined to answer: ";
        var at = body.LastIndexOf(marker, StringComparison.Ordinal);
        if (at < 0 || !body.EndsWith('.'))
        {
            return body;
        }

        var list = body[(at + marker.Length)..^1];
        return list.Length >= 2 && list[0] == '"' && list[^1] == '"' ? body[..at] : body;
    }

    private static int FindSegmentEnd(string body, int valueStart, IReadOnlyList<UserQuestion> questions, int index)
    {
        var end = body.Length;
        for (var next = index + 1; next < questions.Count; next++)
        {
            var needle = " \"" + questions[next].Question + "\"=";
            var at = body.IndexOf(needle, valueStart, StringComparison.Ordinal);
            if (at >= 0 && at < end)
            {
                end = at;
            }
        }

        return end;
    }

    private static void ApplyReceiptSegment(ForgeQuestionPrompt prompt, int qIndex, UserQuestion question, string segment)
    {
        if (qIndex >= prompt.ReceiptQuestionDeclined.Length)
        {
            return;
        }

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
                        "the question is unclear to them" => Loc.Instance["questions.discussReason.unclear"],
                        "the question seems not relevant to them" => Loc.Instance["questions.discussReason.irrelevant"],
                        "they need more context" => Loc.Instance["questions.discussReason.context"],
                        var other => other,
                    };
                }

                rest = StripFieldPrefix(segment[(close + 1)..]);
            }

            var discussNote = rest.StartsWith("user notes: ", StringComparison.Ordinal)
                ? TrimTrailingPeriod(rest["user notes: ".Length..])
                : string.Empty;
            prompt.ReceiptQuestionDiscuss[qIndex] = true;
            prompt.ReceiptDiscussReason[qIndex] = reason;
            prompt.ReceiptOwnAnswer[qIndex] = discussNote;
            prompt.DiscussNotes[qIndex] = discussNote;
            prompt.IsDiscussing[qIndex] = true;
            prompt.AnswerKinds[qIndex] = UserQuestionAnswerKind.Discuss;
            return;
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
            const string next = ". user notes: ";
            var at = fields.LastIndexOf(next, StringComparison.Ordinal);
            fields = at >= 0 ? fields[(at + 2)..] : string.Empty;
        }

        if (fields.StartsWith("user notes: ", StringComparison.Ordinal))
        {
            notes = TrimTrailingPeriod(fields["user notes: ".Length..]);
        }

        if (question.MultiSelect)
        {
            var labels = SplitMultiLabels(scalar, question);
            var list = prompt.MultiSelections[qIndex];
            list.Clear();
            var selectedDisplay = new List<string>(labels.Count);
            for (var i = 0; i < labels.Count; i++)
            {
                var label = labels[i];
                var optionIndex = FindOptionIndex(question, label);
                if (optionIndex >= 0)
                {
                    list.Add(optionIndex);
                }

                selectedDisplay.Add(DisplayLabel(label));
            }

            list.Sort();
            prompt.ReceiptSelectedText[qIndex] = string.Join(", ", selectedDisplay);
            if (own.Length > 0)
            {
                prompt.OwnAnswers[qIndex] = own;
                prompt.IncludeOwnAnswer[qIndex] = true;
                prompt.ReceiptOwnAnswer[qIndex] = own;
            }

            if (notes.Length > 0)
            {
                prompt.Notes[qIndex] = notes;
            }

            prompt.AnswerKinds[qIndex] = UserQuestionAnswerKind.Multi;
            ApplyOptionNotes(prompt, qIndex, question, notes);
            return;
        }

        var matched = FindOptionIndex(question, scalar);
        if (matched >= 0)
        {
            prompt.SingleSelections[qIndex] = matched;
            prompt.ReceiptSelectedText[qIndex] = DisplayLabel(question.Options[matched].Label);
            prompt.AnswerKinds[qIndex] = UserQuestionAnswerKind.Option;
            if (notes.Length > 0)
            {
                prompt.Notes[qIndex] = notes;
                ApplyOptionNotes(prompt, qIndex, question, notes);
            }
        }
        else if (scalar.Length > 0)
        {
            prompt.OwnAnswers[qIndex] = scalar;
            prompt.ReceiptOwnAnswer[qIndex] = scalar;
            prompt.SingleSelections[qIndex] = -1;
            prompt.AnswerKinds[qIndex] = UserQuestionAnswerKind.Custom;
            if (notes.Length > 0)
            {
                prompt.Notes[qIndex] = notes;
            }
        }
    }

    private static void ApplyOptionNotes(ForgeQuestionPrompt prompt, int qIndex, UserQuestion question, string notes)
    {
        if (string.IsNullOrEmpty(notes))
        {
            return;
        }

        foreach (var rawLine in notes.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var separator = line.IndexOf(": ", StringComparison.Ordinal);
            if (separator <= 0)
            {
                continue;
            }

            var label = line[..separator];
            var note = line[(separator + 2)..];
            var optionIndex = FindOptionIndex(question, label);
            if (optionIndex >= 0 && prompt.OptionNotes[qIndex].Length > optionIndex)
            {
                prompt.OptionNotes[qIndex][optionIndex] = note;
            }
        }
    }

    private static int FindOptionIndex(UserQuestion question, string label)
    {
        for (var i = 0; i < question.Options.Count; i++)
        {
            var optionLabel = question.Options[i].Label;
            if (string.Equals(optionLabel, label, StringComparison.Ordinal) ||
                string.Equals(DisplayLabel(optionLabel), label, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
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

    private static List<string> SplitMultiLabels(string scalar, UserQuestion question)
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

                if (end + 2 <= scalar.Length && scalar[end] == ',' && scalar[end + 1] == ' ' &&
                    Match(index + 1, end + 2))
                {
                    return true;
                }

                selected.RemoveAt(selected.Count - 1);
            }

            return false;
        }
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
            if (rest.StartsWith("user's own answer: \"", StringComparison.Ordinal) ||
                rest.StartsWith("selected preview: ", StringComparison.Ordinal) ||
                rest.StartsWith("user notes: ", StringComparison.Ordinal))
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
        const string suffix = "(recommended)";
        return trimmed.Length >= suffix.Length &&
               trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
               trimmed[..^suffix.Length].TrimEnd() is { Length: > 0 } text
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
