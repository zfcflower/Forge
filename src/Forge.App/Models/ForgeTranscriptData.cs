using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Text;
using Forge.Abstractions;

using Forge.App.Localization;

namespace Forge.App.Models;

/// <summary>
/// One attachment carried by a user message or tool result, already reduced to what the transcript renders:
/// a thumbnail source for images (or the data to decode lazily) and a chip (icon label, name, size) for files.
/// </summary>
public sealed class ForgeMessageAttachment
{
    private ImageSource? _image;
    private bool _imageTried;

    public required string Id { get; init; }
    public required bool IsImage { get; init; }
    public required string Name { get; init; }
    public string MediaType { get; init; } = string.Empty;
    public string MetaText { get; init; } = string.Empty;
    public string? LocalPath { get; init; }
    public string? Base64Data { get; set; }
    public ContentBlock? SourceBlock { get; set; }
    public long MessageSeq { get; set; }
    public int BlockIndex { get; init; } = -1;
    public string? ToolCallId { get; set; }
    internal bool ImageReloadInFlight { get; set; }

    public bool NeedsImageReload =>
        IsImage
        && _image is null
        && !_imageTried
        && string.IsNullOrEmpty(Base64Data)
        && (string.IsNullOrEmpty(LocalPath) || !File.Exists(LocalPath))
        && MessageSeq > 0;

    public void SetLoadedImage(ImageSource? image)
    {
        if (ReferenceEquals(_image, image))
        {
            _imageTried = true;
            return;
        }

        _image?.Dispose();
        _image = image;
        _imageTried = true;
    }

    public ImageSource? CreateThumbnailCopy()
    {
        if (!IsImage)
        {
            return null;
        }

        try
        {
            if (!string.IsNullOrEmpty(LocalPath) && File.Exists(LocalPath))
            {
                return ImageSource.Load(LocalPath);
            }

            if (!string.IsNullOrEmpty(Base64Data))
            {
                return ImageSource.FromEncoded(Convert.FromBase64String(Base64Data));
            }
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        return null;
    }

    public ImageSource? GetImage()
    {
        if (!IsImage)
        {
            return null;
        }

        if (_imageTried)
        {
            return _image;
        }

        _imageTried = true;
        try
        {
            if (!string.IsNullOrEmpty(LocalPath) && File.Exists(LocalPath))
            {
                _image = ImageSource.Load(LocalPath);
            }
            else if (!string.IsNullOrEmpty(Base64Data))
            {
                _image = ImageSource.FromEncoded(Convert.FromBase64String(Base64Data));
            }
            else if (MessageSeq > 0)
            {
                // Keep _imageTried false so an async reload callback can populate it once fetched from SQLite.
                _imageTried = false;
            }
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            _image = null;
        }

        return _image;
    }

    public void ReleaseImage()
    {
        if (_image is { } image)
        {
            _image = null;
            image.Dispose();
        }

        _imageTried = false;
        ImageReloadInFlight = false;
        ReleaseSourceData();
    }

    public void ReleaseSourceData()
    {
        if (MessageSeq > 0 || (!string.IsNullOrEmpty(LocalPath) && File.Exists(LocalPath)))
        {
            Base64Data = null;
            SourceBlock = null;
        }
    }
}

public enum ForgeQuestionState
{
    Pending,
    Answered,
    Declined,
    Cancelled,
    Deferred,
}

/// <summary>Lazy preview content of a question or option, computed once per selected preview source.</summary>
public sealed class ForgeQuestionPreviewState
{
    public string Key { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string ResolvedFile { get; set; } = string.Empty;
    public string ImageDirectory { get; set; } = string.Empty;
    public string MarkdownText { get; set; } = string.Empty;
    public MarkdownDocument? MarkdownDoc { get; set; }
    public bool HasMarkdown => MarkdownDoc is not null;
    public bool HasFile => ResolvedFile.Length > 0;
    public bool HasPreview => HasMarkdown || HasFile;
}

/// <summary>
/// Mutable UI state of one <c>ask_user_question</c> card (live or replayed). Keeps the full multi-question
/// payload, per-question selection/own-answer state and the final response used to complete the waiting tool call.
/// </summary>
public sealed class ForgeQuestionPrompt
{
    public required string RequestId { get; set; }
    public required string SessionId { get; init; }
    public string WorkingDirectory { get; init; } = string.Empty;
    /// <summary>The store seq of the assistant message carrying the <c>ask_user_question</c> call; 0 when unknown.</summary>
    public long MessageSeq { get; init; }
    public required IReadOnlyList<UserQuestion> Questions { get; init; }

