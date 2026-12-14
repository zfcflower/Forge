using Forge.Workspace;

namespace Forge.App.Localization;

internal static partial class InspectorStrings
{
    /// <summary>The "全部" tab's accessible name with its badge count: "全部文件（348）" / "All files (348)". The number is
    /// an ungrouped identifier, matching the badge it stands in for.</summary>
    public static string FilesAllCountName(int count) =>
        FilesAllCountName(FilesAllName, TextFormat.Id(count));

    /// <summary>The "已改动" tab's accessible name with its badge count: "已改动文件（12）" / "Changed files (12)".</summary>
    public static string FilesChangedCountName(int count) =>
        FilesChangedCountName(FilesChangedName, TextFormat.Id(count));

    /// <summary>"12 个文件 · 按轮次/未提交改动/全部改动".</summary>
    public static string ChangesSummaryLine(int files, bool byTurn, bool allChanges = false) =>
        ChangesSummary(            ChangesSummaryFilesText(files),             Loc.Instance[allChanges ? Keys.ChangesAll : byTurn ? Keys.ChangesByTurn : Keys.ChangesUncommitted]);

    /// <summary>"第 3 轮 · 12:30:45" for one entry of the by-turn picker.</summary>
    public static LocText ChangeTurnLabel(int turn, DateTimeOffset startedAt) =>
        ChangesTurnText(TextFormat.Number(turn), TextFormat.Clock(startedAt));

    /// <summary>One diff file header: the path and its added/removed line counts.</summary>
    public static string FileDiffHeader(string path, int added, int removed) =>
        ChangesFileHeader(path, TextFormat.Number(added), TextFormat.Number(removed));

    /// <summary>"1/3": how many of a group's steps are done, out of all of them (grouped counts).</summary>
    public static string TodoProgress(int done, int total) =>
        TodoGroupProgress(TextFormat.Id(done), TextFormat.Id(total));

    /// <summary>"L12" or "L12–14": line numbers are identifiers, never grouped.</summary>
    public static string ReviewLine(int start, int end) =>
        start == end
            ? ReviewLine(TextFormat.Id(start))
            : ReviewLineRange(TextFormat.Id(start), TextFormat.Id(end));

    /// <summary>"已解决 · 已发送" / "Resolved · Sent".</summary>
    public static string ReviewStatusLine(bool resolved, bool sent) =>
        ReviewStatus(resolved ? ReviewResolved : ReviewUnresolved, sent ? ReviewSent : ReviewDraft);

    /// <summary>The agent's answer to a comment, "Agent(提问):…" / "Agent (asks): …"; empty when it has not answered.</summary>
    public static string ReviewReplyLine(string? verdict, string? text)
    {
        if (string.IsNullOrWhiteSpace(verdict))
        {
            return string.Empty;
        }

        var name = verdict switch
        {
            "apply" => ReviewReplyApply,
            "push_back" => ReviewReplyPushBack,
            "clarify" => ReviewReplyClarify,
            _ => verdict,
        };
        return ReviewReply(name, text ?? string.Empty);
    }

    /// <summary>
    /// "评审 · 阻塞 · 有争议" / "Reviewer · Blocking · Disputed": who wrote a review comment, how heavy it is and what it waits
    /// for. The author is always named (a reviewer's findings and the user's own comments sit in one list); a plain note has
    /// nothing to add about its weight, and a comment waiting for nothing has nothing to add about its state.
    /// </summary>
    public static string ReviewPanelMetaLine(ReviewAuthor author, ReviewSeverity severity, ReviewCommentState state)
    {
        var text = author == ReviewAuthor.Reviewer ? ReviewPanelAuthorReviewer : ReviewPanelAuthorUser;
        var weight = severity switch
        {
            ReviewSeverity.Minor => ReviewPanelSeverityMinor,
            ReviewSeverity.Major => ReviewPanelSeverityMajor,
            ReviewSeverity.Blocking => ReviewPanelSeverityBlocking,
            _ => string.Empty,
        };
        var waiting = state switch
        {
            ReviewCommentState.Disputed => ReviewPanelStateDisputed,
            ReviewCommentState.Awaiting => ReviewPanelStateAwaiting,
            ReviewCommentState.Dismissed => ReviewPanelStateDismissed,
            _ => string.Empty,
        };
        if (weight.Length > 0)
        {
            text = ReviewPanelMeta(text, weight);
        }

        if (waiting.Length > 0)
        {
            text = ReviewPanelMeta(text, waiting);
        }

        return text;
    }

    /// <summary>"我 · 重大" / "Me · Major": who wrote a review comment and how heavy it is; a note adds no weight word.</summary>
    public static string ReviewPanelRowMeta(ReviewAuthor author, ReviewSeverity severity)
    {
        var who = author == ReviewAuthor.Reviewer ? ReviewPanelAuthorReviewer : ReviewPanelAuthorUser;
        var weight = severity switch
        {
            ReviewSeverity.Minor => ReviewPanelSeverityMinor,
            ReviewSeverity.Major => ReviewPanelSeverityMajor,
            ReviewSeverity.Blocking => ReviewPanelSeverityBlocking,
            _ => string.Empty,
        };
        return weight.Length > 0 ? ReviewPanelMeta(who, weight) : who;
    }

