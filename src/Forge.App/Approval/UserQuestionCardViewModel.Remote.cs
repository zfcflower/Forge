using Forge.Abstractions;

namespace Forge.App.Approval;

/// <summary>Remote reply path of the question card: applies validated ThinkRail-shaped answers through the same state and rules the UI uses.</summary>
internal sealed partial class UserQuestionCardViewModel
{
    internal bool TrySubmitAnswers(IReadOnlyList<UserQuestionAnswer> answers, out string error)
    {
        ArgumentNullException.ThrowIfNull(answers);
        error = string.Empty;
        if (IsDecided)
        {
            error = "The question card is already resolved.";
            return false;
        }

        if (answers.Count == 0)
        {
            error = "No answers were provided.";
            return false;
        }

        // Validate everything before touching the card, so an invalid request leaves the desktop state unchanged.
        var byIndex = new Dictionary<int, UserQuestionAnswer>();
        foreach (var answer in answers)
        {
            if (answer.QuestionIndex < 0 || answer.QuestionIndex >= Questions.Count)
            {
                error = $"Question index {answer.QuestionIndex} is out of range.";
                return false;
            }

            if (!byIndex.TryAdd(answer.QuestionIndex, answer))
            {
                error = $"Question index {answer.QuestionIndex} was answered more than once.";
                return false;
            }

            var question = Questions[answer.QuestionIndex];
            if (!ValidateAnswer(question, answer, out error))
            {
                return false;
            }
        }

        foreach (var question in Questions)
        {
            question.ResetState();
        }

        foreach (var (index, answer) in byIndex)
        {
            Questions[index].ApplyAnswer(answer);
        }

        if (!CanSubmit)
        {
            error = "The answers do not satisfy the questions.";
            return false;
        }

        Submit();
        return IsDecided;
    }

    private static bool ValidateAnswer(QuestionItemViewModel question, UserQuestionAnswer answer, out string error)
    {
        error = string.Empty;
        var id = answer.QuestionIndex;
        switch (answer.Kind)
        {
            case UserQuestionAnswerKind.Discuss:
                if (answer.Selected is { Count: > 0 } || !string.IsNullOrWhiteSpace(answer.Answer))
                {
                    error = $"Question {id} cannot carry picks and a discussion request together.";
                    return false;
                }

                return true;

            case UserQuestionAnswerKind.Option:
                if (question.MultiSelect)
                {
                    error = $"Question {id} is multi-select; use kind 'multi'.";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(answer.Answer)
                    || !question.Options.Any(option => string.Equals(option.Label, answer.Answer, StringComparison.Ordinal)))
                {
                    error = $"Question {id} has no option '{answer.Answer}'.";
                    return false;
                }

                if (answer.Selected is { Count: > 0 })
                {
                    error = $"Question {id} option answer cannot carry 'selected'.";
                    return false;
                }

                return true;

            case UserQuestionAnswerKind.Custom:
                if (question.MultiSelect)
                {
                    error = $"Question {id} is multi-select; use kind 'multi'.";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(answer.Answer))
                {
                    error = $"Question {id} custom answer needs non-empty text.";
                    return false;
                }

                if (answer.Selected is { Count: > 0 })
                {
                    error = $"Question {id} custom answer cannot carry 'selected'.";
                    return false;
                }

                return true;

            case UserQuestionAnswerKind.Multi:
                if (!question.MultiSelect)
                {
                    error = $"Question {id} is single-select; use kind 'option' or 'custom'.";
                    return false;
                }

                var selected = answer.Selected ?? [];
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var label in selected)
                {
                    if (!question.Options.Any(option => string.Equals(option.Label, label, StringComparison.Ordinal)))
                    {
                        error = $"Question {id} has no option '{label}'.";
                        return false;
                    }

                    if (!seen.Add(label))
                    {
                        error = $"Question {id} repeats option '{label}'.";
                        return false;
                    }
                }

                if (selected.Count == 0 && string.IsNullOrWhiteSpace(answer.Answer))
                {
                    error = $"Question {id} needs at least one selected option or an own answer.";
                    return false;
                }

                return true;

            default:
                error = $"Question {id} has an unknown answer kind.";
                return false;
        }
    }
}
