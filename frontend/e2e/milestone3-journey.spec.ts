import { expect, test, type Page } from '@playwright/test';
import { SEEDED_DEV_MECHANIC, SEEDED_DEV_USER } from './fixtures';

/**
 * Milestone 3 (P2-WP5 frontend) real end-to-end journey.
 *
 * Runs against a real PostgreSQL-backed backend and a real served frontend —
 * no mocks, same orchestration as the Milestone 1/2 journey specs. Two real
 * logins (all seeded users share DevelopmentSeeder's one dev password):
 *
 *  - Owner (Ralph): Customer -> Vehicle -> Job (primary technician picked at
 *    intake) -> estimate under the $500 owner-approval threshold -> submit
 *    (lands on "sent") -> record the customer's approval -> move the job
 *    checked_in -> estimate_pending -> awaiting_approval -> approved -> the
 *    locked Tasks/Parts sections unlock -> add a repair task assigned to the
 *    seeded mechanic and a part.
 *  - Owner then does the office sourcing moves: needed -> searching -> ordered
 *    -> arrived (D10: the mechanic cannot do these).
 *  - Mechanic (Ahmed Hassan), in a separate browser context: the job is
 *    assigned to him (primary technician + the task), so he can open it; he
 *    sees no part prices and no sourcing buttons, starts and completes the task
 *    assigned to him and marks the arrived part installed (D10: installed is
 *    owner/manager/mechanic).
 *  - Owner again: reloads and sees the part installed.
 *
 * Starting a task on an Approved job moves the job to In Progress server-side:
 * the spec never clicks "Move to In Progress" — it asserts the job page shows it.
 *
 * Role/transition edge cases (other mechanic's task, return-requires-reason,
 * 409s) are proven at the component layer (features/repairTasks and
 * features/jobParts __tests__) and at the HTTP layer by the backend
 * integration tests; this spec proves the real click-through.
 */

const money = (value: number, currency: string) =>
  new Intl.NumberFormat('en-US', { style: 'currency', currency, maximumFractionDigits: 2 }).format(value);

/** Logs in and returns the garage currency the app loaded from GET /api/v1/garage/profile. */
async function login(page: Page, credentials: { email: string; password: string }): Promise<string> {
  await page.goto('/login');
  await page.getByLabel('Email').fill(credentials.email);
  await page.getByLabel('Password').fill(credentials.password);
  const profile = page.waitForResponse(
    (r) => r.url().endsWith('/api/v1/garage/profile') && r.request().method() === 'GET',
  );
  await page.getByRole('button', { name: 'Log in' }).click();
  await expect(page).toHaveURL(/\/floor$/);
  const response = await profile;
  expect(response.status(), 'GET /api/v1/garage/profile').toBe(200);
  return ((await response.json()) as { currency: string }).currency;
}

/** Clicks a control and waits for the matching API response, asserting its status. */
async function clickAndExpect(
  page: Page,
  testId: string,
  match: { urlPart: string; method: string; status: number },
) {
  const response = page.waitForResponse(
    (r) => r.url().includes(match.urlPart) && r.request().method() === match.method,
  );
  await page.getByTestId(testId).click();
  const result = await response;
  expect(result.status(), `${match.method} ${match.urlPart}`).toBe(match.status);
  return result;
}

async function moveJob(page: Page, jobId: string, target: string, expectedLabel: string) {
  await expect(page.getByTestId(`transition-${target}`)).toBeEnabled();
  await clickAndExpect(page, `transition-${target}`, {
    urlPart: `/api/v1/jobs/${jobId}/status-transitions`,
    method: 'POST',
    status: 200,
  });
  await expect(page.getByTestId('job-current-status')).toHaveText(expectedLabel);
}

