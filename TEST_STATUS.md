# TEST_STATUS.md

Live automated-test status per work package. Updated as each WP's test suite
is added and run. "Pass locally" means `dotnet test` / `npm test` was actually
executed and observed to pass in this environment, not merely written.

| WP | Suite | Status | Last run | Notes |
|----|-------|--------|----------|-------|
| WP-1 | — (no logic; QA requirement: none) | N/A | — | — |
| WP-2 | `GarageOS.Tests.Unit` | **PASS (2/2)** | 2026-08-27 | Options-binding tests (`DemoOptionsBindingTests`). |
| WP-2 | `GarageOS.Tests.Integration` | **PASS (2/2)** | 2026-08-27 | `HealthCheckTests`, `ProblemDetailsTests`. Run against real PostgreSQL 15.19 (user-space local instance — see `KNOWN_ISSUES.md` KI-1, resolved). Unreachable-DB fail-loud path also verified separately (2/2 fail with a clear connection error, 0 skipped). |
| WP-3 | `GarageOS.Tests.Unit` (`TenantGuardTests`) | **PASS (2/2)** | 2026-08-27 | Happy-path + throw-path coverage for `TenantGuard.EnsureOwned` in isolation, no DB dependency. |
| WP-3 | `GarageOS.Tests.Integration` (`TenantIsolation/`: 12 resources + `PlatformAdminUnreachabilityTests` + `QueryFilterCoverageTests`) | **PASS (62/62)** | 2026-08-27 | Run against real PostgreSQL 15.19 (device-local instance, migrations applied fresh). 9 of the 12 resources carry the full 5-test pattern (incl. parent-mismatch); Customers/GarageSettings/Users have the 4-test pattern (no eligible parent relationship). `QueryFilterCoverageTests` is a reflection-based meta-test proving the global query filter covers every `ITenantOwned` entity and only those. Combined with WP-2's 2 integration tests: **64/64 `GarageOS.Tests.Integration` total.** Combined with WP-2's 2 unit tests: **4/4 `GarageOS.Tests.Unit` total.** Grand total **68/68**. |
| WP-3B | Account/Garage provisioning: creation, duplicate-rejection, cross-account, unknown-account, soft-delete-reactivate, atomicity, no-partial-rows, DB-backstop-bypass, 2-way + 10-way concurrency, bypass-protection source scan | **DONE** | 2026-08-27 | 11 new tests (1 unit + 10 integration), all passing against real PostgreSQL 15.19. See "Current verified state" below. |
| WP-4 | Auth/JWT tests (`GarageOS.Tests.Integration/Auth/`: LoginTests, RefreshTokenTests, LogoutTests, ForgotPasswordTests, ResetPasswordTests, MeEndpointTests, AccountLockoutTests, JwtValidationTests, AuthorizationPolicyMutualExclusionTests, PlatformAdminRouteInventoryTests, RateLimitingTests) | **DONE** | 2026-08-27 | 46 tests, all passing against real PostgreSQL 15.19. Includes a concurrent-refresh-reuse regression test (`Refresh_ConcurrentPresentationOfSameToken_ExactlyOneWinsAndReuseDetectionStillFires`, fires two genuinely concurrent `/refresh` calls via `Task.WhenAll`) added to close a HIGH finding from Security Reviewer's post-implementation gate. Platform-admin/garage-tenant mutual exclusion asserted both via `IAuthorizationService.AuthorizeAsync` directly and live endpoints. Zero live platform-admin route proven via `EndpointDataSource` reflection + controller-type reflection + live 404 probes. |
| WP-5 | Authorization boundary tests (`GarageOS.Tests.Unit/{Authorization,Estimates,Architecture}/`: `DiscountLimitHandlerTests`, `EstimateApprovalThresholdHandlerTests`, `EstimateDiscountServiceTests`, `EstimateApprovalServiceTests`, `EstimateMutationBoundaryTests`, `AuthorizationAttributeMisuseTests`) | **DONE** | 2026-08-28 | 25 tests, all passing. Mandatory matrix covered: Manager 15.00%->allowed, 15.01%->denied (`exceeds_manager_cap`); Owner 40%->allowed; advisor/mechanic/accountant->denied (`role_not_permitted`, Theory); tenant mismatch/missing `garage_id` claim->denied (`tenant_mismatch`) for both policies; $500.00->no approval required; $500.01->`requires_owner_approval` regardless of role (Theory over owner/manager/advisor). Bypass-protection architecture tests went through 4 adversarial-hardening rounds this session (round 1-2 by QA Automation Engineer, round 3 by QA Lead's own gate review, round 4 by Security Reviewer's own gate review) -- see `IMPLEMENTATION_MAP.md`'s WP-5 row and `KNOWN_ISSUES.md` KI-16/KI-17 for the full finding-by-finding history. No fake Phase 3 HTTP endpoints -- confirmed by grep, zero controllers reference the new services. |
| WP-6 | Email service tests (`GarageOS.Tests.Unit`: `Email/ResendEmailServiceTests`, `ResendOptionsBindingTests`; `GarageOS.Tests.Integration`: `Auth/ForgotPasswordTests` extended with a template/subject assertion) | **DONE** | 2026-08-28 | 10 new tests, all passing (10 unit; 0 new integration tests -- one new assertion added to an existing ForgotPasswordTests case instead). `IEmailService` grew a `SendTransactionalAsync` method (approved Phase 1 infrastructure per 11_engineering_handoff.md §11A/DECISIONS.md, no current caller); `ResendEmailService` implements both methods via a hand-rolled typed-HttpClient POST against Resend's REST API (`https://api.resend.com/emails`) -- deliberately not a third-party SDK package, so there is no SDK type to leak. Registered in `Program.cs` (`AddHttpClient<IEmailService, ResendEmailService>`), replacing the WP-4 `NoOpEmailService` registration (kept, unregistered, as a documented fallback/swap-proof). `ResendOptions.ApiKey` follows `JwtOptions`' secrets pattern exactly (`.Validate()` + `.ValidateOnStart()`, empty placeholder in appsettings.json/appsettings.Development.json, fixed obviously-fake test-only value in appsettings.Testing.json since `ResendEmailService` is never actually constructed in the Testing host). `AuthService.ProcessForgotPasswordRequestAsync` is unchanged except for which `IEmailService` implementation DI resolves -- all WP-4 anti-enumeration/rate-limiting/token-expiry/single-use behavior confirmed unweakened by both gates. Resend-SDK-isolation CI regression check (`scripts/ci/check-no-resend-outside-service.sh`, allow-listing only `ResendEmailService.cs`) wired into `.github/workflows/ci.yml` as a blocking step; negative-test proof run and independently re-run by both QA Lead and Security Reviewer via actual script execution. QA Lead: **PASS** (independently built/ran both suites and reproduced the CI check's negative-test proof itself; one MINOR documentation-parity note, fixed). Security Reviewer: **PASS** (traced the actual HTTP call/logging code directly rather than trusting doc comments; confirmed no SSRF/injection risk, hardcoded HTTPS, a 10s request timeout, and that `EnsureSuccessStatusCode()`'s default exception message cannot leak a Resend response body; one LOW/informational note -- the Authorization header was being set on the shared `HttpClient.DefaultRequestHeaders` rather than per-request, safe under today's only call pattern but a latent race for a future long-lived caller -- fixed opportunistically by building the request explicitly). |
| WP-7 | Branding config tests (`GarageOS.Tests.Unit`: `BrandingOptionsBindingTests`, `Architecture/ConfigControllerDependencySurfaceTests`; `GarageOS.Tests.Integration`: `BrandingConfigEndpointTests`, `BrandingConfigPropagationTests`, `BrandingJwtDecouplingTests`) | **DONE** | 2026-08-28 | 19 tests, all passing (7 unit + 12 integration). `BrandingOptions` (ProductDisplayName/EmailFromName/LogoUrl/SupportEmail) bound via `IOptions<T>`, exposed anonymously via `GET /api/config/branding` through a hand-mapped closed DTO (`BrandingConfigResponse`) -- structurally incapable of leaking a secret (reflection-proven: the controller's sole dependency is `IOptions<BrandingOptions>`). Strict JWT/Branding decoupling proven at runtime, not just by code inspection: `BrandingJwtDecouplingTests` boots two hosts from the same compiled `Program` with identical `Jwt:*` config but different `Branding:ProductDisplayName`, logs in via the real `/api/v1/auth/login` path on both, and asserts the decoded issued tokens' iss/aud claims are identical and unchanged. Placeholder-brand ("Rashid") CI regression check implemented (`scripts/ci/check-no-legacy-brand.sh`, unrestricted grep over backend/frontend excluding only node_modules/bin/obj/dist/.git/.review-snapshots) and wired into `.github/workflows/ci.yml` as a blocking step; negative-test proof run twice (once against the initial extension-restricted version QA Lead's gate review correctly rejected, once against the corrected unrestricted version across .cs/.txt/.yaml/.svg/.resx -- fail-and-list, remove-and-pass both times). QA Lead gate: PASS (2 rounds -- round 1 found 2 CRITICALs on the CI check's extension coverage and an unsubstantiated doc citation, both fixed and re-verified). Security Reviewer gate: PASS (independently re-executed the negative-test proof and the JWT-decoupling logic rather than trusting QA's sign-off; one LOW/advisory note carried forward to WP-8: validate `LogoUrl`/`SupportEmail` scheme/encoding before ever rendering them client-side). |
| WP-8 | Frontend scaffold tests (Vitest + RTL: `App.test.tsx`, `routing.test.tsx`, `LoginForm.test.tsx`, `brand-mark.test.tsx`, `support-email-link.test.tsx`, `safe-url.test.ts`, `apiClient.test.ts`; Playwright e2e: `login.spec.ts`) | **DONE** | 2026-09-02 | 79 Vitest+RTL tests + 4 Playwright e2e tests, all passing. React 18 + TypeScript + Vite + Tailwind + shadcn scaffold, real `POST /api/v1/auth/login` integration (no fake auth endpoint), access token in-memory only / refresh token in an httpOnly cookie, real `GET /api/config/branding` consumption (`safeHttpUrlOrNull`-gated `LogoUrl`, with an `onError` fallback to the glyph mark added after real-device screenshot review caught a broken-image case a syntactically-safe-but-404ing logo URL produces). Playwright e2e logs in with the real seeded development account against the real backend and real PostgreSQL -- no mock server. A vitest CRITICAL (GHSA-5xrq-8626-4rwp) and a vite HIGH (GHSA-fx2h-pf6j-xcff) dependency finding from Security Reviewer's gate were fixed via a major-version bump (vite ^5.4.21->^7.3.6, vitest ^2.1.9->^4.1.11, react-router-dom ^6.30.6->^7.18.3, @vitejs/plugin-react 4.3.3->^5.2.0), independently re-verified via a from-scratch `npm install && npm audit` (0 vulnerabilities). `build-and-test-frontend` and `e2e-frontend` jobs wired into `.github/workflows/ci.yml`. Design Lead: PASS (two rounds; round 1 caught a real broken-image bug via screenshot review, not code reading alone). QA Lead: PASS (two rounds; round 2 caught and required a fix for a specialist-review snapshot-staleness process error, then independently re-verified the CI-wiring finding against a from-scratch unified checkout after round 1's review copy turned out inconsistent). Security Reviewer: PASS (independently re-ran `npm audit` from a clean install rather than trusting the fix description). |
| WP-9 | CI-enforced execution of all of the above | REAL CI VERIFIED (2026-09-02) | 2026-09-02 | Real GitHub remote created (`https://github.com/Ruffmaalouf/Pit961`), real push, real Actions runs -- no longer local simulation. `e2e-frontend` job now orchestrates a real Postgres 15 + real backend (Development env, dev seed) + real Vite server, each health-check-gated, running the real unmocked WP-8 Playwright suite. First real run: happy path GREEN (`build-and-test`, `build-and-test-frontend`, `e2e-frontend` all passed; e2e backend healthy in 5s, frontend in 2s, Playwright 4/4 in 3.9s) -- run https://github.com/Ruffmaalouf/Pit961/actions/runs/33629806752. Real negative-gate proof completed on three temporary, never-merged branches/PRs, each confirmed to fail at exactly the intended step, then closed/deleted: (1) a deliberate failing unit test -> failed at "Test (GarageOS.Tests.Unit + GarageOS.Tests.Integration)"; (2) a deliberate "Rashid" reintroduction -> failed at "Check for placeholder brand name (Rashid)"; (3) a deliberate Resend-API-outside-service reference -> failed at "Check for Resend API references outside ResendEmailService". `main` confirmed clean of all three fixtures afterward. DevOps Engineer, Technical Architect, QA Lead, and Security Reviewer WP-9 gates all PASS (Security: one MEDIUM finding -- Playwright trace-on-retry could embed the bearer token/dev password into the CI artifact -- fixed same day, see KI-19). 3-consecutive-clean-run stability proof in progress. |

**Environment note (2026-08-27, superseded — kept for history):** `.NET 8 SDK`
restore/build was originally verified working in the device-bridge shell via a
throwaway `dotnet new webapi` project, before any PIT961 application test existed.

**Current verified state (2026-09-02, WP-8 + JWT-flake fix):** Backend:
**181/181 tests passing** (47 unit + 134 integration -- the +1 integration test
versus the prior 180/180 snapshot is `FlipSignatureBit_AlwaysProducesADifferentDecodedByteSequence`,
the regression guard added when the intermittent
`JwtValidationTests.Me_TamperedSignature_ReturnsUnauthorized` flake was made
deterministic; see `KNOWN_ISSUES.md`'s JWT-flake entry for the full root-cause
and fix). Re-run clean, 0 failures, real PostgreSQL 15.19, no Docker/
Testcontainers/InMemory substitute. Frontend (new, WP-8): **79/79 Vitest+RTL
tests passing** + **4/4 Playwright e2e tests passing** against the real
backend, real PostgreSQL, and the real seeded development account -- no mock
server. `npm run build` (typecheck + Vite build) succeeds; `npm audit`
reports 0 vulnerabilities after the vitest/vite major-version security bump
(see WP-8's `PROGRESS.md` entry). Both `build-and-test-frontend` and
`e2e-frontend` jobs are wired into `.github/workflows/ci.yml` alongside the
existing backend `build-and-test` job; the pipeline has not yet run in
anger (no push/PR has triggered it), so device-side execution remains the
verified source of truth for all of the above.

**Current verified state (2026-08-28):** WP-2, WP-3, WP-3B, WP-4, WP-5, WP-6, and
WP-7 application test suites now exist and pass. **180/180 tests passing** — 47
`GarageOS.Tests.Unit` (`DemoOptionsBindingTests` from WP-2, `TenantGuardTests` from
WP-3, `GarageInsertBoundaryTests` from WP-3B, the 6-file WP-5
`Authorization`/`Estimates`/`Architecture` suite, `BrandingOptionsBindingTests` +
`Architecture/ConfigControllerDependencySurfaceTests` from WP-7,
`Email/ResendEmailServiceTests` + `ResendOptionsBindingTests` from WP-6) + 133
`GarageOS.Tests.Integration` (`HealthCheckTests`/`ProblemDetailsTests` from WP-2, the
12-resource `TenantIsolation/` suite + `PlatformAdminUnreachabilityTests` +
`QueryFilterCoverageTests` from WP-3, `AccountProvisioningServiceTests` +
`AccountProvisioningConcurrencyTests` from WP-3B, the 11-file `Auth/` suite from
WP-4 (WP-5 added zero new integration tests, out of its own scope; WP-6 extended an
existing `ForgotPasswordTests` case with a template/subject assertion rather than
adding a new integration test class),
`BrandingConfigEndpointTests` + `BrandingConfigPropagationTests` +
`BrandingJwtDecouplingTests` from WP-7) — run against real PostgreSQL 15.19
(device-local instance; no Docker/Testcontainers/PG14/SQLite/InMemory substitute).
Migrations `MakeGaragesAccountActiveIndexUnique` (WP-3B), `AddUserLockoutColumns`
(WP-4), and `AddPendingOwnerApprovalEstimateStatus` (WP-5) applied cleanly to both
`pit961_integration_test` and `pit961_dev`; neither WP-6 nor WP-7 introduced a new
migration (WP-6 is an HTTP-integration/options layer, WP-7 a pure configuration/
options layer -- neither touches the schema). Seed flow smoke-tested end-to-end
against real `pit961_dev` via the actual DI-wired `IAccountProvisioningService`
(idempotent re-run and fresh-after-TRUNCATE run both verified). One pre-existing,
unrelated environmental flake noted under WP-5's row
(`JwtValidationTests.Me_TamperedSignature_ReturnsUnauthorized` — intermittent under
full-batch load, 100% reliable in isolation, not caused by any WP-5, WP-6, or WP-7
change). See the per-WP rows above for the breakdown.

---

## Phase 2 test status (added 2026-12-11)

**Scope of this section:** everything below that is not in a Phase 1 row above exists in
commits on branch `claude/quizzical-bose-998975` (pushed, not merged to `main`; these lines were first written while the work was uncommitted)
(P2-WP5 backend and P2-WP4 are the exceptions: they are in git history, `869de76` and
`8cb58b8`/`09b7087`). The counts were produced locally on 2026-12-11 and have **not** been
reproduced on GitHub Actions or on PostgreSQL 15.

### Counts (local, 2026-12-11)

| Suite | Result | Baseline at session start |
|-------|--------|---------------------------|
| `GarageOS.Tests.Unit` | `513` passed, 0 failed, 0 skipped | 173 |
| `GarageOS.Tests.Integration` | `738` passed, 0 failed, 0 skipped | 258 |
| Frontend Vitest + RTL (`npm test`) | `568` passed | 148 |
| Playwright e2e (`npm run test:e2e`) | `14` of `14` passed | 8 |

These are the dispatcher's runs on the final code (after the fixes that followed the Final
Company Gate). The final independent QA gate ran the suites itself one step earlier, before
those last fixes, and reported 499 unit + 733 integration + 568 Vitest, 0 failed, with the
concurrency-heavy classes (`Concurrency`, `InvoiceConcurrencyTests`,
`EstimateStateRecheckTests`, `MechanicScopingApiTests`) repeated twice more with no
flakiness. The Playwright run is the dispatcher's own; QA read every spec but did not run it.

Other checks run: backend build 0 warnings / 0 errors; `dotnet ef migrations
has-pending-model-changes` clean; frontend `npm run build` (typecheck + Vite build) passes;
both CI guard scripts (`scripts/ci/check-no-legacy-brand.sh`,
`scripts/ci/check-no-resend-outside-service.sh`) pass; final screens checked by screenshot at
1440px and 375px (no horizontal overflow) and compared with the rendered `prototype.html`
(`docs/phase2-checkpoints/`).

Environment: Windows 11, .NET SDK 10 targeting net8.0, Node 22, a throwaway local
PostgreSQL **18** instance (no Docker/Testcontainers/InMemory). The e2e run used a real
backend in `Development` (dev seed) + real PostgreSQL + the Vite dev server, in CI mode
with the CI-equivalent rate-limit settings.

### What was NOT run

- **GitHub Actions CI** has not run on this work, including the
  `.github/workflows/ci.yml` change (rate-limit variables on the e2e job). The branch is
  pushed, but the workflow runs only on a pull request against `main` (or a push to `main`).
- **PostgreSQL 15** (the CI version) was not used locally; results are from PostgreSQL 18.
- The small fixes made after the Final Company Gate (`KNOWN_ISSUES.md` KI-37, "Fixed after
  the gates") are covered by the counts above and by new tests, but were not independently
  re-reviewed; the gates themselves passed before them with no finding above LOW (Security)
  and one MAJOR usability mismatch (QA), which is the first of those fixes.
- The Owner has not personally viewed the Milestone 3 and 4 screens; the visual checkpoints
  were performed by the Dispatcher under the Owner's delegation (`DECISIONS.md` #13).
- The Security gate was a read-only review (it ran no tests, by design, while QA used the
  test database).

### Suite inventory

**Unit (`backend/GarageOS.Tests/GarageOS.Tests.Unit`)**
- `Authorization/` -- `DiscountLimitHandlerTests`, `EstimateApprovalThresholdHandlerTests`
  (15.00%/15.01% and $500.00/$500.01 boundaries).
- `Estimates/` -- `EstimateDiscountServiceTests`, `EstimateApprovalServiceTests`,
  `MoneyRoundingAndBillingTests` (one rounding rule, approved-line billing).
- `Jobs/` -- `JobManagementServiceTests`, `JobStatusServiceTests` (state machine, role gating).
- `RepairTasks/`, `JobParts/` -- `RepairTaskServiceTests`, `JobPartServiceTests`.
- `Invoices/` -- `InvoiceServiceTests`, `PaymentServiceTests`, `PaymentReconciliationTests`.
- `MoneyVisibilityTests`, `RequestValidationTests`.
- `Architecture/` -- source-scan boundary tests proving sole writers per aggregate:
  `Customer`/`Vehicle`/`Estimate`/`Job`/`RepairTask`/`JobPart`/`Invoice`/`Payment`
  `MutationBoundaryTests`, `GarageInsertBoundaryTests`,
  `TrackerStateAndBulkWriteBoundaryTests`, `AuthorizationAttributeMisuseTests`,
  `ConfigControllerDependencySurfaceTests`; plus the scanner's own tests
  `SourceScanUtilitiesTests` and `RawSqlScanRegressionTests` (proves raw-SQL patterns
  actually match after the P2-WP7 masking fix, for every boundary suite).
- Phase 1 unit suites listed in the rows above are unchanged.

**Integration (`backend/GarageOS.Tests/GarageOS.Tests.Integration`, real PostgreSQL)**
- Resource API tests: `Customers/`, `Vehicles/`, `Jobs/`, `Estimates/`, `RepairTasks/`
  (incl. `WorkItemJobCouplingApiTests`), `JobParts/`, `Invoices/`
  (`InvoicesApiTests`, `InvoiceApprovedLinesApiTests`, `InvoiceConcurrencyTests`), `Users/`.
- `TenantIsolation/` -- one file per tenant-owned resource including
  `InvoicesTenantIsolationTests`, `PaymentsTenantIsolationTests`,
  `PaymentIntentsTenantIsolationTests`, `JobHistoryTenantIsolationTests`, plus
  `ClientSuppliedGarageIdHttpTests` (HTTP-level) and the Phase 1 meta-tests.
- `Hardening/` -- `RoleGatingApiTests`, `MoneyRedactionApiTests`,
  `JobApprovalGateApiTests`, `CrossEntityIntegrityApiTests`, `RequestValidationApiTests`,
  `RequestBodyProblemDetailsTests`, `CorrectnessFixesApiTests`, `GarageProfileApiTests`,
  `ApiRouteCoverageTests`.
- `Concurrency/HttpConcurrencyConflictTests` -- HTTP-level races (409s, no lost updates).
- `Schema/SchemaCatalogTests` -- catalog-level assertions that Phase 2 invoice/payment/
  payment-intent indexes, CHECK constraints, FKs and defaults exist post-migration (KI-9
  rider), plus the `garages` index pair.
- `Auth/` -- Phase 1 suite plus `AuthHardeningGapTests` (cookie attributes, lockout expiry,
  `alg: none`).
- Parallel job-number allocation test in `Jobs/JobsApiTests`.

**Frontend Vitest + RTL (`frontend/**/__tests__`)** -- app/routing, auth (`LoginForm`,
`ProtectedRoute` return-to-page), customers (list, detail, form), vehicles form, jobs
(intake, detail), floor (`FloorPage`, `FloorShopHall`), estimates (`EstimateSection`),
repair tasks, job parts, team (`useMechanics`), garage profile, invoice detail, Money page,
app shell, plus unit tests for `lib/` (`permissions`, `format`, `conflict`, `safe-url`),
`validation/` (`estimateForm`, `workItemForms`), `types/` (work-item transitions) and
`services/apiClient`.

**Playwright e2e (`frontend/e2e`)** -- `login`, `navigation-layout`,
`milestone1-journey` (customer -> vehicle -> job -> floor), `milestone2-journey`
(estimate, discount cap, $500 routing, Owner clear, customer decision, re-quote, plus a
per-line approval journey), `milestone3-journey` (repair tasks and parts),
`milestone4-journey` (invoice, two payments, close, Paid on Money; manager not offered Void, owner voids an unpaid invoice). All run against the real
stack; no mocks.

### How to run locally

Prerequisites: .NET 8-compatible SDK, Node 22, a reachable PostgreSQL (CI uses 15) with a
**dedicated** integration-test database. No Docker.

```
# 1. Point the integration fixture at your test database (never commit the value).
#    Override order is documented in IntegrationTestFixture.cs; appsettings.Integration.json
#    only holds a credential-free default.
export ConnectionStrings__IntegrationTestDb="<your connection string>"

# 2. Apply migrations FIRST (the fixture now throws if the public schema has no tables):
cd backend   # ef needs the app connection string; point it at the same test database (see ci.yml env). Run `dotnet tool restore` first.
dotnet ef database update --context AppDbContext --project GarageOS.Infrastructure/GarageOS.Infrastructure.csproj --startup-project GarageOS.Api/GarageOS.Api.csproj
dotnet ef database update --context PlatformDbContext --project GarageOS.Infrastructure/GarageOS.Infrastructure.csproj --startup-project GarageOS.Api/GarageOS.Api.csproj

# 3. Backend tests
dotnet test GarageOS.sln   # still in backend/

# 4. Frontend
cd ../frontend && npm ci && npm run build && npm test

# 5. e2e: start the backend in Development (dev seed) and `npm run dev`, then
#    npm run test:e2e   (set RateLimiting__AuthLogin__PermitLimit and
#    RateLimiting__AuthRefresh__PermitLimit to 1000 for the backend process, as CI does,
#    or the Development default of 5 logins / 60 s throttles the suite)
```

The exact `dotnet ef` arguments (project, startup project, connection source) are in the
migration steps of `.github/workflows/ci.yml`; the commands above are a summary, not a
substitute.
