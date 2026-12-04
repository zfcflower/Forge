using System.Collections.ObjectModel;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.ViewModels;
using Forge.Workspace;

namespace Forge.App.Git;

/// <summary>Live git settings the row and the agent tools read on every operation (backed by <c>AppPreferences</c>).</summary>
internal sealed record GitPanelSettings(Func<GitPullStrategy> PullStrategy, Func<TimeSpan> NetworkTimeout);

/// <summary>
/// The files panel's git row: the active session's worktree, reduced to what a 24 px status line can carry — branch,
/// upstream, ahead/behind as of the last fetch, the three sync verbs, the in-progress operation with its conflicted files,
/// and the outcome of the last operation with a recovery hint.
/// <para>Why it lives on the files panel: the 已改动 tree compares against a local ref, and nothing fetches on its own, so
/// "look at the changes" and "make the baseline current" belong on one screen. It is not a panel of its own any more — the
/// old Git panel carried branch CRUD, remotes and the pull-request surface, all of which moved out (the session/project tree
/// and the agent's tools), leaving less than one row of content.</para>
/// <para>Threading: every git call runs on the thread pool; results are applied on the UI thread as one immutable
/// snapshot. All fields are touched on the UI thread only.</para>
/// <para>Per-worktree state: the row shows one worktree at a time but remembers a small, bounded table of
/// <see cref="WorktreeState"/> keyed by working directory (<see cref="MaxRememberedWorktrees"/> entries, least recently
/// attached idle one evicted first), so an operation that finishes after a session switch is not lost.</para>
/// <para>Reads belong to the attached context: <see cref="Attach"/>, a clear and <see cref="Dispose"/> cancel the read in
/// flight, and a cancelled read never applies its result. Writes are never cancelled by <see cref="Attach"/> — killing a
/// push half way is worse than letting it finish. <see cref="IsBusy"/> describes the attached worktree only.</para>
/// <para>There is no automatic fetch: refresh happens on attach, after every operation, after each main-session turn and on
/// demand. A write never forces and never leases; a rejected non-fast-forward is reported, not worked around.</para>
/// </summary>
internal sealed partial class GitSyncViewModel : ObservableObject, IDisposable
{
    /// <summary>How much of a commit hash the detached-head label keeps (git's own short form).</summary>
    private const int ShortCommitLength = 7;

    /// <summary>How many worktrees keep their busy flag and last result; idle, least recently attached ones go first.</summary>
    internal const int MaxRememberedWorktrees = 16;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly GitCli git;
    private readonly GitPanelSettings settings;
    private readonly Action<string>? openFile;
    private readonly IPrPlatform? pullRequests;
    private readonly Func<PullRequestDraft, Task<PullRequestDraft?>>? composePullRequest;
    private readonly Func<PullRequestMergeRequest, Task<PullRequestMergeChoice?>>? composeMerge;
    private readonly Func<string, string, Task<bool>>? confirm;
    private readonly Func<Task<string?>>? describePullRequest;
    private readonly Action<int>? openChecks;
    private readonly Func<string, CancellationToken, Task>? trash;
    private readonly Func<string, Task<string?>>? suggestCommitMessage;
    private readonly ISessionCommitScopeSource? commitScopes;
    private readonly RelayCommand[] commands;

    /// <summary>The thread the row was built on (the UI thread); a language notification from another one is not ours.</summary>
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    /// <summary>Cancels whatever git call is in flight when the row goes away; never replaced, only cancelled.</summary>
    private readonly CancellationTokenSource lifetime = new();

    private readonly Dictionary<string, WorktreeState> worktrees = new(PathComparer);

    /// <summary>The state of "no session": never stored in <see cref="worktrees"/>, never busy.</summary>
    private readonly WorktreeState emptyState = new(string.Empty);

    private PanelContext context = PanelContext.Empty;

    /// <summary>
    /// Whether the attached session may change the branch and the remote. An agent-session tab is read-only here: only the root
    /// session owns the branch, so that tab keeps the branch, the numbers, fetch and the pull-request state and hides the
    /// remote writes (pull, push, publish, the pull-request menu).
    /// </summary>
    private bool fullWrites = true;

    /// <summary>
    /// Whether the attached session may commit. True for the root's tab and for a session the user opened under it: that
    /// session's steps and its <c>git_commit</c> tool commit only its own paths, so the commit form belongs there too.
    /// </summary>
    private bool commitWrites = true;

    /// <summary>
    /// True when the attached session shares its worktree with its root and may commit only its own paths: the dock then counts,
    /// shows and commits that path set instead of everything uncommitted in the worktree. Set from the context, resolved by
    /// <see cref="ISessionCommitScopeSource"/> on every change read.
    /// </summary>
    private bool ownScoped;

    /// <summary>The attached session's own paths while <see cref="ownScoped"/>; null when the whole worktree is the scope.</summary>
    private IReadOnlyList<string>? ownPaths;
    private WorktreeState current;
    private GitSnapshot snapshot = GitSnapshot.Empty;
    /// <summary>The shell's notification entry; null (a row built on its own) means nothing is announced.</summary>
    private readonly INotifications? notifications;

    private bool busy;
    private bool refreshQueued;

    // The dock: what the platform last said about the branch's pull request.
    private PullRequestPhase pullRequestPhase = PullRequestPhase.Unknown;
    private int? pullRequestNumber;
    private string? pullRequestUrl;
    private string? pullRequestProblem;
    private PrMergeReadiness pullRequestReadiness = PrMergeReadiness.Unknown;
    private string? defaultBranch;

    /// <summary>The read of the attached context; cancelled and cleared by every context change and by <see cref="Dispose"/>.</summary>
    private CancellationTokenSource? readSource;

    private bool disposed;

    /// <param name="openFile">Opens a conflicted file in the editor; null leaves the banner's rows inert.</param>
    /// <param name="pullRequests">
    /// The pull-request platform behind the dock: reading the branch's pull request and opening one. Null (a row built on
    /// its own) keeps the row local — nothing is asked and the menu offers only local actions.
    /// </param>
    /// <param name="composePullRequest">
    /// Asks the user for a title, a body and the draft flag; null when this host cannot show a dialog, in which case the
    /// menu row reports that instead of creating a pull request nobody described.
    /// </param>
    /// <param name="openChecks">
    /// Opens the checks panel for a pull request's number. Null (a row built on its own, or a host without the panel) leaves
    /// that row disabled and says why.
    /// </param>
    /// <param name="trash">
    /// Moves a path to the trash. Null leaves 丢弃全部改动 disabled: a new file cannot be thrown away without a way back.
    /// </param>
    /// <param name="suggestCommitMessage">The subject the commit form starts with for a session; null or an empty answer starts it blank.</param>
    /// <param name="commitScopes">
    /// Where the attached session may commit and over which paths; null (a row built on its own) commits the whole worktree.
    /// </param>
    public GitSyncViewModel(
        GitCli git,
        GitPanelSettings settings,
        Action<string>? openFile = null,
        INotifications? notifications = null,
        IPrPlatform? pullRequests = null,
        Func<PullRequestDraft, Task<PullRequestDraft?>>? composePullRequest = null,
        Func<PullRequestMergeRequest, Task<PullRequestMergeChoice?>>? composeMerge = null,
        Func<string, string, Task<bool>>? confirm = null,
        Func<Task<string?>>? describePullRequest = null,
        Action<int>? openChecks = null,
        Func<string, CancellationToken, Task>? trash = null,
        Func<string, Task<string?>>? suggestCommitMessage = null,
        ISessionCommitScopeSource? commitScopes = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(settings);

        this.git = git;
        this.settings = settings;
        this.openFile = openFile;
        this.notifications = notifications;
        this.pullRequests = pullRequests;
        this.composePullRequest = composePullRequest;
        this.composeMerge = composeMerge;
        this.confirm = confirm;
        this.describePullRequest = describePullRequest;
        this.openChecks = openChecks;
        this.trash = trash;
        this.suggestCommitMessage = suggestCommitMessage;
        this.commitScopes = commitScopes;
        current = emptyState;

        RefreshCommand = new RelayCommand(() => Launch(ReadOnlyAsync), CanRead);
        FetchCommand = new RelayCommand(() => Launch(FetchAsync, GitAction.Fetch), CanFetchRow);
        PullCommand = new RelayCommand(() => Launch(PullAsync, GitAction.Pull), CanPullRow);
        PushCommand = new RelayCommand(() => Launch(PushAsync, GitAction.Push), CanPushRow);
        AbortOperationCommand = new RelayCommand(() => Launch(AbortOperationAsync, GitAction.Abort), CanOperate);
        ContinueOperationCommand = new RelayCommand(() => Launch(ContinueOperationAsync, GitAction.Continue), CanOperate);
        ComposePullRequestCommand = new RelayCommand(() => Launch(ComposePullRequestAsync), () => !busy && CanComposePullRequest);
        OpenPullRequestCommand = new RelayCommand(OpenPullRequestInBrowser, () => PullRequestUrl.Length > 0);
        OpenChecksCommand = new RelayCommand(
            () =>
            {
                if (pullRequestNumber is { } number)
                {
                    openChecks?.Invoke(number);
                }
            },
            () => pullRequestNumber is not null && openChecks is not null);
        ComparePageCommand = new RelayCommand(
            () => OpenUrl(CompareUrl),
            () => HasCompareUrl);
        MergeLocallyCommand = new RelayCommand(() => Launch(MergeLocallyAsync), () => !busy && CanMergeLocally());
        MergePullRequestCommand = new RelayCommand(() => Launch(MergePullRequestAsync), () => !busy && CanMergePullRequest);
        MarkPullRequestReadyCommand = new RelayCommand(
            () => Launch(MarkPullRequestReadyAsync),
            () => !busy && CanMarkPullRequestReady);
        DeleteRemoteBranchCommand = new RelayCommand(() => Launch(DeleteRemoteBranchAsync), () => !busy && CanDeleteRemoteBranch);
        CreateChangeCommands();
        commands =
        [
            RefreshCommand,
            FetchCommand,
            PullCommand,
            PushCommand,
            AbortOperationCommand,
            ContinueOperationCommand,
            ComposePullRequestCommand,
            OpenPullRequestCommand,
            OpenChecksCommand,
            MergeLocallyCommand,
            MergePullRequestCommand,
            MarkPullRequestReadyCommand,
            DeleteRemoteBranchCommand,
            .. ChangeCommands,
        ];
        RebuildShipActions();

        // Every formatted text follows a language switch, the same way the settings sections do. The subscription is
        // dropped by Dispose, which the main window view model calls with itself.
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        RepositoryRemotes.Added += OnRemoteAdded;
    }

