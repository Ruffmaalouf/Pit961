# PIT961 — FINAL PHASE 2 REPORT

Prepared by: Company Dispatcher
Date: 2026-12-11
Repository: https://github.com/Ruffmaalouf/Pit961
Branch: `claude/quizzical-bose-998975` (based on `main` at `742af95`)

This report closes out `14_phase2_execution_plan.md` (owner-approved 2026-09-03)
and the Phase 2 Final Company Gate (P2-WP12). It follows the structure of
`FINAL_PHASE1_REPORT.md`. Unlike Phase 1, **this report is written before any
GitHub Actions run on the Phase 2 work**: every result below is local evidence
unless it says otherwise, and the sections say plainly what is not proven.

On 2026-12-11 the Owner instructed the Company Dispatcher to stop bringing the
open decisions back, to decide them itself and to finish Phase 2 completely.
The decisions taken under that delegation are recorded as `DECISIONS.md` #13 and
summarised below. Merging to `main`, production deployment, production data and
PIT961 OS implementation were **not** delegated and have not been done.

## P2-WP12 STATUS

**PASSED on local evidence (2026-12-11).** The Dispatcher convened the QA Lead
and the Security Reviewer as independent reviewers against the real repository
(not tracking-document labels), on the complete Phase 2 code. Both returned
PASS. One evidence item required by the plan's style of gate is missing: a
GitHub Actions run (see CI RUN).

## GIT REMOTE STATUS

- Remote: `origin` → `https://github.com/Ruffmaalouf/Pit961.git` (public).
- All Phase 2 work that was in the working tree is committed on
  `claude/quizzical-bose-998975` and pushed to `origin`.
- **Not merged to `main`.** `main` is unchanged at `742af95`.

## CI RUN URL/IDENTIFIER

**None.** `.github/workflows/ci.yml` runs on a pull request against `main` and
on a push to `main`; a push to a feature branch alone does not start it. The
GitHub CLI on the build machine is not signed in, so the Dispatcher could not
open the pull request itself. CI starts when the pull request is opened:
`https://github.com/Ruffmaalouf/Pit961/compare/main...claude/quizzical-bose-998975`

## CI HAPPY-PATH RESULT

**Not available — no CI run yet.** Local equivalents of every CI job were run
(see the sections below). Differences between the local runs and CI that remain
unproven until CI is green:

- CI uses PostgreSQL 15; local runs used PostgreSQL 18.
- The `.github/workflows/ci.yml` change in this work (higher login/refresh rate
  limits for the e2e job only; the limiter stays on) has never executed on
  GitHub.
- The e2e job needs the existing repository secret `CI_E2E_JWT_SIGNING_KEY`.

## CI NEGATIVE TEST RESULT

Not re-run for Phase 2. The Phase 1 negative gates (failing test, placeholder
brand, Resend bypass) were proven in Phase 1 and their scripts are unchanged;
both guard scripts pass locally on this branch.

## E2E RESULT (LOCAL)

`14` of `14` Playwright tests passed in CI mode (`CI=1`, one worker,
one retry allowed) against a real local stack: the real backend in
`Development` with the development seed, real PostgreSQL, the Vite dev server.
Specs: login (4), navigation (1), milestone 1 (1), milestone 2 (3), milestone 3
(1), milestone 4 (2), roles and privacy (2). The QA Lead read every spec and
judged that each asserts real outcomes (HTTP status, stored values, absence of
last name and phone for a mechanic, amounts); QA did not run Playwright itself.

## MIGRATION RESULT (LOCAL)

All migrations apply from an empty database to both local databases;
`dotnet ef migrations has-pending-model-changes` reports no pending changes
(dispatcher run and independent QA run). The final decisions round added no
migration. Latest migration: `20261211114017_AddInvoiceAmountChecks`.

## STABILITY RESULT (LOCAL)

The QA Lead ran the full backend suite once and the concurrency-heavy classes
(`Concurrency`, `InvoiceConcurrencyTests`, `EstimateStateRecheckTests`,
`MechanicScopingApiTests`) two more times: 0 failures, no flakiness. One test
(`Exploit_ParallelSubmitAndDiscount…`) had been timing-sensitive earlier in the
day; its expectation was corrected (the invariant it protects is unchanged) and
it has passed in every run since.

## QA LEAD RESULT

