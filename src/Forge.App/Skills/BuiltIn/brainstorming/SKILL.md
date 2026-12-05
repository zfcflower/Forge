---
name: brainstorming
workflow: true
description: >-
  Use after choosing-a-workflow routes a product behavior change here: a feature, a behavior change or a bug,
  however small, or only the proposal for one. It interviews in rounds (product first, then design), records the answers in a temporary task
  spec, plans with the todo tool, and implements in reviewed steps. Do not use it for a question, a read-only
  look, a typo or a prose-only edit, or for handing finished work to a pull request (shipping-a-pr).
---

# Brainstorming

A change to what the product does starts with questions and ends with reviewed steps. The point is not ceremony:
the design is agreed before a source file is touched, so it does not have to be renegotiated halfway through.

## Order of work

1. Product questions: why, for whom, what the user sees.
2. Technical questions: where the change belongs, what it costs, what it replaces.
3. Write the task spec and get the design accepted.
4. Plan in the `todo` tool (load the skill by name: `skill {"name": "todos"}`).
5. Implement step by step, every code step reviewed with `request_review`.
6. Move what lasts into the owning spec, delete the task spec, then take the `shipping-a-pr` route.

Steps 1-3 are this skill. Steps 4-5 belong to the `todos` skill. Step 6 closes this one.

When the request is only the proposal (a plan, a design, the options), step 3 is the end: the accepted design,
written where the user asked for it, is the deliverable, and steps 4-6 wait for a request to build it. The rounds
still come first - a proposal finished on open choices and listing them at the end is a late question.

## Phase 1: the product

Settle these before any technical question:

- Who is it for, and what problem does it remove for them?
- What does the user see when it works, and what do they see when there is nothing (empty), when it fails (error)
  and at the boundary (zero, one, many; very long input; slow response; no permission)?
- How will anyone know it is done - what is observable, not what is intended?
- What must not change: the behavior, defaults, wording or flow around it that people already depend on?

Facts are yours to find, not the user's to answer. Read the code, the specs and the existing behavior first;
never spend a question on something the repository already answers. Ask only decisions that belong to the user:
a preference between valid designs, a requirement that is missing, a cost they should choose.

## Phase 2: the design

- Which module and which spec owns this? Specs are Markdown files with an `id` in their frontmatter, laid out the way
  this repository's AGENTS.md says; `spec_get`/`spec_graph` read them when those tools are in your tool list, `grep`
  and `read` otherwise. The `writing-specs` skill says how to find the owner and how to write one.
- What is the smallest design that satisfies the product answers? Prefer extending what exists over adding a
  parallel implementation; name the code you will reuse.
- What did you reject, and why, in one line each? A design without a rejected alternative is usually a guess.
- How will it be verified: the command that has to pass, and the test project that should cover it. "It builds" is
  not a verification for a behavior change.
- What constraints does the repository impose (runtime targets, dependency policy, layering, naming)? Read them out
  of AGENTS.md, the specs and the code instead of asking.

If reading turns into a lot of ground, delegate it: `spawn_agent` with kind `Scout` (read-only) for "where does X
live and who calls it", or `Plan` for a second opinion on the design. You still own the decision.

## How to ask

`ask_user` takes one to four questions per call; use rounds and batch related questions instead of a chain.

- Each question: a short `header`, the full `question` ending with "?", one plain sentence in `about` on what the
  question is about and why it is being asked, and two to six `options` with a concise `description` each. Put
  the option you recommend first; the card wraps every text, so say what it means instead of cutting it short.
- Set `multiSelect` when several options can apply, and bound it with `minSelect` / `maxSelect` when the count
  matters.
- Product round first. Only after those answers, the design round. Do not mix "what should it do" with "which
  class should own it" in one call.
- A question the user skipped is not an answer: decide, and write the decision into the task spec as an
  assumption with what would settle it.
- If the whole call was dismissed, continue on your best judgment, say which choices you assumed, and keep going.
- Parts of the design, the acceptance criteria or the edge cases the request already states are approved. Record
  them; do not ask them again. Never ask permission for work you were already asked to do. When the request already settles the product and the
  design, record them in the task spec and ask nothing.

## The task spec

Write the answers to `.forge/context/_work/TASK-<slug>.md` (kebab-case slug from the work) and update it after every
round. Five sections, nothing else:

- `## Request`: what was asked, in one paragraph, plus the paths or issues it points at.
- `## Product`: the phase 1 answers, including empty, error and boundary behavior and the done criterion.
- `## Design`: the chosen design, the rejected alternatives in one line each, and the files or modules involved.
- `## Unconfirmed assumptions`: each assumption with what would settle it, and who owns it.
- `## Out of scope`: what this change deliberately does not do, so it is not smuggled in later.

It is scratch, not a deliverable, and git ignores it. In step 6, load `skill {"name": "writing-specs"}` and move only its
durable content into the owning spec - the contracts, boundaries and decisions, not the interview or the plan - then
delete it.

The design is accepted when the user approved it in an answer, or when the request itself already stated it. It is
not accepted because you are confident. Only after acceptance do you edit source files, plan the steps, or run
anything that writes to the worktree (the task spec itself excepted).

## A bug is the same workflow, shorter

- Reproduce first: a failing command, an existing test, a recorded trace. If it cannot be reproduced, say what is
  missing and ask for it; do not fix a guess.
- Find the root cause before the fix: read the code path, `grep` for the other callers, `git_log` and `git_diff`
  to see what changed. Write the cause in one sentence in `## Product`.
- Fix minimally: no opportunistic refactor in the same change. If a cleanup is needed, it is a separate group.
- Add or adjust a regression test that fails before the fix and passes after, in the project the repository uses
  for that layer. If the layer has no test, say so in the step's verification instead of pretending.
- The interview shrinks to what is still unclear: expected behavior, and who else is affected by the bug fix.

## Scale, not ceremony

- Small (a message, a default, a narrow condition): at most one short product round, a task spec of a few lines, one
  or two steps.
- Medium (a new option, a changed flow): product round, design round, a plan of two to five steps.
- Large or cross-module: update the owning spec before the code as its own step, split the work by module, and
  consider a `Plan` sub-agent before starting.

Whatever the size, the sequence holds: product, design, accepted, planned, implemented, reviewed, spec updated,
task spec deleted, then `shipping-a-pr`.