using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// The ThinkRail-aligned <c>ask_user_question</c> tool: puts one or more structured multiple-choice questions to the user
/// and continues with the answers. It is read-only (it changes nothing and is itself the user interaction, so it never goes
/// through approval); it is registered only when the host has an <see cref="IUserQuestionHandler"/>. One call per assistant
/// response is kept by the loop; other tool calls in the same response are discarded and can be re-issued after the answer.
/// </summary>
public sealed class AskUserTool : ITool
{
    public const string Name = "ask_user_question";

    public const int MinOptions = 1;
    public const int MaxOptions = 4;
    public const int MaxHeaderLength = 16;
    public const int MaxLabelLength = 60;
    public const int MaxRecommendedReasonLength = 160;

    public const string OtherLabel = "Other";
    public const string ChatLabel = "Chat about this";
    public const string DiscussLabel = "Discuss this…";
    public const string NextLabel = "Next →";

    public static readonly IReadOnlyList<string> ReservedLabels =
        [OtherLabel, "Type something.", ChatLabel, DiscussLabel, NextLabel];

    private static readonly string Description = BuildDescription(WorkspaceLayout.PromptPath(WorkspaceLayout.MockupsFolder) + "/");

    private static readonly string SchemaJson =
        """
        {"type":"object","properties":{"questions":{"type":"array","minItems":1,"description":"Independent questions for this round.","items":{"type":"object","properties":{"question":{"type":"string","description":"Complete question, or the inferred statement when confirming with one option."},"header":{"type":"string","description":"Short tab label, max 16 chars."},"preview":{"type":"string","description":"Inline markdown above the options (context, current state, design to approve)."},"previewFile":{"type":"string","description":"Workspace-relative file shown above the options (.md inline, others as a link)."},"previewBefore":{"type":"string","description":"Existing workspace-relative \u0027before\u0027 file: the label reads before \u2192 file and only the previewFile\u0027s content is shown."},"multiSelect":{"type":"boolean","default":false,"description":"Allow multiple options; free-text Other adds to them."},"options":{"type":"array","minItems":1,"maxItems":4,"description":"2-4 distinct choices, or 1 \u0022Looks right\u0022 to confirm an inference.","items":{"type":"object","properties":{"label":{"type":"string","description":"1-5 words, max 60 chars."},"description":{"type":"string","description":"Meaning, outcome, or trade-off of this choice."},"preview":{"type":"string","description":"Inline markdown preview (single-select only)."},"previewFile":{"type":"string","description":"Workspace-relative file preview (single-select only)."},"previewBefore":{"type":"string","description":"Existing \u0027before\u0027 file for this option\u0027s previewFile: labelled before \u2192 file and only the previewFile\u0027s content is shown (single-select only)."},"recommendedReason":{"type":"string","description":"Why recommended, max 160 chars, rendered as \u0027Why:\u0027; only on the (Recommended) option."}},"required":["label","description"]}}},"required":["question","header","options"]}}},"required":["questions"]}
        """;

    public AskUserTool(IUserQuestionHandler handler, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        this.handler = handler;
        this.time = time ?? TimeProvider.System;
        Definition = new ToolDefinition(Name, Description, SchemaJson);
    }

    private readonly IUserQuestionHandler handler;
    private readonly TimeProvider time;

    public ToolDefinition Definition { get; }

    public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

    public const string ChatText =
        "The user chose to discuss these questions in chat instead of answering them here. This turn ends here; their reply will arrive as the next user message. Do not assume an answer until it arrives.";

    public const string AskStoppedError = "Question cancelled because the run was stopped";

    public const string DeclinedText = "User declined to answer questions";

    public const string EnvelopePrefix = "User has answered your questions:";

    public const string EnvelopeSuffix = "You can now continue with the user's answers in mind.";

    public const string DiscussInstruction =
        "Do not guess answers to the questions the user wants to discuss first: explain each in plain words (what is being decided and why it matters), then ask it again in a later round.";

    public static string BuildDescription(string mockupsDirectory) =>
        $"""
        Ask the user multiple-choice questions for user-owned decisions (scope, requirements, preferences, irreversible actions) instead of guessing; verify code/spec facts yourself first.

        - The call pauses the run until the user answers in the card, replies in chat (the card is then superseded and that turn ends with their message), or the run is stopped.
        - Sole tool call of the turn: `ask_user_question` cannot share a response, so run lookups and write any `previewFile` (e.g. under `{mockupsDirectory}`) in a prior turn.
        - One call = one round: batch every independent question; put the recommended option first, labelled `(Recommended)`, with `recommendedReason`.
        - 2-4 options, or 1 `"Looks right"` to confirm an inference; never author an `Other`, `Discuss this…` or `Next →` choice — the card adds the Other and Discuss rows and the Next button, and those labels fail validation.
        - A question the user marks for discussion comes back unanswered: never guess — explain it in plain words and re-ask it in a later round.
        - `preview` or `previewFile`, never both; `previewBefore` pairs with `previewFile`; option previews are single-select only.
        - Interview flow, framing, and reply handling: skill `asking-user-questions`.
        """;