    /// <summary>The pairing action added a remote: when it is the attached repository's, the row re-reads so it offers push and pull requests.</summary>
    private void OnRemoteAdded(string configPath)
    {
        if (!disposed && HasContext && RepositoryRemotes.SameConfig(configPath, RepositoryRemotes.FindConfig(context.WorkingDirectory)))
        {
            RequestRefresh();
        }
    }

    /// <summary>True when the attached session is in a repository; the row is hidden otherwise.</summary>
    public bool HasRepository => snapshot.Status is not null;

    /// <summary>
    /// False in an agent-session tab: the sync verbs, the publish pill and the pull-request menu are its write half and only
    /// the root session owns the branch. The reads (branch, ahead/behind, fetch, the row's own state) stay.
    /// </summary>
    public bool ShowsWriteActions => fullWrites;

    /// <summary>The branch name, or <c>HEAD@3f2a1c9</c> for a detached head; empty outside a repository.</summary>
    public string BranchLabel
    {
        get
        {
            if (snapshot.Status is not { } status)
            {
                return string.Empty;
            }

            if (status.Branch is { Length: > 0 } branch)
            {
                return branch;
            }

            return status is { IsDetached: true, HeadCommit: { Length: > 0 } head }
                ? "HEAD@" + Shorten(head)
                : string.Empty;
        }
    }

    public bool HasBranch => BranchLabel.Length > 0;

    /// <summary>How many commits the branch is ahead of its upstream; 0 when unknown (no upstream, gone, never fetched).</summary>
    public int Ahead => Counts is { } counts ? counts.Ahead : 0;

    /// <summary>How many commits the upstream is ahead of the branch; 0 when unknown.</summary>
    public int Behind => Counts is { } counts ? counts.Behind : 0;

    /// <summary>Non-zero for the legend text: "↓2" is drawn by the view from the number, not from a formatted string.</summary>
    public string AheadText => Ahead > 99 ? "99+" : Ahead.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public bool HasAhead => Ahead > 0;

    public string BehindText => Behind > 99 ? "99+" : Behind.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public bool HasBehind => Behind > 0;

    /// <summary>
    /// "↑2 ↓0" for the session composer's strip, which is a readout rather than a control. Empty when there is nothing to
    /// compare against, so the strip does not grow a pair of zeroes.
    /// </summary>
    public string AheadBehindText => Counts is { } counts
        ? GitStrings.GitStateAheadBehind(counts.Ahead, counts.Behind)
        : string.Empty;

    /// <summary>The upstream as configured ("origin/main"), "no upstream", or the gone marker; empty outside a repository.</summary>
    public string UpstreamText
    {
        get
        {
            if (snapshot.Status is not { } status)
            {
                return string.Empty;
            }

            return status.Upstream is { Length: > 0 } upstream
                ? status.UpstreamGone ? GitStrings.GitStateUpstreamGone(upstream) : upstream
                : GitStrings.GitStateNoUpstream;
        }
    }

    /// <summary>True when the branch tracks an upstream that still exists — the only case where "ahead/behind" means anything.</summary>
    public bool HasUpstream => snapshot.Status is { Upstream: not null, UpstreamGone: false };

    /// <summary>True when the branch has a remote to push to (any remote at all; the push lands on the name-matched branch).</summary>
    public bool HasRemote => snapshot.Remotes.Count > 0;

    public bool IsDetached => snapshot.Status is { IsDetached: true };

    /// <summary>
    /// The <em>branch name</em> a push lands on: the CLI's refspec is always
    /// <c>refs/heads/&lt;branch&gt;:refs/heads/&lt;branch&gt;</c>, so the name is knowable without asking git. Which remote
    /// that goes to is not: <c>GitCli.ResolvePushRemoteAsync</c> walks <c>branch.&lt;b&gt;.pushRemote</c> →
    /// <c>branch.&lt;b&gt;.remote</c> → <c>origin</c>, so naming a remote here would be a guess presented as a fact.
    /// </summary>
    public string PushTarget => snapshot.Status is { Branch: { Length: > 0 } branch } ? branch : string.Empty;

    /// <summary>"Rebase in progress" etc.; empty when nothing is in progress.</summary>
    public string OperationText => snapshot.Conflicts.Operation switch
    {
        GitOperationKind.Rebase => GitStrings.GitOperationRebase,
        GitOperationKind.Merge => GitStrings.GitOperationMerge,
        GitOperationKind.CherryPick => GitStrings.GitOperationCherryPick,
        GitOperationKind.Revert => GitStrings.GitOperationRevert,
        _ => string.Empty,
    };

    public bool HasOperation => snapshot.Conflicts.InProgress;

    /// <summary>The files a stopped rebase/merge left unmerged; clicking one opens it in the editor.</summary>
    public ObservableCollection<ConflictedFileItem> ConflictedFiles { get; } = [];

    /// <summary>
    /// True while the <em>attached</em> worktree has a write running or its state is being read. Work of a worktree that
    /// was switched away from does not count.
    /// </summary>
    public bool IsBusy => busy;

    /// <summary>
    /// Which verb is running <em>for the attached worktree</em>, so the view puts the pulse on that button. Like the busy
    /// flag it belongs to a worktree: a write of a session that was switched away from must not light up this row.
    /// </summary>
    public GitAction Running => current.Running;

    /// <summary>True while the fetch that this row started is in flight (the view shows a pulse on that button).</summary>
    public bool IsFetchRunning => Running == GitAction.Fetch;

    public bool IsPullRunning => Running == GitAction.Pull;

    public bool IsPushRunning => Running == GitAction.Push;

    // ---------------------------------------------------------------- the row's tooltips and names

    /// <summary>"抓取：只看远端，不动本地分支" — the read-only verb, never tinted.</summary>
    public string FetchTooltip => GitStrings.GitRowFetchHint;

    /// <summary>"拉取：按 ff-only 并入 origin/main（落后 2 个提交）"; the strategy comes from the settings page.</summary>
    public string PullTooltip => Loc.Instance.Format(
        HasBehind ? GitStrings.Keys.GitRowPullHintBehind : GitStrings.Keys.GitRowPullHint,
        StrategyText,
        HasUpstream ? UpstreamText : GitStrings.GitStateNoUpstream,
        Behind);

    /// <summary>"推送：把 2 个提交推到 origin/x", or the first-push variant when there is no upstream yet.</summary>
    public string PushTooltip
    {
        get
        {
            if (IsDetached)
            {
                return GitStrings.GitPushDetached;
            }

            if (!HasRemote)
            {
                return GitStrings.GitRowNoRemote;
            }

            return HasUpstream
                ? GitStrings.GitRowPushHint(Ahead, PushTarget)
                : GitStrings.GitRowPushHintFirst(PushTarget);
        }
    }

    /// <summary>
    /// The branch label's tooltip: what the branch tracks, where a push lands (the refspec is name-matched, which the
    /// upstream need not be) and the head commit. The single place both facts are visible at once.
    /// </summary>
    public string BranchTooltip => GitStrings.GitRowBranchHint(        BranchLabel,         PushTarget.Length > 0 ? PushTarget : "-",         HasUpstream ? UpstreamText : GitStrings.GitStateNoUpstream,         HeadShort is { Length: > 0 } head ? head : "-");

    /// <summary>The row's accessible name; the numbers are in it because a chip's colour and arrow are not read out.</summary>
    public string RowAutomationName => GitStrings.GitRowAutomationName(        BranchLabel,         UpstreamText,         Ahead,         Behind);

    /// <summary>"ff-only" / "rebase" / "merge" — the strategy a pull would use right now.</summary>
    public string StrategyText => settings.PullStrategy() switch
    {
        GitPullStrategy.Rebase => GitStrings.GitSettingsPullStrategyRebase,
        GitPullStrategy.Merge => GitStrings.GitSettingsPullStrategyMerge,
        _ => GitStrings.GitSettingsPullStrategyFfOnly,
    };

    // ---------------------------------------------------------------- the dock's pull-request state

    /// <summary>What the platform last said about this branch's pull request.</summary>
    public PullRequestPhase PullRequestPhase => pullRequestPhase;

    /// <summary>True while the branch is published (it has an upstream) and the platform says it has no pull request.</summary>
    public bool CanComposePullRequest =>
        fullWrites
        && pullRequests is not null
        && composePullRequest is not null
        && HasUpstream
        && pullRequestPhase == PullRequestPhase.None
        && defaultBranch is { Length: > 0 };

    /// <summary>
    /// The 远程 readout: one line that always answers "am I on the remote?" — not published yet, N commits to push, in sync,
    /// or behind. It is text, not a control: the verbs stay on the branch row above, so nothing here can push by accident.
    /// </summary>
    public string RemoteStateText
    {
        get
        {
            if (!HasRepository)
            {
                return string.Empty;
            }

            if (!HasRemote)
            {
                return GitStrings.GitShipNoRemote;
            }

            if (!HasUpstream)
            {
                return GitStrings.GitShipRemoteNotPublished;
            }

            if (Ahead > 0)
            {
                return GitStrings.GitShipRemoteToPush(Ahead);
            }

            return Behind > 0
                ? GitStrings.GitShipRemoteBehind(Behind)
                : GitStrings.GitShipRemoteInSync;
        }
    }

    /// <summary>The state of the branch's pull request; empty before one was read.</summary>
    public string PullRequestLabel => pullRequestPhase switch
    {
        PullRequestPhase.Open => GitStrings.GitPrStateOpen,
        PullRequestPhase.Draft => GitStrings.GitPrStateDraft,
        PullRequestPhase.Merged => GitStrings.GitPrStateMerged,
        PullRequestPhase.Closed => GitStrings.GitPrStateClosed,
        _ => string.Empty,
    };

    /// <summary>"#2", or empty while no pull request was read.</summary>
    public string PullRequestNumberText => pullRequestNumber is { } number
        ? "#" + number.ToString(System.Globalization.CultureInfo.InvariantCulture)
        : string.Empty;

    /// <summary>True once the platform has reported a pull request in any state.</summary>
    public bool HasPullRequestState => pullRequestPhase is PullRequestPhase.Open or PullRequestPhase.Draft
        or PullRequestPhase.Merged or PullRequestPhase.Closed;

