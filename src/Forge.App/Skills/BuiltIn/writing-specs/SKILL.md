---
name: writing-specs
description: >-
  Use before creating or editing a spec file, and when moving durable rules from a task spec into the owning spec.
  Defines spec ownership, normative content standards (what belongs vs. what is forbidden), exact frontmatter and
  `## Rules` validation rules, and graph hygiene. Not for deciding what to build (`brainstorming`) or edits touching no spec.
---

# Writing specs

A spec is the normative standard that governs code and guides agents to follow the right design and best practices. It states rules, contracts, invariants, and boundaries — never stories, evidence, or implementation steps.

## Ownership

A spec is a Markdown file whose frontmatter declares **both `id` and `type`** (files missing either are invisible to `spec_get`/`spec_graph`/`spec_validate`).

- A spec owns the directory it sits in, or the workspace-relative prefixes listed in `paths` (**exact whole-segment prefixes only — no globs or wildcards**). Declare `paths` only when the spec does not sit in the directory it governs.
- A file's owner is the spec with the longest matching prefix (ties break by deeper `parent` chain, then ordinal `id`). Look up the owner with `spec_get {"path": "<file>"}` (or `grep` for `^id:` in `*.md` if spec tools are unavailable).
- Cross-module rules belong in their common parent (e.g., the architecture spec), never duplicated across child modules.

## `## Rules` (validated by `spec_validate`)

Every `module-design` and `submodule-design` spec must open with a `## Rules` section — this is the summary `spec_get` hands to every agent inspecting files under that spec. `spec_validate` enforces all five constraints:

1. **Present and non-empty** (`missing-rules`).
2. **First level-2 (`##`) section** of the file (`rules-not-first`); only `# Title` and a brief scope line may precede it.
3. **At most 1500 characters** for the section body excluding the heading (`rules-too-long`).
4. **Every non-empty line** must be a single line matching `- **R<n>** <rule>` with `n >= 1` (`malformed-rule-line`): no intro prose, no `###` subheadings, no multi-line wrapping, no `R0`.
5. **Unique rule numbers** within the spec (`duplicate-rule-number`). Never reuse a deleted rule's number.

Every rule is protected by either:
- an automated test citing `<spec-id>/R<n>` in a comment (e.g., `billing-core/R3`), or
- the literal suffix `(manual)` on the rule line when no automated test can check it, with the manual check criteria stated in the body.

`## Rules` and the body below it must stay consistent: `## Rules` is the crisp checklist; the body gives exact contract details, boundaries, and edge cases.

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

## Seed the project's AGENTS.md

Spec discipline is a project rule, not a global one: the system prompt does not tell an agent to read specs, so a project that keeps none is not bound to them. When the first spec in a project is created, write these into the workspace's `AGENTS.md` (create the file when absent; add only what is missing — never rewrite what the user put there):

- Specs are ground truth: read the owning spec before changing code (`spec_get {"path": "<file>"}` names it).
- When a documented contract, boundary, or invariant changes, update the spec's normative rules in the same change.
- Never put evidence, logs, background stories, or plans in a spec.

A repository that already states its own spec policy keeps it: these lines are the default for a project that has none.

## One fact, one place

- Define each rule, limit, or default once in its owning spec. Elsewhere, cite it by `<spec-id>` and section title — never copy values or duplicate rules.
- Search existing specs before adding a rule; move or link instead of restating.
- If two specs conflict, do not let code break the tie: fix the non-owning spec.

## Anchors, frontmatter, and size

- **Anchors**: reference code by path and symbol (`src/Billing/Invoice.cs`, `InvoiceBuilder.Close`), never line numbers.
- **Frontmatter**: flat YAML-like syntax only (`key: value`, `[a, b]`, or `- a` block lists — no `|`/`>` block scalars, `{...}` flow maps, multi-line quotes, or nested objects). Required: `id` (unique kebab-case), `type` (`goal-and-requirements`, `architecture-design`, `module-design`, `submodule-design`, or `task-spec`). Standard: `title`. Optional edges/metadata: `parent`, `depends-on`, `references`, `implements`, `covers`, `tags`, `paths`.
- **Size**: keep each non-task spec under ~400 lines (or the repository's configured limit). When larger, split sections into `submodule-design` specs with `parent` pointing to the module spec, leaving a one-line pointer in the parent.

## Before finishing

1. Run `spec_validate` (if available) and fix all graph issues (`duplicate-id`, `dangling-parent`, `dangling-link`, `parent-cycle`) and `## Rules` issues.
2. Check repository-enforced checks not covered by `spec_validate` (rule-to-test `<spec-id>/R<n>` coverage, file line limits).
3. Re-read your diff: every added line must be a checkable standard or boundary — zero evidence, zero background narrative, zero history, zero duplication.