    public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        var runStart = time.GetTimestamp();
        var problem = Parse(call.ArgumentsJson, out var questions);
        if (problem is not null)
        {
            return new ToolResult(problem, IsError: true)
            {
                RunElapsed = NonNegative(time.GetElapsedTime(runStart)),
            };
        }

        if (ct.IsCancellationRequested)
        {
            return new ToolResult(AskStoppedError)
            {
                TerminateTurn = true,
                RunElapsed = NonNegative(time.GetElapsedTime(runStart)),
            };
        }

        if (PreviewFileProblem(questions, context.WorkingDirectory) is { } previewProblem)
        {
            return new ToolResult(previewProblem, IsError: true)
            {
                RunElapsed = NonNegative(time.GetElapsedTime(runStart)),
            };
        }

        var beforeWait = NonNegative(time.GetElapsedTime(runStart));
        UserQuestionResponse response;
        try
        {
            // Wait time on the user is intentionally excluded from RunElapsed: only active parse, validation and formatting time count.
            response = await handler
                .AskAsync(new UserQuestionRequest(context.SessionId, context.AgentId, context.AgentName, questions)
                {
                    WorkingDirectory = context.WorkingDirectory,
                }, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new ToolResult(AskStoppedError) { TerminateTurn = true, RunElapsed = beforeWait };
        }
        catch (Exception exception)
        {
            return new ToolResult($"{Name} failed: {exception.Message}", IsError: true) { RunElapsed = beforeWait };
        }

        var afterWaitStart = time.GetTimestamp();
        var formatted = Format(response, questions);
        var totalRun = beforeWait + NonNegative(time.GetElapsedTime(afterWaitStart));
        return formatted with { RunElapsed = totalRun };
    }

    private static TimeSpan NonNegative(TimeSpan elapsed) => elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero;

    /// <summary>An argument refusal in the shared wording: the tool's name, the sentence, and the structure it answers with.</summary>
    private static string Problem(string sentence) => ToolArgumentError.Refusal(Name, sentence);

    /// <summary>Validates the arguments; returns the error text, or null with the questions filled in.</summary>
    internal static string? Parse(string argumentsJson, out IReadOnlyList<UserQuestion> questions)
    {
        questions = [];
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return ToolArgumentError.NotAnObject(Name, ToolArgumentError.KindOf(root.ValueKind));
            }

            if (!root.TryGetProperty("questions", out var array) || array.ValueKind == JsonValueKind.Null)
            {
                return ToolArgumentError.RequiredArgument(Name, "questions");
            }

            if (array.ValueKind != JsonValueKind.Array)
            {
                // Refusal rather than WrongType: this tool has no request struct in ToolStructures, so the shared
                // "cannot convert ... to <declared type>" sentence has no type to name here.
                return Problem("'questions' must be an array");
            }

            var count = array.GetArrayLength();
            if (count == 0)
            {
                return Problem("At least one question is required");
            }

            var list = new List<UserQuestion>(count);
            var seenQuestions = new HashSet<string>(StringComparer.Ordinal);
            var index = 0;
            foreach (var item in array.EnumerateArray())
            {
                index++;
                var problem = ParseQuestion(item, index, out var question);
                if (problem is not null)
                {
                    return problem;
                }

                if (!seenQuestions.Add(question!.Question))
                {
                    return Problem("Question text must be unique within a call");
                }

                list.Add(question);
            }

            for (var questionIndex = 0; questionIndex < list.Count; questionIndex++)
            {
                var question = list[questionIndex];
                if (PreviewProblem($"questions[{questionIndex}]", question.Preview, question.PreviewFile, question.PreviewBefore) is { } questionPreview)
                {
                    return questionPreview;
                }

                for (var optionIndex = 0; optionIndex < question.Options.Count; optionIndex++)
                {
                    var option = question.Options[optionIndex];
                    if (PreviewProblem($"questions[{questionIndex}].options[{optionIndex}]", option.Preview, option.PreviewFile, option.PreviewBefore) is { } optionPreview)
                    {
                        return optionPreview;
                    }
                }
            }