    /// <summary>"草稿" / "未解决" / "待裁决" / "待回答" / "已解决" / "已驳回": one row's state word.</summary>
    public static string ReviewPanelRowStatus(bool isDraft, bool isResolved, ReviewCommentState state)
    {
        if (isDraft)
        {
            return Loc.Instance[Keys.ReviewDraft];
        }

        if (isResolved)
        {
            return Loc.Instance[Keys.ReviewResolved];
        }

        return state switch
        {
            ReviewCommentState.Dismissed => Loc.Instance[Keys.ReviewPanelStateDismissed],
            ReviewCommentState.Disputed => Loc.Instance[Keys.ReviewPanelStateDisputed],
            ReviewCommentState.Awaiting => Loc.Instance[Keys.ReviewPanelStateAwaiting],
            _ => Loc.Instance[Keys.ReviewUnresolved],
        };
    }

    /// <summary>
    /// The status line of a send: "已发送 2 个文件" / "2 files sent" when every file went out, and otherwise that plus what did not
    /// and why - "已发送 2 个文件 · 1 个文件未发出：a.cs（已撤回）". The failures arrive already joined into one text, because the
    /// sender reports a list and the separator between its entries is the language's.
    /// </summary>
    public static LocText ReviewPanelSendResult(int sentFiles, int failedFiles, LocText failures) =>
        failedFiles == 0
            ? ReviewPanelSentFilesText(sentFiles)
            : ReviewPanelSendFailedText(ReviewPanelSentFilesText(sentFiles), ReviewPanelUnsentFilesText(failedFiles), failures);

    /// <summary>"3 处引用" / "3 references".</summary>
    public static LocText EditorLspReferences(int count) =>
        FilesEditorLspReferencesCountText(count);

    /// <summary>"只显示前 2000 条" / "Only the first 2,000 are shown".</summary>
    public static LocText ProblemsTruncatedRows(int rows) => ProblemsTruncatedText(TextFormat.Number(rows));

    /// <summary>"新建 Worker 会话，修复所选 3 条": what the enabled hand-off button will do.</summary>
    public static LocText ProblemsFixStart(int count) =>
        ProblemsFixStartText(count);

    /// <summary>"修复以下 3 条诊断：" — the draft's opening line.</summary>
    public static LocText ProblemsDraftIntro(int count) =>
        ProblemsDraftIntroText(count);

    /// <summary>"- [错误] dom/2-obj.js:67:19 — ts(2339) Property …" — one problem of the draft.</summary>
    public static LocText ProblemsDraftLine(string severity, string path, int line, int column, string code, string message) =>
        ProblemsDraftLineText(            severity,             LocText.Literal(path),             TextFormat.Id(line),             TextFormat.Id(column),             LocText.Literal(code.Length == 0 ? message : code + " " + message));

    /// <summary>"…另有 4 条已略去。" / "…4 more are left out."</summary>
    public static LocText ProblemsDraftOmitted(int count) =>
        ProblemsDraftOmittedText(count);

    /// <summary>"C#(CS0168)": the rule with its source, or just the rule when the server names no source.</summary>
    public static string ProblemsRowCodeLine(string? source, string code) =>
        string.IsNullOrEmpty(source) ? code : ProblemsRowCode(source, code);

    /// <summary>"<c>line</c>:<c>column</c>": both are identifiers, never grouped.</summary>
    public static string EditorLspReferenceLocation(int line, int column) =>
        FilesEditorLspReferencesLocation(TextFormat.Id(line), TextFormat.Id(column));

    /// <summary>The git status description of a changed file; shown as the row's tooltip.</summary>
    public static LocText ChangeDescription(bool staged, bool unstaged) =>
        new(staged && unstaged ? Keys.FilesStatusStagedAndUnstaged : staged ? Keys.FilesStatusStaged : Keys.FilesStatusWorkingTree);

    /// <summary>"文件不存在：<c>path</c>" — the path itself is not translated.</summary>
    public static LocText FileMissing(string path) => FilesMissingText(LocText.Literal(path));

    /// <summary>"文件过大，无法显示：<c>bytes</c> 字节" / "File too large to display: <c>bytes</c> bytes".</summary>
    public static LocText FileTooLarge(long bytes) => FilesTooLargeText(TextFormat.Number(bytes));

    /// <summary>"文件监视不可用：<c>message</c>" — the OS message is inserted as is.</summary>
    public static LocText WatchUnavailable(string message) => FilesWatchUnavailableText(LocText.Literal(message));

    public static LocText FileCopyFailed(string message) => FilesCopyFailedText(LocText.Literal(message));

}