test.describe('Milestone 3 — real Repair Task & Parts journey', () => {
  test('an approved job turns into tasks and parts; the assigned mechanic completes his task; the part is installed', async ({
    page,
    browser,
  }, testInfo) => {
    test.setTimeout(180_000);
    const stamp = Date.now();

    // --- Owner: Customer -> Vehicle -> Job ------------------------------------
    const currency = await login(page, SEEDED_DEV_USER);

    await page.getByTestId('nav-item-customers').click();
    await page.getByTestId('new-customer-button').click();
    await page.getByLabel(/first name/i).fill('E2E');
    await page.getByLabel(/^last name$/i).fill(`Workshop${stamp}`);
    await page.getByLabel(/^phone$/i).fill(`+961 3 ${String(stamp).slice(-6)}`);
    const createCustomer = page.waitForResponse(
      (r) => r.url().includes('/api/v1/customers') && r.request().method() === 'POST',
    );
    await page.getByRole('button', { name: /create customer/i }).click();
    expect((await createCustomer).status()).toBe(201);
    await expect(page).toHaveURL(/\/customers\/[0-9a-f-]{36}$/);

    await page.getByTestId('add-vehicle-button').click();
    await page.getByLabel(/plate number/i).fill(`WRK${stamp}`);
    await page.getByLabel(/plate country/i).fill('LB');
    await page.getByLabel(/^make$/i).fill('BMW');
    await page.getByLabel(/^model$/i).fill('328i');
    const createVehicle = page.waitForResponse(
      (r) => r.url().includes('/api/v1/vehicles') && r.request().method() === 'POST',
    );
    await page.getByRole('button', { name: /add vehicle/i }).click();
    expect((await createVehicle).status()).toBe(201);

    await page.getByTestId(/^new-job-for-vehicle-/).click();
    await expect(page).toHaveURL(/\/jobs\/new/);
    await page.getByLabel(/customer complaint/i).fill('E2E: clunk from the front suspension');
    // Technician assignment at intake, fed by GET /api/v1/users/mechanics.
    const primarySelect = page.getByTestId('job-intake-primary-mechanic-select');
    await expect(primarySelect.locator('option', { hasText: SEEDED_DEV_MECHANIC.name })).toHaveCount(1);
    await primarySelect.selectOption({ label: SEEDED_DEV_MECHANIC.name });
    const createJob = page.waitForResponse(
      (r) => r.url().endsWith('/api/v1/jobs') && r.request().method() === 'POST',
    );
    await page.getByTestId('create-job-submit').click();
    const jobResponse = await createJob;
    expect(jobResponse.status()).toBe(201);
    const job = (await jobResponse.json()) as { id: string; primaryMechanicId: string | null };
    expect(job.primaryMechanicId).not.toBeNull();
    await expect(page).toHaveURL(new RegExp(`/jobs/${job.id}$`));
    await expect(page.getByTestId('job-technicians')).toContainText(SEEDED_DEV_MECHANIC.name);

    // Before approval, tasks and parts are visibly locked.
    await expect(page.getByTestId('repair-tasks-locked')).toBeVisible();
    await expect(page.getByTestId('job-parts-locked')).toBeVisible();
    await expect(page.getByTestId('add-task-button')).toHaveCount(0);

    // --- Estimate under $500 -> submit -> customer approval ------------------
    await expect(page.getByTestId('estimate-empty-state')).toBeVisible();
    await page.getByTestId('start-create-estimate').click();
    await page.getByTestId('item-description-0').fill('Front control arms — parts and labor');
    await page.getByTestId('item-quantity-0').fill('1');
    await page.getByTestId('item-unit-cost-0').fill('110');
    await page.getByTestId('item-unit-price-0').fill('235');
    const estimateResult = await clickAndExpect(page, 'submit-create-estimate', {
      urlPart: '/api/v1/estimates',
      method: 'POST',
      status: 201,
    });
    const estimate = (await estimateResult.json()) as { id: string };

    const submitResult = await clickAndExpect(page, 'submit-for-approval', {
      urlPart: `/api/v1/estimates/${estimate.id}/submit`,
      method: 'POST',
      status: 200,
    });
    expect(((await submitResult.json()) as { status: string }).status).toBe('sent');

    await page.getByTestId('customer-decision-select').selectOption('approved');
    await page.getByTestId('customer-method-select').selectOption('in_person');
    await clickAndExpect(page, 'record-customer-approval', {
      urlPart: `/api/v1/estimates/${estimate.id}/customer-approval`,
      method: 'POST',
      status: 200,
    });
    await expect(page.getByTestId('customer-approval-status')).toBeVisible();

    // --- Job: checked_in -> estimate_pending -> awaiting_approval -> approved --
    await moveJob(page, job.id, 'estimate_pending', 'Estimate Pending');
    await moveJob(page, job.id, 'awaiting_approval', 'Awaiting Approval');
    await moveJob(page, job.id, 'approved', 'Approved');

    // --- Tasks and parts unlock ----------------------------------------------
    await expect(page.getByTestId('repair-tasks-locked')).toHaveCount(0);
    await expect(page.getByTestId('job-parts-locked')).toHaveCount(0);

    await page.getByTestId('add-task-button').click();
    await page.getByTestId('task-name-input').fill('Replace both front control arms');
    const taskMechanic = page.getByTestId('task-mechanic-select');
    await expect(taskMechanic.locator('option', { hasText: SEEDED_DEV_MECHANIC.name })).toHaveCount(1);
    await taskMechanic.selectOption({ label: SEEDED_DEV_MECHANIC.name });
    const taskResult = await clickAndExpect(page, 'task-form-submit', {
      urlPart: '/api/v1/repair-tasks',
      method: 'POST',
      status: 201,
    });
    const task = (await taskResult.json()) as { id: string; status: string; assignedMechanicId: string };
    expect(task.status).toBe('pending');
    await expect(page.getByTestId(`task-${task.id}`)).toBeVisible();
    await expect(page.getByTestId(`task-technician-${task.id}`)).toContainText(SEEDED_DEV_MECHANIC.name);

    await page.getByTestId('add-part-button').click();
    await page.getByTestId('part-name-input').fill('Front control arm');
    await page.getByTestId('part-number-input').fill(`OEM-${stamp}`);
    await page.getByTestId('part-quantity-input').fill('2');
    await page.getByTestId('part-unit-cost-input').fill('55');
    await page.getByTestId('part-unit-price-input').fill('80');
    await page.getByTestId('part-supplier-input').fill('Midway Auto Parts');
    const partResult = await clickAndExpect(page, 'part-form-submit', {
      urlPart: '/api/v1/parts',
      method: 'POST',
      status: 201,
    });
    const part = (await partResult.json()) as { id: string; status: string };
    expect(part.status).toBe('needed');
    await expect(page.getByTestId(`part-status-${part.id}`)).toHaveText('Needed');
    await expect(page.getByTestId(`part-price-${part.id}`)).toHaveText(money(160, currency));

    // --- Owner: office sourcing moves needed -> searching -> ordered -> arrived --
    for (const [target, label] of [
      ['searching', 'Searching'],
      ['ordered', 'Ordered'],
      ['arrived', 'Arrived'],
    ] as const) {
      await clickAndExpect(page, `part-action-${part.id}-${target}`, {
        urlPart: `/api/v1/parts/${part.id}/status-transitions`,
        method: 'POST',
        status: 200,
      });
      await expect(page.getByTestId(`part-status-${part.id}`)).toHaveText(label);
    }

    // --- Mechanic (separate session): starts and completes his own task -----
    const mechanicContext = await browser.newContext({ baseURL: testInfo.project.use.baseURL });
    try {
      const mechanicPage = await mechanicContext.newPage();
      await login(mechanicPage, SEEDED_DEV_MECHANIC);
      await mechanicPage.goto(`/jobs/${job.id}`);
      await expect(mechanicPage.getByTestId(`task-${task.id}`)).toBeVisible();
      await expect(mechanicPage.getByTestId(`task-technician-${task.id}`)).toContainText('(you)');
      // Mechanics never see money and never get the cancel/edit controls.
      await expect(mechanicPage.getByTestId(`part-${part.id}`)).toBeVisible();
      await expect(mechanicPage.getByTestId(`part-price-${part.id}`)).toHaveCount(0);
      await expect(mechanicPage.getByTestId(`part-cost-${part.id}`)).toHaveCount(0);
      await expect(mechanicPage.getByTestId(`task-action-${task.id}-cancelled`)).toHaveCount(0);
      await expect(mechanicPage.getByTestId(`edit-task-${task.id}`)).toHaveCount(0);
      // D3/D4: a technician sees the vehicle and the customer's first name only, never estimates.
      await expect(mechanicPage.getByTestId('job-customer-name')).toHaveText('E2E');
      await expect(mechanicPage.getByTestId('estimate-section')).toHaveCount(0);
      // D10: the part has arrived; he may mark it installed but not do sourcing moves.
      await expect(mechanicPage.getByTestId(`part-status-${part.id}`)).toHaveText('Arrived');
      await expect(mechanicPage.getByTestId(`part-action-${part.id}-searching`)).toHaveCount(0);
      await expect(mechanicPage.getByTestId(`part-action-${part.id}-returned`)).toHaveCount(0);

      const started = await clickAndExpect(mechanicPage, `task-action-${task.id}-in_progress`, {
        urlPart: `/api/v1/repair-tasks/${task.id}/status-transitions`,
        method: 'POST',
        status: 200,
      });
      expect(((await started.json()) as { status: string; startedAt: string | null }).startedAt).not.toBeNull();
      await expect(mechanicPage.getByTestId(`task-status-${task.id}`)).toHaveText('In progress');
      // Starting the task moved the Approved job to In Progress on the server; the page reloaded it.
      await expect(mechanicPage.getByTestId('job-current-status')).toHaveText('In Progress');

      const completed = await clickAndExpect(mechanicPage, `task-action-${task.id}-completed`, {
        urlPart: `/api/v1/repair-tasks/${task.id}/status-transitions`,
        method: 'POST',
        status: 200,
      });
      expect(((await completed.json()) as { status: string }).status).toBe('completed');
      await expect(mechanicPage.getByTestId(`task-status-${task.id}`)).toHaveText('Done');
      await expect(mechanicPage.getByTestId(`task-action-${task.id}-completed`)).toHaveCount(0);

      await clickAndExpect(mechanicPage, `part-action-${part.id}-installed`, {
        urlPart: `/api/v1/parts/${part.id}/status-transitions`,
        method: 'POST',
        status: 200,
      });
      await expect(mechanicPage.getByTestId(`part-status-${part.id}`)).toHaveText('Installed');
    } finally {
      await mechanicContext.close();
    }

    // --- Owner: reload and see the part installed by the mechanic ---------------
    await page.reload();
    await expect(page.getByTestId(`task-status-${task.id}`)).toHaveText('Done');
    await expect(page.getByTestId('job-current-status')).toHaveText('In Progress');
    await expect(page.getByTestId(`part-status-${part.id}`)).toHaveText('Installed');
    await expect(page.getByTestId(`part-lifecycle-${part.id}`).locator('[aria-current="step"]')).toContainText('Installed');
  });
});
