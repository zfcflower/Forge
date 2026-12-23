---
name: asking-user-questions
description: >-
  Shared norms for composing and handling `ask_user_question` rounds inside a workflow, or whenever
  a workflow skill references it at a question step. Defines interviewing, option design, response
  handling, and degradation — not a standalone workflow.
---

# Asking User Questions

Shared norms for `ask_user_question`. Referencing workflow skills decide *when* to ask and *where*
to record answers; this skill governs *how* to ask and handle replies.

## Round & tool-call mechanics

- **Model decisions as a design tree.** The **frontier** is the set of open user decisions whose
  prerequisites are already settled (askable now without guessing).
- **One call = one round = the entire frontier** (no size cap). Never split independent questions
  across back-to-back calls, and never put a dependent question in the same round as the question
  it depends on.
- **Sole tool call per turn.** Emit `ask_user_question` as the **only** tool call in the assistant
  turn — any other tool calls in the same turn are discarded.
- **Blocking execution.** The call blocks until answers arrive (seconds or days later). Do not
  proceed on assumptions or work on the blocked step while waiting.
- **Iterate until the frontier is empty.** Each reply settles branches, unblocks dependents, and
  prunes irrelevant paths. Recompute the frontier for the next round; never pre-write future
  rounds. Stop as soon as no open user decisions remain — do not add a wrap-up "are we aligned?"
  round (the referencing skill's own gates still apply).
- **Depth follows the work.** Zero open decisions = zero rounds; decision-heavy work may take
  several.

## Facts vs. decisions

- **Facts are yours.** Never ask the user for anything answerable from the workspace, specs, or the
  web — look it up. If a lookup is slow, launch it in the background (e.g., via a sub-agent) in a
  **prior turn before** calling `ask_user_question`, then ask the unblocked frontier while only
  downstream questions wait.
- **User-visible decisions are theirs.** Scope, observable behavior, and trade-offs the user will
  live with go to the user. Picking an option silently is answering your own question, not
  inferring.
- **Purely internal choices are yours.** When options produce identical observable behavior, decide
  yourself and record the rationale in the workflow's artifact.

## What makes a question worth asking

- **Changes the outcome:** different answers lead to visibly different results. If all options end
  in the same place, drop the question.
- **Grounded in this work:** name the actual feature, screen, file, or role (e.g., *"when a project
  is renamed while collapsed…"*), never generic templates.
- **Concrete scenario over abstract principle:** ask *"a user drags a file onto a busy session —
  queue it or reject it?"*, not *"how should concurrency be handled?"*.
- **Probes blind spots:** check scope edges and non-goals, empty/error/failure states, limits and
  edge cases, concurrency or multiple instances, migration/compatibility with existing data,
  defaults, and target users.
- **Surfaces conflicts explicitly:** if a choice clashes with a recorded spec, an earlier answer,
  or the user's request, quote both sides and ask directly.
- **Never re-asks:** treat anything settled by the request, specs, or prior answers as settled.

## Authoring questions, options & previews

### Fields & option rules
- **`header`:** short chip, **≤ 16 chars**.
- **Choice options:**
  - Concise label (**1–5 words, ≤ 60 chars**) + description stating the concrete trade-off or
    consequence.
  - Frame options as **observable behavior or outcomes** (*"collapsed projects stay collapsed after
    rename"*), never implementation mechanics (*"semantic guard"*, *"activation ref"*).
  - For decision questions, place the recommended option **first**, suffix its label with
    `(Recommended)`, and provide a one-line `recommendedReason` explaining why it beats the
    alternatives (rendered inline as `Why:`).
- **`multiSelect`:** set `multiSelect: true` when multiple answers can apply simultaneously (e.g.,
  feature checklists); use single-select for one path or a confirmation.
- **Never author escape options:** do **not** add "Other", free-text, "None of these", or "Discuss"
  options — reserved labels are rejected. The tool automatically provides Skip, a "discuss first"
  mark, and a free-text row (under `multiSelect: true`, free-text is **additive** alongside checked
  options, not a replacement).

### Visual & file previews
When showing an artifact is clearer than describing it:
- **`questions[].preview`:** inline markdown showing what the question is about (design to approve,
  current state).
- **`options[].preview`:** inline markdown showing a concrete alternative (code, config, mockup).
  **Single-select only**; an option may omit it.
- **`previewFile` (with optional `previewBefore` for current state):** reference a workspace file
  (e.g., a mockup under `.forge/context/mockups/`). Markdown files render inline; other files show
  their path with an Open file action.

### Confirming an inference
When you need a yes/adjust check on an inference rather than an open choice:
- Put the inferred statement as the **question text**.
- Provide a **single option**: label `"Looks right"`, description `"accurate as written"` (do not
  add edit/reject options; edits arrive via the automatic free-text row and objections via "discuss
  first").

## Handling responses & degradation

| User / host response | Action |
|---|---|
| **Normal selection** | Settle the branch and recompute the frontier. |
| **Inference confirmation** | `"Looks right"` → keep unchanged. Minor free-text tweak → update only that field. Substantial rewrite → re-derive all downstream inferences before continuing. |
| **Marked "discuss first"** (`unclear`, `not relevant`, `needs more context`) | **Not answered** — never guess or settle it. For an inference, discard it. Explain in plain language what is being decided and why it matters (or whether it's needed at all), then re-ask in a later round (or as an open question). |
| **"I don't know / help me understand"** | Treat as a **framing failure**, not missing user knowledge. Re-explain from user-visible behavior in plain words and re-ask with behavior-framed options — do not repeat technical options with more detail. |
| **Composer message while card is open** | Supersedes the round (card closes unanswered). Treat the message as the user's reply and re-ask only what remains unresolved. |
| **Single question skipped / declined** | Settle on your recommended option, record it as **unconfirmed** in the workflow's artifact, and continue downstream work from that assumption. Do not re-ask. |
| **Whole round skipped** | Stop interviewing. Ask no further rounds and proceed on recorded assumptions for all remaining open decisions. |
| **No interactive UI / non-human decline** | Do not block; state and record your assumptions the same way and proceed. |
| **`ask_user_question` tool unavailable** | Ask the same frontier in a plain chat message (numbered options, recommended first with reason), then **end the turn and wait** — never replace the missing tool with a guess. Treat questions left unanswered in the reply as declined. |

## Red flags

- Calling another tool in the same turn as `ask_user_question` (it will be discarded).
- Stopping after one round while dependent decisions remain open.
- Choosing for the user instead of asking — or asking for a fact you could have looked up.
- Putting two dependent questions in the same round, or splitting independent ones across rounds.
- Authoring manual "Other", "None", or "Discuss" options.
- Re-asking settled facts, or asking generic questions that don't name this work's specifics.