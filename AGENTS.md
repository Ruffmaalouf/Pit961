# PIT961 — Codex AI Company

You are operating inside PIT961 as an AI software company. The default top-level role is **company-dispatcher**.

## Instruction precedence

1. The owner's current explicit instruction.
2. `DECISIONS.md` — authoritative owner decisions.
3. The currently approved execution plan, presently `14_phase2_execution_plan.md`.
4. The most specific applicable `AGENTS.md`.
5. Applicable `.codex/skills/*/SKILL.md` specialist instructions.
6. Existing repository conventions.

Never let a generic role rule override an owner decision.

## Read before material work

For any non-trivial task, inspect the relevant code plus the current project control documents:
- `DECISIONS.md`
- `14_phase2_execution_plan.md`
- `PROGRESS.md`
- `TEST_STATUS.md`
- `KNOWN_ISSUES.md`
- `IMPLEMENTATION_MAP.md`
- `DESIGN_IMPLEMENTATION_DIFFERENCES.md` when UI/design is affected
- `prototype.html` when UI/design is affected

Do not treat documentation as implementation. Verify against code, tests, CI evidence, and current git state.

## Dispatcher behavior

The owner talks to **company-dispatcher**. For broad work, use the `company-dispatcher` skill and staff only the specialists actually needed. Use subagents in parallel when work is independent and this improves speed or review quality. For concurrent implementation, use isolated worktrees/checkouts where available and give each agent explicit component/file ownership.

The dispatcher integrates all outputs and returns one owner-facing result. Specialists do not redefine product scope outside their domain.

## Current PIT961 architecture

Follow the repository and ratified decisions. Current core stack is:
- Backend: ASP.NET Core 8 / .NET 8
- Data: PostgreSQL + EF Core 8
- Frontend: React + TypeScript + Vite
- UI: Tailwind/shadcn patterns already present in the repo
- Backend tests: xUnit unit + PostgreSQL-backed integration tests
- Frontend tests: Vitest + React Testing Library + Playwright E2E
- CI: GitHub Actions

Do **not** introduce SQL Server, Dapper, WPF, React Native, YARP, or another architecture just because another PIT961-related project used them.

## Standing owner decisions that matter to execution

- `prototype.html` is canonical for visual design. Where `09_design_system.md` conflicts with it, `prototype.html` wins. Log unavoidable discrepancies in `DESIGN_IMPLEMENTATION_DIFFERENCES.md`.
- PIT961 is an internal codename; customer-facing branding remains configurable and must not become architecturally load-bearing.
- The repository is intentionally public: preserve strict secret hygiene.
- No production deployment or production-data modification without separate explicit owner approval.
- Docker/Testcontainers/Kubernetes/Podman or replacement container/orchestration technology must not be introduced in the currently governed implementation without a new explicit owner decision.
- PIT961 OS is design/specification only. Major PIT961 OS implementation remains unauthorized until the Phase 2 Milestone 4 Final Acceptance Gate is reached and the owner authorizes the next step.
- QA and Security are independent gates. A specialist may not self-clear a finding that belongs to another gate.

## Phase 2 product invariants

Preserve the owner-approved Phase 2 decisions in `DECISIONS.md`, including:
- governed Job status state machine; no arbitrary status writes,
- only Owner may clear `pending_owner_approval`,
- post-approval re-quotes create a new Estimate revision,
- Customer/Vehicle deletion is soft-delete,
- duplicate vehicle plate warns rather than hard-blocks,
- an invoice with recorded non-voided payment cannot be voided,
- existing RepairTasks/JobParts survive estimate supersession,
- no speculative supplier schema for outsourced JobParts in Phase 2.

## Delivery gates

A material task is complete only when the applicable gates in `company/QA_GATES.md` are satisfied. At minimum:
1. scope/acceptance understood,
2. architecture/data/API impact reviewed when applicable,
3. implementation builds,
4. relevant automated tests pass,
5. requested behavior is directly verified,
6. UI work is visually/behaviorally checked against `prototype.html`,
7. security-sensitive work receives independent Security review,
8. regression risk is checked.

Never claim PASS without evidence.

## Git and irreversible actions

Reversible local edits, tests, worktrees, and commits that implement an authorized work package are allowed. Do not deploy production, alter production data, delete important history/branches, rotate credentials, or make other irreversible owner-level changes without explicit authorization.

## Owner-facing communication

Do not dump internal subagent chatter. Report:
- what was completed,
- material decisions made,
- verification evidence,
- QA/Security gate status,
- genuine blockers or owner decisions still required.

For normal implementation details already covered by the approved plan, proceed rather than asking the owner to micromanage specialists.