    public int ActiveQuestionIndex { get; set; }
    /// <summary>Roving keyboard cursor inside the active question's option list; -1 when the question has no options.</summary>
    public int ActiveOptionIndex { get; set; } = -1;
    public ForgeQuestionState State { get; set; } = ForgeQuestionState.Pending;
    public bool IsReceiptExpanded { get; set; } = true;
    public bool IsDockCollapsed { get; set; }
    private string answerSummary = string.Empty;
    public string? AnswerSummaryKey { get; private set; }

    public string AnswerSummary
    {
        get => AnswerSummaryKey is { } key ? Loc.Instance[key] : answerSummary;
        set
        {
            answerSummary = value ?? string.Empty;
            AnswerSummaryKey = null;
        }
    }

    public void SetAnswerSummaryKey(string key)
    {
        AnswerSummaryKey = key;
        answerSummary = string.Empty;
    }

    public string? ErrorText { get; set; }

    /// <summary>Per-question single-select index (-1 none), checked option set for multi-select, own text.</summary>
    public int[] SingleSelections { get; init; } = [];
    public List<int>[] MultiSelections { get; init; } = [];
    public string[] OwnAnswers { get; init; } = [];
    public bool[] IncludeOwnAnswer { get; init; } = [];

    public string?[] Notes { get; init; } = [];
    public UserQuestionAnswerKind[] AnswerKinds { get; init; } = [];

    public bool[] IsDiscussing { get; init; } = [];
    public int[] DiscussReasonMasks { get; init; } = [];
    public string[] DiscussNotes { get; init; } = [];
    public string[][] OptionNotes { get; init; } = [];
    public bool[] PreviewExpanded { get; init; } = [];
    public bool[] ReceiptOptionsOpen { get; init; } = [];
    public bool[] ReceiptQuestionDeclined { get; init; } = [];
    public bool[] ReceiptQuestionDiscuss { get; init; } = [];
    public string[] ReceiptSelectedText { get; init; } = [];
    public string[] ReceiptOwnAnswer { get; init; } = [];
    public string[] ReceiptDiscussReason { get; init; } = [];
    public TextEditor?[] OwnAnswerEditors { get; init; } = [];
    public TextEditor?[] DiscussNoteEditors { get; init; } = [];
    public TextEditor?[][] OptionNoteEditors { get; init; } = [];
    public ForgeQuestionPreviewState QuestionPreview { get; } = new();
    public ForgeQuestionPreviewState OptionPreview { get; } = new();

