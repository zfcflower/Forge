---
name: writing-specs
description: >-
  Use before creating/editing a spec or promoting durable rules from a task spec: the spec quality bar, status
  lifecycle, ownership, numbered tagged rule lines in the body, verification layers/bindings, the `spec_*` tools and
  the `verify_specs` check. Not for deciding what to build (`brainstorming`) or non-spec edits.
---

# Writing specs

A spec is the normative standard that governs code and guides agents to follow the right design and best practices. It states rules, contracts, invariants, and boundaries — never stories, evidence, or implementation steps.

The bar for every spec: **short, honest, on-rails**.

- **Short**: small enough to read in one sitting; intent, not inventory — never a file listing or a restatement of the code.
- **Honest**: only settled content. Never pad with `[TBD]` or placeholder sections — a section that is not settled simply does not exist yet. Anything inferred rather than confirmed is marked unconfirmed where it stands.
- **On-rails**: high-signal enough that a future agent lands on the decisions without re-deriving them. The spec is the only home for rationale (decisions, invariants, trade-offs); code keeps at most a one-line pointer. One spec per *genuine* boundary — not per directory, not per file.

A `goal-and-requirements` spec is the living record of what the product is and why — goal, problem, audience, capabilities, non-goals, durable principles. It describes the product, not a plan: no versions, releases, phases, MVP/v1/v2 splits, or "later" lists, and a change that adds a capability or overturns a principle updates it in the same change.

## Status: draft, active, deprecated

Frontmatter `status` carries the lifecycle: `draft` → `active` → `deprecated`. Every spec must declare it: `spec_validate` and `verify_specs` report a missing or unrecognised `status` line. For the graph, a missing value still reads as `draft` and an unrecognised one as `active`.

- **`draft`** — written but not yet in force. The graph surfaces exclude it: `spec_graph` traversal, `spec_search` and `spec_get {"path": …}` ownership. `spec_validate` skips its rules and parent/link checks but still validates every spec's `status` line. `spec_get {"id": …}` and `spec_edit` still address it — that is how a reviewed draft is flipped to `active`.
- **`active`** — in force. The only status the graph, search, ownership and rule/parent/link validation see.
- **`deprecated`** — retired but kept for reference; hidden exactly like a draft.

New specs are created `draft` and flip to `active` only after the user has reviewed them — the flip follows the user's review, never the drafting agent's own judgment. A spec that is still being settled stays `draft`; retiring a spec is `deprecated`, never deletion, when its rules are still cited.

## Ownership

A spec is a Markdown file whose frontmatter declares **both `id` and `type`** (files missing either are invisible to the spec tools).

- A spec owns the directory it sits in, or the workspace-relative prefixes listed in `paths` (**exact whole-segment prefixes only — no globs or wildcards**). Declare `paths` only when the spec does not sit in the directory it governs.
- A file's owner is the active spec with the longest matching prefix (ties break by deeper `parent` chain, then ordinal `id`). Look up the owner with `spec_get {"path": "<file>"}`.
- Cross-module rules belong in their common parent (e.g., the architecture spec), never duplicated across child modules.

## Rule lines in the body

There is no dedicated rules section: a rule is a **single-line list item in the spec body whose first token is its own backticked identifier followed by a bracketed verification tag**:

```md
- `billing-core-3` [formal:cscheck] An invoice is closed at most once; a second close is a no-op, never a second ledger entry.
- `billing-core-4` [e2e] The close boundary exposes the closed state through the public service entry.
- `billing-core-5` [manual] Refunds above the review limit require an approver — checked manually by walking the refund form with two accounts.
```

- The identifier is `<spec-id>-<n>` with `n >= 1`; the number is never reused and never duplicated within a spec, and a rule line outside fenced code blocks is the only place the identifier is declared.
- **Never reuse a deleted rule's number**, and never reuse a deleted spec's `id`: the identifier is the permanent address that tests cite, so a reused one silently points an existing test at a different rule.
- The tag on every rule is required and one of:
  - `[invariant]` — a shared invariant module (a `*.Specs` project) plus **both** a `*.FormalTests` and a `*.E2ETests` binding;
  - `[formal:cscheck]`, `[formal:coyote]`, `[formal:z3]`, `[formal:dafny]` — formal verification in `*.FormalTests`;
  - `[e2e]` — a real end-to-end test in `*.E2ETests`;
  - `[unit]` — in `Hybrid` mode a zero-Mock golden test in `*.UnitTests`; in `FormalE2E` mode it is upgraded and must bind `*.FormalTests` or `*.E2ETests` (the unit layer is disabled);
  - `[manual]` — a human checklist item with its check criteria stated in the body (the legacy trailing `(manual)` suffix is accepted as `[manual]`).
