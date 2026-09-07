# PIT961 Company State

Last bootstrapped for Codex: 2026-09-07.

## Governance
- `DECISIONS.md` is authoritative.
- Phase 1 v3 was owner-approved and implementation-authorized.
- Phase 2 (`14_phase2_execution_plan.md`) was owner-approved and implementation-authorized on 2026-09-03.
- Production deployment/data modification still requires separate explicit owner approval.

## Current implementation evidence
- Backend verified snapshot in `TEST_STATUS.md`: 181/181 tests passing as of 2026-09-02, using real PostgreSQL rather than Docker/Testcontainers/InMemory substitutes.
- Frontend verified snapshot: 79/79 Vitest+RTL tests plus 4/4 Playwright E2E tests passing as of 2026-09-02; frontend build succeeds and npm audit was reported clean at that gate.
- Real GitHub Actions CI was subsequently exercised and verified in WP-9; prefer the newest dated evidence when older text in tracking docs conflicts.
- Phase 2 implementation is underway; do not restart Phase 1 or re-plan already ratified work.

## Current known issue to notice
- KI-20 in `KNOWN_ISSUES.md`: SourceScanUtilities raw-string-literal masking gap, MEDIUM, tracked and non-blocking, routed to backend-engineer. No owner input required based on the current record.

## PIT961 OS
- `PIT961_OS_SPEC.md` is specification/design only.
- Major PIT961 OS implementation is NOT AUTHORIZED yet.
- Reconsider only at Phase 2 Milestone 4 Final Acceptance Gate: complete Customer → Vehicle → Job → Estimate → Approval → Repair Tasks/Parts → Invoice → Payment operational loop, followed by owner authorization.

## Dispatcher boot rule
At the start of a new material session, reconcile this snapshot against newer `PROGRESS.md`, `TEST_STATUS.md`, `KNOWN_ISSUES.md`, `IMPLEMENTATION_MAP.md`, git history, and the current approved plan. Newer repository evidence wins; update this file only when useful and do not silently rewrite owner decisions.
