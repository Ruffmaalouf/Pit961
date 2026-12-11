import { expect, request, test, type APIRequestContext, type Page } from '@playwright/test';
import { API_BASE_URL, SEEDED_DEV_MANAGER, SEEDED_DEV_MECHANIC, SEEDED_DEV_USER } from './fixtures';

/**
 * Role privacy (final decisions D1, D3, D4) against the REAL stack: no mocks.
 *
 * The owner sets the data up through the API (a customer with a vehicle, one job
 * assigned to the seeded mechanic and one not), then:
 *  (a) the mechanic's floor board shows the job assigned to him and not the other,
 *      the job page shows only the customer's first name and no phone, the other
 *      job is "not found", and a direct visit to /customers shows the permission
 *      state (no Customers nav item either);
 *  (b) the manager is not offered "Delete customer" and a direct API delete by the
 *      manager is refused with 403 (customer delete is owner-only).
 *
 * All seeded users share the one dev password, referenced from fixtures only.
 */

interface Session {
  api: APIRequestContext;
  token: string;
}

async function apiSession(credentials: { email: string; password: string }): Promise<Session> {
  const api = await request.newContext({ baseURL: API_BASE_URL });
  const response = await api.post('/api/v1/auth/login', { data: credentials });
  expect(response.status(), 'API login').toBe(200);
  const body = (await response.json()) as { accessToken: string };
  return { api, token: body.accessToken };
}

const auth = (session: Session) => ({ Authorization: `Bearer ${session.token}` });

async function uiLogin(page: Page, credentials: { email: string; password: string }) {
  await page.goto('/login');
  await page.getByLabel('Email').fill(credentials.email);
  await page.getByLabel('Password').fill(credentials.password);
  await page.getByRole('button', { name: 'Log in' }).click();
  await expect(page).toHaveURL(/\/floor$/);
}

interface Fixture {
  customerId: string;
  lastName: string;
  phone: string;
  assignedJobId: string;
  unassignedJobId: string;
}

/** Owner creates: customer + vehicle + two jobs, only the first assigned to the seeded mechanic. */
async function createFixture(owner: Session): Promise<Fixture> {
  const stamp = Date.now();
  const lastName = `Privacy${stamp}`;
  const phone = `+961 3 ${String(stamp).slice(-6)}`;

  const mechanics = await owner.api.get('/api/v1/users/mechanics', { headers: auth(owner) });
  expect(mechanics.status()).toBe(200);
  const mechanic = ((await mechanics.json()) as { id: string; name: string }[]).find(
    (m) => m.name === SEEDED_DEV_MECHANIC.name,
  );
  expect(mechanic, 'seeded mechanic in /users/mechanics').toBeTruthy();

  const customerResponse = await owner.api.post('/api/v1/customers', {
    headers: auth(owner),
    data: { firstName: 'E2E', lastName, phone, isFleet: false },
  });
  expect(customerResponse.status()).toBe(201);
  const customer = (await customerResponse.json()) as { id: string };

  const vehicleResponse = await owner.api.post('/api/v1/vehicles', {
    headers: auth(owner),
    data: { customerId: customer.id, plateNumber: `PRV${stamp}`, plateCountry: 'LB', make: 'BMW', model: '328i' },
  });
  expect(vehicleResponse.status()).toBe(201);
  const vehicleId = ((await vehicleResponse.json()) as { vehicle: { id: string } }).vehicle.id;

  const newJob = async (primaryMechanicId: string | null) => {
    const response = await owner.api.post('/api/v1/jobs', {
      headers: auth(owner),
      data: {
        customerId: customer.id,
        vehicleId,
        primaryMechanicId,
        customerWaiting: false,
        source: 'walk_in',
        overnight: false,
        isWarrantyReturn: false,
        customerComplaint: 'E2E: role privacy',
      },
    });
    expect(response.status()).toBe(201);
    return ((await response.json()) as { id: string }).id;
  };

  return {
    customerId: customer.id,
    lastName,
    phone,
    assignedJobId: await newJob(mechanic!.id),
    unassignedJobId: await newJob(null),
  };
}

test.describe('Role privacy — real stack', () => {
  test('a mechanic sees only his own job, only the customer first name, and no customer records', async ({ page }) => {
    test.setTimeout(120_000);
    const owner = await apiSession(SEEDED_DEV_USER);
    const fixture = await createFixture(owner);

    await uiLogin(page, SEEDED_DEV_MECHANIC);

    // Floor: the assigned job is on the board, the unassigned one is not.
    await expect(page.getByTestId('floor-board')).toBeVisible();
    await expect(page.getByTestId(`floor-card-${fixture.assignedJobId}`)).toBeVisible();
    await expect(page.getByTestId(`floor-card-${fixture.unassignedJobId}`)).toHaveCount(0);
    // The card carries the first name only.
    await expect(page.getByTestId(`floor-card-${fixture.assignedJobId}`)).toContainText('E2E');
    await expect(page.getByTestId(`floor-card-${fixture.assignedJobId}`)).not.toContainText(fixture.lastName);

    // Job page: first name only, no phone, no customer link, no estimate/money.
    await page.goto(`/jobs/${fixture.assignedJobId}`);
    await expect(page.getByTestId('job-detail')).toBeVisible();
    await expect(page.getByTestId('job-customer-name')).toHaveText('E2E');
    const body = page.locator('body');
    await expect(body).not.toContainText(fixture.lastName);
    await expect(body).not.toContainText(fixture.phone);
    await expect(page.locator(`a[href="/customers/${fixture.customerId}"]`)).toHaveCount(0);
    await expect(page.getByTestId('estimate-section')).toHaveCount(0);

    // A job that is not assigned to him is "not found" (the server answers 404).
    await page.goto(`/jobs/${fixture.unassignedJobId}`);
    await expect(page.getByTestId('job-not-found')).toBeVisible();

    // Customers: no nav item, and a direct visit shows the permission state.
    await expect(page.getByTestId('nav-item-customers')).toHaveCount(0);
    await page.goto('/customers');
    await expect(page.getByTestId('customers-no-access')).toBeVisible();
    await expect(body).not.toContainText(fixture.lastName);
    await page.goto(`/customers/${fixture.customerId}`);
    await expect(page.getByTestId('customer-no-access')).toBeVisible();

    await owner.api.dispose();
  });

  test('a manager is not offered Delete customer, and a direct API delete is refused with 403', async ({ page }) => {
    test.setTimeout(120_000);
    const owner = await apiSession(SEEDED_DEV_USER);
    const fixture = await createFixture(owner);

    await uiLogin(page, SEEDED_DEV_MANAGER);
    await page.goto(`/customers/${fixture.customerId}`);
    await expect(page.getByTestId('edit-customer-button')).toBeVisible();
    await expect(page.getByTestId('delete-customer-button')).toHaveCount(0);

    const manager = await apiSession(SEEDED_DEV_MANAGER);
    const refused = await manager.api.delete(`/api/v1/customers/${fixture.customerId}`, { headers: auth(manager) });
    expect(refused.status(), 'manager DELETE /customers/{id}').toBe(403);
    // The customer is still there.
    const stillThere = await manager.api.get(`/api/v1/customers/${fixture.customerId}`, { headers: auth(manager) });
    expect(stillThere.status()).toBe(200);

    await owner.api.dispose();
    await manager.api.dispose();
  });
});