    /// <summary>
    /// The page that opens a pull request for this branch on its hosting platform, or empty when the platform cannot build
    /// one for this remote. It is what a user can always fall back to when the platform's tool is missing: the page creates
    /// the pull request with the branch already selected. A published branch needs it just as much as an unpublished one -
    /// "the platform cannot answer" and "the branch is not pushed" are different situations, and only the second one has
    /// another way to open a pull request.
    /// </summary>
    public string CompareUrl =>
        pullRequests is not null
        && snapshot.Status?.Branch is { Length: > 0 } branch
        && defaultBranch is { Length: > 0 } baseBranch
        && CompareRemote?.FetchUrl is { Length: > 0 } remoteUrl
        && PrPlatformBinding.IsBound(remoteUrl)
            ? pullRequests.GetCompareUrl(remoteUrl, baseBranch, branch) ?? string.Empty
            : string.Empty;

    public bool HasCompareUrl => CompareUrl.Length > 0;

    /// <summary>The remote a pull request targets: <c>origin</c> when there is one, else the first.</summary>
    private GitRemote? CompareRemote => PrimaryRemote(snapshot.Remotes);

    private static GitRemote? PrimaryRemote(IReadOnlyList<GitRemote> remotes) =>
        remotes.FirstOrDefault(remote => string.Equals(remote.Name, "origin", StringComparison.Ordinal))
        ?? (remotes.Count > 0 ? remotes[0] : null);

    /// <summary>The pull request's address; the pill opens it in the browser when it is not empty.</summary>
    public string PullRequestUrl => pullRequestUrl ?? string.Empty;

    /// <summary>
    /// Why there is no pull-request state to show (the remote's platform has no adapter, its tool is missing or not signed
    /// in, the read failed); empty when read fine.
    /// </summary>
    public string PullRequestProblemText => pullRequestProblem ?? string.Empty;

    /// <summary>The dock's ▲ menu: rows keep their place; an action that does not apply is disabled and says why.</summary>
    public ObservableCollection<ShipActionViewModel> ShipActions { get; } = [];

    /// <summary>Opens the branch's pull request in the browser (the pill's own click).</summary>
    public RelayCommand OpenPullRequestCommand { get; }

    /// <summary>Opens the checks panel for the pull request the row read; a host without the panel leaves it disabled.</summary>
    public RelayCommand OpenChecksCommand { get; }

    /// <summary>Merges the session branch into the repository's default branch, in the root checkout.</summary>
    public RelayCommand MergeLocallyCommand { get; }

    /// <summary>Merges the open pull request with the strategy the user picks.</summary>
    public RelayCommand MergePullRequestCommand { get; }

    /// <summary>Takes a draft pull request out of draft; nothing is destroyed, so it runs without a question.</summary>
    public RelayCommand MarkPullRequestReadyCommand { get; }

    /// <summary>Deletes the branch on the platform; only after the commit landed there and only after a confirmation.</summary>
    public RelayCommand DeleteRemoteBranchCommand { get; }

    /// <summary>The default branch this row merges into, without any remote prefix; empty when unknown.</summary>
    public string DefaultBranchLabel => defaultBranch ?? string.Empty;

    /// <summary>True when a local merge is possible in principle: there is a root checkout and a different default branch.</summary>
    public bool CanMergeLocally() =>
        fullWrites && context.ProjectRoot is { Length: > 0 } && defaultBranch is { Length: > 0 }
        && !string.Equals(defaultBranch, snapshot.Status?.Branch, StringComparison.Ordinal);

    /// <summary>A draft pull request can be marked ready; every other state has nothing to take out of draft.</summary>
    public bool CanMarkPullRequestReady => fullWrites && pullRequests is not null && pullRequestPhase == PullRequestPhase.Draft;

    /// <summary>A pull request can be merged when it is open, not a draft, and the platform says it is mergeable.</summary>
    public bool CanMergePullRequest =>
        fullWrites
        && pullRequests is not null
        && composeMerge is not null
        && pullRequestPhase == PullRequestPhase.Open
        && pullRequestReadiness == PrMergeReadiness.Ready;

    /// <summary>The remote branch may be cleaned up once the work is in the base branch (merged or closed for good).</summary>
    public bool CanDeleteRemoteBranch =>
        fullWrites
        && pullRequestPhase is PullRequestPhase.Merged or PullRequestPhase.Closed
        && HasRemote
        && snapshot.Status?.Branch is { Length: > 0 } branch
        && !string.Equals(branch, defaultBranch, StringComparison.Ordinal);

    /// <summary>Asks for a title, a body and the draft flag, then opens the pull request.</summary>
    public RelayCommand ComposePullRequestCommand { get; }

    /// <summary>Opens the compare page — the creation path that needs no platform tool.</summary>
    public RelayCommand ComparePageCommand { get; }

    public RelayCommand RefreshCommand { get; }

    // ---------------------------------------------------------------- the dock's ▲ menu

    /// <summary>
    /// Rebuilds the menu rows on every state change. Rows are fixed while they still have a way to become true; only the
    /// ones that describe a pull request that does not exist disappear (they would have nothing to act on).
    /// </summary>
    private void RebuildShipActions()
    {
        ShipActions.Clear();
        AddChangeActions();
        ShipActions.Add(new ShipActionViewModel(
            "compose",
            ComposePullRequestCommand,
            () => CanComposePullRequest,
            () => GitStrings.GitShipCompose,
            () => ShipComposeHint()));
        ShipActions.Add(new ShipActionViewModel(
            "browser",
            OpenPullRequestCommand,
            () => PullRequestUrl.Length > 0,
            () => GitStrings.GitShipBrowser,
            () => PullRequestUrl.Length > 0 ? PullRequestUrl : GitStrings.GitShipNoPullRequest));
        ShipActions.Add(new ShipActionViewModel(
            "compare",
            ComparePageCommand,
            () => HasCompareUrl && !HasPullRequestState,
            () => GitStrings.GitShipComparePage,
            () => HasCompareUrl ? CompareUrl : ShipCompareHint()));
        ShipActions.Add(new ShipActionViewModel(
            "local",
            MergeLocallyCommand,
            CanMergeLocally,
            () => GitStrings.GitShipMergeLocally(DefaultBranchLabel),
            () => CanMergeLocally()
                ? (confirm is null ? GitStrings.GitShipNoDialog : string.Empty)
                : LocalMergeHint()));
        ShipActions.Add(new ShipActionViewModel(
            "merge-pr",
            MergePullRequestCommand,
            () => CanMergePullRequest && confirm is not null,
            () => GitStrings.GitShipMergePullRequest,
            () => PullRequestMergeHint()));
        ShipActions.Add(new ShipActionViewModel(
            "ready",
            MarkPullRequestReadyCommand,
            () => CanMarkPullRequestReady,
            () => GitStrings.GitShipMarkReady,
            () => PullRequestReadyHint()));
        ShipActions.Add(new ShipActionViewModel(
            "checks",
            OpenChecksCommand,
            () => pullRequestNumber is not null && openChecks is not null,
            () => GitStrings.GitShipChecks,
            () => ChecksHint()));
        ShipActions.Add(new ShipActionViewModel(
            "delete-remote",
            DeleteRemoteBranchCommand,
            () => CanDeleteRemoteBranch && confirm is not null,
            () => GitStrings.GitShipDeleteRemote,
            () => PullRequestPhase is PullRequestPhase.Merged or PullRequestPhase.Closed
                ? GitStrings.GitShipDeleteRemoteHint
                : GitStrings.GitShipDeleteRemoteNotYet));
    }

    /// <summary>Why 在本地合并 is unavailable: no project root, or the session is already on the default branch.</summary>
    private string LocalMergeHint()
    {
        if (context.ProjectRoot is not { Length: > 0 })
        {
            return GitStrings.GitShipNoProjectRoot;
        }

        if (defaultBranch is not { Length: > 0 })
        {
            return GitStrings.GitShipNoDefaultBranch;
        }

        return GitStrings.GitShipAlreadyOnBranch(DefaultBranchLabel);
    }

    /// <summary>
    /// Why 在浏览器打开 compare 页面 is unavailable, in the order the user would hit the reasons. It never says "no remote"
    /// when there is one: a remote whose platform has no adapter, or has no such page, is its own answer.
    /// </summary>
    private string ShipCompareHint()
    {
        if (HasPullRequestState)
        {
            return GitStrings.GitShipAlreadyExists;
        }

        if (!HasRemote)
        {
            return GitStrings.GitShipNoRemote;
        }

        if (!PrPlatformBinding.IsBound(CompareRemote?.FetchUrl))
        {
            return GitStrings.GitShipPlatformUnsupported;
        }

        if (defaultBranch is not { Length: > 0 })
        {
            return GitStrings.GitShipNoDefaultBranch;
        }

        return HasCompareUrl ? string.Empty : GitStrings.GitShipCompareUnavailable;
    }

    /// <summary>Why 合并 PR is unavailable: nothing open, a draft, or the platform's own mergeability says no.</summary>
    private string PullRequestMergeHint() => pullRequestPhase switch
    {
        PullRequestPhase.Unknown => GitStrings.GitShipReading,
        PullRequestPhase.None => GitStrings.GitShipNoPullRequest,
        PullRequestPhase.Draft => GitStrings.GitShipMergeDraft,
        PullRequestPhase.Merged => GitStrings.GitShipMerged,
        PullRequestPhase.Closed => GitStrings.GitShipClosed,
        PullRequestPhase.Unavailable => PullRequestProblemText,
        _ => pullRequestReadiness switch
        {
            PrMergeReadiness.Ready => string.Empty,
            PrMergeReadiness.Behind => GitStrings.GitShipMergeBehind,
            PrMergeReadiness.Conflicting => GitStrings.GitShipMergeConflicting,
            PrMergeReadiness.Blocked => GitStrings.GitShipMergeBlocked,
            _ => GitStrings.GitShipMergeUnknown,
        },
    };

    /// <summary>Why 标记为可评审 is unavailable: there is nothing read, no pull request, or it is not a draft.</summary>
    private string PullRequestReadyHint() => pullRequestPhase switch
    {
        PullRequestPhase.Draft => string.Empty,
        PullRequestPhase.None => GitStrings.GitShipNoPullRequest,
        PullRequestPhase.Unknown => GitStrings.GitShipReading,
        PullRequestPhase.Unavailable => PullRequestProblemText,
        _ => GitStrings.GitShipReadyNotDraft,
    };

