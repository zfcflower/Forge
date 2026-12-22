using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.ViewModels;
using ZLogger;

namespace Forge.App.Approval;

/// <summary>
/// The preview of a question or of one option: markdown text or a workspace file path (+ optional before path for a
/// before → after pair). Markdown files render inline; other files show their path and an Open action. It owns the Open
/// command so the card does not know how the shell opens a file tab.
/// </summary>
internal sealed class QuestionPreviewViewModel : NotifyingObject
{
    private readonly string resolvedFile;

    private QuestionPreviewViewModel(string? markdown, string? file, string? resolvedFile, string? before, Action<string>? openFile)
    {
        MarkdownText = markdown ?? string.Empty;
        this.resolvedFile = resolvedFile ?? string.Empty;
        IsFile = !string.IsNullOrWhiteSpace(file);
        Title = IsFile
            ? !string.IsNullOrWhiteSpace(before) ? $"{before} → {file}" : file!
            : string.Empty;
        HasRenderableMarkdown = MarkdownText.Trim().Length > 0;
        CanExpand = HasRenderableMarkdown && (MarkdownText.Length > 700 || MarkdownText.Contains("```mermaid", StringComparison.OrdinalIgnoreCase));
        OpenCommand = new RelayCommand(
            () =>
            {
                if (this.resolvedFile.Length > 0)
                {
                    openFile?.Invoke(this.resolvedFile);
                }
            },
            () => this.resolvedFile.Length > 0);
    }

    public static QuestionPreviewViewModel Empty { get; } = new(null, null, null, null, null);

    public bool HasPreview => HasRenderableMarkdown || IsFile;

    public bool IsFile { get; }

    public bool HasRenderableMarkdown { get; }

    public string MarkdownText { get; }

    public string Title { get; }

    public bool CanExpand { get; }

    public RelayCommand OpenCommand { get; }

    internal static QuestionPreviewViewModel Create(
        string? preview,
        string? previewFile,
        string? previewBefore,
        string? workspace,
        Action<string>? openFile)
    {
        if (!string.IsNullOrWhiteSpace(previewFile))
        {
            var markdown = string.Empty;
            var resolved = string.Empty;
            if (!string.IsNullOrWhiteSpace(workspace))
            {
                try
                {
                    resolved = UserQuestionPreviewFile.Resolve(workspace, previewFile);
                    if (IsMarkdownPath(resolved))
                    {
                        markdown = ReadMarkdownFile(resolved);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    AppLogs.Approval.ZLogWarning($"question preview file '{previewFile}' was not read: {exception.Message}");
                }
            }

            return new QuestionPreviewViewModel(markdown, previewFile, resolved, previewBefore, openFile);
        }

        return string.IsNullOrWhiteSpace(preview)
            ? Empty
            : new QuestionPreviewViewModel(preview, null, null, null, openFile);
    }

    private static bool IsMarkdownPath(string path) =>
        path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".mdx", StringComparison.OrdinalIgnoreCase);

    private static string ReadMarkdownFile(string path)
    {
        try
        {
            // Previews are a card affordance, not a file reader: cap the read so a huge markdown file cannot stall the UI thread.
            const long MaxPreviewBytes = 256 * 1024;
            return new FileInfo(path).Length <= MaxPreviewBytes ? File.ReadAllText(path) : string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            AppLogs.Approval.ZLogWarning($"question preview file '{path}' was not read: {exception.Message}");
            return string.Empty;
        }
    }
}

/// <summary>One option row of a question; selection and note state belong to the card.</summary>
internal sealed class QuestionOptionViewModel : NotifyingObject
{
    private readonly QuestionItemViewModel owner;
    private bool isSelected;
    private string note = string.Empty;
    private bool isNoteEditing;
    private bool isCursor;

    public QuestionOptionViewModel(QuestionItemViewModel owner, UserQuestionOption option)
    {
        this.owner = owner;
        Option = option;
        var recommendation = SplitRecommended(option.Label);
        DisplayLabel = recommendation.Text;
        IsRecommended = recommendation.Recommended || !string.IsNullOrWhiteSpace(option.RecommendedReason);
        RecommendedReason = option.RecommendedReason?.Trim() ?? string.Empty;
        Description = option.Description ?? string.Empty;
        Preview = QuestionPreviewViewModel.Create(option.Preview, option.PreviewFile, option.PreviewBefore, owner.Workspace, path => owner.OpenFile(path));
        OpenNoteCommand = new RelayCommand(OpenNote);
        EditNoteCommand = new RelayCommand(OpenNote);
    }

    public UserQuestionOption Option { get; }

    public string Label => Option.Label;

    public string DisplayLabel { get; }

    public string Description { get; }

    public bool HasDescription => Description.Length > 0;

