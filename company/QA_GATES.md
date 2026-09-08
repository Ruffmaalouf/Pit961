# PIT961 Quality Gates

A gate is PASS only with evidence.

| Gate | Required when | PASS evidence |
|---|---|---|
| G0 Scope | All material work | Implemented behavior matches approved scope/acceptance criteria |
| G1 Design | UI/UX work | `prototype.html`/approved design checked against implemented states; differences logged when unavoidable |
| G2 Architecture | Cross-component/refactor/API work | Contracts, dependencies, invariants and migration impact reviewed |
| G3 Data/API | Schema/API changes | EF migration/contract validated; tenant isolation and compatibility handled |
| G4 Build | Code changes | Relevant .NET and/or frontend builds succeed |
| G5 Automated tests | Behavior changes | Relevant xUnit/Vitest/RTL/Playwright tests pass; meaningful gaps called out |
| G6 Direct behavior | User-visible changes | Requested path exercised directly |
| G7 Security | Security-sensitive changes | Independent Security Reviewer PASS or blocking findings remediated and re-reviewed |
| G8 Regression | Material changes | Focused regression suite/checklist passes |
| G9 CI | Work package/milestone completion | Applicable GitHub Actions checks pass when the approved plan requires CI evidence |
| G10 Milestone | Phase milestone | Approved milestone acceptance criteria and owner checkpoint requirements satisfied |

## Independent gate policy
QA owns QA closure. Security owns Security closure. Implementing engineers may remediate findings but cannot mark the independent gate PASS themselves.

## Blocking severity
Follow the currently approved phase plan and `DECISIONS.md`. Phase 2 standing policy treats QA BLOCKER/CRITICAL and Security CRITICAL/HIGH as non-self-clearing release blockers.

## Verification principle
Use the smallest meaningful test set that proves the change, then broaden based on risk. Never fabricate evidence or count documentation as implementation.