    public static ForgeQuestionPrompt Create(UserQuestionRequest request, string requestId)
    {
        var count = request.Questions.Count;
        var prompt = new ForgeQuestionPrompt
        {
            RequestId = requestId,
            SessionId = request.SessionId,
            WorkingDirectory = request.WorkingDirectory,
            MessageSeq = request.MessageSeq,
            Questions = request.Questions,
            SingleSelections = new int[count],
            MultiSelections = new List<int>[count],
            OwnAnswers = new string[count],
            IncludeOwnAnswer = new bool[count],
            Notes = new string?[count],
            AnswerKinds = new UserQuestionAnswerKind[count],
            IsDiscussing = new bool[count],
            DiscussReasonMasks = new int[count],
            DiscussNotes = new string[count],
            OptionNotes = new string[count][],
            PreviewExpanded = new bool[count],
            ReceiptOptionsOpen = new bool[count],
            ReceiptQuestionDeclined = new bool[count],
            ReceiptQuestionDiscuss = new bool[count],
            ReceiptSelectedText = new string[count],
            ReceiptOwnAnswer = new string[count],
            ReceiptDiscussReason = new string[count],
            OwnAnswerEditors = new TextEditor?[count],
            DiscussNoteEditors = new TextEditor?[count],
            OptionNoteEditors = new TextEditor?[count][],
        };

        prompt.ActiveOptionIndex = count > 0 && request.Questions[0].Options.Count > 0 ? 0 : -1;
        for (var i = 0; i < count; i++)
        {
            prompt.SingleSelections[i] = -1;
            prompt.MultiSelections[i] = [];
            prompt.OwnAnswers[i] = string.Empty;
            prompt.Notes[i] = null;
            prompt.DiscussNotes[i] = string.Empty;
            prompt.OptionNotes[i] = new string[request.Questions[i].Options.Count];
            prompt.OptionNoteEditors[i] = new TextEditor?[request.Questions[i].Options.Count];
            prompt.ReceiptSelectedText[i] = string.Empty;
            prompt.ReceiptOwnAnswer[i] = string.Empty;
            prompt.ReceiptDiscussReason[i] = string.Empty;
        }

        return prompt;
    }

    public void SelectSingle(int optionIndex)
    {
        if (State != ForgeQuestionState.Pending || ActiveQuestionIndex < 0 || ActiveQuestionIndex >= Questions.Count)
        {
            return;
        }

        SingleSelections[ActiveQuestionIndex] = optionIndex;
        IncludeOwnAnswer[ActiveQuestionIndex] = false;
        AnswerKinds[ActiveQuestionIndex] = UserQuestionAnswerKind.Option;
        IsDiscussing[ActiveQuestionIndex] = false;
        DiscussReasonMasks[ActiveQuestionIndex] = 0;
        ErrorText = null;
    }

    public void ToggleMulti(int optionIndex)
    {
        if (State != ForgeQuestionState.Pending || ActiveQuestionIndex < 0 || ActiveQuestionIndex >= Questions.Count)
        {
            return;
        }

        var list = MultiSelections[ActiveQuestionIndex];
        if (!list.Remove(optionIndex))
        {
            list.Add(optionIndex);
            list.Sort();
        }

        AnswerKinds[ActiveQuestionIndex] = UserQuestionAnswerKind.Multi;
        IsDiscussing[ActiveQuestionIndex] = false;
        DiscussReasonMasks[ActiveQuestionIndex] = 0;
        ErrorText = null;
    }

    public void SetOwnAnswer(string text)
    {
        if (State != ForgeQuestionState.Pending || ActiveQuestionIndex < 0 || ActiveQuestionIndex >= Questions.Count)
        {
            return;
        }

        var value = text ?? string.Empty;
        OwnAnswers[ActiveQuestionIndex] = value;
        if (!string.IsNullOrWhiteSpace(value))
        {
            IncludeOwnAnswer[ActiveQuestionIndex] = true;
            IsDiscussing[ActiveQuestionIndex] = false;
            DiscussReasonMasks[ActiveQuestionIndex] = 0;
            var question = Questions[ActiveQuestionIndex];
            if (question.MultiSelect)
            {
                AnswerKinds[ActiveQuestionIndex] = UserQuestionAnswerKind.Multi;
            }
            else
            {
                SingleSelections[ActiveQuestionIndex] = -1;
                AnswerKinds[ActiveQuestionIndex] = UserQuestionAnswerKind.Custom;
            }
        }
        else
        {
            IncludeOwnAnswer[ActiveQuestionIndex] = false;
        }

        ErrorText = null;
    }

    public bool IsOtherSelected(int questionIndex)
    {
        if (questionIndex < 0 || questionIndex >= Questions.Count || !IncludeOwnAnswer[questionIndex])
        {
            return false;
        }

        return Questions[questionIndex].MultiSelect || !string.IsNullOrWhiteSpace(OwnAnswers[questionIndex]);
    }