    public bool IsRecommended { get; }

    public string RecommendedReason { get; }

    public bool HasRecommendedReason => RecommendedReason.Length > 0;

    public QuestionPreviewViewModel Preview { get; }

    public bool HasPreview => Preview.HasPreview;

    public bool IsMulti => owner.MultiSelect;

    public bool IsSingle => !owner.MultiSelect;

    /// <summary>The keyboard/roving cursor sits on this row (or Other); the preview pane follows it.</summary>
    public bool IsCursor
    {
        get => isCursor;
        internal set
        {
            if (Set(ref isCursor, value))
            {
                owner.OnCursorChanged();
            }
        }
    }

    public bool IsSelected
    {
        get => isSelected;
        set
        {
            if (!owner.SetOptionSelected(this, value))
            {
                OnPropertyChanged();
            }
        }
    }

    public bool ShowsNoteSlot => isSelected;

    public bool ShowNoteAdd => isSelected && !isNoteEditing && note.Trim().Length == 0;

    public bool ShowNoteSaved => isSelected && !isNoteEditing && note.Trim().Length > 0;

    public bool ShowNoteEditor => isSelected && isNoteEditing;

    public string Note
    {
        get => note;
        set
        {
            if (!Set(ref note, value ?? string.Empty))
            {
                return;
            }

            OnPropertyChanged(nameof(ShowNoteAdd));
            OnPropertyChanged(nameof(ShowNoteSaved));
            OnPropertyChanged(nameof(HasNote));
        }
    }

    public bool HasNote => note.Trim().Length > 0;

    public bool IsNoteEditing
    {
        get => isNoteEditing;
        internal set
        {
            if (Set(ref isNoteEditing, value))
            {
                OnPropertyChanged(nameof(ShowNoteAdd));
                OnPropertyChanged(nameof(ShowNoteSaved));
                OnPropertyChanged(nameof(ShowNoteEditor));
            }
        }
    }

    public RelayCommand OpenNoteCommand { get; }

    public RelayCommand EditNoteCommand { get; }

    internal QuestionItemViewModel Owner => owner;

    internal void FinishNote() => owner.FinishNote(this);

    public string NoteButtonLabel => QuestionsStrings.QuestionsNoteAddLabel(DisplayLabel);

    public string NoteEditLabel => QuestionsStrings.QuestionsNoteEditLabel(DisplayLabel);

    public string NoteEditorLabel => QuestionsStrings.QuestionsNoteLabel(DisplayLabel);

    internal void SetSelectedSilently(bool value)
    {
        if (isSelected == value)
        {
            return;
        }

        isSelected = value;
        if (!value)
        {
            isNoteEditing = false;
        }

        OnPropertyChanged(nameof(IsSelected));
        OnPropertyChanged(nameof(ShowsNoteSlot));
        OnPropertyChanged(nameof(ShowNoteAdd));
        OnPropertyChanged(nameof(ShowNoteSaved));
        OnPropertyChanged(nameof(ShowNoteEditor));
        OnPropertyChanged(nameof(HasNote));
    }

    internal void RefreshLanguage()
    {
        OnPropertyChanged(nameof(NoteButtonLabel));
        OnPropertyChanged(nameof(NoteEditLabel));
        OnPropertyChanged(nameof(NoteEditorLabel));
    }

    private void OpenNote() => owner.OpenNote(this);

    internal static (string Text, bool Recommended) SplitRecommended(string label)
    {
        var trimmed = label.TrimEnd();
        const string Suffix = "(recommended)";
        return trimmed.Length >= Suffix.Length
            && trimmed.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase)
            && trimmed[..^Suffix.Length].TrimEnd() is { Length: > 0 } text
            ? (text, true)
            : (label, false);
    }
}

/// <summary>One "why discuss" chip: at most one is on, and none is fine.</summary>
internal sealed class DiscussReasonViewModel : NotifyingObject
{
    private readonly QuestionItemViewModel owner;
    private readonly string labelKey;
    private bool isSelected;

    public DiscussReasonViewModel(QuestionItemViewModel owner, UserQuestionDiscussReason reason, string labelKey)
    {
        this.owner = owner;
        this.labelKey = labelKey;
        Reason = reason;
    }

    public UserQuestionDiscussReason Reason { get; }

    public string Label => Loc.Instance[labelKey];

    internal void RefreshLanguage() => OnPropertyChanged(nameof(Label));

    public bool IsSelected
    {
        get => isSelected;
        set
        {
            if (Set(ref isSelected, value))
            {
                owner.OnReasonChanged(this);
            }
        }
    }

    internal void SetSilently(bool value)
    {
        if (isSelected != value)
        {
            isSelected = value;
            OnPropertyChanged(nameof(IsSelected));
        }
    }
}

