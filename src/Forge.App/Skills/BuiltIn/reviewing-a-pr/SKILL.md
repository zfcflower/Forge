---
name: reviewing-a-pr
workflow: true
allowed-tools: git_diff git_log git_status shell read write patch grep find ls file_symbols find_symbol find_references spec_get spec_graph todo_list run_code spawn_agent review_comments
description: >-
  Use to review someone else's PR against its claimed intent and produce a review brief. Not for tending your own PR or
  reviewing your own uncommitted work.
---

# Reviewing a pull request

A review is a judgement about a change, and this skill is the order that produces one a person can act on. It is not a
reading of the diff: a diff shows what moved, not whether the change is right, and the eight stages below exist because
each one catches what the one before it cannot.

Forge cannot write to pull requests (there is no PR write tool, and `shell` refuses PR writes). The deliverable is a
brief under `.forge/context/review-<n>/` for the user to review and post.

## Ground rules

- **Read before judging, judge before writing.** No finding is written before the code it is about has been read in its
  context - the caller, the test, the spec rule it implements.
- **Every finding needs a failure scenario**: the input or state that triggers it and the wrong result that follows. A
  finding you cannot trigger is a preference; leave it out, except a clear violation of an explicit mandatory rule:
  quote the rule and the offending line, with no runtime failure scenario required.
- **Label the evidence.** Each claim in the brief carries how it was established: `read` (the code says so), `run` (a
  command was executed and its output is quoted), `test` (a test covers or fails on it), `browser` (observed in a running
  app). An unlabelled claim is a guess and does not belong in a review.
- **Never claim a check you did not make.** "The tests pass" without a run, "this is covered" without the test, "the
  screenshot shows" without a screenshot - none of them survive a reviewer asking to see it.
- **The change's own words are a claim, not a fact.** The description and the commit messages say what the author
  intended; the diff says what they did, and the review is about the difference. Intent can explain a deliberate
  behavior change; it never excuses a security bug, crash, data corruption, or broken caller.

## 1. Intake

Establish what is being reviewed before opening anything: the pull request's number, its base branch, its head commit,
and what it says it does. Read the description, then every commit subject, then the file list with its sizes.

Write down the claim in one paragraph: what this change promises, in whose interest. A change with no stated intent is
itself the first finding - you cannot measure work against a promise nobody made.

## 2. Measure

Get the size before deciding how to spend attention: files touched, lines added and removed, and how many of those
files are tests, specs or generated output. A change that is mostly tests tells a different story from one that is
mostly production code.

Read the diff whole at least once, however large: a review that samples the diff is a review of a sample.

## 3. Map

Build the map of what the change reaches: for every changed member, its callers and callees (`find_references`,
`file_symbols`, `find_symbol`); for every changed contract, the places that consume it; for every changed file, the spec
that governs it.

This is where `spec_get` earns its place: a change that breaks a rule the project already wrote down is the cheapest
finding there is, and the rule can be quoted. Read the owning spec's numbered rule lines (`<spec-id>-<n>` items) first,
then the section the change touches (`spec_get` / `spec_graph` run through `run_code` when active, and can be batched across changed files).

## 4. Hunt

Six angles, each judged independently. One angle's conclusion never suppresses another's, and a line two angles flag
for different reasons is two findings.

- **Line by line, then the enclosing member.** A defect on an unchanged line of a touched member is in scope.
- **Removed behavior.** For each deleted or replaced line, name the invariant it enforced and where the new code
  re-establishes it. A guard, a validation or a test that is gone and not rebuilt is a finding.
- **Cross-file.** Each changed member's callers and callees: a new precondition, a changed result shape, a new
  exception, an ordering dependency.
- **Language and runtime hazards the change introduces.** A failure swallowed inside async work, a cancellation signal
  not passed on, a missing `await`, a resource released in the wrong order, a closure keeping a large scope alive, a
  lock or an allocation added to a hot path, a locale-sensitive comparison; plus any hazard the project's `AGENTS.md`
  names.
- **Wrapping types.** A type that wraps another: every member routes to the wrapped instance rather than back through
  a registry or a singleton, and the members the callers use are forwarded.
- **Contracts, tests and specs.** A changed contract whose call sites did not move with it; a test missing for new
  risky behavior, or one deleted or weakened; a spec rule the change breaks - quote the rule and the line that breaks
  it, or report nothing for this angle.

Run what can be run. A finding backed by a failing command is worth five that are argued; a suite that passes tells
you which findings are wrong.

## 5. Challenge

Take every candidate finding and try to kill it. For each one: what would the author say, and is that answer already
in the code? Is the behavior intentional and tested? Is the guard somewhere else?

Drop only when the code or a run disproves the finding (already guarded, impossible, or caught by the
compiler/analyzer/linter); a rare but reachable trigger is still a defect. A review that reports ten findings of which
three are wrong teaches the author to discount all ten.

## 6. Assess

Decide what the whole change amounts to, not what its parts are: does it do what it claims, is the design the one this
project uses, and is the risk proportionate to the value? A change can be correct line by line and still be the wrong
change.

This is the stage that produces the verdict: **approve** when the change should ship, **request changes** when
something in it must be fixed first. There is no third answer, and "no verdict" is not a review.

## 7. Brief

Write the review under `.forge/context/review-<n>/`, one file per part:

- `summary.md` - one paragraph on what the change does, in terms a reader who has not seen it needs.
- `findings.md` - every finding, worst first, each with the file and line, the severity (blocking, major, minor,
  note), the problem, the concrete fix, the failure scenario, and its evidence label.
- `reading-order.md` - the order that makes this change readable: the files to open, in sequence, each with one line
  saying why a reader should start there.
- `verdict.md` - the verdict and the one or two sentences that justify it.

Severity means what it says. **Blocking** is a defect that must not ship. **Major** is one worth fixing before this
work ends. **Minor** is a small improvement. **Note** is a remark. A real defect someone can hit is at least Major
however rare its trigger; Minor is an improvement, never a defect judged tolerable. A review where everything is
blocking is a review that has not decided anything.

## 8. Hand off (user posts)

The brief under `.forge/context/review-<n>/` is the deliverable, and Forge cannot write to the pull request: there is no PR
write tool, and `shell` refuses `gh pr comment`, `gh pr review`, and every other write (reads only). Present the brief
path, summary, kept findings, and verdict in the user's language, and note that posting belongs to the user.

Posting is the user's decision, not the review's: a review delivered as the brief is complete.

## Never

- Never approve a change you have not read whole.
- Never report a finding you cannot trigger, except an explicit mandatory rule violation quoted with the offending line.
- Never try to write to the pull request - no comment, no review, no label, no merge: no tool here does it and `shell`
  refuses. Present the brief; the user posts it.
- Never soften a blocking finding to keep the tone pleasant, and never inflate a minor one to look thorough.
- Never review your own uncommitted work: that is what `git_diff`, `/review`, and `spawn_agent` with `kind: "Reviewer"` are for (`review.uncommitted`, the branch scope, `review.commit`, `review.base` + `to` or `review.steps`; `review.stepId` when step reviews are enabled).
