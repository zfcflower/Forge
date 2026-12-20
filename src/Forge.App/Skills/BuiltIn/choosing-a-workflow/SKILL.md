---
name: choosing-a-workflow
description: >-
  Use once per new task that may change code, tests, specs, or PRs to route to one workflow (`brainstorming`,
  `hardening-tests`, `reviewing-a-pr`, `shipping-a-pr`) or no route if nothing user-visible changes. Skip for pure
  questions, read-only lookups, explanations, or greetings; never re-route active workflow work.
---

# Choosing a workflow

Make one routing decision per new task and hand off immediately. Read no code, edit no files, and create no plan entries before routing.

## Routing table

Judge by **what changes**, not by how the user phrased the request ("refactor", "bug", "small" are labels, not routes):

| What the task changes | Route |
|---|---|
| Any product behavior change: feature, bug fix, default, validation, output, or user-visible string/UI change — however small | `brainstorming` |
| Proposal only for a product change (plan, design, or options for the user to decide before building) | `brainstorming` (stop once design is accepted) |
| The test suite itself: hardening a critical module's tests, pinning behavior for an important refactor (plus behavior-preserving edits), or a one-off/scheduled test audit | `hardening-tests` |
| Reviewing someone else's pull request (judging diff against intent and producing a review brief) | `reviewing-a-pr` |
| Creating or tending your own pull request (CI failures, review comments, syncing with base, PR description) | `shipping-a-pr` |
| Nothing user-visible changes: question, explanation, read-only lookup, running tests once, self-review of uncommitted work, typo, prose-only doc edit, tool-description or prompt wording edit that keeps behavior and schema unchanged, or pure rename keeping all observable behavior | no route |

Boundary clarifications:
- A proposal decides *what will be* (open choices belong to the user before writing it), unlike an investigation which reports *what is*.
- Requirements or acceptance criteria already stated in the request stay inside `brainstorming`; they simply skip re-asking those parts.
- A tool-description or prompt text edit that only shortens or corrects wording, leaving tool behavior, schema, and contracts unchanged, is no route when tests guard it; changing schema, contract, or behavior is `brainstorming`.
- A reported bug goes to `brainstorming` (the failing repro test is its evidence), not `hardening-tests`. Checking one suspected hollow test is a direct look; sweeping a module's tests is `hardening-tests`.
- Reviewing someone else's PR goes to `reviewing-a-pr`; creating or tending your own PR goes to `shipping-a-pr`; reviewing your own uncommitted work/branch stays direct (`/review` / `git_diff`) or inside `brainstorming` (`spawn_agent` Reviewer).
- Route the task as a whole, never step by step.

## How to route

1. Load the workflow skill: `skill {"name": "brainstorming"}`, `skill {"name": "hardening-tests"}`, `skill {"name": "reviewing-a-pr"}`, or `skill {"name": "shipping-a-pr"}`.
2. State the chosen route and reason in one line (e.g., "This changes tool output, so I will start with brainstorming.").
3. Follow the loaded skill from step 1.

## Verification contract overlay

When the workspace has an active verification contract (the dynamic context shows a `<verification-contract>` block), every
route also obeys it: contract edits happen unlocked, `verify_specs {"action":"contract"}` audits, `verify_specs {"action":"lock"}`
needs user approval before product edits, frozen contract files change only through user-approved `request_contract_change`, and a
full passing `verify_specs` run is required before a turn that changed files may finish. In `FormalE2E` mode never edit unit-test
projects or add Mock frameworks; bind rules in the allowed Formal/E2E layers. Do not bypass the guard through other tools or
sub-agents.

## No route

Handle directly — no task spec, plan entry, or workflow review round. Escalation trigger: if you discover mid-work that observable behavior must change, stop, state why, and load `skill {"name": "brainstorming"}`.

## Do not re-route

- Active workflow work stays in its workflow: fixes, dropped requirements, and review findings during implementation stay in `brainstorming`.
- Valid hand-offs belong to the active skill, not a second routing call: `hardening-tests` hands confirmed product defects to `brainstorming`; `brainstorming` hands finished work to `shipping-a-pr` (only when delivering a PR).
- If the user asks to open a PR for work already being implemented, finish the implementation and take `shipping-a-pr` for delivery only (never restart brainstorming).

## Ambiguity

Resolve anything answerable from code, specs, or the request first. Ask only if the answer changes the route — one `ask_user` call (`header`: `"Route"`, `question`: `"Does this change what the product does for a user?"`, concise `about`, 2–3 options with recommended first).

## Red flags

- Editing observable behavior without `brainstorming` ("it's one line" or "the requirement is clear" buys fewer questions, not skipping the task spec).
- Running `brainstorming` on work that changes no behavior.
- Writing a plan, task spec, or code edit before choosing the route.
- Running `brainstorming` and `shipping-a-pr` concurrently, or routing by which files move instead of who owns the change.