/// <summary>
/// One question of the docked card: prompt, optional preview, single/multi options with notes, the additive Other row, and
/// the optional discuss request. The answer model ports ThinkRail's questionnaire state.
/// </summary>
internal sealed class QuestionItemViewModel : NotifyingObject
{
    private readonly UserQuestionCardViewModel card;
    private string freeText = string.Empty;
    private string discussNote = string.Empty;
    private bool updating;
    private bool otherSelected;
    private bool discussing;
    private bool isCurrent;
    private bool previewExpanded;
    private int cursor;
    private bool otherCursor;
    private int ordinal;

    public QuestionItemViewModel(UserQuestion question, int ordinal, UserQuestionCardViewModel card)
    {
        this.card = card;
        this.ordinal = ordinal;
        Header = question.Header ?? string.Empty;
        Prompt = question.Question;
        PreviewText = question.Preview;
        PreviewFile = question.PreviewFile;
        PreviewBefore = question.PreviewBefore;
        MultiSelect = question.MultiSelect;
        Options = [.. question.Options.Select(option => new QuestionOptionViewModel(this, option))];
        Reasons =
        [
            new(this, UserQuestionDiscussReason.Unclear, QuestionsStrings.Keys.QuestionsDiscussReasonUnclear),
            new(this, UserQuestionDiscussReason.Irrelevant, QuestionsStrings.Keys.QuestionsDiscussReasonIrrelevant),
            new(this, UserQuestionDiscussReason.Context, QuestionsStrings.Keys.QuestionsDiscussReasonContext),
        ];
        Preview = QuestionPreviewViewModel.Create(question.Preview, question.PreviewFile, question.PreviewBefore, card.Workspace, path => card.OpenFile?.Invoke(path));
        HasOptionPreviews = !MultiSelect && Options.Any(static option => option.HasPreview);
        SelectCommand = new RelayCommand(() => card.SelectQuestion(this));
        ToggleDiscussCommand = new RelayCommand(() => IsDiscussing = !IsDiscussing);
        ToggleOtherCommand = new RelayCommand(ToggleOther);
        TogglePreviewCommand = new RelayCommand(() => PreviewExpanded = !PreviewExpanded);
        if (Options.Count > 0)
        {
            Options[0].IsCursor = true;
        }
    }

    public int Index => ordinal;

    public string Header { get; }

    public string Prompt { get; }

    public string? PreviewText { get; }

    public string? PreviewFile { get; }

    public string? PreviewBefore { get; }

    public bool MultiSelect { get; }

    public bool IsSingleSelect => !MultiSelect;

    public IReadOnlyList<QuestionOptionViewModel> Options { get; }

    public IReadOnlyList<DiscussReasonViewModel> Reasons { get; }

    public QuestionPreviewViewModel Preview { get; }

    public bool HasPreview => Preview.HasPreview;

    public bool HasOptionPreviews { get; }

    public string Workspace => card.Workspace;

    internal void OpenFile(string path) => card.OpenFile?.Invoke(path);

    public string TabLabel => Header.Trim().Length > 0 ? Header : QuestionsStrings.QuestionsTabQuestion(ordinal + 1);

    public RelayCommand SelectCommand { get; }

    public RelayCommand ToggleDiscussCommand { get; }

    public RelayCommand ToggleOtherCommand { get; }

    public RelayCommand TogglePreviewCommand { get; }

    public bool IsCurrent
    {
        get => isCurrent;
        internal set => Set(ref isCurrent, value);
    }

    /// <summary>True once the question derives an answer (a pick, own text, or a discuss mark); empty discuss counts.</summary>
    public bool IsAnswered => HasAnswer;

    public bool HasAnswer =>
        discussing
        || (MultiSelect
            ? Options.Any(static option => option.IsSelected) || (otherSelected && HasFreeText)
            : (otherSelected && HasFreeText) || Options.Any(static option => option.IsSelected));

    public bool ChipAnswered => HasAnswer && !discussing;

    public bool ChipDiscuss => discussing;

    public string OtherToggleLabel => IsOtherSelected ? QuestionsStrings.QuestionsOwnExclude : QuestionsStrings.QuestionsOwnInclude;

    private bool HasFreeText => !string.IsNullOrWhiteSpace(freeText);

    /// <summary>The Other row is active; typing sets it, and a multi-select question can uncheck it without losing its text.</summary>
    public bool IsOtherSelected
    {
        get => otherSelected;
        set
        {
            if (updating || otherSelected == value)
            {
                if (!updating)
                {
                    OnPropertyChanged();
                }

                return;
            }

            SetOther(value, clearOptions: value && !MultiSelect);
            if (value)
            {
                ClearDiscussionMark();
            }

            RefreshState();
            card.OnAnswerChanged();
        }
    }

