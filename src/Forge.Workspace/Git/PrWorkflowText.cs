using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Workspace;

/// <summary>
/// The written guidance behind the pull request tools, one text per phase of the work. The gates in the tools are
/// enforced by code; these texts are what the agent reads to know how to do the parts code cannot judge. They are C#
/// raw-string constants (no embedded resources) and are served by the read-only <c>pr_workflow</c> tool.
/// </summary>
public static class PrWorkflowText
{
    public const string CreatingPhase = "creating";
    public const string SyncingPhase = "syncing";
    public const string BodyPhase = "body";
    public const string ChecksPhase = "checks";
    public const string ReviewCommentsPhase = "review-comments";

    /// <summary>Every phase name, in the order a pull request goes through them.</summary>
    public static IReadOnlyList<string> Phases { get; } =
        [CreatingPhase, SyncingPhase, BodyPhase, ChecksPhase, ReviewCommentsPhase];

    public const string Creating = """
        # Creating a pull request (tool: pr_create)

        ## Order of work
        1. Complete work as grouped todo steps (marking each step `done` commits it). Nothing may remain uncommitted, including untracked files.
        2. Run the project's build and tests on the final code; note exact commands and outcomes.
        3. Self-review the full branch diff: call `git_diff` with no `paths` and `stat_only: false` (default base). Clean up debug output, commented-out code, scratch files, unrelated edits, and secrets; commit cleanup and re-read `git_diff` at the new HEAD.
        4. Update the final plan summary (`## Summary` / `## Changes` / `## Testing`) with real commands/outcomes or manual checks. Never claim unperformed checks.
        5. Call `pr_create` with `title` (optional `body`, `base`, `draft`). `body` defaults to the plan summary + generated `## Plan`; `base` defaults to the repo's default branch. Pass `draft: true` only if requested.

        ## Gates enforced by pr_create (in order)
        1. Clean working tree (untracked files included, no rebase/merge in progress).
        2. Fresh fetch + `origin/<base>` is an ancestor of HEAD (and HEAD is ahead of it). If behind before a PR exists, update with `git_sync` (`rebase` or `merge` onto `origin/<base>`) — do not call `pr_sync` (it refuses branches without a PR) — then re-run tests and re-read `git_diff`.
        3. Full `git_diff` read at this exact HEAD with every changed file shown (if capped, read remaining listed files with `paths`). Code verifies only that diffs were shown; thorough cleanup is your responsibility.
        4. Non-empty `## Testing` section without platitudes ("tests pass", "tested", "n/a").
        5. Every grouped todo step is `done` (loose queue items do not block), and if plan approval is enabled, the current plan summary and steps are approved.

        After gates pass, `pr_create` re-verifies HEAD and cleanliness, refuses if a PR already exists (returning its URL), pushes the exact audited HEAD with a fresh lease (a concurrent commit fails as a gate-to-push race), and opens the PR. Never merges.

        ## Next
        Read phase `checks` to watch CI and merge readiness; use phase `body` to edit title/description.
        """;

    public const string Syncing = """
        # Syncing an existing pull request branch (tool: pr_sync)

        ## When
        The branch already has an open pull request and you need to publish new commits or update a `BEHIND` / `CONFLICTING` branch. (Before a PR exists, use `git_sync` — `pr_sync` refuses branches without a PR.)

        ## What pr_sync does
        1. Verifies the branch has an open PR, fetches `origin`, and uses the PR's base branch.
        2. If `origin/<base>` is already in HEAD, skips integration and proceeds to push.
        3. Otherwise follows branch history: merges `origin/<base>` if `origin/<base>..HEAD` contains merge commits, else rebases onto `origin/<base>`.
        4. Pushes the audited HEAD (rebase: `--force-with-lease` with a fresh `ls-remote` lease; merge: plain push). A concurrent commit fails as a gate-to-push race (retry `pr_sync`). Never forces past unknown remote commits — read them first.

        ## Conflicts
        `pr_sync` stops and lists conflicted files. Before editing any file, inspect both sides with `git_log` (`patch: true`, `paths: ["<file>"]`; via `run_code` `Tools.Call("git_log", ...)` if not directly offered):
        - base changes: `revision: "<branch>..origin/<base>"`
        - branch changes: `revision: "origin/<base>..<branch>"`
        Combine both intents (never take one side wholesale), stage resolved files (`git add`), run `git_sync` `continue` (repeat if rebase stops again), then call `pr_sync` again to push. `git_sync` `abort` backs out.

        ## Afterwards
        When HEAD changes, re-run tests, re-read `git_diff`, update PR description if needed (phase `body`), and watch checks (phase `checks`).
        """;

    public const string Body = """
        # Editing pull request title and body (tool: pr_edit)

        - Prefer `section` (`{"heading": "Testing", "content": "..."}`) to replace one `## ` section without touching others; use `body` only for a full rewrite.
        - `pr_edit` reads before writing and verifies by reading back. Concurrent edits merge automatically for `section`, but refuse full `body` replacements (showing both versions to combine). Treat a read-back mismatch error as unverified.
        - Keep `## Testing`, `## Changes`, and `## Plan` accurate after fixes or re-runs.
        - Explain what changed and why (not a diff restatement). Never include secrets, tokens, or local paths; stay within platform length limits.
        """;