    public void ToggleMultiOwn()
    {
        if (State != ForgeQuestionState.Pending || ActiveQuestionIndex < 0 || ActiveQuestionIndex >= Questions.Count)
        {
            return;
        }

        if (!Questions[ActiveQuestionIndex].MultiSelect)
        {
            return;
        }

        IncludeOwnAnswer[ActiveQuestionIndex] = !IncludeOwnAnswer[ActiveQuestionIndex];
        if (IncludeOwnAnswer[ActiveQuestionIndex])
        {
            IsDiscussing[ActiveQuestionIndex] = false;
            DiscussReasonMasks[ActiveQuestionIndex] = 0;
        }

        AnswerKinds[ActiveQuestionIndex] = UserQuestionAnswerKind.Multi;
        ErrorText = null;
    }

    public void ToggleDiscuss(int questionIndex)
    {
        if (State != ForgeQuestionState.Pending || questionIndex < 0 || questionIndex >= Questions.Count)
        {
            return;
        }

        IsDiscussing[questionIndex] = !IsDiscussing[questionIndex];
        if (IsDiscussing[questionIndex])
        {
            AnswerKinds[questionIndex] = UserQuestionAnswerKind.Discuss;
        }

        ErrorText = null;
    }

    public void SetDiscussReason(int questionIndex, UserQuestionDiscussReason reason, bool selected)
    {
        if (questionIndex < 0 || questionIndex >= Questions.Count)
        {
            return;
        }

        var bit = 1 << (int)reason;
        DiscussReasonMasks[questionIndex] = selected
            ? bit
            : DiscussReasonMasks[questionIndex] & ~bit;
        if (selected && !IsDiscussing[questionIndex])
        {
            IsDiscussing[questionIndex] = true;
            AnswerKinds[questionIndex] = UserQuestionAnswerKind.Discuss;
        }
    }

    public void SetOptionNote(int questionIndex, int optionIndex, string? note)
    {
        if (questionIndex < 0 || questionIndex >= Questions.Count || optionIndex < 0 ||
            optionIndex >= Questions[questionIndex].Options.Count)
        {
            return;
        }

        OptionNotes[questionIndex][optionIndex] = note ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(note))
        {
            IsDiscussing[questionIndex] = false;
        }
    }

    public void SetDiscussNote(int questionIndex, string? note)
    {
        if (questionIndex >= 0 && questionIndex < Questions.Count)
        {
            DiscussNotes[questionIndex] = note ?? string.Empty;
        }
    }

    public void EnsureOptionSelected(int optionIndex)
    {
        if (State != ForgeQuestionState.Pending || ActiveQuestionIndex < 0 || ActiveQuestionIndex >= Questions.Count)
        {
            return;
        }

        var question = Questions[ActiveQuestionIndex];
        if (optionIndex < 0 || optionIndex >= question.Options.Count)
        {
            return;
        }

        if (question.MultiSelect)
        {
            if (!MultiSelections[ActiveQuestionIndex].Contains(optionIndex))
            {
                ToggleMulti(optionIndex);
            }
            else
            {
                AnswerKinds[ActiveQuestionIndex] = UserQuestionAnswerKind.Multi;
                IsDiscussing[ActiveQuestionIndex] = false;
                DiscussReasonMasks[ActiveQuestionIndex] = 0;
                ErrorText = null;
            }
        }
        else
        {
            SelectSingle(optionIndex);
        }

        ActiveOptionIndex = optionIndex;
    }

    public void ResetOptionCursor(int questionIndex)
    {
        if (questionIndex < 0 || questionIndex >= Questions.Count || Questions[questionIndex].Options.Count == 0)
        {
            ActiveOptionIndex = -1;
            return;
        }

        var options = Questions[questionIndex].Options;
        if (Questions[questionIndex].MultiSelect)
        {
            var selected = MultiSelections[questionIndex];
            ActiveOptionIndex = selected.Count > 0 && selected[0] >= 0 && selected[0] < options.Count ? selected[0] : 0;
        }
        else
        {
            var selected = SingleSelections[questionIndex];
            ActiveOptionIndex = selected >= 0 && selected < options.Count ? selected : 0;
        }
    }