    public string FreeText
    {
        get => freeText;
        set
        {
            var next = value ?? string.Empty;
            if (!Set(ref freeText, next))
            {
                return;
            }

            if (HasFreeText)
            {
                if (!otherSelected)
                {
                    SetOther(true, clearOptions: !MultiSelect);
                }

                ClearDiscussionMark();
            }
            else if (otherSelected)
            {
                SetOther(false, clearOptions: false);
            }

            RefreshState();
            card.OnAnswerChanged();
        }
    }

    public bool IsDiscussing
    {
        get => discussing;
        set
        {
            if (updating || discussing == value)
            {
                return;
            }

            discussing = value;
            if (value)
            {
                CloseAllNoteEditors();
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(IsAnswered));
            OnPropertyChanged(nameof(ChipAnswered));
            OnPropertyChanged(nameof(ChipDiscuss));
            RefreshState();
            card.OnAnswerChanged();
        }
    }

    public string DiscussNote
    {
        get => discussNote;
        set
        {
            if (Set(ref discussNote, value ?? string.Empty))
            {
                card.OnAnswerChanged();
            }
        }
    }

    public bool PreviewExpanded
    {
        get => previewExpanded;
        set
        {
            if (Set(ref previewExpanded, value))
            {
                OnPropertyChanged(nameof(PreviewMaxHeight));
                OnPropertyChanged(nameof(PreviewToggleText));
            }
        }
    }

    public double PreviewMaxHeight => PreviewExpanded ? 100000 : 240;

    public string PreviewToggleText => PreviewExpanded ? QuestionsStrings.QuestionsPreviewShowLess : QuestionsStrings.QuestionsPreviewShowAll;

    public bool CanExpandPreview => Preview.CanExpand;

    public int CursorIndex
    {
        get => cursor;
        internal set
        {
            var changed = Set(ref cursor, value);
            if (changed || otherCursor)
            {
                otherCursor = false;
                UpdateOptionCursors();
            }
        }
    }

    public QuestionOptionViewModel? CursorOption =>
        !otherCursor && cursor >= 0 && cursor < Options.Count ? Options[cursor] : null;

    internal void SetCursor(QuestionOptionViewModel option)
    {
        for (var index = 0; index < Options.Count; index++)
        {
            if (ReferenceEquals(Options[index], option))
            {
                CursorIndex = index;
                return;
            }
        }
    }

    /// <summary>Focus moved to the Other row: the preview pane falls back to the picked option, or none when Other is the answer.</summary>
    internal void SetOtherCursor()
    {
        if (otherCursor)
        {
            return;
        }

        otherCursor = true;
        UpdateOptionCursors();
        OnCursorChanged();
    }

    private void UpdateOptionCursors()
    {
        for (var index = 0; index < Options.Count; index++)
        {
            Options[index].IsCursor = !otherCursor && index == cursor;
        }
    }

    /// <summary>The option whose preview the pane shows: the cursor option, the picked option while Other has focus, or none while Other is the answer.</summary>
    public QuestionOptionViewModel? PreviewPaneOption
    {
        get
        {
            if (!HasOptionPreviews)
            {
                return null;
            }

            if (IsSingleSelect && otherSelected && HasFreeText)
            {
                return null;
            }

            return CursorOption ?? Options.FirstOrDefault(static option => option.IsSelected);
        }
    }

    public QuestionPreviewViewModel PreviewPaneSource => PreviewPaneOption?.Preview ?? QuestionPreviewViewModel.Empty;

    public string PreviewPaneTitle => PreviewPaneOption is { } option
        ? QuestionsStrings.QuestionsPreviewLabel(option.DisplayLabel)
        : string.Empty;

    public bool HasPreviewPaneContent => PreviewPaneOption is { HasPreview: true };

    internal void RefreshLanguage()
    {
        OnPropertyChanged(nameof(TabLabel));
        OnPropertyChanged(nameof(PreviewToggleText));
        OnPropertyChanged(nameof(OtherToggleLabel));
        foreach (var reason in Reasons)
        {
            reason.RefreshLanguage();
        }

        foreach (var option in Options)
        {
            option.RefreshLanguage();
        }
    }

