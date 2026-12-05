namespace Forge.Abstractions;

/// <summary>One choice of a <see cref="UserQuestion"/>.</summary>
public sealed record UserQuestionOption(string Label, string? Description = null);

/// <summary>
/// What the user added to one picked option, attached to that option's <paramref name="Label"/> (labels are unique within a
/// question). A note only ever rides along with a pick, so it never names an option the answer does not contain.
/// </summary>
public sealed record UserQuestionOptionNote(string Label, string Text);

/// <summary>
/// One question the agent puts to the user. <paramref name="Id"/> is unique within its request and comes back in the answer;
/// <paramref name="Header"/> is a short label shown as the question's title (at most 24 characters), <paramref name="Prompt"/>
/// the full question, <paramref name="About"/> one plain sentence on what the question is about and why it is being asked.
/// Two to six <paramref name="Options"/>; <paramref name="AllowFreeText"/> adds an "other" text box.
/// For a <paramref name="MultiSelect"/> question <paramref name="MinSelect"/>/<paramref name="MaxSelect"/> bound how many
/// options may be picked (null: at least one, at most all); free text counts as one pick. A single-select question ignores
/// both. Every question may be skipped by the user (see <see cref="UserQuestionAnswer.Skipped"/>).
/// </summary>
public sealed record UserQuestion(
    string Id,
    string Header,
    string Prompt,
    string About,
    IReadOnlyList<UserQuestionOption> Options,
    bool MultiSelect = false,
    bool AllowFreeText = true,
    int? MinSelect = null,
    int? MaxSelect = null);

/// <summary>
/// A batch of one to four questions from one agent. <paramref name="AgentName"/> is shown on the card so the user knows
/// whether the main agent or a sub-agent is asking.
/// </summary>
public sealed record UserQuestionRequest(
    string SessionId,
    string? AgentId,
    string? AgentName,
    IReadOnlyList<UserQuestion> Questions);

/// <summary>Why the user wants to talk about a question before answering it.</summary>
public enum UserQuestionDiscussReason
{
    /// <summary>The question is not clear enough.</summary>
    Unclear,

    /// <summary>The question has nothing to do with the task.</summary>
    Unrelated,

    /// <summary>The user needs more context to answer.</summary>
    NeedsContext,
}

/// <summary>
/// The user chose to discuss a question instead of answering it. <paramref name="Reason"/> and <paramref name="Note"/> (what
/// the user would like explained) are both optional.
/// </summary>
public sealed record UserQuestionDiscussion(UserQuestionDiscussReason? Reason = null, string? Note = null);

/// <summary>
/// The answer to one question: the labels picked (in option order), the free text and the per-option notes, if any.
/// <paramref name="Notes"/> holds one entry per picked option the user added text to (null or empty when none did).
/// <paramref name="Skipped"/> means the user chose not to answer this question while answering others; Selected is then empty
/// and FreeText null. <paramref name="Discussion"/> means the user wants to discuss the question first; Selected is then empty
/// and FreeText null.
/// </summary>
public sealed record UserQuestionAnswer(
    string QuestionId,
    IReadOnlyList<string> Selected,
    string? FreeText = null,
    bool Skipped = false,
    UserQuestionDiscussion? Discussion = null,
    IReadOnlyList<UserQuestionOptionNote>? Notes = null);

public enum UserQuestionOutcome
{
    /// <summary>
    /// The user responded; <see cref="UserQuestionResponse.Answers"/> has one entry per question, each answered, skipped or
    /// (<see cref="UserQuestionAnswer.Discussion"/>) marked for discussion.
    /// </summary>
    Answered,

    /// <summary>The user dismissed the card without answering; the agent should continue on its own judgment.</summary>
    Declined,

    /// <summary>The turn or the session ended while the card was open.</summary>
    Cancelled,
}

public sealed record UserQuestionResponse(UserQuestionOutcome Outcome, IReadOnlyList<UserQuestionAnswer> Answers)
{
    public static UserQuestionResponse Declined { get; } = new(UserQuestionOutcome.Declined, []);

    public static UserQuestionResponse Cancelled { get; } = new(UserQuestionOutcome.Cancelled, []);
}

/// <summary>
/// Interactive side of the <c>ask_user</c> tool, implemented by the UI layer. The call completes when the user answers or
/// dismisses the card; cancelling <paramref name="ct"/> withdraws the card and yields <see cref="UserQuestionOutcome.Cancelled"/>
/// (it does not throw for a cancelled turn, so the tool can report the outcome).
/// </summary>
public interface IUserQuestionHandler
{
    ValueTask<UserQuestionResponse> AskAsync(UserQuestionRequest request, CancellationToken ct);
}
