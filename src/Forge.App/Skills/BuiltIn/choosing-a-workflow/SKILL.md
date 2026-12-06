---
name: choosing-a-workflow
description: >-
  Use once when a new task arrives to route it to exactly one workflow (`brainstorming` for any product behavior change,
  `hardening-tests` for test-hardening work, `shipping-a-pr` for creating or tending a pull request) or to no workflow
  when nothing user-visible changes. Never use to execute work, re-route active workflow work, or handle pure questions.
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
| Creating or tending a pull request (CI failures, review comments, syncing with base, PR description) | `shipping-a-pr` |
| Nothing user-visible changes: question, explanation, read-only lookup, running tests once, typo, prose-only doc edit, or pure rename keeping all observable behavior | no route |

Boundary clarifications:
- A proposal decides *what will be* (open choices belong to the user before writing it), unlike an investigation which reports *what is*.
- Requirements or acceptance criteria already stated in the request stay inside `brainstorming`; they simply skip re-asking those parts.
- A reported bug goes to `brainstorming` (the failing repro test is its evidence), not `hardening-tests`. Checking one suspected hollow test is a direct look; sweeping a module's tests is `hardening-tests`.
- Route the task as a whole, never step by step.

## How to route

1. Load the workflow skill: `skill {"name": "brainstorming"}`, `skill {"name": "hardening-tests"}`, or `skill {"name": "shipping-a-pr"}`.
2. State the chosen route and reason in one line (e.g., "This changes tool output, so I will start with brainstorming.").
3. Follow the loaded skill from step 1.

## No route

Handle directly — no task spec, plan entry, or review round. If you discover mid-work that observable behavior must change, stop, state why, and route to `brainstorming`.

## Do not re-route

- Active workflow work stays in its workflow: fixes, dropped requirements, and review findings during implementation stay in `brainstorming`.
- Valid hand-offs belong to the active skill, not a second routing call: `hardening-tests` hands confirmed product defects to `brainstorming`; `brainstorming` hands finished work to `shipping-a-pr`.
- If the user asks to open a PR for work already being implemented, finish the implementation and take `shipping-a-pr` for delivery only (never restart brainstorming).

## Ambiguity

Resolve anything answerable from code, specs, or the request first. Ask only if the answer changes the route — one `ask_user` call (`header`: `"Route"`, `question`: `"Does this change what the product does for a user?"`, concise `about`, 2–3 options with recommended first).

## Red flags

- Editing observable behavior without `brainstorming` ("it's one line" or "the requirement is clear" buys fewer questions, not skipping the task spec).
- Running `brainstorming` on work that changes no behavior.
- Writing a plan, task spec, or code edit before choosing the route.
- Running `brainstorming` and `shipping-a-pr` concurrently, or routing by which files move instead of who owns the change.