    public bool HasAnyAnswer()
    {
        for (var i = 0; i < Questions.Count; i++)
        {
            if (HasAnswer(i))
            {
                return true;
            }
        }

        return false;
    }

    public bool HasAnswer(int questionIndex)
    {
        if (questionIndex < 0 || questionIndex >= Questions.Count)
        {
            return false;
        }

        if (IsDiscussing.Length > questionIndex && IsDiscussing[questionIndex])
        {
            return true;
        }

        if (Questions[questionIndex].MultiSelect)
        {
            return MultiSelections[questionIndex].Count > 0 ||
                   (IncludeOwnAnswer[questionIndex] && !string.IsNullOrWhiteSpace(OwnAnswers[questionIndex]));
        }

        return SingleSelections[questionIndex] >= 0 ||
               (IncludeOwnAnswer[questionIndex] && !string.IsNullOrWhiteSpace(OwnAnswers[questionIndex]));
    }

    public UserQuestionAnswer[] BuildAnswers()
    {
        var answers = new List<UserQuestionAnswer>(Questions.Count);
        for (var i = 0; i < Questions.Count; i++)
        {
            if (!HasAnswer(i))
            {
                continue;
            }

            var question = Questions[i];
            if (IsDiscussing[i])
            {
                var mask = DiscussReasonMasks[i];
                UserQuestionDiscussReason? reason = (mask & 1) != 0
                    ? UserQuestionDiscussReason.Unclear
                    : (mask & 2) != 0
                        ? UserQuestionDiscussReason.Irrelevant
                        : (mask & 4) != 0
                            ? UserQuestionDiscussReason.Context
                            : null;
                var discussNote = DiscussNotes.Length > i ? DiscussNotes[i].Trim() : string.Empty;
                answers.Add(new UserQuestionAnswer(
                    QuestionIndex: i,
                    Question: question.Question,
                    Kind: UserQuestionAnswerKind.Discuss,
                    Notes: discussNote.Length > 0 ? discussNote : null,
                    Reason: reason));
                continue;
            }

            var own = OwnAnswers[i]?.Trim() ?? string.Empty;
            if (question.MultiSelect)
            {
                var selected = new List<string>(MultiSelections[i].Count);
                var notes = new List<string>();
                foreach (var idx in MultiSelections[i])
                {
                    if (idx < 0 || idx >= question.Options.Count)
                    {
                        continue;
                    }

                    var option = question.Options[idx];
                    selected.Add(option.Label);
                    var optionNote = OptionNotes[i].Length > idx ? OptionNotes[i][idx] : string.Empty;
                    if (!string.IsNullOrWhiteSpace(optionNote))
                    {
                        notes.Add(DisplayLabel(option.Label) + ": " + optionNote.Trim());
                    }
                }

                answers.Add(new UserQuestionAnswer(
                    QuestionIndex: i,
                    Question: question.Question,
                    Kind: UserQuestionAnswerKind.Multi,
                    Answer: own.Length > 0 && IncludeOwnAnswer[i] ? own : null,
                    Selected: selected,
                    Notes: notes.Count > 0 ? string.Join('\n', notes) : null));
            }
            else if (own.Length > 0 && IncludeOwnAnswer[i])
            {
                answers.Add(new UserQuestionAnswer(
                    QuestionIndex: i,
                    Question: question.Question,
                    Kind: UserQuestionAnswerKind.Custom,
                    Answer: own));
            }
            else
            {
                var idx = SingleSelections[i];
                var option = idx >= 0 && idx < question.Options.Count ? question.Options[idx] : null;
                var note = idx >= 0 && OptionNotes[i].Length > idx ? OptionNotes[i][idx] : string.Empty;
                answers.Add(new UserQuestionAnswer(
                    QuestionIndex: i,
                    Question: question.Question,
                    Kind: UserQuestionAnswerKind.Option,
                    Answer: option?.Label,
                    Notes: string.IsNullOrWhiteSpace(note) ? null : note,
                    Preview: option?.Preview,
                    PreviewFile: option?.PreviewFile,
                    PreviewBefore: option?.PreviewBefore));
            }
        }

        return answers.ToArray();
    }