    /// <summary>
    /// Why PR 检查… is unavailable: the platform could not be asked (unbound, its tool missing, not signed in), the pull request
    /// number was never read, or the host has no checks panel.
    /// </summary>
    private string ChecksHint()
    {
        if (pullRequestNumber is null)
        {
            return pullRequestPhase == PullRequestPhase.Unavailable ? PullRequestProblemText : GitStrings.GitShipChecksNoPullRequest;
        }

        return openChecks is null ? GitStrings.GitShipNoDialog : string.Empty;
    }

    /// <summary>Why 打开 PR is unavailable, in the order the user would hit the reasons.</summary>
    private string ShipComposeHint()
    {
        // The world first, the host last: "this build has no platform" is a build detail, and answering it while the branch
        // is not even published would point the user at the wrong thing.
        if (!HasRemote)
        {
            return GitStrings.GitShipNoRemote;
        }

        if (!HasUpstream)
        {
            return GitStrings.GitShipPublishFirst;
        }

        var world = pullRequestPhase switch
        {
            PullRequestPhase.Unknown => GitStrings.GitShipReading,
            PullRequestPhase.Unavailable => PullRequestProblemText,
            PullRequestPhase.None => string.Empty,
            _ => GitStrings.GitShipAlreadyExists,
        };
        if (world.Length > 0)
        {
            return world;
        }

        if (pullRequests is null)
        {
            return GitStrings.GitShipNoPlatform;
        }

        return composePullRequest is null ? GitStrings.GitShipNoDialog : string.Empty;
    }

