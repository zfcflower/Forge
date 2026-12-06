---
name: shipping-a-pr
workflow: true
allowed-tools: pr_workflow pr_create pr_sync pr_edit pr_view pr_checks pr_ci_log pr_comments pr_comment_reply pr_comment_resolve review_comments review_comment_resolve git_sync git_diff git_log git_status git_fetch request_review todo read edit bash run_code
description: >-
  Use when delivering finished work as a pull request or tending an existing pull request (syncing with base, fixing CI
  failures, handling review comments, editing title/description). Never use to merge a pull request.
---

# Shipping a pull request

PR tools enforce mechanical gates in code and refuse calls with the failing gate and next step. Read the matching `pr_workflow` phase first — it holds the detailed rules for each tool.

## Phase guide

Call `pr_workflow {"phase": "<phase>"}` before acting in that phase:

| Phase | When |
|---|---|
| `creating` | before `pr_create` |
| `syncing` | before `pr_sync` or resolving rebase/merge conflicts |
| `body` | before `pr_edit` |
| `checks` | when inspecting or waiting on CI and merge readiness (`pr_checks`, `pr_ci_log`, `pr_view`) |
| `review-comments` | before answering PR review threads (`pr_comments`, `pr_comment_reply`, `pr_comment_resolve`) or local review comments (`review_comments`, `review_comment_resolve`) |

## Order & non-negotiables

1. **Before creating (`creating`)**: run `todo {"operation": "list"}`, ensure the branch is clean and up to date with `origin/<base>` (if behind before a PR exists, use `git_sync` — `pr_sync` only works after a PR exists), run real tests, read the full `git_diff` at exact HEAD, write the final plan summary, then call `pr_create`. Treat any gate refusal as an instruction to fix the cause — never bypass with raw git.
2. **Checks (`checks`)**: watch CI after pushing. Empty checks ≠ no CI; pending/queued/UNKNOWN ≠ green. On failure, read the log via `pr_ci_log` and reproduce locally before changing code.
3. **Syncing an existing PR (`syncing`)**: decide before updating `BEHIND`/`CONFLICTING` branches; resolve conflicts only after reading both sides via `git_log` (`patch: true`; via `run_code` `Tools.Call` if not direct). Whenever HEAD moves, re-run tests, re-read `git_diff`, and verify the PR description is still accurate.
4. **Fixes go back through the plan**:
   - Judge every review comment first (`apply`, `push_back`, or `clarify`) — never edit code merely to silence a comment.
   - Reopen the owning todo step, fix, verify, review (`request_review`), and mark it `done` (commits it).
   - Publish with `pr_sync`, update `## Testing`/`## Changes` via `pr_edit` (`section`) if needed, reply to threads only after the fix commit is pushed, resolve answered threads, and re-watch CI.

## Never

- Never merge a pull request or mark a draft ready (only the user does).
- Never force-push the base branch or work around tool gates with raw git.
- Never claim unrun tests or leave review threads unanswered.

## Done

When checks are green, merge readiness is `READY`, and the description is accurate, report the PR URL and any remaining human actions (required review, merge) and stop.