    internal bool SetOptionSelected(QuestionOptionViewModel option, bool value)
    {
        if (updating)
        {
            return false;
        }

        if (!MultiSelect)
        {
            if (!value)
            {
                // A radio choice cannot be unchecked by clicking it again.
                return false;
            }

            var from = Options.FirstOrDefault(static candidate => candidate.IsSelected)
                ?? Options.FirstOrDefault(static candidate => candidate.Note.Trim().Length > 0);
            var carried = from is not null && !ReferenceEquals(from, option) && from.Note.Trim().Length > 0
                ? from.Note
                : null;
            updating = true;
            try
            {
                foreach (var candidate in Options)
                {
                    if (!ReferenceEquals(candidate, option))
                    {
                        candidate.SetSelectedSilently(false);
                    }
                }

                if (otherSelected)
                {
                    otherSelected = false;
                    OnPropertyChanged(nameof(IsOtherSelected));
                }

                option.SetSelectedSilently(true);
                if (carried is not null && option.Note.Trim().Length == 0)
                {
                    from!.Note = string.Empty;
                    option.Note = carried;
                }
            }
            finally
            {
                updating = false;
            }
        }
        else
        {
            option.SetSelectedSilently(value);
        }

        ClearDiscussionMark();
        if (value)
        {
            CursorIndex = OptionsIndex(option);
        }
        else
        {
            option.IsNoteEditing = false;
        }

        RefreshState();
        card.OnAnswerChanged();
        return true;
    }

    internal void OpenNote(QuestionOptionViewModel option)
    {
        if (!option.IsSelected)
        {
            if (!SetOptionSelected(option, true))
            {
                return;
            }
        }

        ClearDiscussionMark();
        CloseAllNoteEditors(except: option);
        option.IsNoteEditing = true;
        CursorIndex = OptionsIndex(option);
        RefreshState();
        card.OnAnswerChanged();
    }

    internal void FinishNote(QuestionOptionViewModel option)
    {
        option.IsNoteEditing = false;
        card.OnAnswerChanged();
    }

    internal void ToggleOther()
    {
        if (MultiSelect)
        {
            IsOtherSelected = !IsOtherSelected;
        }
    }

    internal void OnReasonChanged(DiscussReasonViewModel changedReason)
    {
        if (updating)
        {
            return;
        }

        if (changedReason.IsSelected)
        {
            foreach (var other in Reasons)
            {
                if (!ReferenceEquals(other, changedReason))
                {
                    other.SetSilently(false);
                }
            }

            if (!discussing)
            {
                discussing = true;
                CloseAllNoteEditors();
                OnPropertyChanged(nameof(IsDiscussing));
                OnPropertyChanged(nameof(ChipAnswered));
                OnPropertyChanged(nameof(ChipDiscuss));
            }
        }

        OnPropertyChanged(nameof(IsAnswered));
        OnPropertyChanged(nameof(ChipAnswered));
        OnPropertyChanged(nameof(ChipDiscuss));
        RefreshState();
        card.OnAnswerChanged();
    }

    internal void OnCursorChanged()
    {
        OnPropertyChanged(nameof(PreviewPaneOption));
        OnPropertyChanged(nameof(PreviewPaneSource));
        OnPropertyChanged(nameof(PreviewPaneTitle));
        OnPropertyChanged(nameof(HasPreviewPaneContent));
    }

    private int OptionsIndex(QuestionOptionViewModel option)
    {
        for (var index = 0; index < Options.Count; index++)
        {
            if (ReferenceEquals(Options[index], option))
            {
                return index;
            }
        }

        return 0;
    }

    private void CloseAllNoteEditors(QuestionOptionViewModel? except = null)
    {
        foreach (var option in Options)
        {
            if (!ReferenceEquals(option, except))
            {
                option.IsNoteEditing = false;
            }
        }
    }

    private void SetOther(bool value, bool clearOptions)
    {
        if (otherSelected == value)
        {
            return;
        }

        if (value && clearOptions)
        {
            updating = true;
            try
            {
                foreach (var option in Options)
                {
                    option.SetSelectedSilently(false);
                }
            }
            finally
            {
                updating = false;
            }
        }

        otherSelected = value;
        OnPropertyChanged(nameof(IsOtherSelected));
        OnPropertyChanged(nameof(OtherToggleLabel));
    }

    private void ClearDiscussionMark()
    {
        if (!discussing)
        {
            return;
        }

        discussing = false;
        OnPropertyChanged(nameof(IsDiscussing));
        OnPropertyChanged(nameof(IsAnswered));
        OnPropertyChanged(nameof(ChipAnswered));
        OnPropertyChanged(nameof(ChipDiscuss));
    }

    private void RefreshState()
    {
        OnPropertyChanged(nameof(IsAnswered));
        OnPropertyChanged(nameof(HasAnswer));
        OnPropertyChanged(nameof(ChipAnswered));
        OnPropertyChanged(nameof(ChipDiscuss));
        OnPropertyChanged(nameof(PreviewPaneOption));
        OnPropertyChanged(nameof(PreviewPaneSource));
        OnPropertyChanged(nameof(PreviewPaneTitle));
        OnPropertyChanged(nameof(HasPreviewPaneContent));
    }