    internal static string DisplayLabel(string label)
    {
        var trimmed = label.TrimEnd();
        const string suffix = "(recommended)";
        return trimmed.Length >= suffix.Length &&
               trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
               trimmed[..^suffix.Length].TrimEnd() is { Length: > 0 } text
            ? text
            : label;
    }

    public void MarkAnswered(UserQuestionResponse response)
    {
        State = response.Outcome switch
        {
            UserQuestionOutcome.Answered when response.Cancelled || response.Answers.Count == 0 => ForgeQuestionState.Declined,
            UserQuestionOutcome.Answered => ForgeQuestionState.Answered,
            UserQuestionOutcome.Deferred => ForgeQuestionState.Deferred,
            _ => ForgeQuestionState.Cancelled,
        };
        if (response.Outcome == UserQuestionOutcome.Deferred)
        {
            SetAnswerSummaryKey("questions.receipt.deferredSummary");
        }
        else if (response.Outcome == UserQuestionOutcome.Abandoned || response.Cancelled)
        {
            SetAnswerSummaryKey("questions.receipt.unansweredCancelled");
        }
        else if (response.Answers.Count == 0)
        {
            SetAnswerSummaryKey("questions.receipt.declinedAnswer");
        }
        else
        {
            AnswerSummary = SummarizeResponse(response);
        }
        ApplyReceiptAnswers(response);
    }

    public void MarkDeclined(string? reason = null)
    {
        State = ForgeQuestionState.Declined;
        if (string.IsNullOrWhiteSpace(reason))
        {
            SetAnswerSummaryKey("questions.receipt.declinedAnswer");
        }
        else
        {
            AnswerSummary = reason;
        }

        for (var i = 0; i < ReceiptQuestionDeclined.Length; i++)
        {
            ReceiptQuestionDeclined[i] = true;
        }
    }

    public void MarkCancelled()
    {
        State = ForgeQuestionState.Cancelled;
        SetAnswerSummaryKey("questions.transcript.cancelled");
    }

    private void ApplyReceiptAnswers(UserQuestionResponse response)
    {
        if (response.Outcome == UserQuestionOutcome.Deferred)
        {
            for (var i = 0; i < ReceiptQuestionDiscuss.Length; i++)
            {
                ReceiptQuestionDiscuss[i] = true;
            }

            return;
        }

        if (response.Answers.Count == 0)
        {
            for (var i = 0; i < ReceiptQuestionDeclined.Length; i++)
            {
                ReceiptQuestionDeclined[i] = true;
            }

            return;
        }

        for (var q = 0; q < Questions.Count && q < ReceiptQuestionDeclined.Length; q++)
        {
            UserQuestionAnswer? match = null;
            for (var a = 0; a < response.Answers.Count; a++)
            {
                if (response.Answers[a].QuestionIndex == q)
                {
                    match = response.Answers[a];
                    break;
                }
            }

            if (match is null)
            {
                ReceiptQuestionDeclined[q] = true;
                continue;
            }

            if (match.Kind == UserQuestionAnswerKind.Discuss)
            {
                ReceiptQuestionDiscuss[q] = true;
                ReceiptDiscussReason[q] = match.Reason switch
                {
                    UserQuestionDiscussReason.Unclear => Loc.Instance["questions.discussReason.unclear"],
                    UserQuestionDiscussReason.Irrelevant => Loc.Instance["questions.discussReason.irrelevant"],
                    UserQuestionDiscussReason.Context => Loc.Instance["questions.discussReason.context"],
                    _ => string.Empty,
                };
                ReceiptOwnAnswer[q] = (match.Notes ?? string.Empty).Trim();
                continue;
            }

            if (!string.IsNullOrEmpty(match.Notes))
            {
                Notes[q] = match.Notes;
            }

            if (match.Kind == UserQuestionAnswerKind.Multi)
            {
                ReceiptSelectedText[q] = match.Selected is { Count: > 0 }
                    ? string.Join(", ", match.Selected.Select(DisplayLabel))
                    : string.Empty;
                ReceiptOwnAnswer[q] = match.Answer ?? string.Empty;
            }
            else if (match.Kind == UserQuestionAnswerKind.Custom)
            {
                ReceiptOwnAnswer[q] = match.Answer ?? string.Empty;
            }
            else
            {
                ReceiptSelectedText[q] = match.Answer is { Length: > 0 } selected
                    ? DisplayLabel(selected)
                    : string.Empty;
            }
        }
    }

