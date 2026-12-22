---
id: verification
type: architecture-design
title: Spec-driven verification system
status: active
paths: [src/Forge.Verification, src/Forge.App/Verification, src/Forge.Workspace/Specs, tests/Forge.Verification.FormalTests, tests/Forge.Verification.E2ETests, tests/Forge.Verification.UnitTests]
---

## Purpose

The verification system turns numbered Spec rules with verification tags into an executable check: it audits the Spec
catalog plus static anti-cheat and traceability rules, runs the Formal/E2E (and Hybrid Unit) test layers on demand, and
reports the verification mode in force when a Spec is written or updated.

## Rules

- `verification-4` [formal:z3] Verification tag routing permits Unit bindings only in Hybrid mode and requires Formal or E2E bindings for upgraded Unit rules in FormalE2E, while Invariant rules always require both Formal and E2E.
- `verification-7` [unit] The Spec rule parser extracts canonical verification tags, rejects invalid tag tokens, and accepts the legacy (manual) suffix as the Manual tag.
- `verification-8` [manual] In settings, the verification mode badge and mode selector remain readable with clear contrast in both light and dark themes, and switching the active workspace updates the badge without a restart.
- `verification-9` [e2e] Every indexed Spec declares a valid `status` line (`draft`, `active` or `deprecated`): a missing or unknown status fails the Spec audit for every lifecycle state, and a spec created through `spec_edit` always writes one.
- `verification-10` [e2e] Spec create/update and `spec_validate` results report the verification mode in force with its tag routing, a file-tool write or edit of a Spec document appends the same mode guidance, and the guidance follows a mode change.
- `verification-11` [e2e] The verification audit reports an active rule that lacks a `[SpecRule]` binding in the layer its tag requires as a gap and fails, while a workspace whose rules are bound in their required layers passes.
