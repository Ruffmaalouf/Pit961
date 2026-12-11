# PIT961 Company State

Last bootstrapped for Codex: 2026-09-07. Last reconciled against the repository: 2026-12-11.

## Governance
- `DECISIONS.md` is authoritative.
- Phase 1 v3 was owner-approved and implementation-authorized.
- Phase 2 (`14_phase2_execution_plan.md`) was owner-approved and implementation-authorized on 2026-09-03.
- Production deployment/data modification still requires separate explicit owner approval.

## Current implementation evidence
- Phase 1 snapshot (2026-09-02, kept for history): backend 181/181 tests, frontend 79/79 Vitest+RTL and 4/4 Playwright, real GitHub Actions CI verified in WP-9. Prefer the newest dated evidence when older text in tracking docs conflicts.
- Phase 2 committed history: P2-WP1 (KI-8 closed), P2-WP2 and P2-WP3 backends accepted per `PROGRESS.md`, Milestone 1 frontend, P2-WP4 (Estimate/Discount/Approval, backend + frontend), P2-WP5 backend (Repair Tasks / Job Parts). Latest commit at last reconcile: `742af95`.
- **Phase 2 work committed on branch `claude/quizzical-bose-998975`** (based on `742af95`, pushed for review, not merged to `main`; **GitHub CI has not run on it yet** -- the workflow runs on a pull request against `main`): P2-WP5 frontend, P2-WP6 Invoice & Payment (backend + frontend), P2-WP7 boundary-test replication and the scanner masking fix, P2-WP10 riders, P2-WP11 CI tweak (e2e rate-limit variables), a bug-repair/hardening pass (server-side role checks, validation, money-field redaction, per-line approval, one rounding rule, job/task coupling, garage currency), and the Milestone 3/4 Playwright journeys.
- Local verification (2026-12-11, PostgreSQL 18, not PostgreSQL 15): backend `513` unit + `738` integration, frontend `568` Vitest, `14` Playwright (real local stack), all reported passing with 0 failures; build clean. Details and what was not run: `TEST_STATUS.md` "Phase 2 test status".

## Gates (Phase 2 working-tree work)
- Independent QA review: PASS with no BLOCKER/CRITICAL; 4 MAJOR findings, addressed in a fix round. QA re-review of the fix round (read-only): PASS, no BLOCKER/CRITICAL; it found one new MAJOR (line totals computed in the browser could differ from the server by a cent) and minor residuals, fixed in a final pass that is tested but **not independently re-reviewed**.
- Independent Security review: first pass BLOCKED on one HIGH (advisors could see estimate cost prices); remediated; re-verification PASS (no CRITICAL/HIGH open). It raised 1 MEDIUM and 2 LOW (`KNOWN_ISSUES.md` KI-21..KI-23): all three remediated and **closed by a second independent Security re-verification (PASS, no CRITICAL/HIGH/MEDIUM open)**; its two LOW residuals were fixed in the final pass (tested, not independently re-reviewed).
- Final decisions round (2026-12-11): the open policy questions were decided by the Company Dispatcher on the Owner's instruction and recorded as `DECISIONS.md` #13 (deletes/cancels, job transitions by role, mechanics see only their own jobs and the customer's first name, estimate cost for Owner and Accountant only, cap and threshold from garage settings, no tax in Phase 2, Accountant view-only, parts roles, Clock/Parts inventory/Team/Reports out of Phase 2). The Owner may overturn any of them.
- Visual checkpoints for Milestone 3 (Tasks/Parts) and Milestone 4 (Invoice/Payment): performed by the Dispatcher on the Owner's behalf on 2026-12-11 against the running stack and the rendered `prototype.html` (`docs/phase2-checkpoints/`). **The Owner has not personally viewed them.**
- **P2-WP12 (Final Company Gate): PASSED on local evidence, 2026-12-11.** Final independent QA gate PASS (re-ran every suite itself; no BLOCKER/CRITICAL; 1 MAJOR + minors). Final independent Security gate PASS (no CRITICAL/HIGH/MEDIUM; 4 LOW; secret scan clean). The MAJOR and the 4 LOW were fixed and tested afterwards and were not independently re-reviewed (`KNOWN_ISSUES.md` KI-37). Closeout: `FINAL_PHASE2_REPORT.md`.
- **Evidence still missing: a GitHub Actions run** (PostgreSQL 15, e2e job). Phase 2 is complete on local evidence and becomes fully evidenced when the pull request's CI is green.

## Pending owner actions
1. Open the pull request for `claude/quizzical-bose-998975` against `main` (this starts CI) and merge it once CI is green. Merging to `main` is not delegated.
2. Optionally view the Milestone 3/4 screens personally and confirm or overturn any item of `DECISIONS.md` #13.
3. Decide on production deployment (not authorized) and on PIT961 OS implementation (not authorized).

## Known issues to notice
- KI-20 (SourceScanUtilities raw-string masking gap) is **CLOSED** (2026-09-04, commit `97204e3`).
- Phase 2 items: KI-21..KI-36 in `KNOWN_ISSUES.md` (KI-21..KI-23 closed; KI-24..KI-28 and KI-32 resolved by `DECISIONS.md` #13; KI-35 open until CI runs; KI-36 mostly fixed; KI-37 lists the remaining low-severity residuals).

## PIT961 OS
- `PIT961_OS_SPEC.md` is specification/design only.
- Major PIT961 OS implementation is NOT AUTHORIZED yet.
- Reconsider only at Phase 2 Milestone 4 Final Acceptance Gate: complete Customer → Vehicle → Job → Estimate → Approval → Repair Tasks/Parts → Invoice → Payment operational loop, followed by owner authorization. The Phase 2 Final Company Gate passed on local evidence on 2026-12-11 (GitHub CI pending); PIT961 OS implementation still needs the Owner's explicit authorization, which has **not** been given.

## Dispatcher boot rule
At the start of a new material session, reconcile this snapshot against newer `PROGRESS.md`, `TEST_STATUS.md`, `KNOWN_ISSUES.md`, `IMPLEMENTATION_MAP.md`, git history, and the current approved plan. Newer repository evidence wins; update this file only when useful and do not silently rewrite owner decisions.