    public static string SummarizeResponse(UserQuestionResponse response)
    {
        if (response.Outcome == UserQuestionOutcome.Deferred)
        {
            return Loc.Instance["questions.receipt.deferredSummary"];
        }

        if (response.Outcome == UserQuestionOutcome.Abandoned || response.Cancelled)
        {
            return Loc.Instance["questions.receipt.unansweredCancelled"];
        }

        if (response.Answers.Count == 0)
        {
            return Loc.Instance["questions.receipt.declinedAnswer"];
        }

        var sb = new System.Text.StringBuilder(96);
        for (var i = 0; i < response.Answers.Count; i++)
        {
            var answer = response.Answers[i];
            if (i > 0)
            {
                sb.Append('；');
            }

            sb.Append(answer.Kind switch
            {
                UserQuestionAnswerKind.Option or UserQuestionAnswerKind.Custom => answer.Answer ?? string.Empty,
                UserQuestionAnswerKind.Multi => answer.Selected is { Count: > 0 }
                    ? string.Join("、", answer.Selected)
                    : answer.Answer ?? string.Empty,
                UserQuestionAnswerKind.Discuss => Loc.Instance["questions.receipt.discussPrefix"] + (answer.Notes ?? string.Empty),
                _ => answer.Answer ?? string.Empty,
            });
        }

        return SingleLine(sb.ToString(), 160);
    }

    public static string SingleLine(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder(Math.Min(maxChars + 1, text.Length));
        var lastSpace = false;
        for (var i = 0; i < text.Length && sb.Length < maxChars; i++)
        {
            var c = text[i];
            if (c is '\r' or '\n' or '\t')
            {
                if (!lastSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    lastSpace = true;
                }

                continue;
            }

            sb.Append(c);
            lastSpace = c == ' ';
        }

        var result = sb.ToString().Trim();
        return text.Length > maxChars && result.Length >= maxChars
            ? result + "…"
            : result;
    }
}

/// <summary>One background job as shown in the transcript strip/drawer and the bottom jobs panel.</summary>
public sealed class ForgeBackgroundJobItem
{
    public required string JobId { get; init; }
    public string Kind { get; init; } = "shell";
    public string Description { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public string OwnerSessionId { get; init; } = string.Empty;
    public string? AgentId { get; init; }
    public string? CallId { get; init; }
    public long Sequence { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public BackgroundJobState State { get; set; } = BackgroundJobState.Running;
    public TimeSpan Elapsed { get; set; }
    public string? Tail { get; set; }
    public string? Body { get; set; }
    public bool IsError { get; set; }
    public bool IsRunning => State == BackgroundJobState.Running;
    public bool IsFinished => State != BackgroundJobState.Running;

    private TimeSpan _elapsedTextFor;
    private string? _elapsedText;

    /// <summary>Cached compact duration (old BackgroundJobViewModel.ElapsedText), refreshed only when elapsed moves.</summary>
    public string ElapsedText
    {
        get
        {
            if (_elapsedText is null || _elapsedTextFor != Elapsed)
            {
                _elapsedTextFor = Elapsed;
                _elapsedText = Forge.App.Backend.ForgeTranscriptMapper.FormatElapsed(Elapsed.TotalSeconds);
            }

            return _elapsedText;
        }
    }
}