**PASS — no BLOCKER, no CRITICAL.** Independent run on the complete code: build
0 warnings / 0 errors; 499 unit + 733 integration passed, 0 failed; frontend
build passes; 568 Vitest passed; both guard scripts pass; model check clean.

- Role × action comparison of the UI gating against the server for jobs,
  estimates, tasks, parts, customers, vehicles, invoices and payments: **no
  mismatch**.
- Every plan boundary case is mapped to a named test: 15.00% / 15.01%, $500.00
  / $500.01 (and the same with non-default stored settings), concurrent job and
  invoice numbering, mechanic own-task and own-job, owner-only void and
  clear-approval, invoice from an unapproved estimate, payment idempotency, two
  concurrent partial payments.
- Owner-approved invariants (`DECISIONS.md` #12) and standing rules: none
  violated.
- Findings: 1 MAJOR (the cancel/delete dialog called the reason optional while
  the server requires it), 4 MINOR. The MAJOR and one MINOR were fixed after the
  gate; the rest are tracked in `KNOWN_ISSUES.md` KI-37.

## SECURITY RESULT

**PASS — no CRITICAL, no HIGH, no MEDIUM.** Read-only review of the complete
code (it ran no tests, by design).

- Every endpoint was enumerated for the mechanic rule: a mechanic cannot reach a
  job, task, part, vehicle, estimate, invoice, payment or customer outside their
  assigned jobs; a non-assigned job, a missing job and another garage's job all
  answer the same 404; reassignment removes access; a cancelled task grants none.
- No mechanic-facing response carries a customer's last name, phone, WhatsApp or
  e-mail.
- The Accountant cannot change anything through any route.
- Estimate cost is withheld from Managers and Advisors in one place; their write
  path cannot overwrite a stored cost.
- Cap and threshold are read per garage, tenant-filtered; out-of-range stored
  values fail safe.
- Secret scan of the full change set before publication to the public
  repository: clean (no credentials, keys, connection strings with passwords,
  machine paths or personal data; new specs reuse the existing dev-seed
  constant).
- Findings: 4 LOW, all fixed after the gate and covered by new tests
  (`KNOWN_ISSUES.md` KI-37).

Earlier in Phase 2 the Security gate had blocked once on a HIGH (advisors could
see estimate cost prices); it was remediated and independently re-verified, as
were the three follow-up findings KI-21..KI-23.

**Limit of this evidence:** the fixes made after the two final gates (one MAJOR,
four LOW, three stale comments) are covered by tests and by the dispatcher's
full re-run, but were not sent back for another independent review.

## FINAL BACKEND TEST COUNT

`513` unit + `738` integration tests passed, 0 failed, 0
skipped (dispatcher run on the final code, real PostgreSQL 18, no Docker /
Testcontainers / in-memory provider). Phase 1 closed at 181 backend tests.

## FINAL FRONTEND TEST COUNT

`568` Vitest + React Testing Library tests passed (31 files);
`14` of `14` Playwright tests passed. Phase 1 closed at 79 + 4.

## PHASE 2 WP MATRIX

| WP | Scope | Status |
|----|-------|--------|
| P2-WP1 | Close KI-8 (DbContext.Add bypass-guard gap) | Done (in `main` history) |
| P2-WP2 | Customer & Vehicle API + screens | Done |
| P2-WP3 | Job intake, status machine, floor board | Done |
| P2-WP4 | Estimate, discount & approval | Done |
| P2-WP5 | Repair tasks & job parts (backend + screens) | Done |
| P2-WP6 | Invoice & payment (backend + screens) | Done |
| P2-WP7 | Boundary-test pattern replication | Done (sole-writer source scans for every aggregate) |
| P2-WP8 | Frontend screen delivery | Done. Job parts are a section of the Job page; a standalone Parts inventory screen is out of Phase 2 (`DECISIONS.md` #13) |
| P2-WP9 | Design audit pass | Done (entries in `DESIGN_IMPLEMENTATION_DIFFERENCES.md`) |
| P2-WP10 | Known-issue hardening riders | Done |
| P2-WP11 | CI extension | Done in the workflow file; **not yet executed on GitHub** |
| P2-WP12 | Final Company Gate | Passed on local evidence (this report) |

Operational loop delivered end to end against real data: Customer → Vehicle →
Job → Estimate → Owner / customer approval → Repair tasks and parts → Invoice →
Payment → Close.

## OWNER VISUAL CHECKPOINTS

The record of the Owner's own visual reviews is in
`DESIGN_IMPLEMENTATION_DIFFERENCES.md` (entries 16–18, September 2026). **Milestones 3
(tasks and parts) and 4 (invoice and payment) were checked by the Dispatcher on
the Owner's behalf on 2026-12-11; the Owner has not personally viewed them.**
The running application was compared with the rendered `prototype.html` as
Owner, Manager and Mechanic, at 1440px and 375px. Captures are in
`docs/phase2-checkpoints/`. Result: structure and hierarchy match; the only
differences are the ones already logged in
`DESIGN_IMPLEMENTATION_DIFFERENCES.md` (summarised in its entry 34).

## DECISIONS MADE UNDER DELEGATION

Recorded in full as `DECISIONS.md` #13. Each follows the Owner-approved
permission matrix or plan; each is a small, isolated change if the Owner wants
it otherwise.

1. Deleting a customer, vehicle or job: Owner only. Cancelling a job: Owner or
   Manager. A reason is required.
2. Job stages by role; closing an invoiced job: Owner, Manager or Advisor.
3. Mechanics see only jobs assigned to them, and no estimates or money.
4. Mechanics see the customer's first name only.
5. Estimate cost and margin: Owner and Accountant. Part and outsourcing cost:
   also Manager.
6. Discount cap and approval threshold come from each garage's stored settings
   (15% and $500.00 by default); exactly $500.00 does not need approval.
7. No tax in Phase 2.
8. Accountant is view-only.
9. Parts and task actions by role, per the matrix.
10. Clock, Parts inventory, Team and Reports stay "Soon".

## OPEN KNOWN ISSUES

- **KI-35 (MEDIUM, process):** no GitHub CI run yet; PostgreSQL 15 not
  exercised.
- **KI-37 (LOW):** residual items from the final gates, the main one being that
  the open-task check at invoice time is narrowed but not lock-protected.
- KI-29, KI-30, KI-31 (LOW): dormant tax carry-over on partial approval; cost 0
  until entered by a role that can see cost; older estimates show lines as
  pending.

## DEFERRED ISSUES

- Tax calculation and a settings editing screen (later phase).
- KI-33: forwarded-headers handling for the rate limiter — required before any
  hosted deployment.
- KI-34: architecture briefs cited in code comments are not in the repository.
- Clock, Parts inventory, Team, Reports.

## BLOCKING ISSUES

None found by either gate. The absence of a CI run is an evidence gap, not a
known defect.

## DESIGN CONFORMANCE STATUS

`prototype.html` remains canonical; every extension or deviation is logged in
`DESIGN_IMPLEMENTATION_DIFFERENCES.md` (entries 1–34). No shadcn-default
styling and no new navigation pattern were introduced. No horizontal overflow
at 375px on the checked screens.

## SECURITY STATUS

No CRITICAL, HIGH or MEDIUM finding open. Tenant isolation, role enforcement in
the application layer, server-computed money, payment idempotency, optimistic
concurrency on writes, sole-writer repositories enforced by source-scan
tests. No secrets in the repository; no Docker/Testcontainers introduced.

## PRODUCT/SCOPE STATUS

Within the approved Phase 2 plan. Nothing outside it was built. Owner decisions
#1–#12 are preserved; #13 records the delegated decisions.

## GIT STATUS

Working tree clean after the closing commits; branch pushed; `main` untouched.

## FINAL COMMITS

The Phase 2 working-tree work is committed on `claude/quizzical-bose-998975`
on top of `742af95` (see `git log 742af95..claude/quizzical-bose-998975`).

## FINAL VERDICT

# PHASE 2 COMPLETE — FINAL GATE PASSED ON LOCAL EVIDENCE

Every Phase 2 work package is implemented, the full operational loop runs end to
end against real data, and the independent QA and Security gates both passed on
the complete code with no blocking finding. Two things keep this from being the
unconditional statement Phase 1 could make:

1. **No GitHub Actions run exists for this work.** It becomes fully evidenced
   when the pull request's CI is green (PostgreSQL 15, the e2e job with the
   repository secret).
2. **The Owner has not personally viewed Milestones 3 and 4**, and the policy
   decisions in `DECISIONS.md` #13 were taken by the Dispatcher under
   delegation.

**Next actions, all the Owner's:** open and merge the pull request once CI is
green; decide on production deployment; decide whether to authorize PIT961 OS
implementation. None of these has been started.
