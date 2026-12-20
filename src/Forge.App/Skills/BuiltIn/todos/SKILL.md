---
name: todos
description: >-
  Use whenever work uses the shared `todo` checklist (plan groups, loose queue, step commits, review/plan-approval
  gates, PR plan summary) — read before adding/promoting/finishing steps or handling `request changes`. Not for planless
  tasks.
---

# The shared plan (`todo`)

The checklist is shared live with the user (they can reorder, add loose items, and edit it concurrently). It holds **plan groups** (task → ordered steps) and a **loose queue** (unstructured user items).

## Core workflow

1. **Read before acting**: call `todo {"operation": "list"}` before picking a step, after mid-work user messages, and before finishing. Trust the stored list, not memory.
2. **Groups vs. loose queue**:
   - Group titles name an outcome ("Skill source badge in settings"), not a process ("step 2").
   - **A step is a unit of review and commit, not a unit of activity.** Split where a reviewer could approve one part and reject another, and where the commit would stand on its own. Do not split by file, by layer, or by mechanical action ("add the field", "wire it up", "update the docs"): a slice that cannot fail, be reviewed, or be committed alone belongs to the step around it. A plan written after the code already exists is one step — never mark a step done with "carried by step N". Use `afterId` to insert out of order.
   - To take on a loose user item, `promote` it into a group first, then `add` steps under that group. Never execute a loose item directly, and leave unrelated loose items untouched.
   - The **first `add` into a group** on a session with no plan summary **requires `planSummary`** (`## Summary` / `## Changes` / `## Testing`) in the same call.
3. **One step `in_progress` at a time**: marking a step `in_progress` returns any previous `in_progress` step to `pending`. `in_progress` and `paused` (waiting on external input/review/dependency) never commit. Finish one step before starting the next.
4. **Parallelize inside the step**: when the `in_progress` step splits into pieces that touch disjoint files and do not depend on each other (or needs independent read-only investigations first), spawn one `Worker` (or `Scout` for read-only research) per piece in the same response (`spawn_agent`) instead of doing them serially. Have concurrent Workers sharing one worktree skip shared full builds/tests. Each sub-agent wakes you with its own report as it finishes — integrate only once every spawned id has reported, then run the combined verification before marking the step `done` (`done` commits this session's owned changes, including its Workers' edits, so finishing early commits incomplete work).

## Operations quick reference

| Operation | Purpose |
|---|---|
| `list` | Read groups, steps, ids, loose queue, and plan-approval status (if enabled). |
| `add` | Add a step (`title` + `group`; `planSummary` required on first grouped add without a summary) or loose item (omit `group`). Optional `note`, `afterId`. |
| `update` | Update a step by `id` (`title`, `status`, `note`, `summary`, `verification`, `commitSubject`, `planSummary`), or omit `id` with `planSummary` to rewrite only the plan summary. |
| `promote` | Turn a loose item (`id`) into a group (optional `title` override). |
| `remove` | Delete a mistaken item by `id` — **never** delete `done` steps (they generate the PR's `## Plan`). |
| `plan_summary_get` | Read the current plan summary. |

## Completing a step (`status: "done"`)

Marking a step `done` **commits this session's uncommitted changes** (its own turns plus any `Worker` sub-agents it spawned; unrelated worktree WIP stays untouched) as that step. Pass all receipt fields in the **same `update` call**:

- `summary`: what changed and why (key decisions the diff cannot show) — becomes the commit body and PR plan entry.
- `verification`: concrete `check → result` entries (command + outcome; Markdown list for multiple checks; never `"tests pass"`). Write `not verified` honestly if nothing was run. Kept on the step/PR, excluded from commit message.
- `commitSubject`: one imperative line matching repo style (check recent commits via `git_log` with `limit: 20`); defaults to step title.

If the commit fails, the step remains `done`; fix the cause and call `update` with `status: "done"` again.

## Step completion gate (code-enforced)

When the review arguments (`spawn_agent` with `kind: "Reviewer"` and a `review` object) are available (`preferences.reviewToolEnabled`) and step review is enabled (`preferences.stepReviewRequired`, on by default), a step that changed code (dirty worktree, its own commit, or tree differing from baseline) passes `done` **only when all three hold**:

1. **Approving review on current content**: `spawn_agent {"kind": "Reviewer", "task": "<what this step is supposed to do>", "review": {"stepId": "<id>"}}` (without `review.paths` — path-filtered reviews do not bind to the worktree fingerprint) returned an `approve` verdict matching the current worktree state. Reviews run in the background and arrive as a `<background-result kind="subagent">` message — never start a second review of the same content; keep advancing other work, and when nothing else is left, end your turn so the report starts it.
2. **Real verification**: `verification` is non-empty and not `not verified`.
3. **No open `blocking` or `major` review findings**: an approving verdict alone does not close findings — resolve fixed findings via `review_comment_resolve` using the `[#N]` id from the review report (`verdict: "apply"`), or wait for the user to dismiss them (`push_back` leaves them open and blocking).

Steps with no code changes pass without review.

On a `request_changes` verdict, or an `approve` report that says the step is **not settled** because earlier findings are still open, follow the review report's **Next step** instruction:
- When auto-fix is enabled and under the round limit: fix all findings together in the working tree (do **not** manually commit — `done` commits the step), resolve fixed findings via `review_comment_resolve` using the `[#N]` id from the review report, and call the same `spawn_agent` step review again.
- When auto-fix is disabled or the round limit is reached: report the findings to the user and wait for their decision.

## Reopening for fixes

For review findings, failing tests, or corrections to a finished step, reopen **the same step id** (`status: "in_progress"`) instead of adding a new step. Reopening clears its prior review approval so the fix is reviewed before going `done` again.

## Plan approval (when enabled)

When `preferences.planApprovalRequired` is on:
- `todo list` opens with a `plan approval is required …` status line.
- Do not start or reopen grouped steps until the user approves in the plan panel (loose items are unaffected; opening a pull request from the app always requires approval).
- Write the summary (`planSummary`) with the first grouped `add`, add all steps, then tell the user the plan awaits approval in the plan panel and end your turn (never use `ask_user` for plan approval).
- Adding, removing, or renaming grouped steps, or rewriting `planSummary`, withdraws approval (status/note/summary/verification updates do not; an in-progress step may finish).

## Final plan summary

After the last step is `done`, rewrite the cumulative summary (`update` without `id`, `planSummary` with exactly `## Summary`, `## Changes`, `## Testing` citing real commands and results). Keep it updated if later fixes change what was tested. If plan approval is required, tell the user the final PR description awaits approval and end the turn before opening the pull request from the app.

Next: if delivering a pull request, load `skill {"name": "shipping-a-pr"}`; otherwise report the verified outcome and stop.
