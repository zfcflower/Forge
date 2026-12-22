---
name: brainstorming
workflow: true
description: >-
  Use when choosing-a-workflow routes a product behavior change (feature, behavior change, bug fix, proposal): phased
  product/design interviews, task spec, todo plan, reviewed steps. Not for questions, read-only lookups, non-behavior
  edits, or PR delivery (`shipping-a-pr`).
---

# Brainstorming

Agree on product behavior and design before touching source files so requirements are not renegotiated mid-implementation.

## Sequence

1. **Product** — why, for whom, observable behavior.
2. **Design** — owning module/spec, minimal approach, verification.
3. **Task spec & acceptance** — write `.forge/context/_work/TASK-<slug>.md` and get acceptance.
4. **Plan** — load `skill {"name": "todos"}` and lay out steps.
5. **Implement & review** — execute step by step, fanning independent pieces of a step out to parallel `Worker` sub-agents (see `todos`); review each code step via `spawn_agent` with `kind: "Reviewer"` (passing `review.stepId` when the `review` parameter is available). In a verification workspace, `.forge/context/_work/TASK-<slug>.md` stays editable in both unlocked and locked phases; lock the audited contract (`verify_specs {"action":"lock"}`, user approval) before product edits, and run a full `verify_specs` when finishing the plan; never bypass the guard.
6. **Promote spec & close** — load `skill {"name": "writing-specs"}`, promote only durable standards into the owning spec with their verification tags and layer bindings, run `spec_validate` and `verify_specs`, delete the task spec, then either load `shipping-a-pr` if delivering a PR or report the verified outcome and stop.

For proposal-only requests, stop after step 3 (write the accepted design where requested and finish). Still resolve open user choices before writing the proposal — never dump unresolved choices at its end.

## Phase 1: Product

Settle before any technical question:
- Target user and problem solved.
- Observable behavior for happy path, empty state, errors, and boundaries (0/1/many, oversized input, slow/no permission).
- Observable done criterion.
- Existing behavior, defaults, or flows that must not regress.

Never ask the user facts you can verify in code, specs, or AGENTS.md. Ask only user-owned decisions (preferences between valid options, missing requirements, trade-offs).

## Phase 2: Design

- **Owning spec/module**: inspect `spec_get`/`spec_graph` through one `run_code` script when they are non-direct (or `grep`/`read` if unavailable).
- **Minimal design**: prefer extending existing code over parallel implementations; name what you reuse.
- **Rejected alternatives**: note what was rejected and why in one line each.
- **Verification**: exact build/test commands and test scope ("it builds" is not verification for a behavior change). When the workspace uses the verification contract, name each rule's tag and layer (`[invariant]`, `[formal:*]`, `[e2e]`, `[unit]`, `[manual]`), its `.FormalTests`/`.E2ETests`/`.UnitTests` `[SpecRule]` bindings, and the `verify_specs` run; in `FormalE2E` mode plan no unit-test edits or Mock frameworks.
- **Repo constraints**: check AGENTS.md and specs for runtime targets, dependencies, layering, and naming.

For codebase discovery, delegate to `Scout` (`spawn_agent`) — one Scout per independent question, all spawned in the same response; for a second design opinion on large changes, use `Plan`.

## Interview rules (`ask_user_question`)

Load `skill {"name": "asking-user-questions"}` for the shared interview norms: rounds over the open
frontier, facts looked up instead of asked, decidable options, previews, and degradation.

- Separate rounds: **product round first**, then **design round** — never mix "what should it do" with "which class owns it" in one call.
- One call = one round, holding every question answerable now; dependent questions wait for a later round. Ask follow-up rounds until no material decision is left assumed.
- Options: 2–4 choices (a single "Looks right" only to confirm an inference); recommended option first with "(Recommended)" in its label and a short `recommendedReason`; `header` ≤ 16 characters.
- Use `questions[].preview` for what the question is about and `options[].preview` (or `previewFile` for a workspace artifact such as a mockup under `.forge/context/mockups/`) for visual alternatives; single-select only.
- Already-stated requirements, edge cases, or design choices are pre-approved: record them in the task spec without re-asking. If the request settles both product and design, write the task spec and ask nothing.
- If a question or the whole round is skipped or declined, proceed on best judgment, record the assumption in `## Unconfirmed assumptions`, and continue. A composer message sent while the card is open supersedes the round; treat it as the user's reply.

## Task spec (`.forge/context/_work/TASK-<slug>.md`)

Update after each round. Exactly five sections:
- `## Request`: one-paragraph summary plus referenced paths/issues.
- `## Product`: phase 1 answers (including empty, error, boundary behavior, done criterion; for bugs, root cause in one sentence).
- `## Design`: chosen design, 1-line rejected alternatives, affected modules/files, verification plan.
- `## Unconfirmed assumptions`: assumption, how to settle it, owner.
- `## Out of scope`: explicit exclusions.

**Gate**: Do not edit source files or create todo plan steps until the design is accepted (explicitly approved by the user, or already fully specified in the request). In a verification workspace, audit with `verify_specs {"action":"contract"}` and lock with `verify_specs {"action":"lock"}` (user approval) before any product edit; use `contract_change` with a reason for later Spec/invariant/bound-test changes.

In step 6, load `skill {"name": "writing-specs"}` and promote **only** durable standards (contracts, invariants, boundaries) into the owning spec — never interview notes, background stories, measurements/evidence, or plans — with a verification tag on every rule and a `[SpecRule]` binding in the required layer; then delete the task spec. When that creates the project's first spec, seed the spec rules into the workspace's `AGENTS.md` too (its `AGENTS.md` section says exactly what to write): the system prompt carries no spec rule, so a project that keeps none stays unbound. Run `spec_validate` and a full `verify_specs` before closing.

## Bug-fix fast path

1. **Reproduce first**: failing command, test, or trace. If unreproducible, state what is missing and ask — never fix a guess.
2. **Find root cause**: trace callers (`find_references` / `grep`) and recent changes (`git_log`/`git_diff`); record root cause in `## Product`.
3. **Minimal fix + regression test**: no opportunistic refactoring; add/update a test that fails before and passes after (if the layer has no test suite, state that honestly in verification). In a verification workspace bind the rule with `[SpecRule]` in the allowed layer and verify with `verify_specs` after a user-approved lock; never weaken the spec or frozen tests without `contract_change`.
4. Ask only about genuinely unclear expected behavior or impact.

## Scaling

- **Small** (message, default, narrow condition): ≤1 short product round, brief task spec, one step.
- **Medium** (new option, changed flow): product round, design round, steps split by what lands separately.
- **Large / cross-module**: update owning specs first as their own step, split by module (and fan independent module implementations out to parallel `Worker` sub-agents), consider a `Plan` sub-agent.

Step count follows what can be reviewed and committed separately, never the number of actions — `todos` defines the test. Padding a plan to look thorough is the failure mode, not thoroughness.

Sequence always holds: product → design → accepted → planned → implemented & reviewed → spec updated → task spec deleted → (`shipping-a-pr` if delivering a PR, else done).