    /// <summary>The ThinkRail-shaped answer of this question, or null while unanswered.</summary>
    internal UserQuestionAnswer? ToAnswer()
    {
        var baseIndex = ordinal;
        if (discussing)
        {
            var reason = Reasons.FirstOrDefault(static item => item.IsSelected)?.Reason;
            var note = string.IsNullOrWhiteSpace(discussNote) ? null : discussNote.Trim();
            return new UserQuestionAnswer(baseIndex, Prompt, UserQuestionAnswerKind.Discuss, Reason: reason, Notes: note);
        }

        if (MultiSelect)
        {
            var selected = Options.Where(static option => option.IsSelected).Select(static option => option.Label).ToArray();
            var custom = otherSelected && HasFreeText ? freeText.Trim() : null;
            if (selected.Length == 0 && custom is null)
            {
                return null;
            }

            var noteLines = new List<string>();
            foreach (var option in Options)
            {
                if (!option.IsSelected)
                {
                    continue;
                }

                var note = option.Note.Trim();
                if (note.Length > 0)
                {
                    noteLines.Add(option.DisplayLabel + ": " + note);
                }
            }

            return new UserQuestionAnswer(
                baseIndex,
                Prompt,
                UserQuestionAnswerKind.Multi,
                Answer: custom,
                Selected: selected,
                Notes: noteLines.Count > 0 ? string.Join("\n", noteLines) : null);
        }

        if (otherSelected && HasFreeText)
        {
            return new UserQuestionAnswer(baseIndex, Prompt, UserQuestionAnswerKind.Custom, Answer: freeText.Trim());
        }

        var picked = Options.FirstOrDefault(static option => option.IsSelected);
        if (picked is null)
        {
            return null;
        }

        var pickedNote = picked.Note.Trim();
        return new UserQuestionAnswer(
            baseIndex,
            Prompt,
            UserQuestionAnswerKind.Option,
            Answer: picked.Label,
            Notes: pickedNote.Length > 0 ? pickedNote : null,
            Preview: picked.Option.Preview,
            PreviewFile: picked.Option.PreviewFile,
            PreviewBefore: picked.Option.PreviewBefore);
    }

    internal void ResetState()
    {
        updating = true;
        try
        {
            foreach (var option in Options)
            {
                option.SetSelectedSilently(false);
                option.Note = string.Empty;
                option.IsNoteEditing = false;
            }

            foreach (var reason in Reasons)
            {
                reason.SetSilently(false);
            }

            freeText = string.Empty;
            discussNote = string.Empty;
            otherSelected = false;
            discussing = false;
            otherCursor = false;
        }
        finally
        {
            updating = false;
        }

        UpdateOptionCursors();
        OnPropertyChanged(nameof(FreeText));
        OnPropertyChanged(nameof(DiscussNote));
        OnPropertyChanged(nameof(IsOtherSelected));
        OnPropertyChanged(nameof(OtherToggleLabel));
        OnPropertyChanged(nameof(IsDiscussing));
        RefreshState();
    }

    internal void ApplyAnswer(UserQuestionAnswer answer)
    {
        ResetState();
        switch (answer.Kind)
        {
            case UserQuestionAnswerKind.Discuss:
                foreach (var reason in Reasons)
                {
                    if (answer.Reason is { } target && reason.Reason == target)
                    {
                        reason.SetSilently(true);
                    }
                }

                discussing = true;
                discussNote = answer.Notes ?? string.Empty;
                break;
            case UserQuestionAnswerKind.Option:
                if (answer.Answer is { Length: > 0 } answerLabel)
                {
                    var option = Options.FirstOrDefault(candidate => string.Equals(candidate.Label, answerLabel, StringComparison.Ordinal));
                    if (option is not null)
                    {
                        option.SetSelectedSilently(true);
                        option.Note = answer.Notes ?? string.Empty;
                    }
                }

                break;
            case UserQuestionAnswerKind.Custom:
                otherSelected = true;
                freeText = answer.Answer ?? string.Empty;
                break;
            case UserQuestionAnswerKind.Multi:
                foreach (var label in answer.Selected ?? [])
                {
                    var option = Options.FirstOrDefault(candidate => string.Equals(candidate.Label, label, StringComparison.Ordinal));
                    option?.SetSelectedSilently(true);
                }

                if (!string.IsNullOrWhiteSpace(answer.Answer))
                {
                    otherSelected = true;
                    freeText = answer.Answer;
                }

                if (!string.IsNullOrEmpty(answer.Notes))
                {
                    foreach (var line in answer.Notes.Split('\n'))
                    {
                        var separator = line.IndexOf(": ", StringComparison.Ordinal);
                        if (separator <= 0)
                        {
                            continue;
                        }

                        var noteLabel = line[..separator].Trim();
                        var text = line[(separator + 2)..];
                        var option = Options.FirstOrDefault(candidate =>
                            string.Equals(candidate.DisplayLabel, noteLabel, StringComparison.Ordinal)
                            || string.Equals(candidate.Label, noteLabel, StringComparison.Ordinal));
                        if (option is not null)
                        {
                            option.Note = text;
                        }
                    }
                }

                break;
        }

        OnPropertyChanged(nameof(FreeText));
        OnPropertyChanged(nameof(DiscussNote));
        OnPropertyChanged(nameof(IsOtherSelected));
        OnPropertyChanged(nameof(OtherToggleLabel));
        OnPropertyChanged(nameof(IsDiscussing));
        RefreshState();
    }
}