    private async Task ComposePullRequestAsync()
    {
        if (composePullRequest is null || pullRequests is null || !CanComposePullRequest)
        {
            return;
        }

        var directory = context.WorkingDirectory;
        var branch = BranchLabel;
        // Prefilled the way pr_create defaults its body: the plan summary plus the generated plan. The user edits from there;
        // nothing is sent until the dialog is confirmed.
        var described = (describePullRequest is null ? null : await describePullRequest().ConfigureAwait(true)) ?? string.Empty;
        var draft = await composePullRequest(new PullRequestDraft(branch, described, false)).ConfigureAwait(true);
        if (draft is null || disposed || !string.Equals(context.WorkingDirectory, directory, StringComparison.Ordinal))
        {
            return;
        }

        // The platform call and its trailing re-read are a ship write like the others: the row is busy while the platform
        // works (a second click cannot open a second pull request) and released afterwards, which the plain read alone would
        // not do.
        await RunShipWriteAsync(async writing =>
        {
            var baseBranch = await Task.Run(() => git.GetDefaultBranchAsync(directory, lifetime.Token), lifetime.Token)
                .ConfigureAwait(true) ?? "main";
            var created = await Task.Run(
                    () => pullRequests.CreatePullRequestAsync(directory, draft.Title, draft.Body, baseBranch, branch, draft.Draft, lifetime.Token),
                    lifetime.Token)
                .ConfigureAwait(true);

            Report(writing, created.Success && created.Value is not null
                ? WriteOutcome.Success(GitStrings.GitShipCreated(created.Value.Number))
                : OutcomeOf(created.Status));
            await ReadAfterShipWriteAsync(writing, directory).ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    /// <summary>
    /// 在本地合并: the session branch goes into the repository's default branch in the root checkout. Fast-forward when git can;
    /// a real merge commit only after the user confirmed one, because that commit then sits in their mainline. The two
    /// preconditions are checked here so a refusal names the one that failed instead of surfacing git's wording.
    /// </summary>
    private async Task MergeLocallyAsync()
    {
        if (busy || context.ProjectRoot is not { Length: > 0 } root || defaultBranch is not { Length: > 0 } baseBranch
            || snapshot.Status?.Branch is not { Length: > 0 } branch || string.Equals(branch, baseBranch, StringComparison.Ordinal))
        {
            if (!busy)
            {
                Report(current, WriteOutcome.Failed(GitRemoteFailureKind.Other, GitStrings.GitShipNoDefaultBranch));
                Announce(current, GitAction.None);
            }

            return;
        }

        await RunShipWriteAsync(state =>
        {
            var directory = context.WorkingDirectory;
            return MergeLocallyCoreAsync(state, directory, root, baseBranch, branch);
        }).ConfigureAwait(true);
    }

    /// <summary>
    /// One ship write under the same discipline as the sync verbs: the worktree is marked writing (so a refresh queues
    /// instead of reading half-merged state, and a second click is a no-op), the outcome is recorded on the worktree that
    /// started it, and only that worktree is re-read afterwards.
    /// </summary>
    private async Task RunShipWriteAsync(Func<WorktreeState, Task> body)
    {
        if (disposed || busy)
        {
            return;
        }

        var state = current;
        // A write that ends without reporting (the user declines the merge-commit question) must not re-announce whatever the
        // last write left behind.
        state.Outcome = WriteOutcome.None;
        state.Writing = true;
        RefreshBusy();
        try
        {
            await body(state).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (IsGitFailure(exception))
        {
            Report(state, WriteOutcome.Failed(GitRemoteFailureKind.Other, GitStrings.GitErrorGitFailed(exception.Message)));
        }
        finally
        {
            state.Writing = false;
            EndWork();
        }

        // A ship write carries no verb of its own: the title it gets is the dock's own ("Git finished"), and its body names
        // what happened.
        Announce(state, state.Running);
    }

    /// <summary>
    /// The local merge in two halves, because the confirmation has to be asked on the UI thread: the pool part does the
    /// preflight and tries the fast-forward, and anything that needs a question comes back here to be asked.
    /// </summary>
    private async Task MergeLocallyCoreAsync(WorktreeState state, string directory, string root, string baseBranch, string branch)
    {
        var preflight = await Task.Run(
                () => PreflightLocalMergeAsync(root, baseBranch, branch, lifetime.Token),
                lifetime.Token)
            .ConfigureAwait(true);
        if (preflight.Refusal is { } refusal)
        {
            Report(state, OutcomeOf(refusal));
            await ReadAfterShipWriteAsync(state, directory).ConfigureAwait(true);
            return;
        }

        if (preflight.Merged is { } merged)
        {
            Report(state, OutcomeOf(merged));
            await ReadAfterShipWriteAsync(state, directory).ConfigureAwait(true);
            return;
        }

        // Diverged: a merge commit writes into the user's mainline, so it is asked for on the UI thread.
        var confirmed = confirm is not null
            && await confirm(
                    GitStrings.GitShipMergeCommitTitle(baseBranch),
                    GitStrings.GitShipMergeCommitMessage(branch, baseBranch))
                .ConfigureAwait(true);
        if (!confirmed || disposed)
        {
            return;
        }

        var outcome = await Task.Run(
                () => RunMergeCommitAsync(root, baseBranch, branch, lifetime.Token),
                lifetime.Token)
            .ConfigureAwait(true);
        Report(state, OutcomeOf(outcome));
        await ReadAfterShipWriteAsync(state, directory).ConfigureAwait(true);
    }

    /// <summary>
    /// Everything the local merge can answer without asking anyone. Both preconditions are re-checked immediately before the
    /// write: the root checkout must be <em>on</em> the default branch (otherwise the session branch would land in whatever
    /// is checked out there) and clean.
    /// </summary>
    private async Task<(GitRemoteResult? Refusal, GitRemoteResult? Merged, bool Diverged)> PreflightLocalMergeAsync(
        string root,
        string baseBranch,
        string branch,
        CancellationToken ct)
    {
        if (await git.IsAncestorAsync(root, branch, baseBranch, ct).ConfigureAwait(false))
        {
            return (new GitRemoteResult(
                GitRemoteFailureKind.None,
                GitStrings.GitShipAlreadyMerged(branch, baseBranch),
                string.Empty), null, false);
        }

        if (await RootCheckoutRefusalAsync(root, baseBranch, ct).ConfigureAwait(false) is { } checkout)
        {
            return (checkout, null, false);
        }

        var fastForward = await git.MergeAsync(root, branch, noFastForward: false, ct).ConfigureAwait(false);
        if (fastForward.Success)
        {
            return (null, fastForward, false);
        }

        // A conflict or a dirty tree is a real refusal to report; anything else from `--ff-only` means the branches
        // diverged, which is exactly the case the user is asked about. (Git's own wording for that varies, so the failure
        // kind is not a reliable test here.)
        return fastForward.Failure is GitRemoteFailureKind.Conflict or GitRemoteFailureKind.DirtyWorkTree
            ? (null, fastForward, false)
            : (null, null, true);
    }

    /// <summary>The merge commit half, re-checking the checkout first: the question may have sat open while nothing else moved.</summary>
    private async Task<GitRemoteResult> RunMergeCommitAsync(string root, string baseBranch, string branch, CancellationToken ct)
    {
        if (await RootCheckoutRefusalAsync(root, baseBranch, ct).ConfigureAwait(false) is { } checkout)
        {
            return checkout;
        }

        return await git.MergeAsync(root, branch, noFastForward: true, ct).ConfigureAwait(false);
    }

    /// <summary>Why the root checkout cannot take the merge: it is not on the default branch, or it has uncommitted changes.</summary>
    private async Task<GitRemoteResult?> RootCheckoutRefusalAsync(string root, string baseBranch, CancellationToken ct)
    {
        var current = await git.GetCurrentBranchAsync(root, ct).ConfigureAwait(false);
        if (!string.Equals(current, baseBranch, StringComparison.Ordinal))
        {
            return new GitRemoteResult(
                GitRemoteFailureKind.Other,
                GitStrings.GitShipRootElsewhere(root, current ?? "(detached)", baseBranch),
                string.Empty);
        }

        var changes = await RootChangeCountAsync(root, ct).ConfigureAwait(false);
        return changes > 0
            ? new GitRemoteResult(
                GitRemoteFailureKind.DirtyWorkTree,
                GitStrings.GitShipRootDirty(root, changes),
                string.Empty)
            : null;
    }

    /// <summary>
    /// How many uncommitted changes (tracked and untracked) the root checkout carries — the one read both the local merge
    /// and the post-merge finale make before touching that checkout.
    /// </summary>
    private async Task<int> RootChangeCountAsync(string root, CancellationToken ct)
    {
        var changes = await git.GetStatusAsync(root, includeUntracked: true, ct).ConfigureAwait(false);
        return changes.Count;
    }

    /// <summary>Re-reads only if the worktree that started the write is still the attached one.</summary>
    private async Task ReadAfterShipWriteAsync(WorktreeState state, string directory)
    {
        if (disposed || !IsCurrent(state) || !string.Equals(context.WorkingDirectory, directory, StringComparison.Ordinal))
        {
            return;
        }

        await ReadCoreAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// 合并 PR: the strategy and the "delete the head branch on the platform" flag come from the dialog. The write itself,
    /// including the follow-up on the root checkout, runs under <see cref="RunShipWriteAsync"/> like the sync verbs: the
    /// worktree is marked writing (so a second click is a no-op and a refresh queues instead of reading a half-finished
    /// merge), and everything it touches was captured before the first await.
    /// </summary>
    private async Task MergePullRequestAsync()
    {
        if (pullRequests is null || composeMerge is null || !CanMergePullRequest || pullRequestNumber is not { } number)
        {
            return;
        }

        // Captured before the dialog and before any await: the answer must act on the worktree and the repository root the
        // user was looking at, not on whatever is attached by the time the platform answers.
        var state = current;
        var directory = context.WorkingDirectory;
        var root = context.ProjectRoot;
        var head = snapshot.Status?.Branch ?? string.Empty;

        // The pull request's own base first: a release branch is a legitimate base while the repository's default is not
        // where this pull request merges, and the finale below must follow the branch it actually merged into.
        var baseBranch = PullRequestBaseBranch ?? defaultBranch ?? string.Empty;
        var choice = await composeMerge(
                new PullRequestMergeRequest(number, head, baseBranch))
            .ConfigureAwait(true);
        if (choice is null || disposed || !IsCurrent(state))
        {
            return;
        }

        await RunShipWriteAsync(async writing =>
        {
            var merged = await Task.Run(
                    () => pullRequests.MergePullRequestAsync(directory, number, choice.Method, choice.DeleteBranch, lifetime.Token),
                    lifetime.Token)
                .ConfigureAwait(true);
            Report(
                writing,
                merged.Success
                    ? WriteOutcome.Success(GitStrings.GitShipMergedNumber(number))
                    : OutcomeOf(merged.Status));

            // 合并后收尾: the merged commits are on the platform, so the root checkout this merge was started from can follow
            // its base branch. Only when there is such a root and the pull request named the base it merged into; a failure
            // here is reported and never turned into a failed merge.
            if (merged.Success && root is { Length: > 0 } projectRoot && baseBranch.Length > 0)
            {
                try
                {
                    var finale = await Task.Run(
                            () => FinalizeMergeAsync(projectRoot, baseBranch, lifetime.Token),
                            lifetime.Token)
                        .ConfigureAwait(true);
                    Report(writing, FinaleResult(number, finale));
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    Report(
                        writing,
                        WriteOutcome.Failed(
                            GitRemoteFailureKind.Other,
                            GitStrings.GitShipMergedFinaleProblem(number, exception.Message)));
                }
            }

            await ReadAfterShipWriteAsync(writing, directory).ConfigureAwait(true);

            // A repository with a merge queue accepts the merge and merges later: the pull request is still open right after
            // a successful call. Saying "merged" there would be a lie, so the row reports the queue instead.
            if (merged.Success && IsCurrent(writing) && pullRequestPhase == PullRequestPhase.Open)
            {
                Report(
                    writing,
                    WriteOutcome.Success(GitStrings.GitShipQueuedNumber(number)));
            }
        }).ConfigureAwait(true);
    }

    /// <summary>
    /// 合并后收尾: fetch with prune on the repository root, then fast-forward the base branch there when the root checkout is
    /// on it and clean. Best effort: a failure is reported, never turned into a failed merge.
    /// </summary>
    private async Task<GitRemoteResult> FinalizeMergeAsync(string root, string baseBranch, CancellationToken ct)
    {
        // The same network budget the row's own fetch and pull use: the finale must not hang longer than a manual verb.
        var network = NetworkOptions();
        var fetched = await git.FetchAsync(root, null, network, ct).ConfigureAwait(false);
        if (!fetched.Success)
        {
            return fetched;
        }

        // The pull below integrates the checkout's upstream; on any other branch it would move work the user did not merge
        // into, so the mismatch is a skip and says where the checkout is instead.
        var branch = await git.GetCurrentBranchAsync(root, ct).ConfigureAwait(false);
        if (!string.Equals(branch, baseBranch, StringComparison.Ordinal))
        {
            return GitRemoteResult.Ok(GitStrings.GitShipFinaleSkipped(baseBranch, branch ?? "HEAD"));
        }

        if (await RootChangeCountAsync(root, ct).ConfigureAwait(false) is > 0)
        {
            return GitRemoteResult.Ok(GitStrings.GitShipFinaleDirty(baseBranch));
        }

        // Always a fast-forward, whatever the row's pull strategy says: this step runs without a question on a checkout the
        // user did not ask to change, so a base branch with local commits of its own is left alone (and the refusal
        // reported) rather than rebased or merged behind the user's back.
        var pulled = await git.PullAsync(root, GitPullStrategy.FastForwardOnly, network, ct).ConfigureAwait(false);
        if (!pulled.Success)
        {
            return pulled;
        }

        // Where the base branch landed: the short commit when git can name it, else the base branch itself.
        var commit = await git.RevParseAsync(root, "HEAD", ct).ConfigureAwait(false);
        var updated = commit is { Length: > 0 } ? Shorten(commit) : baseBranch;
        return GitRemoteResult.Ok(GitStrings.GitShipFinaleUpdated(baseBranch, updated));
    }

    /// <summary>The follow-up's outcome in the toast's words: still merged, plus what the fetch and pull did or why they failed.</summary>
    private static WriteOutcome FinaleResult(int number, GitRemoteResult finale) =>
        finale.Success
            ? WriteOutcome.Success(GitStrings.GitShipMergedWithFinale(number, finale.Message))
            : WriteOutcome.Failed(
                finale.Failure,
                GitStrings.GitShipMergedFinaleProblem(number, finale.Message));

    /// <summary>
    /// 标记为可评审: takes the draft out of draft on the platform. Nothing is destroyed and the pull request stays the same
    /// otherwise, so it runs without a question. It is a ship write like the others: the row is busy for its duration (a
    /// second click cannot ask twice) and is released afterwards. Only a success re-reads, because only a success changed
    /// anything – a refusal keeps the platform's words instead of replacing them with a read problem.
    /// </summary>
    private async Task MarkPullRequestReadyAsync()
    {
        if (pullRequests is null || !CanMarkPullRequestReady || pullRequestNumber is not { } number)
        {
            return;
        }

        var directory = context.WorkingDirectory;
        await RunShipWriteAsync(async writing =>
        {
            var ready = await Task.Run(
                    () => pullRequests.MarkPullRequestReadyAsync(directory, number, lifetime.Token),
                    lifetime.Token)
                .ConfigureAwait(true);
            Report(
                writing,
                ready.Success
                    ? WriteOutcome.Success(GitStrings.GitShipReadyNumber(number))
                    : OutcomeOf(ready.Status));
            if (ready.Success)
            {
                await ReadAfterShipWriteAsync(writing, directory).ConfigureAwait(true);
            }
        }).ConfigureAwait(true);
    }

    /// <summary>删除远程分支: irreversible on the platform, so it exists only after the merge and only behind a question.</summary>
    private async Task DeleteRemoteBranchAsync()
    {
        if (!CanDeleteRemoteBranch || confirm is null || UpstreamBranchParts() is not { } tracked)
        {
            return;
        }

        // Captured before the dialog: the answer must act on the worktree the user was looking at, not on whatever is
        // attached by the time they answer.
        var state = current;
        var directory = context.WorkingDirectory;
        var (remote, branch) = tracked;
        var confirmed = await confirm(
                GitStrings.GitShipDeleteRemoteTitle(remote, branch),
                GitStrings.GitShipDeleteRemoteMessage)
            .ConfigureAwait(true);
        if (!confirmed || disposed || !IsCurrent(state))
        {
            return;
        }

        await RunShipWriteAsync(async writing =>
        {
            var deleted = await Task.Run(
                    () => git.DeleteRemoteBranchAsync(directory, remote, branch, lifetime.Token),
                    lifetime.Token)
                .ConfigureAwait(true);
            Report(writing, OutcomeOf(deleted));
            await ReadAfterShipWriteAsync(writing, directory).ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    /// <summary>
    /// The remote and the <em>remote</em> branch name behind the upstream ("origin/release-x" → origin + release-x). The local
    /// name is the wrong thing to delete: a branch may legally track a differently named remote branch, and deleting the
    /// local name would take out an unrelated one.
    /// </summary>
    private (string Remote, string Branch)? UpstreamBranchParts()
    {
        if (snapshot.Status?.Upstream is not { Length: > 0 } upstream)
        {
            return null;
        }

        var slash = upstream.IndexOf('/', StringComparison.Ordinal);
        return slash > 0 && slash + 1 < upstream.Length
            ? (upstream[..slash], upstream[(slash + 1)..])
            : null;
    }

    /// <summary>The base branch the platform reported for the pull request; used when git cannot name the default branch.</summary>
    private string? PullRequestBaseBranch => pullRequestBaseBranch;

    private string? pullRequestBaseBranch;

    private void OpenPullRequestInBrowser() => OpenUrl(PullRequestUrl);

    private void OpenUrl(string url)
    {
        if (url is not { Length: > 0 })
        {
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Report(current, WriteOutcome.Failed(GitRemoteFailureKind.Other, GitStrings.GitErrorGitFailed(exception.Message)));
            Announce(current, GitAction.None);
        }
    }

    public RelayCommand FetchCommand { get; }

    public RelayCommand PullCommand { get; }

    /// <summary>Push; sets the upstream on the first push. Never forces.</summary>
    public RelayCommand PushCommand { get; }

    public RelayCommand AbortOperationCommand { get; }

    public RelayCommand ContinueOperationCommand { get; }

    /// <summary>Follows the active session; an empty context clears the row.</summary>
    public void Attach(PanelContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (disposed)
        {
            return;
        }

        var previous = this.context;
        this.context = context;
        fullWrites = context.GitWrites;
        commitWrites = context.GitCommits;
        var scoped = !context.GitWrites && context.GitCommits && commitScopes is not null;
        if (scoped != ownScoped)
        {
            ownScoped = scoped;
            ownPaths = null;
        }
        if (previous.GitWrites != context.GitWrites || previous.GitCommits != context.GitCommits)
        {
            // Root and agent-session tabs of one worktree share every read; only the write policy differs.
            dockMode = DockMode.Idle;
            frozenScope = null;
            RaiseTexts();
            NotifyCommands();
        }

        // The row reads the workspace's git state, not the session's: switching to another session of the same worktree (a
        // restore, a promoted session, the root and its agent session) keeps the reads and only the write policy changes.
        var active = HasContext;
        var changed = !string.Equals(previous.WorkingDirectory, context.WorkingDirectory, StringComparison.Ordinal);
        if (changed)
        {
            // A read belongs to the context it was started for: it is cancelled and can no longer apply anything. A
            // write is left running; its outcome is recorded on its own worktree and shown when that one is attached.
            CancelRead();
            refreshQueued = false;
            current = active ? StateFor(context.WorkingDirectory) : emptyState;
            if (!active)
            {
                emptyState.Outcome = WriteOutcome.None;
            }
        }

        if (changed || !active)
        {
            // Nothing of the previous workspace may stay on screen while the new read is in flight.
            Clear();
        }

        if (active && changed)
        {
            RequestRefresh();
        }
    }

    /// <summary>Called by the main window after a main-session turn finished, so the row re-reads local state.</summary>
    public void NotifyTurnCompleted(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        if (disposed || !string.Equals(sessionId, context.SessionId, StringComparison.Ordinal))
        {
            return;
        }

        RequestRefresh();
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        RepositoryRemotes.Added -= OnRemoteAdded;
        refreshQueued = false;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;

        // Cancel only: the git call in flight may still be registering on a token, and it reports cancellation as an
        // OperationCanceledException that the work item already handles.
        CancelRead();
        lifetime.Cancel();
        RefreshBusy();
    }

    // ---------------------------------------------------------------- work items

    /// <summary>
    /// Starts a work body without tying a command to its duration: busy-ness is the row's own (per worktree), a command
    /// that stayed "running" until a push finished would keep the same button disabled for the session switched to.
    /// </summary>
    private void Launch(Func<Task> body, GitAction action = GitAction.None) => _ = LaunchAsync(body, action);

    private async Task LaunchAsync(Func<Task> body, GitAction action)
    {
        var state = current;
        if (action != GitAction.None)
        {
            state.Running = action;
            if (IsCurrent(state))
            {
                RaiseRunning();
            }
        }

        try
        {
            await body().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ReportCommandFailure(exception);
        }
        finally
        {
            if (action != GitAction.None)
            {
                state.Running = GitAction.None;
                if (!disposed && IsCurrent(state))
                {
                    RaiseRunning();
                }
            }
        }
    }

    private void RaiseRunning()
    {
        OnPropertyChanged(nameof(Running));
        OnPropertyChanged(nameof(IsFetchRunning));
        OnPropertyChanged(nameof(IsPullRunning));
        OnPropertyChanged(nameof(IsPushRunning));
        OnPropertyChanged(nameof(IsPrimaryRunning));
        OnPropertyChanged(nameof(PrimaryText));
    }

    /// <summary>Starts a read of the current context, or remembers that one is wanted once the work item that is running ends.</summary>
    private void RequestRefresh()
    {
        if (disposed || !HasContext)
        {
            return;
        }

        if (busy)
        {
            refreshQueued = true;
            return;
        }

        Launch(ReadOnlyAsync);
    }

    /// <summary>A read outside any write. A no-op while busy, so it never queues a second one.</summary>
    private async Task ReadOnlyAsync()
    {
        if (disposed || busy || !HasContext)
        {
            return;
        }

        try
        {
            await ReadCoreAsync().ConfigureAwait(true);
        }
        finally
        {
            EndWork();
        }
    }

    /// <summary>
    /// One read of the whole local state for the attached context, applied on the UI thread as one snapshot. The read runs
    /// under its own source, which <see cref="CancelRead"/> cancels when the context changes; a cancelled or superseded
    /// read applies nothing. A failing read leaves the last operation's notice alone and says so itself: every number the row
    /// keeps is then unverified, and the row has no line to say it with.
    /// </summary>
    private async Task ReadCoreAsync()
    {
        var workingDirectory = context.WorkingDirectory;
        var source = new CancellationTokenSource();
        readSource = source;
        refreshQueued = false;
        RefreshBusy();
        try
        {
            var read = await Task.Run(() => ReadSnapshotAsync(workingDirectory, source.Token), source.Token)
                .ConfigureAwait(true);
            if (IsCurrentRead(source))
            {
                Apply(read);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (IsGitFailure(exception))
        {
            if (IsCurrentRead(source))
            {
                ReportReadFailure(workingDirectory, exception.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(readSource, source))
            {
                readSource = null;
            }

            source.Dispose();
        }
    }

    /// <summary>Reads branch state, remotes and the in-progress operation; runs on a pool thread.</summary>
    private async Task<GitSnapshot> ReadSnapshotAsync(string workingDirectory, CancellationToken ct)
    {
        if (!await git.IsRepositoryAsync(workingDirectory, ct).ConfigureAwait(false))
        {
            return GitSnapshot.Empty;
        }

        var status = await git.GetBranchStatusAsync(workingDirectory, ct).ConfigureAwait(false);
        var remotes = await git.GetRemotesAsync(workingDirectory, ct).ConfigureAwait(false);
        var conflicts = await git.GetConflictStateAsync(workingDirectory, ct).ConfigureAwait(false);
        var pullRequest = await ReadPullRequestAsync(workingDirectory, status, PrimaryRemote(remotes), ct).ConfigureAwait(false);
        var defaultBranch = StripRemotePrefix(await git.GetDefaultBranchAsync(workingDirectory, ct).ConfigureAwait(false));
        var dirty = await git.GetStatusAsync(workingDirectory, ct).ConfigureAwait(false);
        return new GitSnapshot(status, remotes, conflicts, pullRequest, defaultBranch, dirty);
    }

    /// <summary>
    /// <c>GetDefaultBranchAsync</c> answers with the ref a fresh clone would follow, which can be <c>origin/main</c>; a local
    /// merge needs the branch name in the root checkout, so the remote prefix is stripped.
    /// </summary>
    private static string? StripRemotePrefix(string? branch)
    {
        if (branch is not { Length: > 0 })
        {
            return null;
        }

        var slash = branch.IndexOf('/', StringComparison.Ordinal);
        return slash > 0 && !string.Equals(branch, "origin/HEAD", StringComparison.Ordinal)
            ? branch[(slash + 1)..]
            : branch;
    }

    /// <summary>
    /// The branch's pull request, read on the pool thread next to the local state. Only a branch that has been published can
    /// have one, so an unpublished branch costs no platform call at all, and neither does a remote whose platform has no
    /// adapter (<see cref="PrPlatformBinding"/>): that is <see cref="PullRequestPhase.Unavailable"/> with a fixed reason, while
    /// local git stays fully usable. "No pull request" is a state, not a failure; the platform's tool being missing or not
    /// signed in is <see cref="PullRequestPhase.Unavailable"/>, which must never be drawn as "none".
    /// </summary>
    private async Task<PrRead> ReadPullRequestAsync(string workingDirectory, GitBranchStatus status, GitRemote? remote, CancellationToken ct)
    {
        if (pullRequests is null || status.Branch is not { Length: > 0 } || status.Upstream is null)
        {
            return PrRead.None;
        }

        if (!PrPlatformBinding.IsBound(remote?.FetchUrl))
        {
            return PrRead.Unavailable(GitStrings.GitShipPlatformUnsupported);
        }

        var availability = await pullRequests.GetAvailabilityAsync(workingDirectory, ct).ConfigureAwait(false);
        if (!availability.IsReady)
        {
            return PrRead.Unavailable(availability.Detail);
        }

        var result = await pullRequests.ViewPullRequestAsync(workingDirectory, null, ct).ConfigureAwait(false);
        if (result.Value is { } info)
        {
            var phase = info.State switch
            {
                PrState.Merged => PullRequestPhase.Merged,
                PrState.Closed => PullRequestPhase.Closed,
                _ => info.IsDraft ? PullRequestPhase.Draft : PullRequestPhase.Open,
            };
            return new PrRead(phase, info.Number, info.Url, null, info.Readiness, info.BaseRefName);
        }

        if (result.PullRequestNotFound)
        {
            return PrRead.None;
        }

        return PrRead.Unavailable(result.Status.Message);
    }

    /// <summary>
    /// One write on the attached worktree, run off the UI thread. The write runs to the end even if another session is
    /// attached meanwhile; its outcome is announced once it is done, and it belongs to its own <see cref="WorktreeState"/>
    /// rather than to whatever is attached by then.
    /// <para>Nothing of it lands in the row: a 28 px branch line has room for a state readout, not for git's stderr (which
    /// used to overlap the icons and squeeze the branch name out). Every outcome — git's own sentence, a refusal, an
    /// operation that failed — goes to the notification center, where a failure stays until the user closes it.</para>
    /// </summary>
    private async Task RunOperationAsync(
        Func<string, CancellationToken, Task<GitRemoteResult>> operation,
        GitAction verb = GitAction.None)
    {
        if (disposed || busy)
        {
            return;
        }

        if (!HasContext)
        {
            Report(current, WriteOutcome.Failed(GitRemoteFailureKind.Other, GitStrings.GitErrorNoRepository));
            Announce(current, GitAction.None);
            return;
        }

        var state = current;
        var workingDirectory = context.WorkingDirectory;
        changesGeneration++;
        changesSince = System.Diagnostics.Stopwatch.GetTimestamp();
        state.Outcome = WriteOutcome.None;
        state.Writing = true;
        RefreshBusy();
        try
        {
            GitRemoteResult? outcome = null;
            try
            {
                outcome = await Task.Run(() => operation(workingDirectory, lifetime.Token), lifetime.Token)
                    .ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception) when (IsGitFailure(exception))
            {
                Report(state, WriteOutcome.Failed(GitRemoteFailureKind.Other, GitStrings.GitErrorGitFailed(exception.Message)));
            }

            if (disposed)
            {
                return;
            }

            if (outcome is not null)
            {
                Report(state, OutcomeOf(outcome));
            }

            if (IsCurrent(state))
            {
                await ReadCoreAsync().ConfigureAwait(true);
            }
        }
        finally
        {
            state.Writing = false;
            EndWork();
        }

        // The verb is the write's own, not `state.Running`: a commit-and-push runs its push inside the commit's `Launch`,
        // so reading the flag back would title a push "Git finished".
        Announce(state, verb == GitAction.None ? state.Running : verb);
    }

    /// <summary>
    /// One operation's result in the toast's words. A failure says why it failed and what to do about it (sign in, pull first,
    /// add a remote) first, then git's own words as the detail: the toast caps its body at four lines and shows the rest on
    /// hover, so the explanation goes first and is never clipped by a long <c>fatal:</c>. The failure's key is the worktree, so
    /// a user who retries a push three times gets one toast counting ×3 instead of three.
    /// </summary>
    private static WriteOutcome OutcomeOf(GitRemoteResult outcome) =>
        outcome.Success
            ? WriteOutcome.Success(outcome.Message)
            : WriteOutcome.Failed(
                outcome.Failure,
                HintFor(outcome.Failure) + "\n" +
                (outcome.StandardError.Trim() is { Length: > 0 } error ? error : outcome.Message));

    /// <summary>Releases the busy flag and runs the refresh that a context change or a turn completion queued behind the work item.</summary>
    private void EndWork()
    {
        RefreshBusy();
        if (refreshQueued && !busy && !disposed && HasContext)
        {
            Launch(ReadOnlyAsync);
        }
    }

    /// <summary>Recomputes <see cref="IsBusy"/> for the attached worktree; the one place that writes the flag.</summary>
    private void RefreshBusy()
    {
        var now = !disposed && (current.Writing || readSource is not null);
        if (busy == now)
        {
            return;
        }

        busy = now;
        OnPropertyChanged(nameof(IsBusy));
        NotifyCommands();
    }

    private void CancelRead()
    {
        var running = readSource;
        if (running is null)
        {
            return;
        }

        // The read's owner disposes the source once its task has unwound; here it only stops counting as the current one.
        readSource = null;
        running.Cancel();
    }

    private bool IsCurrentRead(CancellationTokenSource source) => !disposed && ReferenceEquals(readSource, source);

    private bool IsCurrent(WorktreeState state) => !disposed && ReferenceEquals(current, state);

    private bool HasContext => context.HasSession && context.WorkingDirectory.Length > 0;

    /// <summary>The remembered state of a worktree, created on first use; a full table drops its least recently attached idle entry.</summary>
    private WorktreeState StateFor(string workingDirectory)
    {
        if (!worktrees.TryGetValue(workingDirectory, out var state))
        {
            EvictIfFull();
            state = new WorktreeState(workingDirectory);
            worktrees.Add(workingDirectory, state);
        }

        state.LastUsed = ++useClock;
        return state;
    }

    private void EvictIfFull()
    {
        if (worktrees.Count < MaxRememberedWorktrees)
        {
            return;
        }

        WorktreeState? oldest = null;
        foreach (var candidate in worktrees.Values)
        {
            if (candidate.Writing || candidate.Running != GitAction.None || ReferenceEquals(candidate, current))
            {
                continue;
            }

            if (oldest is null || candidate.LastUsed < oldest.LastUsed)
            {
                oldest = candidate;
            }
        }

        if (oldest is not null)
        {
            worktrees.Remove(oldest.Key);
        }
    }

    // ---------------------------------------------------------------- commands

    private bool CanRead() => !disposed && !busy && HasContext;

    private bool CanOperate() => CanRead() && snapshot.HasRepository;

    /// <summary>Fetch is read-only and only needs a repository and a remote; it stays in an agent-session tab.</summary>
    private bool CanFetchRow() => CanOperate() && HasRemote;

    /// <summary>
    /// Pulling needs an upstream, not a behind count: <see cref="Behind"/> only becomes true after a fetch, so gating the
    /// verb on it would leave the one action that brings the commits in unreachable until something else fetched. The
    /// number on the button is information; the command is the user's call. Only the root session pulls.
    /// </summary>
    private bool CanPullRow() => fullWrites && CanOperate() && HasUpstream;

    /// <summary>
    /// Push needs a remote and a branch — same reasoning as pull: the ahead count is as stale as the last fetch, so it
    /// never gates the verb. With nothing to send git answers "Everything up-to-date", which is a truthful result. Only the
    /// root session pushes.
    /// </summary>
    private bool CanPushRow() => fullWrites && CanOperate() && HasRemote && !IsDetached;

    private void NotifyCommands()
    {
        foreach (var command in commands)
        {
            command.NotifyCanExecuteChanged();
        }
    }

    private async Task FetchAsync()
    {
        var network = NetworkOptions();
        await RunOperationAsync((directory, token) => git.FetchAsync(directory, remote: null, network, token), GitAction.Fetch)
            .ConfigureAwait(true);
    }

    private async Task PullAsync()
    {
        var strategy = settings.PullStrategy();
        var network = NetworkOptions();
        await RunOperationAsync((directory, token) => git.PullAsync(directory, strategy, network, token), GitAction.Pull)
            .ConfigureAwait(true);
    }

    private async Task PushAsync()
    {
        // Pushing straight to the branch everything else merges into is the one push that cannot be reviewed afterwards, so it
        // is asked about first — and the question is raised here, on the UI thread, before any pool work starts.
        if (NeedsSharedBranchConfirmation())
        {
            var baseBranch = defaultBranch!;
            var confirmed = confirm is not null
                && await confirm(
                        GitStrings.GitShipPushSharedTitle(baseBranch),
                        HasUpstream
                            ? GitStrings.GitShipPushSharedMessage(baseBranch, Ahead)
                            : GitStrings.GitShipPushSharedMessageFirst(baseBranch))
                    .ConfigureAwait(true);
            if (!confirmed || disposed)
            {
                return;
            }
        }

        var push = new GitPushOptions { SetUpstream = !HasUpstream };
        var network = NetworkOptions();
        await RunOperationAsync((directory, token) => git.PushAsync(directory, push, network, token), GitAction.Push)
            .ConfigureAwait(true);
    }

    private async Task AbortOperationAsync() =>
        await RunOperationAsync((directory, token) => git.AbortOperationAsync(directory, token), GitAction.Abort)
            .ConfigureAwait(true);

    private async Task ContinueOperationAsync() =>
        await RunOperationAsync((directory, token) => git.ContinueOperationAsync(directory, token), GitAction.Continue)
            .ConfigureAwait(true);

    /// <summary>
    /// True when this push goes to the branch every other branch merges into, with something to send. A push that would only
    /// report "everything up to date" is not worth a question.
    /// </summary>
    private bool NeedsSharedBranchConfirmation() =>
        confirm is not null
        && defaultBranch is { Length: > 0 } shared
        && string.Equals(snapshot.Status?.Branch, shared, StringComparison.Ordinal)
        && (Ahead > 0 || !HasUpstream);

    /// <summary>The network calls read the timeout per operation, so a settings change needs no restart.</summary>
    private GitNetworkOptions NetworkOptions() => new() { Timeout = settings.NetworkTimeout() };

    private void ReportCommandFailure(Exception exception)
    {
        Report(current, WriteOutcome.Failed(GitRemoteFailureKind.Other, GitStrings.GitErrorGitFailed(exception.Message)));
        Announce(current, GitAction.None);
    }

    // ---------------------------------------------------------------- state application

    /// <summary>Applies one immutable read as a whole, on the UI thread.</summary>
    private void Apply(GitSnapshot read)
    {
        snapshot = read;
        pullRequestPhase = read.PullRequest.Phase;
        pullRequestNumber = read.PullRequest.Number;
        pullRequestUrl = read.PullRequest.Url;
        pullRequestProblem = read.PullRequest.Problem;
        pullRequestReadiness = read.PullRequest.Readiness;
        pullRequestBaseBranch = read.PullRequest.BaseBranch;
        defaultBranch = read.DefaultBranch;
        changesGeneration++;
        changesSince = System.Diagnostics.Stopwatch.GetTimestamp();
        changes = read.Changes;
        if (changes.Count == 0)
        {
            dockMode = DockMode.Idle;
            frozenScope = null;
        }

        ConflictedFiles.Clear();
        var workingDirectory = context.WorkingDirectory;
        foreach (var path in read.Conflicts.ConflictedPaths)
        {
            ConflictedFiles.Add(new ConflictedFileItem(path, openFile, workingDirectory));
        }

        RaiseTexts();
        NotifyCommands();
    }

    /// <summary>
    /// Records what a write leaves to say on the worktree that ran it. Nothing is shown from here: the write announces it once
    /// it is done (<see cref="Announce"/>), so an operation that ends with several answers (a merge, then the root checkout
    /// following its base) says the last one and only it - the "last word wins" the branch row's single line used to have.
    /// </summary>
    private void Report(WorktreeState state, WriteOutcome outcome) => state.Outcome = outcome;

    /// <summary>
    /// Says one finished write's outcome, once: a success toast titled by the verb (4 s), or the failure toast whose text the
    /// row used to borrow for its line (<see cref="NotificationLevel.Error"/>, which stays until the user closes it - it is
    /// often the only record of what git said).
    /// </summary>
    private void Announce(WorktreeState state, GitAction verb)
    {
        var outcome = state.Outcome;
        if (outcome.IsSilent)
        {
            return;
        }

        if (outcome.IsFailure)
        {
            notifications.Notify(
                NotificationLevel.Error,
                NotificationsStrings.NotificationsTitleGitOperationFailedText(),
                LocText.Literal(outcome.Text),
                "git-op:" + state.Key);
            return;
        }

        notifications.Notify(NotificationLevel.Success, SuccessTitle(verb), LocText.Literal(outcome.Text));
    }

    /// <summary>The success toast's title: the verb that just finished, or git's own words when no verb was running.</summary>
    private static LocText SuccessTitle(GitAction action) => action switch
    {
        GitAction.Fetch => NotificationsStrings.NotificationsTitleGitFetchedText(),
        GitAction.Pull => NotificationsStrings.NotificationsTitleGitPulledText(),
        GitAction.Push => NotificationsStrings.NotificationsTitleGitPushedText(),
        _ => NotificationsStrings.NotificationsTitleGitDoneText(),
    };

    /// <summary>
    /// A read that failed leaves every number the row keeps unverified, and the row has no line to say so: a warning names the
    /// problem, and the next successful read makes it irrelevant. Keyed by the worktree, so three failing refreshes are one
    /// card counting ×3.
    /// </summary>
    private void ReportReadFailure(string workingDirectory, string message) =>
        notifications.Notify(
            NotificationLevel.Warning,
            NotificationsStrings.NotificationsTitleGitRefreshFailedText(),
            LocText.Literal(GitStrings.GitErrorGitFailed(message)),
            "git-read:" + workingDirectory);

    /// <summary>
    /// Empties everything the row shows about a repository. What a write left to say is not part of it: it belongs to the
    /// attached worktree's <see cref="WorktreeState"/> and has already been announced when the write finished.
    /// </summary>
    private void Clear()
    {
        snapshot = GitSnapshot.Empty;
        changes = [];
        picked = [];
        frozenScope = null;
        dockMode = DockMode.Idle;
        commitMessage = string.Empty;
        OnPropertyChanged(nameof(CommitMessage));
        pullRequestPhase = PullRequestPhase.Unknown;
        pullRequestNumber = null;
        pullRequestUrl = null;
        pullRequestProblem = null;
        pullRequestReadiness = PrMergeReadiness.Unknown;
        pullRequestBaseBranch = null;
        ConflictedFiles.Clear();
        RaiseTexts();
        RefreshBusy();
        NotifyCommands();
    }

    /// <summary>Re-reads every language-dependent text; called after a state change and on <c>Loc.LanguageChanged</c>.</summary>
    private void RaiseTexts()
    {
        OnPropertyChanged(nameof(HasRepository));
        OnPropertyChanged(nameof(BranchLabel));
        OnPropertyChanged(nameof(HasBranch));
        OnPropertyChanged(nameof(Ahead));
        OnPropertyChanged(nameof(Behind));
        OnPropertyChanged(nameof(AheadText));
        OnPropertyChanged(nameof(BehindText));
        OnPropertyChanged(nameof(HasAhead));
        OnPropertyChanged(nameof(HasBehind));
        OnPropertyChanged(nameof(AheadBehindText));
        OnPropertyChanged(nameof(UpstreamText));
        OnPropertyChanged(nameof(HasUpstream));
        OnPropertyChanged(nameof(HasRemote));
        OnPropertyChanged(nameof(IsDetached));
        OnPropertyChanged(nameof(PushTarget));
        OnPropertyChanged(nameof(OperationText));
        OnPropertyChanged(nameof(HasOperation));
        OnPropertyChanged(nameof(FetchTooltip));
        OnPropertyChanged(nameof(PullTooltip));
        OnPropertyChanged(nameof(PushTooltip));
        OnPropertyChanged(nameof(BranchTooltip));
        OnPropertyChanged(nameof(RowAutomationName));
        OnPropertyChanged(nameof(StrategyText));
        OnPropertyChanged(nameof(PullRequestPhase));
        OnPropertyChanged(nameof(ShowsWriteActions));
        OnPropertyChanged(nameof(CanComposePullRequest));
        OnPropertyChanged(nameof(RemoteStateText));
        OnPropertyChanged(nameof(CompareUrl));
        OnPropertyChanged(nameof(HasCompareUrl));
        OnPropertyChanged(nameof(PullRequestLabel));
        OnPropertyChanged(nameof(PullRequestNumberText));
        OnPropertyChanged(nameof(HasPullRequestState));
        OnPropertyChanged(nameof(PullRequestUrl));
        OnPropertyChanged(nameof(PullRequestProblemText));
        OnPropertyChanged(nameof(DefaultBranchLabel));
        OnPropertyChanged(nameof(CanMergePullRequest));
        OnPropertyChanged(nameof(CanMarkPullRequestReady));
        OnPropertyChanged(nameof(CanDeleteRemoteBranch));
        OnPropertyChanged(nameof(ShipActions));
        RebuildShipActions();
        RaiseDockTexts();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A notification from another thread belongs to a row whose window is gone: the properties raised
        // here are bound to controls that live on their own thread.
        if (!disposed && Environment.CurrentManagedThreadId == uiThread)
        {
            RaiseTexts();
        }
    }

    /// <summary>The one line that says why a failure happened and what to do about it; the toast puts it above git's own
    /// words, which are the detail rather than the explanation.</summary>
    private static string HintFor(GitRemoteFailureKind failure) => failure switch
    {
        GitRemoteFailureKind.AuthenticationFailed => GitStrings.GitHintAuthentication,
        GitRemoteFailureKind.NonFastForward => GitStrings.GitHintNonFastForward,
        GitRemoteFailureKind.Conflict => GitStrings.GitHintConflict,
        GitRemoteFailureKind.RemoteNotFound => GitStrings.GitHintRemoteNotFound,
        GitRemoteFailureKind.NoUpstream => GitStrings.GitHintNoUpstream,
        GitRemoteFailureKind.DirtyWorkTree => GitStrings.GitHintDirtyWorkTree,
        GitRemoteFailureKind.Network => GitStrings.GitHintNetwork,
        GitRemoteFailureKind.TimedOut => GitStrings.GitHintTimedOut,
        _ => GitStrings.GitHintUnclassified,
    };

    private static string Shorten(string commit) =>
        commit.Length <= ShortCommitLength ? commit : commit[..ShortCommitLength];

    /// <summary>The failures a git call can report besides its own <see cref="GitRemoteResult"/> (missing executable, I/O).</summary>
    private static bool IsGitFailure(Exception exception) =>
        exception is GitException or IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or ObjectDisposedException;

    private long useClock;

    /// <summary>
    /// What the row remembers about one worktree: whether a write is running for it, and the outcome of its last operation.
    /// Lives in the bounded table; read and written on the UI thread only.
    /// </summary>
    private sealed class WorktreeState(string key)
    {
        public string Key { get; } = key;

        public bool Writing { get; set; }

        /// <summary>The verb this worktree has in flight, for the row's pulse; <see cref="GitAction.None"/> when idle.</summary>
        public GitAction Running { get; set; }

        /// <summary>What the last write of this worktree left to say; announced once, at the end of that write.</summary>
        public WriteOutcome Outcome { get; set; } = WriteOutcome.None;

        /// <summary>Order of attachment, for eviction.</summary>
        public long LastUsed { get; set; }
    }

    /// <summary>One immutable read of the session's repository, built on a pool thread and applied in one go.</summary>
    private readonly record struct GitSnapshot(
        GitBranchStatus? Status,
        IReadOnlyList<GitRemote> Remotes,
        GitConflictState Conflicts,
        PrRead PullRequest,
        string? DefaultBranch,
        IReadOnlyList<GitStatusEntry> Changes)
    {
        /// <summary>No repository, no branch: everything the row shows is empty.</summary>
        public static GitSnapshot Empty { get; } = new(
            null,
            Array.Empty<GitRemote>(),
            new GitConflictState(GitOperationKind.None, Array.Empty<string>()),
            PrRead.None,
            null,
            Array.Empty<GitStatusEntry>());

        public bool HasRepository => Status is not null;
    }

    /// <summary>One read of the branch's pull request: the phase, its number and address when it has one, or why there is none.</summary>
    private readonly record struct PrRead(
        PullRequestPhase Phase,
        int? Number,
        string? Url,
        string? Problem,
        PrMergeReadiness Readiness,
        string? BaseBranch)
    {
        /// <summary>Read, and this branch has no pull request — the one state in which creating one is offered.</summary>
        public static PrRead None { get; } = new(PullRequestPhase.None, null, null, null, PrMergeReadiness.Unknown, null);

        public static PrRead Unavailable(string? problem) =>
            new(
                PullRequestPhase.Unavailable,
                null,
                null,
                problem is { Length: > 0 } ? problem : GitStrings.GitShipPlatformUnavailable,
                PrMergeReadiness.Unknown,
                null);
    }

    /// <summary>
    /// What one write leaves to say to the user. The branch row has no line any more, so this is the toast's payload: the failure
    /// kind decides its level, and the text is its body.
    /// </summary>
    private readonly record struct WriteOutcome(GitRemoteFailureKind Kind, string Text)
    {
        public static WriteOutcome None { get; } = new(GitRemoteFailureKind.None, string.Empty);

        public static WriteOutcome Success(string text) => new(GitRemoteFailureKind.None, text);

        public static WriteOutcome Failed(GitRemoteFailureKind kind, string text) => new(kind, text);

        /// <summary>Nothing to say: a cancellation, or a success that already has a notification of its own (a commit's subject).</summary>
        public bool IsSilent => Kind == GitRemoteFailureKind.None && Text.Length == 0;

        public bool IsFailure => Kind != GitRemoteFailureKind.None;
    }

    /// <summary>The ahead/behind pair, or null when there is nothing to compare against.</summary>
    private (int Ahead, int Behind)? Counts =>
        snapshot.Status is { Upstream: not null, UpstreamGone: false } status
            && status.Ahead is { } ahead
            && status.Behind is { } behind
            ? (ahead, behind)
            : null;

    /// <summary>The short head commit, for the branch tooltip; empty outside a repository.</summary>
    private string HeadShort => snapshot.Status?.HeadCommit is { Length: > 0 } head ? Shorten(head) : string.Empty;
}

/// <summary>Which verb a running work item belongs to, so the row can show where the work is.</summary>
internal enum GitAction
{
    None,
    Fetch,
    Pull,
    Push,
    Commit,
    Continue,
    Abort,
}

/// <summary>One unmerged file of a stopped rebase/merge; a row that opens it in the editor when one can be opened.</summary>
internal sealed class ConflictedFileItem
{
    public ConflictedFileItem(string path, Action<string>? openFile, string workingDirectory)
    {
        Path = path;
        FullPath = System.IO.Path.IsPathRooted(path) || workingDirectory.Length == 0
            ? path
            : System.IO.Path.Combine(workingDirectory, path);
        OpenCommand = new RelayCommand(
            () =>
            {
                if (openFile is not null)
                {
                    openFile(FullPath);
                }
            },
            () => openFile is not null);
    }

    /// <summary>The repository-relative path, as git reports it (what the reviewer recognises).</summary>
    public string Path { get; }

    /// <summary>The absolute path handed to the editor.</summary>
    public string FullPath { get; }

    public RelayCommand OpenCommand { get; }
}
