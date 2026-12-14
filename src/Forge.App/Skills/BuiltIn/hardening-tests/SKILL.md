---
name: hardening-tests
workflow: true
description: >-
  Use after choosing-a-workflow routes test-hardening work here: hardening a critical module's tests, pinning behavior
  for an important refactor, or running a one-off/scheduled test audit. Finds untested contracts, confirms gaps via
  isolated probes, and writes tests that close them. Not for features/bugs (`brainstorming`), one-off suite runs, or PR delivery (`shipping-a-pr`).
---

# Hardening tests

Subject: the test suite, never product behavior. Find untested contracts, prove each gap with an isolated probe, and add tests that fail when the code is wrong.

## Hard constraints

- **No observable behavior changes.** Behavior-preserving refactors needed for testability stay in scope (through `todo` + the Reviewer step review); any confirmed product defect ends this workflow and hands off to `brainstorming` with the failing test as evidence.
- **No new tooling.** Never add test frameworks, runners, packages, linters, or coverage tools. Use only the repository's existing test command.
- **No vanity metrics.** Never report coverage percentages or mutation scores; report concrete contract gaps and the tests closing them.
- **No workspace mutation for probes.** Never edit the session's workspace to run a probe; use a sibling git worktree and remove it afterwards.
- **Bounded runs.** Respect the budgets below; never run the full suite in a loop.

## 1. Settle scope and test command

| Trigger | Scope |
|---|---|
| Critical module | Named module + callers that shape its inputs |
| Important refactor | Diff-touched members + sibling paths that must agree |
| Audit (one-off or scheduled) | Top 3 most-changed modules weighted by fan-in (caller count) |

Read the module's existing tests first, then its specs, docs, and contracts — the contract defines the valid input domain even if no current caller exercises an edge case.

Discover the exact test command from repo files (CI workflow, Makefile/justfile, project/package manifests) and narrow it to the target project/class/file. If no command exists or the baseline run would exceed ~10 minutes, stop and ask.

## 2. Identify candidate gaps

1. **Existing coverage (if built-in)**: if the repo already supports a coverage flag/report with zero added tooling, run one bounded collection to spot uncovered branches; otherwise skip.
2. **Code & test reading**: compare each in-scope member against sibling overloads/paths, contracts/doc comments, real caller inputs (`find_references`), and `git_log` (`paths`, `patch: true`) history. Note contract inputs or assertions the existing tests omit.

Log candidates in `.forge/context/_work/<session-id>/` (one line each: member, missing input/check, evidence).

## 3. Confirm gaps in isolation

Create a sibling worktree outside the workspace (one approval prompt):

    git worktree add ../<workspace-name>-probe HEAD

1. **Control probe first**: introduce one semantic fault inside the target module/scope that the narrowed test command **must** catch. If no control probe fails, the command/filter is not testing the target — report unverifiable and stop.
2. **Candidate probes**: apply one compiling semantic edit at a time (flip condition, drop validation, alter default/boundary, remove early return), run narrowed tests, record `killed` or `survived`, revert before the next edit.
3. **Cleanup**: always remove the probe worktree when done.

If the project cannot build or tests cannot run in isolation, skip probes and label reading/coverage findings as **unconfirmed hypotheses**, never confirmed gaps.

## 4. Close confirmed gaps

- Write one focused test per gap group, matching repository framework, assertions, fixtures, and existing property-test libraries.
- Derive expected values from specs, docs, hand calculation, or an independent model — **never** from current code output.
- Execute edits through `todo` steps and (when step review is enabled) the Reviewer step review like any other code change.
- When confirmed gaps span disjoint test files, spawn one `Worker` per independent file in parallel inside the `todo` step (have concurrent Workers skip shared full builds/tests that contend on build outputs), wait for every report, and verify the combined run before the step review.

## 5. Stop conditions (exactly one)

- **Nothing worth closing**: report scope, checks run, and why remaining branches are non-gaps (unreachable by contract, logging-only, or lacking seams).
- **Gaps closed**: report each gap, evidence, and added test; hand off to `shipping-a-pr` only if the user wants a PR.
- **Real defect found**: stop and hand off to `brainstorming` with the probe or failing contract test as evidence.
- **Unverified or out of budget**: report measured scope, unconfirmed gaps, and remaining work, then stop.

## Budgets

| Trigger | Probes | Test runs | Wall clock (from workflow start) |
|---|---|---|---|
| Critical module | ≤ 5 | ≤ 8 | 30 min |
| Important refactor | ≤ 5 per side | ≤ 8 (+ 1 baseline) | 30 min |
| Periodic audit | ≤ 3 per module (3 modules) | ≤ 10 | 60 min |

Cap every command's timeout to remaining budget; never widen scope unilaterally.

## Red flags

- Writing a test that locks in a confirmed bug's wrong output.
- Reporting gaps without a caught control probe.
- Probing inside the active workspace or leaving a probe worktree behind.
- Installing test/coverage packages to make measurement work.
- Fixing a product bug here instead of handing it to `brainstorming`.
