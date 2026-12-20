using Forge.Abstractions;

namespace Forge.App.Approval;

/// <summary>Remote reply path of the question card: applies validated answers through the same state and rules the UI uses.</summary>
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

        if (answers.Count != Questions.Count)
        {
            error = $"Expected {Questions.Count} answer(s), got {answers.Count}.";
            return false;
        }

        // Validate everything before touching the card, so an invalid request leaves the desktop state unchanged.
        var byId = new Dictionary<string, UserQuestionAnswer>(StringComparer.Ordinal);
        foreach (var answer in answers)
        {
            if (string.IsNullOrWhiteSpace(answer.QuestionId) || !byId.TryAdd(answer.QuestionId, answer))
            {
                error = "Each answer must name a distinct question id.";
                return false;
            }
        }

        foreach (var question in Questions)
        {
            if (!byId.TryGetValue(question.Id, out var answer))
            {
                error = $"Missing answer for question '{question.Id}'.";
                return false;
            }

            if (answer.Discussion is { } discussion)
            {
                if (discussion.Reason is null && string.IsNullOrWhiteSpace(discussion.Note))
                {
                    error = $"Question '{question.Id}' needs a discussion reason or note.";
                    return false;
                }

                if (answer.Selected.Count > 0 || !string.IsNullOrWhiteSpace(answer.FreeText))
                {
                    error = $"Question '{question.Id}' cannot carry picks and a discussion request together.";
                    return false;
                }

                continue;
            }

            if (!question.AllowFreeText && !string.IsNullOrWhiteSpace(answer.FreeText))
            {
                error = $"Question '{question.Id}' does not accept free text.";
                return false;
            }

            var optionLabels = question.Options.Select(static option => option.Label).ToHashSet(StringComparer.Ordinal);
            var picks = 0;
            foreach (var label in answer.Selected)
            {
                if (!optionLabels.Contains(label))
                {
                    error = $"Question '{question.Id}' has no option '{label}'.";
                    return false;
                }

                if (answer.Selected.Count(selected => string.Equals(selected, label, StringComparison.Ordinal)) > 1)
                {
                    error = $"Question '{question.Id}' repeats option '{label}'.";
                    return false;
                }

                picks++;
            }

            var free = !string.IsNullOrWhiteSpace(answer.FreeText);
            if (free)
            {
                picks++;
            }

            if (picks < question.MinSelect || picks > question.MaxSelect)
            {
                error = $"Question '{question.Id}' needs between {question.MinSelect} and {question.MaxSelect} pick(s).";
                return false;
            }

            if (answer.Notes is { Count: > 0 } notes)
            {
                foreach (var note in notes)
                {
                    if (!answer.Selected.Contains(note.Label, StringComparer.Ordinal))
                    {
                        error = $"Question '{question.Id}' has a note for unchosen option '{note.Label}'.";
                        return false;
                    }
                }
            }
        }

        foreach (var question in Questions)
        {
            var answer = byId[question.Id];
            foreach (var option in question.Options)
            {
                option.IsSelected = false;
                option.Note = string.Empty;
            }

            question.IsDiscussing = false;
            question.IsOtherSelected = false;
            question.FreeText = string.Empty;
            question.DiscussNote = string.Empty;
            foreach (var reason in question.Reasons)
            {
                reason.IsSelected = false;
            }

            if (answer.Discussion is { } discussion)
            {
                foreach (var reason in question.Reasons)
                {
                    reason.IsSelected = reason.Reason == discussion.Reason;
                }

                question.DiscussNote = discussion.Note ?? string.Empty;
                question.IsDiscussing = true;
                continue;
            }

            foreach (var label in answer.Selected)
            {
                var option = question.Options.First(candidate => string.Equals(candidate.Label, label, StringComparison.Ordinal));
                option.IsSelected = true;
            }

            if (!string.IsNullOrWhiteSpace(answer.FreeText))
            {
                question.FreeText = answer.FreeText;
            }

            if (answer.Notes is { Count: > 0 } notes)
            {
                foreach (var note in notes)
                {
                    var option = question.Options.FirstOrDefault(candidate => string.Equals(candidate.Label, note.Label, StringComparison.Ordinal));
                    if (option is not null)
                    {
                        option.Note = note.Text;
                    }
                }
            }
        }

        if (!CanSubmit)
        {
            error = "The answers do not satisfy the questions.";
            return false;
        }

        Submit();
        return IsDecided;
    }
}
