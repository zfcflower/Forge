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
   - The **first `add` into a group** may include `planSummary` (`## Summary` / `## Changes` / `## Testing`), though it is optional until plan approval or PR delivery (`PrBodyRenderer` generates a fallback `## Summary` from steps when absent).
   - Use `write` (`operation: "write"`, `items: [...]`, optional `group` defaulting to `"Plan"`, optional `planSummary`) to reconcile an entire step list in one call: matches by `id` then unique `title`, preserves `done` items, never touches loose items, and enforces a single `in_progress` step.
3. **One step `in_progress` at a time**: marking a step `in_progress` returns any previous `in_progress` step to `pending` (only `pending`, `in_progress`, and `done` exist). Finish one step before starting the next.
4. **Parallelize inside the step**: when the `in_progress` step splits into pieces that touch disjoint files and do not depend on each other (or needs independent read-only investigations first), spawn one `Worker` (or `Scout` for read-only research) per piece in the same response (`spawn_agent`) instead of doing them serially. Have concurrent Workers sharing one worktree skip shared full builds/tests. Each sub-agent wakes you with its own report as it finishes — integrate only once every spawned id has reported, then run the combined verification before marking the step `done` (`done` commits this session's owned changes, including its Workers' edits, so finishing early commits incomplete work).

## Operations quick reference

| Operation | Purpose |
|---|---|
| `list` | Read groups, steps, ids, artifacts/commits, loose queue, and plan-approval status (if enabled). |
| `add` | Add a step (`title` + `group`; optional `planSummary`, `note`, `afterId`) or loose item (omit `group`). |
| `write` | Batch-reconcile a group's step list (`items`, optional `group` defaulting to `"Plan"`, optional `planSummary`); matches by `id` then unique `title`, preserves `done` steps, never touches loose items. |
| `update` | Update a step by `id` (`title`, `status`, `note`, `summary`, `verification`, `commitSubject`, `artifacts`, `planSummary`), or omit `id` with `planSummary` to rewrite only the plan summary. |
| `promote` | Turn a loose item (`id`) into a group (optional `title` override). |
| `remove` | Delete a mistaken item by `id` — code-enforced guard blocks deleting `done` steps or steps with an in-flight review. |
| `plan_summary_get` | Read the current plan summary. |

## Completing a step (`status: "done"`)

Marking a step `done` **commits this session's uncommitted changes** (`--no-verify`, single-line subject from `commitSubject` or `title`) and appends the commit SHA to the step's `artifacts` (1 step can accumulate multiple commits across fixes; if commit fails, changed paths are recorded as `change` artifacts as a fallback). Pass receipt fields in the **same `update` call**:

- `summary`: what changed and why (key decisions the diff cannot show) — shown in the PR `## Plan` entry.
- `verification`: concrete `check → result` entries (command + outcome; Markdown list for multiple checks; never `"tests pass"`). Write `not verified` honestly if nothing was run. Kept on the step/PR, excluded from commit message.
- `commitSubject`: one imperative line matching repo style (check recent commits via `git_log` with `limit: 20`); defaults to step title.
- `artifacts`: optional array of `{kind: "file"|"spec"|"change"|"commit", value}` attached to the step.

If the commit fails, the step remains `done`; fix the cause and call `update` with `status: "done"` again. When all steps in a group are `done`, run final verification (including full `verify_specs` in a verification workspace) and request review if not yet reviewed.

## Review flow & optional step completion gate

- **Default flow (`stepReviewRequired` off, ThinkRail-aligned)**: mark the step `done` (which commits and records its SHA in `artifacts`), then review the step via `spawn_agent {"kind": "Reviewer", "task": "...", "review": {"stepId": "<id>"}}` (or batch-review completed steps via **Review All**). Multi-commit steps review all commits in the step; re-reviews use the persisted `reviewedShas` watermark to diff only unreviewed fix commits, and automatic re-reviews are capped by durable `MaxRounds` (default 3).
- **Strict pre-done gate (`preferences.stepReviewRequired` on)**: when enabled together with `preferences.reviewToolEnabled`, a step that changed code passes `done` **only when all three hold**:
  1. **Approving review on current content**: `spawn_agent` Reviewer with `review.stepId` (no `review.paths`) returned `approve` matching the current worktree fingerprint. Never start a second review of the same content while one is running.
  2. **Real verification**: `verification` is non-empty and not `not verified`.
  3. **No open `blocking` or `major` review findings**: resolve fixed findings via `review_comment_resolve` (`verdict: "apply"`), or wait for user dismissal (`push_back` leaves them open).

Steps with no code changes pass without review.

On a `request_changes` verdict (or an `approve` report that says the step is **not settled** because earlier findings are still open), follow the report's **Next step**:
- When auto-fix is enabled and under the round limit: fix findings together, resolve fixed findings via `review_comment_resolve` using the `[#N]` id, and mark the step `done` (committing the fix and triggering delta re-review) or call `spawn_agent` step review again.
- When auto-fix is disabled or the round limit is reached: report the findings to the user and wait for their decision.

## Reopening for fixes

For review findings, failing tests, or corrections to a finished step, reopen **the same step id** (`status: "in_progress"`) instead of adding a new step. Reopening an approved step clears its approval; reopening a `request_changes` step preserves its `reviewedShas` watermark and round count so the fix commit triggers a true delta re-review.

## Plan approval (when enabled)

When `preferences.planApprovalRequired` is on:
- `todo list` opens with a `plan approval is required …` status line.
- Do not start or reopen grouped steps until the user approves in the plan panel (loose items are unaffected; opening a pull request from the app always requires approval).
- Write the summary (`planSummary`) with the first grouped `add`, add all steps, then tell the user the plan awaits approval in the plan panel and end your turn (never use `ask_user` for plan approval).
- Adding, removing, or renaming grouped steps, or rewriting `planSummary`, withdraws approval (status/note/summary/verification updates do not; an in-progress step may finish).

## Final plan summary

After the last step is `done`, rewrite the cumulative summary (`update` without `id`, `planSummary` with exactly `## Summary`, `## Changes`, `## Testing` citing real commands and results). Keep it updated if later fixes change what was tested. If plan approval is required, tell the user the final PR description awaits approval and end the turn before opening the pull request from the app.

Next: if delivering a pull request, load `skill {"name": "shipping-a-pr"}`; otherwise report the verified outcome and stop.
