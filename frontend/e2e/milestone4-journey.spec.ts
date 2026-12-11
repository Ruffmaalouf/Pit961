import { expect, test, type Page } from '@playwright/test';
import { SEEDED_DEV_MANAGER, SEEDED_DEV_USER } from './fixtures';

/**
 * Milestone 4 (P2-WP6 frontend) real end-to-end journey.
 *
 * Runs against a real PostgreSQL-backed backend and a real served frontend —
 * no mocks, same orchestration as the Milestone 1–3 journey specs. All seeded
 * users share DevelopmentSeeder's one dev password (referenced from fixtures,
 * never written out here).
 *
 *  1. Owner (Ralph): Customer -> Vehicle -> Job -> estimate under the $500
 *     owner-approval threshold -> submit -> customer approval -> job to
 *     approved -> in_progress -> completed -> "Create invoice" (201, the job is
 *     now Invoiced and cannot be closed yet) -> partial payment (201, Partial)
 *     -> remaining balance (201, Paid) -> the job can now be closed -> the
 *     invoice is listed as Paid on the Money screen.
 *  2. Manager (Rima Haddad) invoices a job but is not offered Void; the Owner,
 *     in a separate browser context, voids the unpaid invoice with a reason
 *     and the job returns to Completed.
 *
 * Validation, the idempotent retry-after-network-failure path, 409s and the
 * role matrix are proven at the component layer (pages/invoices and
 * pages/money __tests__) and at the HTTP layer by the backend integration
 * tests; this spec proves the real click-through.
 */

const INVOICE_NUMBER_PATTERN = /^[A-Za-z0-9-]*\d{6}$/;

interface InvoiceJson {
  id: string;
  invoiceNumber: string;
  jobId: string;
  status: string;
  total: number;
  totalPaid: number;
  balanceDue: number;
  currency: string;
}

const money = (value: number, currency: string) =>
  new Intl.NumberFormat('en-US', { style: 'currency', currency, maximumFractionDigits: 2 }).format(value);

