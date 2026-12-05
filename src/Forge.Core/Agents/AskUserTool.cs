using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// Lets an agent put one to four structured questions to the user and continue with the answers. It is read-only (it
/// changes nothing and is itself the user interaction, so it never goes through approval); it is registered only when the
/// host has an <see cref="IUserQuestionHandler"/>. Cancelling the turn yields a "cancelled" result, never a hang.
/// </summary>
public sealed class AskUserTool : ITool
{
    public const string Name = "ask_user";

    public const int MaxQuestions = 4;
    public const int MinOptions = 2;
    public const int MaxOptions = 6;
    public const int MaxHeaderLength = 24;

    private const string SchemaJson =
        """{"type":"object","properties":{"questions":{"type":"array","minItems":1,"maxItems":4,"description":"One to four questions asked together.","items":{"type":"object","properties":{"id":{"type":"string","description":"Optional stable id, unique within the call; q1..qN are generated when absent."},"header":{"type":"string","maxLength":24,"description":"Short label shown as the question's title, at most 24 characters."},"question":{"type":"string","description":"The full question, ending with a question mark."},"about":{"type":"string","description":"One plain sentence on what the question is about and why it is being asked: what the answer decides. Always shown under the question."},"options":{"type":"array","minItems":2,"maxItems":6,"description":"The choices; put the one you recommend first.","items":{"type":"object","properties":{"label":{"type":"string","description":"Short choice text, unique within the question."},"description":{"type":"string","description":"What picking it means or implies, in plain words. Concise and accurate; the card wraps it."}},"required":["label"],"additionalProperties":false}},"multiSelect":{"type":"boolean","description":"Allow picking several options. Default false."},"allowFreeText":{"type":"boolean","description":"Offer an 'other' text box next to the options. Default true."},"minSelect":{"type":"integer","minimum":1,"description":"Only with multiSelect: the fewest picks required (free text counts as one pick). Default 1."},"maxSelect":{"type":"integer","minimum":1,"description":"Only with multiSelect: the most picks allowed (free text counts as one pick). Default: no limit."}},"required":["header","question","about","options"],"additionalProperties":false}}},"required":["questions"],"additionalProperties":false}""";

    private const string Description =
        "Ask the user one to four multiple-choice questions and wait for the answers. Use it only for a decision that is the user's and that you cannot settle from the code or the project: a preference between valid designs, a missing requirement, a choice with different costs for them. When a plan or proposal you are asked to write turns on such a choice, ask before writing it, not in a list at its end. "
        + "Do not use it to confirm obvious next steps, to ask permission for work you were already asked to do, or for anything you can decide or look up yourself; take a sensible default and say so. "
        + "Batch related questions into one call. Each question carries a header of at most 24 characters, the question itself, and one plain sentence saying what the question is about and why you are asking it — what the answer will decide. Give it two to six distinct options, the one you recommend first, each described in plain words: say what picking it means or implies, concisely and accurately, and let it wrap rather than cutting the meaning. The card shows every text in full, so the only limit is clarity. "
        + "Set multiSelect when several options may apply (minSelect/maxSelect bound the picks and are an error on a single-select question). The user can also type free text unless allowFreeText is false, and can add a note to any option they pick. "
        + "The result lists each question's chosen labels, a note line per picked option the user added text to, and free text. A question the user skipped reads (skipped). A question the user wants to discuss first reads (discussion requested) with their reason and note: explain in plain text, then ask again. If the user dismisses the questions, continue on your best judgment or ask in plain text.";

    private readonly IUserQuestionHandler handler;

    public AskUserTool(IUserQuestionHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        this.handler = handler;
        Definition = new ToolDefinition(Name, Description, SchemaJson);
    }

    public ToolDefinition Definition { get; }

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        var problem = Parse(call.ArgumentsJson, out var questions);
        if (problem is not null)
        {
            return new ToolResult($"{Name}: {problem}", IsError: true);
        }

        if (ct.IsCancellationRequested)
        {
            return new ToolResult("cancelled");
        }

        UserQuestionResponse response;
        try
        {
            response = await handler
                .AskAsync(new UserQuestionRequest(context.SessionId, context.AgentId, context.AgentName, questions), ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new ToolResult("cancelled");
        }
        catch (Exception exception)
        {
            return new ToolResult($"{Name} failed: {exception.Message}", IsError: true);
        }

        return Format(response, questions);
    }

