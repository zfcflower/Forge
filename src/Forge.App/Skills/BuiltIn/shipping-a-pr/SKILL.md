---
name: shipping-a-pr
workflow: true
allowed-tools: git_sync git_branch git_fetch git_commit git_diff git_log git_status spawn_agent review_comments review_comment_resolve todo_list todo_update shell patch verify_specs run_code
description: >-
  Use to ship finished work as a PR or tend an existing PR (cutting/updating branch, addressing review findings/CI
  failures, keeping description accurate). Not for non-PR work or merging.
---

# Shipping a pull request

Forge has no pull-request tools. The branch is prepared here; the pull request itself is opened from the app - the dock's
"Open PR" row, which fills the description from the plan - and a person merges it. This skill carries the order and the
non-negotiables of getting the branch to that point.

When `run_code` is active, call script-only tools (`git_sync`, `git_branch`, `git_fetch`, `verify_specs`) inside `run_code`; `git_status`, `git_log`, `git_diff`, `git_commit`, `todo_list`, `todo_update`, `review_comments`, and `review_comment_resolve` remain direct (batch multiple `review_comment_resolve` calls in `run_code` when resolving many).

Whatever the hosting platform reports is read with `shell` (`gh pr view <n>`, `gh pr diff <n>`, `gh pr checks <n>`,
`gh run view <id> --log-failed`, and `glab` on GitLab): read the output, never assume it. A one-off command is fine
here; Forge deliberately wraps none of it.

## Before the pull request is opened

- The working tree is clean: everything that belongs to the change is committed, everything that does not is removed or
  ignored. Finishing a todo step commits for you; a cleanup outside a step is `git_commit` where the session holds it.
- The full diff was read at the current HEAD (`git_diff` with no paths, after the last commit) and it is what you mean to
  publish: no debug output, no commented-out code, no scratch or temporary files, no unrelated edits, no secrets. Commit
  the cleanup - and a new commit moves HEAD, so read `git_diff` again afterwards.
- The tests were run after the last change and the result is known. A red test is a bug in the change, not a note for the
  description. In a verification workspace a full `verify_specs` run must pass; cite its result (and any `[manual]` checklist items) in `## Testing`.
- `todo_list` shows every grouped step of the plan as done. Loose items the user queued are not steps.
- The base is current: `git_sync` brings the branch up to date with its base.

The description the dialog starts with is the plan summary plus a generated `## Plan` section (one entry per step with
its commit). Rewrite `## Testing` so it states the real commands and what they showed; a manual check is written as a
manual check with what you observed. Never claim a run, a test or a screenshot you did not make.

## When the branch is behind or conflicting

`git_sync` fetches and integrates the base. Any merge commit in `origin/<base>..HEAD` means merge; no merge commit means
rebase - follow the branch's own history rather than picking one.

Conflicts: before editing any conflicted file, read both sides with `git_log` and `patch: true`, once for
`<branch>..origin/<base>` (what the base changed) and once for `origin/<base>..<branch>` (what this branch changed).
Work out what each side intended and combine them; never take one side wholesale just to make the conflict go away. Then
stage the resolved files (`git add` via `shell`) and run `git_sync` `continue` - a rebase may stop again on the next commit; repeat. `git_sync`
abort backs out entirely.

A rebase rewrites commits, so the push afterwards is a force-with-lease and Forge refuses to overwrite remote commits
this checkout never had. Do not force past that refusal: read those commits first.

HEAD changed, so everything downstream is stale: re-run the tests (and `verify_specs` in a verification workspace), read
`git_diff` again, and check whether the description still matches.

## After it exists

The user tells you the pull request's number or address.

- **A failing check is a bug in your change until proven otherwise.** Read the failed job's log (`gh run view <id>
  --log-failed`, or the check's link when it has none), reproduce it locally, fix the cause, publish, watch again. A rerun
  without reading the log is not a diagnosis.
- **Pending, queued and unknown are not results.** Never report green while a check is pending, and never treat an empty
  check list as "this repository has no CI" - a fresh push has not registered its checks yet.
- **Readiness covers only the required conditions.** A failing check that is not required still shows in the check list,
  so read the list too. Ready never guarantees the merge: the platform runs its own server-side rules when it merges and
  can still refuse. Tell the user it is ready, not that it will merge.
- **Behind** means the base moved on: decide whether to update before doing it, then see the section above.
- **Blocked** means a required check, review or rule is missing, or the pull request is a draft. Read the checks, the
  review decision and the draft flag; do not try to get around the rule. Marking a draft ready is the user's call, never
  yours.
- **The description drifted**: after re-running tests or changing the approach, update `## Testing` and `## Changes` so
  the description, the code and what you tell the user agree.

## Review findings go back into the implementation

A CI failure or a review finding is never answered on the pull request: Forge has no write access to one, and `shell` refuses `gh pr comment`/`gh pr review` (only reads are open). The finding goes back into the code, and the judgement comes first.

For each comment — a pull request thread read with `shell` (`gh pr view <n> --comments`), or a local comment from `review_comments` — read the code it points at and its context, then decide:

- **apply**: the comment is right. Reopen the todo step it belongs to (`todo_update` `in_progress`), fix it there, mark it done (`todo_update` `done` commits only this step's new delta), review the step (`spawn_agent` with `kind: "Reviewer"` and `review.stepId` when step reviews are enabled — the `review` object offers `stepId`; otherwise review the change by scope with `review.base` + `to`, `commit`, `uncommitted` or `steps`), and when the review requests changes verify each finding first (fix confirmed findings and apply them, push_back disproved sent findings with evidence in the note, clarify ones you cannot judge, and wait for the user on disputes), reopen that same step for confirmed fixes, mark it done again and re-review (if no fix changed any file, request the step review again yourself). Publish with `git_sync`.
- **push_back**: the comment is wrong, out of scope, or conflicts with a requirement. The reason is the code, the requirement, or the test that shows it — write the `note` in clear, concise plain words (no jargon) for the user, who decides whether the push back stands.
- **clarify**: you cannot judge without more information. There is nothing to change yet; the question belongs to the user, who posts it.

List the threads first, group them by file, and judge all of them before changing anything. Then make the changes through the steps they belong to and publish once. Report the verdict for every thread to the user: they post the answers, and a thread nobody answered is the one failure mode left, so name it instead of leaving it out.

For a local comment the three judgements above are recorded with `review_comment_resolve` (`apply` / `push_back` / `clarify`). A reviewer finding can be answered whether sent or still a draft, while a draft the user wrote in the panel cannot be answered by the agent (the user sends or dismisses it) — and a comment belongs to the session that wrote it: one worktree can host more than one session (the root and its agent sessions), and you see and answer only your own.

After publishing, watch the checks again: changes made for a review can break CI.

## Never

- Never merge a pull request, and never push the base branch.
- Never force-push, and never override a refusal with raw git.
- Never mark a draft ready on the user's behalf.
- Never claim a run, a test or a screenshot you did not make, to the user or in a description.
- Never leave a finding answered by silence.

## Done

When the checks are green and the branch matches what the description says: tell the user the pull request and what
remains (a review, a human merge), then stop. The delivery ends here.