async function login(page: Page, credentials: { email: string; password: string }) {
  await page.goto('/login');
  await page.getByLabel('Email').fill(credentials.email);
  await page.getByLabel('Password').fill(credentials.password);
  await page.getByRole('button', { name: 'Log in' }).click();
  await expect(page).toHaveURL(/\/floor$/);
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

/**
 * Customer -> Vehicle -> Job -> approved estimate -> job completed -> Create
 * invoice. Ends on the new invoice's page and returns the created invoice.
 */
async function createInvoicedJob(page: Page, prefix: string): Promise<InvoiceJson> {
  const stamp = Date.now();

  await page.getByTestId('nav-item-customers').click();
  await page.getByTestId('new-customer-button').click();
  await page.getByLabel(/first name/i).fill('E2E');
  await page.getByLabel(/^last name$/i).fill(`${prefix}${stamp}`);
  await page.getByLabel(/^phone$/i).fill(`+961 3 ${String(stamp).slice(-6)}`);
  const createCustomer = page.waitForResponse(
    (r) => r.url().includes('/api/v1/customers') && r.request().method() === 'POST',
  );
  await page.getByRole('button', { name: /create customer/i }).click();
  expect((await createCustomer).status()).toBe(201);
  await expect(page).toHaveURL(/\/customers\/[0-9a-f-]{36}$/);

  await page.getByTestId('add-vehicle-button').click();
  await page.getByLabel(/plate number/i).fill(`${prefix.slice(0, 3).toUpperCase()}${stamp}`);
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
  await page.getByLabel(/customer complaint/i).fill(`E2E: ${prefix} invoice journey`);
  const createJob = page.waitForResponse(
    (r) => r.url().endsWith('/api/v1/jobs') && r.request().method() === 'POST',
  );
  await page.getByTestId('create-job-submit').click();
  const jobResponse = await createJob;
  expect(jobResponse.status()).toBe(201);
  const job = (await jobResponse.json()) as { id: string };
  await expect(page).toHaveURL(new RegExp(`/jobs/${job.id}$`));

  // Estimate under $500 so it is sent straight to the customer (no owner approval).
  await expect(page.getByTestId('estimate-empty-state')).toBeVisible();
  await page.getByTestId('start-create-estimate').click();
  await page.getByTestId('item-description-0').fill('Front control arms — parts and labor');
  await page.getByTestId('item-quantity-0').fill('1');
  // D5: only the owner (and accountant) sees the cost field; the manager is cost-blind on estimates.
  const costInput = page.getByTestId('item-unit-cost-0');
  if ((await costInput.count()) > 0) await costInput.fill('110');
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

  await moveJob(page, job.id, 'estimate_pending', 'Estimate Pending');
  await moveJob(page, job.id, 'awaiting_approval', 'Awaiting Approval');
  await moveJob(page, job.id, 'approved', 'Approved');
  await moveJob(page, job.id, 'in_progress', 'In Progress');
  // No repair tasks are created in this journey, so nothing blocks completing the job
  // (the server refuses ->completed while any task is pending, in progress or paused).
  await moveJob(page, job.id, 'completed', 'Completed');

  // The manual "Move to Invoiced" is gone; creating the invoice is the only way in.
  await expect(page.getByTestId('transition-invoiced')).toHaveCount(0);
  await expect(page.getByTestId('create-invoice-button')).toBeEnabled();
  const invoiceResult = await clickAndExpect(page, 'create-invoice-button', {
    urlPart: `/api/v1/jobs/${job.id}/invoices`,
    method: 'POST',
    status: 201,
  });
  const invoice = (await invoiceResult.json()) as InvoiceJson;
  expect(invoice.invoiceNumber).toMatch(INVOICE_NUMBER_PATTERN);
  expect(invoice.status).toBe('unpaid');
  expect(invoice.jobId).toBe(job.id);
  expect(invoice.balanceDue).toBe(invoice.total);

  await expect(page).toHaveURL(new RegExp(`/invoices/${invoice.id}$`));
  await expect(page.getByTestId('invoice-number')).toHaveText(invoice.invoiceNumber);
  await expect(page.getByTestId('invoice-status')).toHaveText('Unpaid');
  await expect(page.getByTestId('invoice-balance-due')).toHaveText(money(invoice.balanceDue, invoice.currency));
  return invoice;
}

/** Opens the payment form (waiting for the server-issued intent) and records `amount`. */
async function recordPayment(page: Page, invoiceId: string, amount: number | null, method: string) {
  const intentResponse = page.waitForResponse(
    (r) => r.url().includes(`/api/v1/invoices/${invoiceId}/payment-intents`) && r.request().method() === 'POST',
  );
  await page.getByTestId('record-payment-button').click();
  // 201 for a new intent, 200 when the server hands back the caller's unconsumed one.
  expect([200, 201]).toContain((await intentResponse).status());
  const dialog = page.getByTestId('record-payment-dialog');
  await expect(dialog).toBeVisible();
  if (amount !== null) await dialog.getByTestId('payment-amount-input').fill(amount.toFixed(2));
  await dialog.getByTestId('payment-method-select').selectOption(method);
  await expect(dialog.getByTestId('payment-submit')).toBeEnabled();
  const result = await clickAndExpect(page, 'payment-submit', {
    urlPart: `/api/v1/invoices/${invoiceId}/payments`,
    method: 'POST',
    status: 201,
  });
  await expect(dialog).toHaveCount(0);
  return (await result.json()) as InvoiceJson;
}

test.describe('Milestone 4 — real Invoice & Payment journey', () => {
  test('a completed job is invoiced, paid in two payments, closed, and shows as Paid on Money', async ({ page }) => {
    test.setTimeout(240_000);
    await login(page, SEEDED_DEV_USER);
    const invoice = await createInvoicedJob(page, 'Invoice');

    // --- The job is Invoiced and cannot be closed until the invoice is paid ---
    await page.getByTestId('invoice-job-link').click();
    await expect(page).toHaveURL(new RegExp(`/jobs/${invoice.jobId}$`));
    await expect(page.getByTestId('job-current-status')).toHaveText('Invoiced');
    await expect(page.getByTestId('transition-closed')).toBeDisabled();
    await expect(page.getByTestId('transition-close-hint')).toBeVisible();
    await expect(page.getByTestId(`job-invoice-${invoice.id}`)).toContainText(invoice.invoiceNumber);
    await page.getByTestId(`job-invoice-link-${invoice.id}`).click();
    await expect(page).toHaveURL(new RegExp(`/invoices/${invoice.id}$`));

    // --- Partial payment ---------------------------------------------------
    const partialAmount = 100;
    expect(invoice.total).toBeGreaterThan(partialAmount);
    const afterPartial = await recordPayment(page, invoice.id, partialAmount, 'card');
    expect(afterPartial.status).toBe('partial');
    expect(afterPartial.totalPaid).toBe(partialAmount);
    expect(afterPartial.balanceDue).toBeCloseTo(invoice.total - partialAmount, 2);
    await expect(page.getByTestId('invoice-status')).toHaveText('Partial');
    await expect(page.getByTestId('invoice-balance-due')).toHaveText(money(afterPartial.balanceDue, invoice.currency));
    await expect(page.getByTestId('payment-result')).toContainText('recorded');

    // --- Remaining balance (the amount defaults to the balance due) --------
    const afterFull = await recordPayment(page, invoice.id, null, 'cash');
    expect(afterFull.status).toBe('paid');
    expect(afterFull.balanceDue).toBe(0);
    await expect(page.getByTestId('invoice-status')).toHaveText('Paid');
    await expect(page.getByTestId('invoice-settled')).toBeVisible();
    await expect(page.getByTestId('record-payment-button')).toHaveCount(0);
    await expect(page.getByTestId('invoice-payments').locator('li')).toHaveCount(2);

    // --- Now the job can be closed -------------------------------------------
    await page.getByTestId('invoice-job-link').click();
    await expect(page).toHaveURL(new RegExp(`/jobs/${invoice.jobId}$`));
    await expect(page.getByTestId('transition-close-hint')).toHaveCount(0);
    await moveJob(page, invoice.jobId, 'closed', 'Closed');

    // --- Money lists it as Paid ---------------------------------------------
    await page.getByTestId('nav-item-money').click();
    await expect(page).toHaveURL(/\/money$/);
    const paidList = page.waitForResponse(
      (r) => r.url().includes('/api/v1/invoices?') && r.url().includes('status=paid') && r.request().method() === 'GET',
    );
    await page.getByTestId('money-filter-paid').click();
    expect((await paidList).status()).toBe(200);
    const row = page.getByTestId(`invoice-row-${invoice.id}`);
    await expect(row).toBeVisible();
    await expect(row).toContainText(invoice.invoiceNumber);
    await expect(page.getByTestId(`invoice-row-status-${invoice.id}`)).toHaveText('Paid');
  });

  test('a manager is not offered Void; the owner voids an unpaid invoice and the job returns to Completed', async ({
    page,
    browser,
  }, testInfo) => {
    test.setTimeout(240_000);
    await login(page, SEEDED_DEV_MANAGER);
    const invoice = await createInvoicedJob(page, 'Void');
    await expect(page.getByTestId('record-payment-button')).toBeVisible();
    await expect(page.getByTestId('void-invoice-button')).toHaveCount(0);

    // --- Owner, in a separate browser session --------------------------------
    const ownerContext = await browser.newContext({ baseURL: testInfo.project.use.baseURL });
    const ownerPage = await ownerContext.newPage();
    try {
      await login(ownerPage, SEEDED_DEV_USER);
      await ownerPage.goto(`/invoices/${invoice.id}`);
      await expect(ownerPage.getByTestId('invoice-number')).toHaveText(invoice.invoiceNumber);
      await ownerPage.getByTestId('void-invoice-button').click();
      const dialog = ownerPage.getByTestId('void-invoice-dialog');
      await expect(dialog.getByTestId('void-invoice-statement')).toContainText('returns to Completed');
      await dialog.getByTestId('void-reason-input').fill('E2E: wrong labor rate on the invoice');
      const voidResult = await clickAndExpect(ownerPage, 'void-invoice-submit', {
        urlPart: `/api/v1/invoices/${invoice.id}/void`,
        method: 'POST',
        status: 200,
      });
      expect(((await voidResult.json()) as InvoiceJson).status).toBe('voided');
      await expect(ownerPage.getByTestId('invoice-status')).toHaveText('Voided');
      await expect(ownerPage.getByTestId('invoice-voided-banner')).toContainText('wrong labor rate');
      await expect(ownerPage.getByTestId('void-invoice-button')).toHaveCount(0);

      await ownerPage.getByTestId('invoice-job-link').click();
      await expect(ownerPage).toHaveURL(new RegExp(`/jobs/${invoice.jobId}$`));
      await expect(ownerPage.getByTestId('job-current-status')).toHaveText('Completed');
      await expect(ownerPage.getByTestId('create-invoice-button')).toBeEnabled();
      await expect(ownerPage.getByTestId(`job-invoice-${invoice.id}`)).toHaveClass(/is-voided/);
    } finally {
      await ownerContext.close();
    }
  });
});