            questions = list;
            return null;
        }
        catch (JsonException exception)
        {
            return ToolArgumentError.NotJson(Name, exception.Message);
        }
    }

    private static string? ParseQuestion(JsonElement item, int index, out UserQuestion? question)
    {
        question = null;
        var at = $"question {index}: ";
        if (item.ValueKind != JsonValueKind.Object)
        {
            return Problem(at + "must be an object");
        }

        if (!TryGetString(item, "question", required: true, out var prompt) || prompt is null)
        {
            return Problem(at + "requires a 'question' string");
        }

        if (!TryGetString(item, "header", required: true, out var header) || header is null)
        {
            return Problem(at + "requires a 'header' string");
        }

        if (header.Length > MaxHeaderLength)
        {
            return Problem(at + $"header is {header.Length} characters; the limit is {MaxHeaderLength}");
        }

        if (!TryGetString(item, "preview", required: false, out var preview)
            || !TryGetString(item, "previewFile", required: false, out var previewFile)
            || !TryGetString(item, "previewBefore", required: false, out var previewBefore))
        {
            return Problem(at + "'preview', 'previewFile' and 'previewBefore' must be strings");
        }

        if (!item.TryGetProperty("options", out var optionsElement) || optionsElement.ValueKind != JsonValueKind.Array)
        {
            return Problem(at + "requires an 'options' array");
        }

        var optionCount = optionsElement.GetArrayLength();
        if (optionCount < MinOptions)
        {
            return Problem($"Each question requires at least {MinOptions} option");
        }

        if (optionCount > MaxOptions)
        {
            return Problem($"Each question accepts at most {MaxOptions} options");
        }

        var options = new List<UserQuestionOption>(optionCount);
        var labels = new HashSet<string>(StringComparer.Ordinal);
        var reserved = new HashSet<string>(ReservedLabels, StringComparer.Ordinal);
        foreach (var option in optionsElement.EnumerateArray())
        {
            if (option.ValueKind != JsonValueKind.Object)
            {
                return Problem(at + "each option must be an object");
            }

            if (!TryGetString(option, "label", required: true, out var label) || label is null)
            {
                return Problem(at + "each option requires a 'label' string");
            }

            if (label.Length > MaxLabelLength)
            {
                return Problem(at + $"option label is {label.Length} characters; the limit is {MaxLabelLength}");
            }

            if (reserved.Contains(label))
            {
                return Problem($"Option label is reserved ({string.Join(", ", ReservedLabels)})");
            }

            if (!labels.Add(label))
            {
                return Problem("Option labels must be unique within a question");
            }

            if (!TryGetString(option, "description", required: true, out var description) || description is null)
            {
                return Problem(at + "each option requires a 'description' string");
            }

            if (!TryGetString(option, "preview", required: false, out var optionPreview)
                || !TryGetString(option, "previewFile", required: false, out var optionPreviewFile)
                || !TryGetString(option, "previewBefore", required: false, out var optionPreviewBefore)
                || !TryGetString(option, "recommendedReason", required: false, out var recommendedReason))
            {
                return Problem(at + "option preview fields and 'recommendedReason' must be strings");
            }

            if (recommendedReason is { Length: > MaxRecommendedReasonLength } reason)
            {
                return Problem(at + $"'recommendedReason' is {reason.Length} characters; the limit is {MaxRecommendedReasonLength}");
            }

            options.Add(new UserQuestionOption(label, description, optionPreview, optionPreviewFile, optionPreviewBefore, recommendedReason));
        }

        var hasMultiSelect = item.TryGetProperty("multiSelect", out var multiElement) && multiElement.ValueKind != JsonValueKind.Null;
        if (hasMultiSelect && multiElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return Problem(at + "'multiSelect' must be a boolean");
        }

        var multiSelect = hasMultiSelect && multiElement.GetBoolean();
        question = new UserQuestion(header, prompt, options, preview, previewFile, previewBefore, multiSelect);
        return null;
    }

    private static bool TryGetString(JsonElement item, string name, bool required, out string? value)
    {
        value = null;
        if (!item.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return !required;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString();
        return true;
    }

    private static string? PreviewProblem(string location, string? preview, string? previewFile, string? previewBefore)
    {
        if (previewBefore is not null && previewFile is null)
        {
            return Problem($"{location}.previewBefore needs previewFile (the after file)");
        }

        if (preview is not null && previewFile is not null)
        {
            return Problem($"set either preview or previewFile on {location}, not both");
        }

        return null;
    }

    /// <summary>Every distinct workspace-relative preview file path with the first location that names it.</summary>
    internal static IReadOnlyList<(string Location, string Path)> PreviewFileSources(IReadOnlyList<UserQuestion> questions)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sources = new List<(string Location, string Path)>();
        for (var questionIndex = 0; questionIndex < questions.Count; questionIndex++)
        {
            var question = questions[questionIndex];
            Add(questionIndex, -1, "previewFile", question.PreviewFile);
            Add(questionIndex, -1, "previewBefore", question.PreviewBefore);
            for (var optionIndex = 0; optionIndex < question.Options.Count; optionIndex++)
            {
                var option = question.Options[optionIndex];
                Add(questionIndex, optionIndex, "previewFile", option.PreviewFile);
                Add(questionIndex, optionIndex, "previewBefore", option.PreviewBefore);
            }
        }

        return sources;

        void Add(int questionIndex, int optionIndex, string field, string? path)
        {
            if (path is null || !seen.Add(path))
            {
                return;
            }

            var location = optionIndex < 0
                ? $"questions[{questionIndex}].{field}"
                : $"questions[{questionIndex}].options[{optionIndex}].{field}";
            sources.Add((location, path));
        }
    }

    private static string? PreviewFileProblem(IReadOnlyList<UserQuestion> questions, string workspace)
    {
        foreach (var (location, path) in PreviewFileSources(questions))
        {
            try
            {
                UserQuestionPreviewFile.Resolve(workspace, path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return Problem($"cannot show {location} ({path}): {exception.Message}. Write the file first, then ask again");
            }
        }

        return null;
    }

    private static ToolResult Format(UserQuestionResponse response, IReadOnlyList<UserQuestion> questions)
    {
        switch (response.Outcome)
        {
            case UserQuestionOutcome.Deferred:
                return new ToolResult(ChatText) { TerminateTurn = true };
            case UserQuestionOutcome.Abandoned:
                return new ToolResult(AskStoppedError) { TerminateTurn = true };
        }

        if (response.Cancelled)
        {
            return new ToolResult(DeclinedText);
        }

        return new ToolResult(BuildQuestionnaireResponse(response, questions));
    }

    /// <summary>The model-facing envelope of an answered questionnaire, aligned with ThinkRail's builder.</summary>
    internal static string BuildQuestionnaireResponse(UserQuestionResponse result, IReadOnlyList<UserQuestion> questions)
    {
        if (result.Cancelled)
        {
            return DeclinedText;
        }

        var segments = new List<string>();
        var declined = new List<string>();
        for (var index = 0; index < questions.Count; index++)
        {
            var question = questions[index];
            UserQuestionAnswer? answer = null;
            for (var answerIndex = 0; answerIndex < result.Answers.Count; answerIndex++)
            {
                if (result.Answers[answerIndex].QuestionIndex == index)
                {
                    answer = result.Answers[answerIndex];
                    break;
                }
            }

            if (answer is not null)
            {
                segments.Add(AnswerSegment(answer));
            }
            else
            {
                declined.Add($"\"{question.Question}\"");
            }
        }

        if (segments.Count == 0)
        {
            return DeclinedText;
        }

        var declinedNote = declined.Count > 0
            ? $" The user declined to answer: {string.Join(", ", declined)}."
            : string.Empty;
        var discussNote = result.Answers.Any(static answer => answer.Kind == UserQuestionAnswerKind.Discuss)
            ? " " + DiscussInstruction
            : string.Empty;
        return $"{EnvelopePrefix} {string.Join(" ", segments)}{declinedNote}{discussNote} {EnvelopeSuffix}";
    }

    private static string AnswerSegment(UserQuestionAnswer answer)
    {
        if (answer.Kind == UserQuestionAnswerKind.Discuss)
        {
            var why = answer.Reason is { } reason ? ": " + DiscussReasonText(reason) : string.Empty;
            var parts = new List<string> { $"\"{answer.Question}\"=(the user wants to discuss this question first{why})" };
            if (!string.IsNullOrEmpty(answer.Notes))
            {
                parts.Add($"user notes: {answer.Notes}");
            }

            return string.Join(". ", parts) + ".";
        }

        var scalar = answer.Kind == UserQuestionAnswerKind.Multi
            ? string.Join(", ", answer.Selected ?? [])
            : answer.Answer ?? "(no answer)";
        var fields = new List<string> { $"\"{answer.Question}\"=\"{scalar}\"" };
        if (answer.Kind == UserQuestionAnswerKind.Multi && !string.IsNullOrEmpty(answer.Answer))
        {
            fields.Add($"user's own answer: \"{answer.Answer}\"");
        }

        if (!string.IsNullOrEmpty(answer.PreviewFile))
        {
            fields.Add($"selected preview: file {(answer.PreviewBefore is { Length: > 0 } before ? before + " → " : string.Empty)}{answer.PreviewFile}");
        }
        else if (!string.IsNullOrEmpty(answer.Preview))
        {
            fields.Add($"selected preview: {answer.Preview}");
        }

        if (!string.IsNullOrEmpty(answer.Notes))
        {
            fields.Add($"user notes: {answer.Notes}");
        }

        return string.Join(". ", fields) + ".";
    }

    internal static string DiscussReasonText(UserQuestionDiscussReason reason) => reason switch
    {
        UserQuestionDiscussReason.Unclear => "the question is unclear to them",
        UserQuestionDiscussReason.Irrelevant => "the question seems not relevant to them",
        _ => "they need more context",
    };
}
