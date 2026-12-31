namespace Forge.Abstractions;

/// <summary>
/// One choice of a <see cref="UserQuestion"/>. <paramref name="Description"/> carries what the choice means or its
/// trade-off; <paramref name="Preview"/> (markdown) or <paramref name="PreviewFile"/> (+ optional <paramref name="PreviewBefore"/>
/// for a before → after pair) shows the alternative; <paramref name="RecommendedReason"/> is the short inline "Why:" line.
/// </summary>
public sealed record UserQuestionOption(
    string Label,
    string Description,
    string? Preview = null,
    string? PreviewFile = null,
    string? PreviewBefore = null,
    string? RecommendedReason = null);

/// <summary>
/// One question the agent puts to the user. <paramref name="Header"/> is the short tab/chip title (at most 16 characters);
/// <paramref name="Question"/> is the complete question; <paramref name="Preview"/> (markdown) or <paramref name="PreviewFile"/>
/// (+ optional <paramref name="PreviewBefore"/>) is the subject shown above the options (markdown files render inline; other
/// files show their path as a link that opens them). One to four
/// <paramref name="Options"/>; <paramref name="MultiSelect"/> allows several checked options plus the additive Other answer.
/// </summary>
public sealed record UserQuestion(
    string Header,
    string Question,
    IReadOnlyList<UserQuestionOption> Options,
    string? Preview = null,
    string? PreviewFile = null,
    string? PreviewBefore = null,
    bool MultiSelect = false);

/// <summary>
/// A batch of questions from one agent. <paramref name="AgentName"/> is shown on the card so the user knows whether the
/// main agent or another agent is asking.
/// </summary>
public sealed record UserQuestionRequest(
    string SessionId,
    string? AgentId,
    string? AgentName,
    IReadOnlyList<UserQuestion> Questions)
{
    /// <summary>The workspace root the call ran in; preview files are resolved and checked against it.</summary>
    public string WorkingDirectory { get; init; } = string.Empty;

    /// <summary>
    /// The seq the store gave the assistant message carrying the <c>ask_user_question</c> call; 0 when the host has no
    /// store. The transcript card binds to the same seq the replayed tool call maps under.
    /// </summary>
    public long MessageSeq { get; init; }
}

/// <summary>Why the user wants to talk about a question before answering it.</summary>
public enum UserQuestionDiscussReason
{
    /// <summary>The question is unclear to the user.</summary>
    Unclear,

    /// <summary>The question seems not relevant to the user.</summary>
    Irrelevant,

    /// <summary>The user needs more context.</summary>
    Context,
}

public enum UserQuestionAnswerKind
{
    /// <summary>One authored option was picked (single-select).</summary>
    Option,

    /// <summary>The user typed their own answer (single-select).</summary>
    Custom,

    /// <summary>Several authored options were checked, optionally with an additive own answer.</summary>
    Multi,

    /// <summary>The user marked the question for discussion first instead of answering it.</summary>
    Discuss,
}

/// <summary>
/// The answer to one question. <paramref name="QuestionIndex"/> identifies the asked question; <paramref name="Question"/>
/// keeps its text. <paramref name="Answer"/> is the label (option), own text (custom), additive own text (multi) or null;
/// <paramref name="Selected"/> lists the checked labels for a multi-select question; <paramref name="Notes"/> carries the
/// per-option notes (one <c>label: note</c> line each for multi) or the discussion text; <paramref name="Preview"/> /
/// <paramref name="PreviewFile"/> / <paramref name="PreviewBefore"/> echo the picked option's preview path or markdown.
/// </summary>
public sealed record UserQuestionAnswer(
    int QuestionIndex,
    string Question,
    UserQuestionAnswerKind Kind,
    string? Answer = null,
    IReadOnlyList<string>? Selected = null,
    string? Notes = null,
    string? Preview = null,
    string? PreviewFile = null,
    string? PreviewBefore = null,
    UserQuestionDiscussReason? Reason = null);

public enum UserQuestionOutcome
{
    /// <summary>
    /// The user responded with the answers in <see cref="UserQuestionResponse.Answers"/>. A response with
    /// <see cref="UserQuestionResponse.Declined"/> semantics (declined from a remote client, or nothing answered) reads as
    /// declined.
    /// </summary>
    Answered,

    /// <summary>
    /// The user replied in chat instead of answering: the card is superseded and the turn ends so their message starts next.
    /// </summary>
    Deferred,

    /// <summary>The run or session was stopped while the card was open.</summary>
    Abandoned,
}

public sealed record UserQuestionResponse(UserQuestionOutcome Outcome, IReadOnlyList<UserQuestionAnswer> Answers, bool Cancelled = false)
{
    public static UserQuestionResponse Declined { get; } = new(UserQuestionOutcome.Answered, [], Cancelled: true);

    public static UserQuestionResponse Deferred { get; } = new(UserQuestionOutcome.Deferred, []);

    public static UserQuestionResponse Abandoned { get; } = new(UserQuestionOutcome.Abandoned, [], Cancelled: true);
}

/// <summary>
/// Interactive side of the <c>ask_user_question</c> tool, implemented by the UI layer. The call completes when the user
/// answers the card, replies in chat (deferred), a remote client declines it (declined), or the run stops (abandoned);
/// cancelling <paramref name="ct"/>
/// withdraws the card and yields <see cref="UserQuestionOutcome.Abandoned"/> (it does not throw for a cancelled turn, so the
/// tool can report the outcome).
/// </summary>
public interface IUserQuestionHandler
{
    ValueTask<UserQuestionResponse> AskAsync(UserQuestionRequest request, CancellationToken ct);
}