    /// <summary>Validates the arguments; returns the problem text, or null with the questions filled in.</summary>
    internal static string? Parse(string argumentsJson, out IReadOnlyList<UserQuestion> questions)
    {
        questions = [];
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return "arguments must be a JSON object.";
            }

            if (!root.TryGetProperty("questions", out var array) || array.ValueKind != JsonValueKind.Array)
            {
                return "requires a 'questions' array.";
            }

            var count = array.GetArrayLength();
            if (count is < 1 or > MaxQuestions)
            {
                return $"'questions' must hold 1 to {MaxQuestions} items, got {count}.";
            }

            var list = new List<UserQuestion>(count);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var index = 0;
            foreach (var item in array.EnumerateArray())
            {
                index++;
                var problem = ParseQuestion(item, index, out var question);
                if (problem is not null)
                {
                    return problem;
                }

                if (!ids.Add(question!.Id))
                {
                    return $"question {index}: duplicate id '{question.Id}'.";
                }

                list.Add(question);
            }

            questions = list;
            return null;
        }
        catch (JsonException exception)
        {
            return $"arguments are invalid: {exception.Message}";
        }
    }

    private static string? ParseQuestion(JsonElement item, int index, out UserQuestion? question)
    {
        question = null;
        var at = $"question {index}: ";
        if (item.ValueKind != JsonValueKind.Object)
        {
            return at + "must be an object.";
        }

        var id = JsonArguments.OptionalString(item, "id")?.Trim();
        if (string.IsNullOrEmpty(id))
        {
            id = "q" + index.ToString(CultureInfo.InvariantCulture);
        }

        var header = JsonArguments.OptionalString(item, "header")?.Trim();
        if (string.IsNullOrEmpty(header))
        {
            return at + "requires a non-empty 'header'.";
        }

        if (header.Length > MaxHeaderLength)
        {
            return at + $"'header' must be at most {MaxHeaderLength} characters, got {header.Length}.";
        }

        var prompt = JsonArguments.OptionalString(item, "question")?.Trim();
        if (string.IsNullOrEmpty(prompt))
        {
            return at + "requires a non-empty 'question'.";
        }

        var about = JsonArguments.OptionalString(item, "about")?.Trim();
        if (string.IsNullOrEmpty(about))
        {
            return at + "requires a non-empty 'about'.";
        }

        if (!item.TryGetProperty("options", out var optionsElement) || optionsElement.ValueKind != JsonValueKind.Array)
        {
            return at + "requires an 'options' array.";
        }

        var optionCount = optionsElement.GetArrayLength();
        if (optionCount is < MinOptions or > MaxOptions)
        {
            return at + $"'options' must hold {MinOptions} to {MaxOptions} items, got {optionCount}.";
        }

        var options = new List<UserQuestionOption>(optionCount);
        var labels = new HashSet<string>(StringComparer.Ordinal);
        foreach (var option in optionsElement.EnumerateArray())
        {
            if (option.ValueKind != JsonValueKind.Object)
            {
                return at + "each option must be an object with a 'label'.";
            }

            var label = JsonArguments.OptionalString(option, "label")?.Trim();
            if (string.IsNullOrEmpty(label))
            {
                return at + "each option requires a non-empty 'label'.";
            }

            if (!labels.Add(label))
            {
                return at + $"duplicate option label '{label}'.";
            }

            var description = JsonArguments.OptionalString(option, "description")?.Trim();
            options.Add(new UserQuestionOption(label, string.IsNullOrEmpty(description) ? null : description));
        }

        var multiSelect = OptionalBool(item, "multiSelect", false);
        var allowFreeText = OptionalBool(item, "allowFreeText", true);
        var problem = OptionalInt(item, "minSelect", at, out var minSelect);
        if (problem is not null)
        {
            return problem;
        }

        problem = OptionalInt(item, "maxSelect", at, out var maxSelect);
        if (problem is not null)
        {
            return problem;
        }

        if ((minSelect is not null || maxSelect is not null) && !multiSelect)
        {
            return at + "'minSelect'/'maxSelect' require 'multiSelect': true.";
        }

        // Free text counts as one pick, so it raises the number of picks a user can make by one.
        var pickable = optionCount + (allowFreeText ? 1 : 0);
        if (minSelect is { } lo && lo > pickable)
        {
            return at + $"'minSelect' ({lo}) exceeds the {pickable} possible picks (options plus free text).";
        }

        if (maxSelect is { } hi && hi > pickable)
        {
            return at + $"'maxSelect' ({hi}) exceeds the {pickable} possible picks (options plus free text).";
        }

        if (minSelect is { } min && maxSelect is { } max && min > max)
        {
            return at + $"'minSelect' ({min}) must not exceed 'maxSelect' ({max}).";
        }

        question = new UserQuestion(id, header, prompt, about, options, multiSelect, allowFreeText, minSelect, maxSelect);
        return null;
    }

    /// <summary>Reads an optional integer >= 1; absent or null leaves it null; anything else is an error text.</summary>
    private static string? OptionalInt(JsonElement item, string name, string at, out int? value)
    {
        value = null;
        if (!item.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var number))
        {
            return at + $"'{name}' must be an integer.";
        }

        if (number < 1)
        {
            return at + $"'{name}' must be at least 1, got {number}.";
        }

        value = number;
        return null;
    }

    private static bool OptionalBool(JsonElement root, string name, bool fallback) =>
        root.TryGetProperty(name, out var element) && (element.ValueKind == JsonValueKind.True || element.ValueKind == JsonValueKind.False)
            ? element.GetBoolean()
            : fallback;

    private static ToolResult Format(UserQuestionResponse response, IReadOnlyList<UserQuestion> questions)
    {
        switch (response.Outcome)
        {
            case UserQuestionOutcome.Cancelled:
                return new ToolResult("cancelled");
            case UserQuestionOutcome.Declined:
                return new ToolResult(
                    "The user dismissed the questions without answering. Proceed on your best judgment, or ask in plain text if you cannot continue without an answer.");
        }

        var builder = new StringBuilder();
        var discussing = false;
        foreach (var question in questions)
        {
            UserQuestionAnswer? answer = null;
            foreach (var candidate in response.Answers)
            {
                if (string.Equals(candidate.QuestionId, question.Id, StringComparison.Ordinal))
                {
                    answer = candidate;
                    break;
                }
            }

            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append(question.Header).Append(": ");
            if (answer is { Skipped: true })
            {
                builder.Append("(skipped)");
                continue;
            }

            if (answer is { Discussion: { } discussion })
            {
                discussing = true;
                builder.Append("(discussion requested");
                if (discussion.Reason is { } reason)
                {
                    builder.Append(", reason: ").Append(DescribeReason(reason));
                }

                builder.Append(')');
                if (!string.IsNullOrWhiteSpace(discussion.Note))
                {
                    builder.Append(' ').Append(SingleLine(discussion.Note));
                }

                continue;
            }

            var wrote = false;
            if (answer is not null && answer.Selected.Count > 0)
            {
                builder.AppendJoin(", ", answer.Selected);
                wrote = true;
            }

            if (answer is not null && !string.IsNullOrWhiteSpace(answer.FreeText))
            {
                if (wrote)
                {
                    builder.Append("; ");
                }

                builder.Append("other: ").Append(SingleLine(answer.FreeText));
                wrote = true;
            }

            if (!wrote)
            {
                builder.Append("(no answer)");
            }

            // A note rides on its own line, prefixed with the label it belongs to, so a note never reads as another pick and
            // the transcript card can put it back under that option. The text is folded to one line for the same reason.
            if (answer is not null && answer.Notes is { } notes)
            {
                foreach (var note in notes)
                {
                    if (string.IsNullOrWhiteSpace(note.Text))
                    {
                        continue;
                    }

                    builder.Append("\n  note ").Append(note.Label).Append(": ").Append(SingleLine(note.Text));
                }
            }
        }

        if (discussing)
        {
            builder.Append(
                "\nThe user did not answer the question(s) marked for discussion. Discuss with the user in plain text first: address their note and reason, "
                + "explain or add the context they need, and do not call ask_user again in the same message. Once that is cleared up, call ask_user again "
                + "with only the unresolved question(s), reworded if they were unclear; keep the answers already given above.");
        }

        return new ToolResult(builder.ToString());
    }

    private static string DescribeReason(UserQuestionDiscussReason reason) => reason switch
    {
        UserQuestionDiscussReason.Unclear => "the question is not clear enough",
        UserQuestionDiscussReason.Unrelated => "the question is not relevant",
        _ => "the user needs more context",
    };

    /// <summary>The note on one line, so a result line always starts with its question's header.</summary>
    private static string SingleLine(string text) =>
        text.Trim().Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' ').Replace('\r', ' ');
}
