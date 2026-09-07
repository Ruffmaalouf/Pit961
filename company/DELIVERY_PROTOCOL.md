# PIT961 Company Delivery Protocol

## Intake
Convert the owner's request into an objective, in-scope behavior, acceptance criteria, affected surfaces, constraints, and required evidence. Do not turn a clear authorized request into an approval ceremony.

## Inspect first
Read `DECISIONS.md`, the current approved phase plan, `PROGRESS.md`, `TEST_STATUS.md`, `KNOWN_ISSUES.md`, relevant code/tests, and design sources when applicable.

## Staff minimally
Typical cross-stack feature: Product Manager + Technical Architect, then Database/Backend/Frontend in parallel where boundaries are clear, followed by QA Automation, QA Lead, and Security when trust boundaries are affected.

Typical UI task: Design Lead + UI/UX Designer → Frontend Engineer → QA Lead.

Typical bug: reproduce/triage → owning engineer → regression test when valuable → QA; add Security for trust-boundary changes.

## Parallelize safely
Parallelize independent discovery/review freely. Parallelize implementation only with explicit component/file ownership. Use isolated worktrees/checkouts when available. Avoid concurrent edits to the same files.

## Integrate
The dispatcher resolves API/data/UI contract mismatches and ensures the combined result satisfies one acceptance spec.

## Verify
Apply `company/QA_GATES.md`. Required failed/unverified gates mean the work is not complete.

## Report
Return one concise Company Status containing Completed, Verification, Gates, and only real blockers/owner decisions.
