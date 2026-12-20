---
id: verification
type: architecture-design
title: Spec-driven verification system
status: active
paths: [src/Forge.Verification, src/Forge.App/Verification, tests/Forge.Verification.Specs, tests/Forge.Verification.FormalTests, tests/Forge.Verification.E2ETests, tests/Forge.Verification.UnitTests]
---

## Purpose

The verification system turns numbered Spec rules with verification tags into an executable contract. It audits the
Spec catalog, scans verification layers for static anti-cheat violations and traceability, executes Formal/E2E (and
Hybrid Unit) tests, freezes contract files while implementation is in progress, and gates turns on a receipt matching
the current workspace fingerprint and policy.

## Rules

- `verification-1` [invariant] A locked contract baseline revision never changes while the phase remains Locked: product edits leave contract files identical, and any contract change either is blocked or moves the phase to Tampered.
- `verification-2` [formal:cscheck] Every generated sequence of contract lifecycle actions preserves the shared invariants, and a verification receipt is valid only when its workspace revision, contract revision and policy equal the current snapshot.
- `verification-3` [formal:coyote] Concurrent state-store readers and writers never observe a partially written contract state file and never lose a lock or receipt transition.
- `verification-4` [formal:z3] Verification tag routing permits Unit bindings only in Hybrid mode and requires Formal or E2E bindings for upgraded Unit rules in FormalE2E, while Invariant rules always require both Formal and E2E.
- `verification-5` [e2e] Locking a real temporary workspace writes contract state outside the workspace, rejects frozen-file writes through the guard, and marks the contract tampered when a frozen file drifts; a real SQLite database survives the lifecycle unchanged.
- `verification-6` [e2e] The turn completion gate accepts only a receipt matching the current workspace fingerprint and policy and rejects stale or missing receipts with compact feedback.
- `verification-7` [unit] The Spec rule parser extracts canonical verification tags, rejects invalid tag tokens, and accepts the legacy (manual) suffix as the Manual tag.
- `verification-8` [manual] In settings, the verification mode badge and mode selector remain readable with clear contrast in both light and dark themes, and switching the active workspace updates the badge without a restart.