/// <summary>
/// An <c>ask_user_question</c> card. It is docked above the session's composer (not in the approval overlay): Submit completes
/// it as <see cref="ApprovalCardDecision.Allow"/> with <see cref="Response"/> set, Skip as a denial (declined), a composer
/// reply supersedes it (<see cref="ApprovalCardDecision.Superseded"/>), and a withdrawal (turn cancelled, session released,
/// shutdown) completes it as <see cref="ApprovalCardDecision.Withdrawn"/> (abandoned).
/// </summary>
internal sealed partial class UserQuestionCardViewModel : ApprovalCardViewModel
{
    private readonly string agentName;
    private UserQuestionResponse? response;
    private QuestionItemViewModel current;
    private int waitingCount;
    private bool isCollapsed;
    private bool nudgeVisible;

    public UserQuestionCardViewModel(UserQuestionRequest request, string sessionTitle)
        : base("ask:" + Guid.NewGuid().ToString("N"), request.SessionId, sessionTitle, DateTimeOffset.UtcNow)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Questions.Count == 0)
        {
            throw new ArgumentException("A question card needs at least one question.", nameof(request));
        }

        Workspace = request.WorkingDirectory;
        agentName = string.IsNullOrWhiteSpace(request.AgentName) ? "main" : request.AgentName;
        Questions = [.. request.Questions.Select((question, index) => new QuestionItemViewModel(question, index, this))];
        current = Questions[0];
        current.IsCurrent = true;
        DismissCommand = new RelayCommand(Dismiss, () => !IsDecided);
        NextCommand = new RelayCommand(Next, () => !IsDecided && HasNext);
        SubmitCommand = new RelayCommand(Submit, () => CanSubmit);
        ToggleCollapseCommand = new RelayCommand(() => IsCollapsed = !IsCollapsed);
        AttachLanguageChanged(OnLanguageChanged);
    }

    public string Workspace { get; }

    public IReadOnlyList<QuestionItemViewModel> Questions { get; }

    public QuestionItemViewModel Current => current;

    public int CurrentIndex => IndexOfCurrent();

    public bool HasMultipleQuestions => Questions.Count > 1;

    public RelayCommand SubmitCommand { get; }

    public RelayCommand DismissCommand { get; }

    public RelayCommand NextCommand { get; }

    public RelayCommand ToggleCollapseCommand { get; }

    public bool HasNext => IndexOfCurrent() < Questions.Count - 1;

    public bool ShowsNext => HasNext;

    public bool ShowsSubmit => !HasNext;

    public bool CanSubmit => !IsDecided && HasAnyAnswer;

    public bool HasAnyAnswer => Questions.Any(static question => question.IsAnswered);

    public bool IsCollapsed
    {
        get => isCollapsed;
        set
        {
            if (Set(ref isCollapsed, value))
            {
                OnPropertyChanged(nameof(CollapseLabel));
            }
        }
    }

    public string CollapseLabel => IsCollapsed ? QuestionsStrings.QuestionsDockExpand : QuestionsStrings.QuestionsDockCollapse;

    /// <summary>Raised by the card when a submit gesture had nothing answered ("Choose an option first").</summary>
    public bool NudgeVisible
    {
        get => nudgeVisible;
        private set => Set(ref nudgeVisible, value);
    }

    public string NudgeText => QuestionsStrings.QuestionsCardNeedsChoice;

    public string HintText
    {
        get
        {
            var question = current;
            var parts = new List<string>
            {
                QuestionsStrings.QuestionsHintMove,
                current.MultiSelect ? QuestionsStrings.QuestionsHintToggle : QuestionsStrings.QuestionsHintSelect,
                QuestionsStrings.QuestionsHintNote,
                QuestionsStrings.QuestionsHintDiscuss("D"),
                QuestionsStrings.QuestionsHintSubmit("Ctrl+Enter"),
            };
            if (HasMultipleQuestions)
            {
                parts.Add(QuestionsStrings.QuestionsHintQuestions);
            }

            parts.Add(QuestionsStrings.QuestionsHintSkip("Shift+Esc"));
            parts.Add(QuestionsStrings.QuestionsHintEscape);
            return string.Join(" ", parts);
        }
    }

    public string AgentName => agentName;

    public string WaitingText => waitingCount > 0 ? QuestionsStrings.QuestionsCardWaiting(waitingCount) : string.Empty;

    public int WaitingCount
    {
        get => waitingCount;
        internal set
        {
            if (SetAndNotify(ref waitingCount, value, nameof(HasWaiting)))
            {
                OnPropertyChanged(nameof(WaitingText));
            }
        }
    }

    public bool HasWaiting => waitingCount > 0;

    /// <summary>The answers once the user submitted; null before.</summary>
    public UserQuestionResponse? Response => response;

    /// <summary>Set by the session workspace: whether the card may claim focus (the composer has no draft).</summary>
    public Func<bool>? CanClaimFocus { get; set; }

    /// <summary>Set by the session workspace: returns keyboard focus to the composer after a card answer.</summary>
    public Action? FocusComposer { get; set; }

    /// <summary>Set by the shell: opens a preview file in the workspace's preview tab.</summary>
    public Action<string>? OpenFile { get; set; }

    /// <summary>Set by the session workspace: focuses the docked card (transcript stub click).</summary>
    public Action? FocusQuestion { get; set; }

    /// <summary>A withdrawal is abandoned/stopped, not a refusal: the waiter tells the model which one it was.</summary>
    protected override ApprovalCardOutcome WithdrawalOutcome => new(ApprovalCardDecision.Withdrawn);

    internal void SelectQuestion(QuestionItemViewModel question)
    {
        if (ReferenceEquals(current, question))
        {
            return;
        }

        current.IsCurrent = false;
        current = question;
        current.IsCurrent = true;
        IsCollapsed = false;
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(CurrentIndex));
        OnPropertyChanged(nameof(HintText));
        RaiseStepChanged();
    }

    internal void SelectPage(int index)
    {
        if (index >= 0 && index < Questions.Count)
        {
            SelectQuestion(Questions[index]);
        }
    }

    internal void MovePage(int delta)
    {
        var index = IndexOfCurrent() + delta;
        if (index >= 0 && index < Questions.Count)
        {
            SelectQuestion(Questions[index]);
        }
    }

    internal bool IsFirstPage => IndexOfCurrent() == 0;

    internal bool IsLastPage => IndexOfCurrent() == Questions.Count - 1;

    /// <summary>Submit gesture: sends every answered question, leaving the others reported as declined.</summary>
    internal bool AttemptSubmit()
    {
        if (IsDecided)
        {
            return false;
        }

        if (!HasAnyAnswer)
        {
            IsCollapsed = false;
            NudgeVisible = true;
            return false;
        }

        NudgeVisible = false;
        Submit();
        return true;
    }

    internal void OnAnswerChanged()
    {
        if (nudgeVisible && HasAnyAnswer)
        {
            nudgeVisible = false;
            OnPropertyChanged(nameof(NudgeVisible));
        }

        SubmitCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanSubmit));
        OnPropertyChanged(nameof(HasAnyAnswer));
        OnPropertyChanged(nameof(ShowsSubmit));
        OnPropertyChanged(nameof(ShowsNext));
        OnPropertyChanged(nameof(HasNext));
    }

    private void Next()
    {
        if (HasNext)
        {
            MovePage(1);
        }
    }

    private void Submit()
    {
        if (!CanSubmit)
        {
            return;
        }

        var answers = new List<UserQuestionAnswer>(Questions.Count);
        foreach (var question in Questions)
        {
            if (question.ToAnswer() is { } answer)
            {
                answers.Add(answer);
            }
        }

        if (answers.Count == 0)
        {
            NudgeVisible = true;
            return;
        }

        response = new UserQuestionResponse(UserQuestionOutcome.Answered, answers, Cancelled: false);
        if (!TryComplete(ApprovalCardOutcome.Allow))
        {
            response = null;
        }
    }

    private void Dismiss() => TryComplete(ApprovalCardOutcome.Deny);

    private int IndexOfCurrent()
    {
        for (var i = 0; i < Questions.Count; i++)
        {
            if (ReferenceEquals(Questions[i], current))
            {
                return i;
            }
        }

        return 0;
    }

    private void RaiseStepChanged()
    {
        NextCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasNext));
        OnPropertyChanged(nameof(ShowsNext));
        OnPropertyChanged(nameof(ShowsSubmit));
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(WaitingText));
        OnPropertyChanged(nameof(NudgeText));
        OnPropertyChanged(nameof(HintText));
        OnPropertyChanged(nameof(CollapseLabel));
        foreach (var question in Questions)
        {
            question.RefreshLanguage();
        }
    }
}
