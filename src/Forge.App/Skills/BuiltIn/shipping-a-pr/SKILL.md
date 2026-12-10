---
name: shipping-a-pr
workflow: true
allowed-tools: git_sync git_diff git_log git_status request_review review_comments review_comment_resolve todo shell
description: >-
  Use when finished work has to become a pull request, or when an existing pull request needs tending: cutting the
  branch that can be shipped, bringing it up to date with its base, driving review findings and CI failures back into
  the code, or keeping the description true. Do not use it for work that is not being delivered as a pull request,
  and do not use it to merge.
---

# Shipping a pull request

Forge has no pull-request tools. The branch is prepared here; the pull request itself is opened from the app - the dock's
"Open PR" row, which fills the description from the plan - and a person merges it. This skill carries the order and the
non-negotiables of getting the branch to that point.

Whatever the hosting platform reports is read with `shell` (`gh pr view <n>`, `gh pr diff <n>`, `gh pr checks <n>`,
`gh run view <id> --log-failed`, and `glab` on GitLab): read the output, never assume it. A one-off command is fine
here; Forge deliberately wraps none of it.

## Before the pull request is opened

- The working tree is clean: everything that belongs to the change is committed, everything that does not is removed or
  ignored. Finishing a todo step commits for you.
- The full diff was read at the current HEAD (`git_diff` with no paths, after the last commit) and it is what you mean to
  publish: no debug output, no commented-out code, no scratch or temporary files, no unrelated edits, no secrets. Commit
  the cleanup - and a new commit moves HEAD, so read `git_diff` again afterwards.
- The tests were run after the last change and the result is known. A red test is a bug in the change, not a note for the
  description.
- `todo {"operation": "list"}` shows every grouped step of the plan as done. Loose items the user queued are not steps.
- The base is current: `git_sync` brings the branch up to date with its base. Read the conflict before resolving one;
  never take one side wholesale.

The description the dialog starts with is the plan summary plus a generated `## Plan` section (one entry per step with
its commit). Rewrite `## Testing` so it states the real commands and what they showed; a manual check is written as a
manual check with what you observed. Never claim a run, a test or a screenshot you did not make.

## When the branch is behind or conflicting

`git_sync` fetches and integrates the base. Any merge commit in `origin/<base>..HEAD` means merge; no merge commit means
rebase - follow the branch's own history rather than picking one.

Conflicts: before editing any conflicted file, read both sides with `git_log` and `patch: true`, once for
`<branch>..origin/<base>` (what the base changed) and once for `origin/<base>..<branch>` (what this branch changed).
Work out what each side intended and combine them; never take one side wholesale just to make the conflict go away. Then
stage the resolved files and run `git_sync` continue - a rebase may stop again on the next commit; repeat. `git_sync`
abort backs out entirely.

A rebase rewrites commits, so the push afterwards is a force-with-lease and Forge refuses to overwrite remote commits
this checkout never had. Do not force past that refusal: read those commits first.

HEAD changed, so everything downstream is stale: re-run the tests, read `git_diff` again, and check whether the
description still matches.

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

A CI failure or a review finding is not answered on the pull request. It goes back into the code, and the judgement comes
first.

For each comment - a pull request thread read with `shell`, or a local comment from `review_comments` - read the code it
points at and its context, then decide:

- **apply**: the comment is right. Reopen the todo step it belongs to, fix it there, review the step again
  (`request_review`) and mark it done, which commits it. Once it is published with `git_sync`, answer the thread and cite
  the pushed commit.
- **push_back**: the comment is wrong, out of scope, or conflicts with a requirement. Answer with the concrete reason: the
  code, the requirement, the test that shows it.
- **clarify**: you cannot judge without more information. Ask a precise question and change nothing; the thread stays
  open.

List all threads first, group them by file, judge all of them, then make the changes through the steps they belong to and
publish once. Answer each thread after that, then resolve.

Resolving needs an answer first: a thread with no verdict of yours is not resolved, and a clarify thread cannot be
resolved until the reviewer answers. Any comment that arrives after your answer blocks resolving - read it and answer
again. A thread the platform says this account may not resolve stays open; your answer is the reply. Outdated threads
still deserve an answer.

Local comments (`review_comments`, `review_comment_resolve`) get the same judgement and the same verdicts. Only comments
that were actually sent can be resolved; a draft has nobody to answer. A comment belongs to the session that wrote it, and
one worktree can host more than one session (the root and its agent sessions): you see and answer only your own.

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
