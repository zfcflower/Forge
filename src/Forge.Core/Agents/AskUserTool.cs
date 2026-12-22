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
        {
          "type": "object",
          "properties": {
            "questions": {
              "type": "array",
              "minItems": 1,
              "description": "One or more questions to ask.",
              "items": {
                "type": "object",
                "properties": {
                  "question": {
                    "type": "string",
                    "description": "The complete question, ending with a question mark. E.g. \"Which library should we use for date formatting?\""
                  },
                  "header": {
                    "type": "string",
                    "description": "MAX 16 CHARACTERS. Very short chip/tag next to the question, e.g. \"Auth method\"."
                  },
                  "preview": {
                    "type": "string",
                    "description": "Optional markdown shown above the options: what this question is about (the design being approved, the text to confirm, the current state). Not a per-option preview."
                  },
                  "previewFile": {
                    "type": "string",
                    "description": "Optional workspace-relative path of an existing file shown with what this question is about (for example the current state, or the design being approved). Markdown files render inline; other files show their path and an Open file action. Write the file first. Use either preview or previewFile, not both."
                  },
                  "previewBefore": {
                    "type": "string",
                    "description": "Optional workspace-relative path of the 'before' file; with previewFile the pair is shown as before → after."
                  },
                  "multiSelect": {
                    "type": "boolean",
                    "default": false,
                    "description": "Allow multiple selections. The \"Other\" free-text option stays available; its text arrives as an additional answer alongside the checked options."
                  },
                  "options": {
                    "type": "array",
                    "minItems": 1,
                    "maxItems": 4,
                    "description": "2-4 distinct choices; a single option only to confirm an inference (the statement is the question, the option is 'Looks right'). An 'Other' free-text option, a way to discuss the question first, and a Skip escape are added automatically — do NOT author 'Other'-, 'discuss'- or 'ask me differently'-style options.",
                    "items": {
                      "type": "object",
                      "properties": {
                        "label": {
                          "type": "string",
                          "description": "MAX 60 CHARACTERS. The concise (1-5 word) text the user sees and selects."
                        },
                        "description": {
                          "type": "string",
                          "description": "What this option means or what happens if chosen — the trade-off/implication."
                        },
                        "preview": {
                          "type": "string",
                          "description": "Optional markdown preview of this option (a mockup, code snippet, Mermaid diagram or config) shown beside the options. Single-select only. An option may honestly have none."
                        },
                        "previewFile": {
                          "type": "string",
                          "description": "Optional workspace-relative path of an existing file shown as the preview of this option (for example a mockup of this alternative). Markdown files render inline; other files show their path and an Open file action. Write the file first. Use either preview or previewFile, not both."
                        },
                        "previewBefore": {
                          "type": "string",
                          "description": "Optional workspace-relative path of the 'before' file; with previewFile the pair is shown as before → after."
                        },
                        "recommendedReason": {
                          "type": "string",
                          "description": "MAX 160 CHARACTERS. Why you recommend this option — one short sentence, rendered as a 'Why:' line under the option. Set only on the option whose label carries '(Recommended)'."
                        }
                      },
                      "required": ["label", "description"]
                    }
                  }
                },
                "required": ["question", "header", "options"]
              }
            }
          },
          "required": ["questions"]
        }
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
        Ask the user one or more structured, multiple-choice questions during execution, instead of guessing. Use when:
        1. The request is underspecified and you cannot proceed without a concrete decision.
        2. You need a user preference, requirement, or a direction/implementation choice.

        Calling this tool PAUSES EXECUTION until the user answers: the questions render as an interactive card docked above the chat's message box (tabs when there are several), and the user's answers arrive as this tool's result. Do not continue working on the blocked task or assume an answer while the tool is pending. The user answers or skips through the card, or replies in chat instead — then the card is superseded and their free-form reply arrives as the next user message. Notes:
        - Every question also gets an "Other" option with a free-text field and a Discuss button the user presses when a question is unclear, not relevant or needs more context; the user can always Skip the whole questionnaire (you are told they declined). Do NOT author "Other"-, "None of these"-, "ask me differently"-style or escape options yourself (reserved labels are rejected).
        - A question the user marks for discussion comes back with an optional reason and text instead of an answer: do not guess it — explain the question in plain words (what is being decided and why it matters; reconsider whether it is needed at all when the reason is "not relevant") and ask it again in a later round.
        - Give each question 2-4 options. A single option is only for confirming an inference: the inferred statement is the question and the option is "Looks right"; corrections arrive through Other, disagreement through Discuss.
        - Set multiSelect: true when several answers are valid; the user may combine checked options with their own typed answer.
        - Every option needs a concise label (1-5 words) and a description of what it means / its trade-off.
        - If you recommend one option, make it FIRST, append "(Recommended)" to its label, and set its recommendedReason to one short sentence on why you recommend it over the alternatives (shown inline under the option). The user can always type a custom answer, press Discuss on a question, or skip the questionnaire.
        - Use questions[].preview (markdown) for what the question is about — the design being approved, the text to confirm, the current state; it is shown above the options. Use options[].preview for the alternatives you compare (code, mockups, Mermaid diagrams, configs); single-select only; an option may honestly have none.
        - To attach a workspace file instead of pasting it, write the file first (for example under `{mockupsDirectory}`) and reference it with previewFile; markdown files render inline, while other files show their path and an Open file action from the card. Add previewBefore (the current state) with previewFile to show the pair as before → after.
        - One call = one round: ask every question you can ask now in a single call — never split independent questions across back-to-back calls. A question that depends on another question's answer waits for a later round; ask follow-up rounds until no decision is left assumed.
        - Call ask_user_question as the only tool in the assistant response; other tool calls in that response are discarded and can be re-issued after the answer.
        - The user may answer only some questions; unanswered ones are reported as declined.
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
                return "Error: arguments must be a JSON object";
            }

            if (!root.TryGetProperty("questions", out var array) || array.ValueKind != JsonValueKind.Array)
            {
                return "Error: At least one question is required";
            }

            var count = array.GetArrayLength();
            if (count == 0)
            {
                return "Error: At least one question is required";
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
                    return "Error: Question text must be unique within a call";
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
            return $"Error: arguments are invalid: {exception.Message}";
        }
    }

    private static string? ParseQuestion(JsonElement item, int index, out UserQuestion? question)
    {
        question = null;
        var at = $"Error: question {index}: ";
        if (item.ValueKind != JsonValueKind.Object)
        {
            return at + "must be an object";
        }

        if (!TryGetString(item, "question", required: true, out var prompt) || prompt is null)
        {
            return at + "requires a 'question' string";
        }

        if (!TryGetString(item, "header", required: true, out var header) || header is null)
        {
            return at + "requires a 'header' string";
        }

        if (!TryGetString(item, "preview", required: false, out var preview)
            || !TryGetString(item, "previewFile", required: false, out var previewFile)
            || !TryGetString(item, "previewBefore", required: false, out var previewBefore))
        {
            return at + "'preview', 'previewFile' and 'previewBefore' must be strings";
        }

        if (!item.TryGetProperty("options", out var optionsElement) || optionsElement.ValueKind != JsonValueKind.Array)
        {
            return at + "requires an 'options' array";
        }

        var optionCount = optionsElement.GetArrayLength();
        if (optionCount < MinOptions)
        {
            return $"Error: Each question requires at least {MinOptions} option";
        }

        if (optionCount > MaxOptions)
        {
            return $"Error: Each question accepts at most {MaxOptions} options";
        }

        var options = new List<UserQuestionOption>(optionCount);
        var labels = new HashSet<string>(StringComparer.Ordinal);
        var reserved = new HashSet<string>(ReservedLabels, StringComparer.Ordinal);
        foreach (var option in optionsElement.EnumerateArray())
        {
            if (option.ValueKind != JsonValueKind.Object)
            {
                return at + "each option must be an object";
            }

            if (!TryGetString(option, "label", required: true, out var label) || label is null)
            {
                return at + "each option requires a 'label' string";
            }

            if (reserved.Contains(label))
            {
                return $"Error: Option label is reserved ({string.Join(", ", ReservedLabels)})";
            }

            if (!labels.Add(label))
            {
                return "Error: Option labels must be unique within a question";
            }

            if (!TryGetString(option, "description", required: true, out var description) || description is null)
            {
                return at + "each option requires a 'description' string";
            }

            if (!TryGetString(option, "preview", required: false, out var optionPreview)
                || !TryGetString(option, "previewFile", required: false, out var optionPreviewFile)
                || !TryGetString(option, "previewBefore", required: false, out var optionPreviewBefore)
                || !TryGetString(option, "recommendedReason", required: false, out var recommendedReason))
            {
                return at + "option preview fields and 'recommendedReason' must be strings";
            }

            options.Add(new UserQuestionOption(label, description, optionPreview, optionPreviewFile, optionPreviewBefore, recommendedReason));
        }

        var hasMultiSelect = item.TryGetProperty("multiSelect", out var multiElement) && multiElement.ValueKind != JsonValueKind.Null;
        if (hasMultiSelect && multiElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return at + "'multiSelect' must be a boolean";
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
            return $"Error: {location}.previewBefore needs previewFile (the after file)";
        }

        if (preview is not null && previewFile is not null)
        {
            return $"Error: set either preview or previewFile on {location}, not both";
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
                return $"Error: cannot show {location} ({path}): {exception.Message}. Write the file first, then ask again.";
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