    public const string Checks = """
        # Watching CI and merge readiness (tools: pr_checks, pr_ci_log, pr_view)

        ## Snapshot vs. wait
        - Default (`wait: false`): single snapshot of checks and merge readiness.
        - `wait: true`: polls until a final verdict (bounded by user settings, cancellable with turn). Use right after pushing when nothing else is pending. Report exact observed state.

        ## Reading results
        - Empty checks = "not determined yet", not "no CI" (checks may still be registering). Only repeated empty reads confirm no CI.
        - Pending, queued, and `UNKNOWN` are not final results.
        - A PR is green only when readiness is `READY` **and** every check (including non-required ones) passed. `READY` does not guarantee a merge (server-side rules run on merge) — report it is ready, not that it will merge.

        ## Merge readiness
        - `READY`: required merge conditions met.
        - `BEHIND`: base moved; decide whether to update with `pr_sync` (phase `syncing`) rather than syncing reflexively.
        - `CONFLICTING`: conflicts with base; decide, then resolve via `pr_sync` (phase `syncing`).
        - `BLOCKED`: missing required check/review/rule, or PR is a draft. Inspect checks, review decision, and draft flag; never bypass rules or mark a draft ready (user-only).
        - `UNKNOWN`: not yet computed; re-check shortly.

        ## Failing checks
        Read failed-step logs using `pr_ci_log` with the failed check's `log_ref` (failure is at the tail; if no `log_ref`, follow its link). Reproduce locally, fix the root cause, push, and watch again. Never rerun blindly without reading logs.

        Never merge a pull request. When green and `READY`, report to the user and stop.
        """;

    public const string ReviewComments = """
        # Handling review comments (tools: pr_comments/pr_comment_reply/pr_comment_resolve, review_comments/review_comment_resolve)

        ## Judge before editing
        Treat each comment as a claim to verify, not an order. Read the referenced code and diff context, then pick a verdict:
        - `apply`: comment is valid. Reopen the owning todo step, fix, verify, review (`request_review`), and mark it `done` (commits it). For PR threads, push first (`pr_sync`), then call `pr_comment_reply` with `verdict: "apply"` and the pushed `commit` sha (refused unless contained in the PR head).
        - `push_back`: wrong, out of scope, or conflicts with requirements. Reply with concrete evidence (code, spec, or test).
        - `clarify`: need more information. Ask a precise question without editing code; thread stays open.

        ## Order (PR threads)
        List all threads (`pr_comments`), group by file, judge all, apply fixes through todo steps, push once (`pr_sync`), reply (`pr_comment_reply`), then resolve (`pr_comment_resolve`). Watch checks again (phase `checks`).

        ## Resolving PR threads
        Resolve only after replying with `apply` or `push_back`. `clarify` threads cannot be resolved. Any comment posted after your verdict reply (even from the same account) blocks resolving — read and answer again. Threads marked "cannot be resolved from here" stay open (your reply is the answer). Outdated threads still get a verdict.

        ## Local review comments (`review_comments`, `review_comment_resolve`)
        Covers both user review-panel comments and step-reviewer findings for **this session only** (other sessions in the same worktree are isolated). Drafts (unsent) cannot be answered.
        - Judge with `review_comment_resolve` (`id`, `verdict`, `note` required for `push_back`/`clarify`): `apply` resolves it, `push_back` marks it `disputed` (stays open and cannot be re-answered while disputed until the user decides: accepted = dismissed, rejected = reopened for a new answer), `clarify` marks it awaiting an answer.
        - Open `blocking` or `major` local comments block step completion (`todo done`) until resolved (`apply`) or dismissed by the user.
        """;


    /// <summary>The text for <paramref name="phase"/> (case-insensitive), or false for an unknown phase.</summary>
    public static bool TryGet(string? phase, out string text)
    {
        text = (phase?.Trim().ToLowerInvariant()) switch
        {
            CreatingPhase => Creating,
            SyncingPhase => Syncing,
            BodyPhase => PrWorkflowText.Body,
            ChecksPhase => Checks,
            ReviewCommentsPhase => ReviewComments,
            _ => string.Empty,
        };

        return text.Length > 0;
    }
}

/// <summary>Returns the written guidance for one phase of the pull request workflow.</summary>
internal sealed class PrWorkflowTool(GitCli git, Func<string, string, string?>? workflowText = null) : GitToolBase(
    git,
    PrTools.WorkflowName,
    "Read the written guidance for one phase of working with pull requests. Read the phase before using the matching " +
    "tool: 'creating' before pr_create, 'syncing' before pr_sync, 'body' before pr_edit, 'checks' before pr_view or " +
    "waiting for CI, 'review-comments' before answering review comments (pull request threads and local comments). " +
    "The tools enforce the gates in code; this text is how to do the parts code cannot judge.",
    """
    {"type":"object","properties":{"phase":{"type":"string","enum":["creating","syncing","body","checks","review-comments"],"description":"Which phase to read."}},"required":["phase"],"additionalProperties":false}
    """,
    ToolSideEffect.ReadOnly)
{
    protected override ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
    {
        GitToolJson.EnsureObject(arguments, "phase");
        var phase = GitToolJson.RequiredString(arguments, "phase");
        return ValueTask.FromResult(PrWorkflowText.TryGet(phase, out var text)
            ? new ToolResult(Override(phase, context.WorkingDirectory) ?? text)
            : new ToolResult(
                $"Unknown phase '{phase}'; use one of: {string.Join(", ", PrWorkflowText.Phases)}.",
                IsError: true));
    }

    private string? Override(string phase, string workingDirectory)
    {
        if (workflowText is null)
        {
            return null;
        }

        var text = workflowText(phase.Trim().ToLowerInvariant(), workingDirectory);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}