- The verification mode in force is a workspace setting, never written into a spec or `AGENTS.md`: the spec tools report it in their results, and when a tag or a layer is unclear, run `spec_validate` first.
- Automated rules are protected by a `[SpecRule("<spec-id>-<n>")]` attribute on a `[Fact]`/`[Theory]` test method in the required layer; a deterministic regression reduced from a counterexample/seed also carries `[ReducedRegression("<spec-id>-<n>")]`. Tests never satisfy a rule through a comment, a non-test member, or a skipped test: `verify_specs` traces test-method attributes only.
- Formal tests must actually invoke a formal engine (CsCheck/Coyote/Z3/Dafny) or carry `[ReducedRegression]`; Mock frameworks (`Moq`, `NSubstitute`, `FakeItEasy`, …), `InternalsVisibleTo` leaks from product code into verification layers, and E2E tests that construct internal stores instead of driving the public entry are rejected by the static audit.
- `spec_validate` checks every spec's `status` line, the rule identifier shape, uniqueness within the spec, and that every rule carries a valid tag — it does not scan test bindings; `verify_specs` performs traceability.

## Verification check

When `verify_specs` is available (a workspace with specs or verification layer projects), the check is on demand:

1. Edit Specs, shared invariants and bound layer tests freely. When you create or update a spec, the `spec_edit` and `spec_validate` results — and a `write`/`edit` of a Spec document — report the verification mode in force and what each rule tag binds to under it.
2. `verify_specs {"action":"audit"}` audits Spec structure, static anti-cheat and rule coverage without running any test layer.
3. `verify_specs {"action":"verify"}` (optionally with `rules`/`seed` for a targeted inner loop) executes the required Formal/E2E (plus Hybrid Unit) layers. Run it before finishing implementation and resolve every gap and diagnostic.
4. In `FormalE2E` mode never create or modify unit tests or Mock packages; legacy unit-test projects are exempt from rule coverage. `[manual]` items are reported in the tool's manual checklist for the user.

## What goes in

Only normative standards that tell an agent what must hold and how to do the right thing:

- **Contracts and invariants**: caller guarantees, forbidden states, state transitions, exact limits/defaults/formats.
- **Module boundaries**: what this module owns, what it must never do, and which module owns the excluded responsibility.
- **Prescriptive best practices and guardrails**: required patterns and hard prohibitions — when preventing an obvious regression, state the prohibition and invariant in one crisp rule ("Never do X; do Y instead because Z breaks invariant W").
- **Verification criteria**: observable behavior a test or check must verify.

## What stays out (forbidden)

Delete anything that falls into these categories — never write them into a spec:

- **Evidence and measurements**: benchmark numbers, profiling output, token/timing measurements, test-run logs, probe counts, production incident forensics, bug reproduction narratives.
- **Background and storytelling**: problem motivation essays, feature history ("used to be / replaced / migrated from"), who asked for a change, task/PR context. Git keeps history.
- **Implementation details**: step-by-step plans, edit order, pseudo-code, internal helper walkthroughs, or restatements of code. Litmus test: *if a different implementation with identical behavior would require changing this line, it does not belong in the spec.*
- **In-flight scratch**: interview notes, rejected-options debates, task-spec checklists, and settled open questions. Keep an open-questions section only for genuinely undecided or unbuilt items; once decided, move the rule into the body and remove the item.

## Spec first, then code

- Behavior change = update the spec first, then align the code.
- Code violating the spec = bug: keep the spec intact, fix the code, and add a regression test.
- Tests follow the spec, never the code: never weaken a test assertion to match broken code.
- When documenting existing code, record known defects as open issues — never canonize buggy behavior as a rule.

## AGENTS.md: project spec rule and sub-module conventions

Spec discipline is a project rule, not a global one: the system prompt carries no spec rule (only the sub-agent prompts point at `spec_get`), so a project that keeps none is not bound to them. Before writing or creating a spec, check whether the workspace's `AGENTS.md` already carries this list; when the block is missing (the project's first spec, or an older project without it), append the missing lines from this list to the workspace's `AGENTS.md` first — create the file when absent, add only what is missing, never rewrite what the user put there — and only then write the spec:

- Specs are ground truth: read the owning spec before changing code (`spec_get {"path": "<file>"}` names it).
- When a documented contract, boundary, or invariant changes, update the spec's normative rules in the same change.
- Never put evidence, logs, background stories, or plans in a spec.
- Before you write or edit a spec, load the `writing-specs` skill: it carries the rule-line format, the tags and the layer bindings.

