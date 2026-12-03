---
name: writing-specs
description: >-
  Use before you create or edit a spec file, and when a finished change moves its durable decisions into the owning
  spec. It says which spec owns a file, what a spec states and what it leaves to the code, how to keep each fact in
  one place, and how to keep the spec graph valid. Do not use it to decide what to build (brainstorming) or for an
  edit that touches no spec.
---

# Writing specs

A spec is the contract the code is held to. The agent that reads it next has no memory of why it was written, so it
must state the rule, not the story, and it must be the only place the rule is stated.

## Which spec owns a file

A spec is a Markdown file whose frontmatter carries an `id`. A spec owns the directory its file sits in, or the path
prefixes its `paths` field lists; the owner of a file is the spec with the longest prefix of it. Ask `spec_get` with the
file's `path` when it is in your tool list; otherwise `grep` for `^id:` in `*.md`. Declare `paths` only when the spec
does not sit in the directory it governs.

A rule that spans modules belongs to their common parent (the architecture spec), not to each of them.

## Rules

A `module-design` or `submodule-design` spec opens with a `## Rules` section: the constraints anyone changing its code
must keep, each one checkable, in at most 1500 characters. `spec_get` hands this section to every agent that asks
about a path the spec owns, so it is the part read most; the reasons and details stay in the sections below it.

Write one rule per line as `- **R1** …`, `- **R2** …`. Numbers are permanent: a deleted rule's number is never
reused, so a stale reference can never point at a different rule.

A rule is protected by a test. The test names it in a comment as `<spec id>/R<n>` — rule 3 of `billing` is
`billing/R3` — so a reader can go from the rule to its test and back.

Some rules no test can reach, such as a window's layout or a manual smoke step. Those end with the literal marker
`(manual)`, and the body says what a person does to check them. A rule with neither a test nor the marker is
unprotected: unfinished work, not a shortcut.

## What goes in

- Contracts and invariants: what callers may rely on, what never happens, the limits and defaults as numbers.
- Boundaries: what this unit does not do, and which unit does it instead.
- Decisions that the code alone cannot explain: the chosen shape and, in one line, the alternative that was rejected
  and why, when that alternative is the obvious regression.
- How it is verified: the observable behavior a test or a command checks.

## What stays out

- Implementation steps, pseudo-code, and the order of edits; the code is the authority on how. The test for a line:
  if a different implementation with the same behavior would have to change it, it does not belong in the spec.
- History: what it used to be, when it changed, who asked. Git keeps that.
- Interview notes, plans, open questions that are now settled, and anything else from a task spec that was only true
  while the work was in flight. An open-questions section holds only what is still undecided or not yet built; once
  settled, the answer moves into the body as a rule.

## Spec first, then code

- A change in behavior changes the spec first; the code is then brought in line with it.
- Code that breaks its spec is a bug: the spec stays as it is, and a test that reproduces the bug comes with the fix.
- A test takes its expectations from the spec, not from the code. A test that disagrees with the code stays failing
  until one of them is fixed; never loosen its assertion to match the code.
- When writing a spec for code that already exists, record what the code gets wrong as a bug or an open question, never
  as a rule.

## One fact, one place

- Write each rule, number or default once, in its owner. Everywhere else, refer to it by spec id and section name;
  do not copy the value.
- Before adding a rule, search the specs for it. If it is already stated, move or link it instead of stating it twice.
- When two specs disagree, the code decides nothing: report the conflict and fix the spec that is not the owner.

## Anchors

Name code by path and symbol (`src/Billing/Invoice.cs`, `InvoiceBuilder.Close`), never by line number: a line number
is wrong after the next edit.

## Frontmatter

Every new spec starts with a frontmatter block, or the spec tools cannot see it:

- `id` (stable, unique, kebab-case), `type` (`goal-and-requirements`, `architecture-design`, `module-design`,
  `submodule-design` or `task-spec`) and `title`.
- When they apply: `parent` (the tree edge), `depends-on`, `references`, `implements`, `covers`, `tags`, `paths`.

## Size

A spec that one task has to read end to end should fit that task. When one grows past a few hundred lines, split it by
section into `submodule-design` specs whose `parent` is the module spec, and leave a one-line pointer where each
section was.

## Before you finish

- Run `spec_validate` when it is in your tool list, and fix every issue your edit introduced (dangling link, missing
  parent, duplicate id, cycle).
- Re-read your diff of the spec: every added line is a rule someone can check, and nothing in it restates another spec.
