---
name: asking-user-questions
description: >-
  Shared interview norms for multi-round `ask_user_question` workflows: frontier batching,
  question quality, behavior-framed options, and reply/degradation handling. Not a standalone
  workflow.
---

# Asking User Questions

Shared interview norms for `ask_user_question`. Referencing workflows decide *when* to ask and
*where* to record answers; the tool schema covers the call fields; this skill governs interview
progression, framing, what the card can show, and reply handling.

## Interview flow

- **Ask the full open frontier.** Model decisions as a design tree: the **frontier** is every open
  user decision whose prerequisites are settled. Put the entire frontier in one `ask_user_question`
  call (no size cap); defer dependent questions to later rounds.
- **Prepare in a prior turn.** Never ask facts verifiable from code, specs, or the web. Launch slow
  lookups (e.g. a sub-agent) or write `previewFile` / `previewBefore` artifacts in a **prior turn**
  before calling `ask_user_question` (sibling tool calls in the same turn are discarded).
- **Iterate until empty, then stop.** Recompute the frontier from each reply — never pre-write
  future rounds, and never add a wrap-up "are we aligned?" round (workflow gates still apply). Zero
  open decisions = zero rounds.

## What to ask & how to frame it

- **User-visible decisions only:** ask about scope, observable behavior, and user-facing
  trade-offs. Decide purely internal choices (identical observable behavior) yourself and record
  the rationale in the workflow artifact.
- **Worth asking:** different answers must change the outcome. Ground every question in this work's
  actual feature, screen, or file, using concrete scenarios (*"user drags a file onto a busy
  session — queue or reject?"*) over abstract principles (*"how should concurrency work?"*).
- **Probe blind spots & conflicts:** check non-goals, empty/error/edge states, limits, concurrency,
  compatibility/migration, and defaults. If a choice clashes with specs, the request, or an earlier
  answer, quote both sides and ask directly. Never re-ask settled facts.
- **Behavior-framed options:** frame choices as observable outcomes (*"collapsed projects stay
  collapsed after rename"*), never internal mechanics (*"semantic guard"*). Use `preview` /
  `previewFile` when showing beats describing; for an inference confirmation, use `"Looks right"`
  (`description`: `"accurate as written"`).

## Using what the card can show

- **Previews draw rich markdown:** a `preview` draws Mermaid fences (` ```mermaid `), SVG fences,
  images, math, tables and syntax-highlighted code — a diagram or a small table usually beats a
  paragraph of prose. Long previews fold behind a `Show all` toggle.
- **Preview landing spot:** a question's `preview`/`previewFile` renders in the narrow left question
  column above the options; the right 360px preview pane only shows option previews of single-select
  questions. Keep the question preview short and contextual; put long documents or visual comparisons
  in option previews (single-select only).
- **`multiSelect: true`** when several answers can hold at once (feature checklists, scope
  inclusions); single-select when choosing one path or confirming an inference.
- **The result echoes what you showed:** `selected preview: …` names the alternative the user
  picked (its preview text, or the `before → after` preview file pair); `user's own answer: "…"` is
  text they typed (additive under `multiSelect`); `user notes: …` is a note they attached to the
  choice (under `multiSelect` one `Label: note` line per checked option). All three constrain that
  answer — none of them is a new question.

## Handling responses & degradation

| Response / condition | Action |
|---|---|
| **Inference confirmation** | `"Looks right"` → keep. Minor free-text tweak → update that field only. Substantial rewrite → re-derive downstream inferences before continuing. |
| **Marked "discuss first"** (`unclear`, `not relevant`, `needs more context`) | **Not answered** — never guess (discard it if it was an inference). Explain in plain words what is being decided and why it matters (or drop if irrelevant), then re-ask in a later round. |
| **"I don't know / help me understand"** | Treat as a **framing failure**, not missing user knowledge. Re-explain from user-visible behavior and re-ask with outcome-framed options — do not repeat technical options with more detail. |
| **Chat reply while card is open** | The card is superseded and that turn ended. Treat the chat message as the reply, settle what it covers, and ask only what remains open. |
| **Single question declined / left unanswered** | Settle on your recommended option, record it as **unconfirmed** in the workflow artifact, and continue without re-asking. |
| **Whole round declined** | Stop interviewing; record assumptions for all remaining open decisions and proceed. |
| **`ask_user_question` unavailable (interactive chat)** | Ask the same frontier in plain chat (numbered options, recommended first with reason) and **end the turn to wait** — never substitute guesses. Treat unanswered items in the reply as declined. *(Sub-agents have no interactive chat and return blockers in their report.)* |