`AGENTS.md` is also where a **sub-module's own development conventions and constraints** go when they are narrower than the project-wide rules but do not warrant a spec of their own (build flags, naming rules, review requirements for one directory). This supplement is optional and unvalidated: nothing checks it, so keep it short and checkable. Prefer a rule line in the module's spec when the constraint is a real contract. A constraint has one home — the module's spec when it is a contract, `AGENTS.md` when it is a convention — never both (see One fact, one place).

A repository that already states its own spec policy keeps it: these lines are the default for a project that has none.

## One fact, one place

- Define each rule, limit, or default once in its owning spec. Elsewhere, cite it by `<spec-id>` and section title — never copy values or duplicate rules.
- Search existing specs before adding a rule (`spec_search` / `spec_get` through `run_code` when active, or directly without it); move or link instead of restating.
- If two specs conflict, do not let code break the tie: fix the non-owning spec.

## Anchors, frontmatter, and size

- **Anchors**: reference code by path and symbol (`src/Billing/Invoice.cs`, `InvoiceBuilder.Close`), never line numbers.
- **Frontmatter**: flat YAML-like syntax only (`key: value`, `[a, b]`, or `- a` block lists — no `|`/`>` block scalars, `{...}` flow maps, multi-line quotes, or nested objects). Required: `id` (unique kebab-case), `type` (`goal-and-requirements`, `architecture-design`, `module-design`, `submodule-design`, or `task-spec`), and a `status` line (`draft`, `active` or `deprecated`). Standard: `title`. Optional edges — `parent` (ownership hierarchy: this spec sits under that one; drives `subtree`/`ancestors` and the ownership tie-break), `depends-on` (runtime or contract dependency: a change in the target invalidates this spec; the default `neighbors` edge and what `dependsOn` filters on), `implements` (realizes a higher-level requirement or architecture spec), `references` (non-blocking cross-link carrying no obligation) — plus the metadata fields `tags`, `paths`.
- **Size**: keep each non-task spec under ~400 lines (or the repository's configured limit). When larger, split sections into `submodule-design` specs with `parent` pointing to the module spec, leaving a one-line pointer in the parent.

## Tools

When `run_code` is active, **all** spec and verification tools (`spec_get`, `spec_graph`, `spec_search`, `spec_edit`, `spec_validate`, `verify_specs`) live in `run_code`'s Script catalog — prefer invoking and chaining them in one `run_code` script via their `*Request` structs (`SpecGetRequest`, `SpecGraphRequest`, `SpecSearchRequest`, `SpecEditRequest`, `SpecValidateRequest`, `VerifySpecsRequest`); direct calls also work when held, and full direct schemas appear when `run_code` is unavailable. Read and edit prose files directly with `read`/`write`/`edit`.

- `spec_get` — one spec by `id`, or the owning specs of a code `path`; pass `section` for one section in full. Works on any status by `id`.
- `spec_graph` — walk `subtree`, `ancestors`, or `neighbors` of one edge kind from an active spec.
- `spec_search` — `query` (words, or an array of phrasings that are ranked and fused) ranks sections; `pattern` greps bodies (`regex`, `ignoreCase`); narrow either with `type`/`tag`/`parent`/`dependsOn`. Active specs only.
- `spec_edit` — `create` (frontmatter plus a heading-only stub for its type; always writes a `status` line, default `draft`; fails when the file exists or the id is in use), `update` (frontmatter only: `set`, `remove`, `addList`, `removeList`; changing `id` rewrites every `<old-id>-<n>` citation and link in the workspace's non-ignored text files), `delete` (removes the file and reports rule ids still cited elsewhere). Prose goes through `write`/`edit`. `create` and `update` results carry the verification mode note.
- `spec_validate` — `missing-status`/`invalid-status` on every spec; on `active` specs only: `duplicate-id`, `dangling-parent`, `dangling-link`, `parent-cycle`, rule id shape/uniqueness and `missing-rule-tag`/`invalid-rule-tag`; the result carries the verification mode note.
- `verify_specs` — the on-demand verification check (`action`: `verify` default runs the audit and the required test layers, `audit` runs the Spec/static/traceability audit only; `rules`/`seed` apply to `verify` and are refused with `audit`); returns compact JSON with `mode`, `passed`, `stage`, `rulesTotal`, `rulesCovered`, `gaps`, `diagnostics`, `manual`, `runs` and `nextStep`.

## Before finishing

1. Run `spec_validate` (and in a verification workspace `verify_specs {"action":"verify"}` — batch both in one `run_code` script when active) and fix every issue it reports.
2. Check what `spec_validate` cannot see: each rule line's identifier matches its spec id, is not reused from a deleted rule, carries its valid `[tag]`, and is protected by a `[SpecRule("<id>")]` binding in the required layer (or `[manual]` with its criteria in the body); file line limits.
3. Re-read your diff: every added line must be a checkable standard or boundary — zero evidence, zero background narrative, zero history, zero duplication.
