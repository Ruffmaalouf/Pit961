import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { signInAs } from '@/lib/test-utils';
import { JobIntakePage } from '@/pages/jobs/JobIntakePage';
import { ApiError } from '@/services/apiClient';
import { resetAuthStore } from '@/stores/authStore';
import type { CustomerDetailResponse, CustomerListResponse, JobDto } from '@/types/api';

vi.mock('@/features/customers/api', () => ({
  searchCustomers: vi.fn(),
  getCustomerDetail: vi.fn(),
  listVehiclesForCustomer: vi.fn(),
}));
vi.mock('@/features/team/api', () => ({
  listMechanics: vi.fn(),
}));
vi.mock('@/features/jobs/api', () => ({
  createJob: vi.fn(),
}));

import * as customersApi from '@/features/customers/api';
import * as jobsApi from '@/features/jobs/api';
import * as teamApi from '@/features/team/api';

const mockedSearch = vi.mocked(customersApi.searchCustomers);
const mockedGetDetail = vi.mocked(customersApi.getCustomerDetail);
const mockedListVehicles = vi.mocked(customersApi.listVehiclesForCustomer);
const mockedCreateJob = vi.mocked(jobsApi.createJob);
const mockedListMechanics = vi.mocked(teamApi.listMechanics);

const CUSTOMER = {
  id: 'c-1',
  firstName: 'Amir',
  lastName: 'Haddad',
  phone: '+961 3 111 222',
  email: null,
  isFleet: false,
  vehicleCount: 1,
  createdAt: '2026-01-01T00:00:00.000Z',
};

const VEHICLE = {
  id: 'v-1',
  plateNumber: '123456',
  plateCountry: 'LB',
  make: 'Toyota',
  model: 'Corolla',
  year: 2018,
  currentMileage: 42000,
};

const DETAIL: CustomerDetailResponse = {
  customer: {
    id: 'c-1',
    firstName: 'Amir',
    lastName: 'Haddad',
    phone: '+961 3 111 222',
    whatsapp: null,
    email: null,
    notes: null,
    isFleet: false,
    createdAt: '2026-01-01T00:00:00.000Z',
    updatedAt: '2026-01-01T00:00:00.000Z',
  },
  vehicles: [VEHICLE],
  jobsHistory: { recentJobs: [], totalJobCount: 0, moreAvailable: false },
  balanceSummary: { totalInvoiced: 0, totalPaid: 0, outstandingBalance: 0, currency: 'USD' },
};

function renderAt(route: string) {
  return render(
    <MemoryRouter initialEntries={[route]}>
      <Routes>
        <Route path="/jobs/new" element={<JobIntakePage />} />
        <Route path="/jobs/:id" element={<div data-testid="job-detail-stub" />} />
      </Routes>
    </MemoryRouter>,
  );
}

beforeEach(() => {
  signInAs('advisor');
  mockedListMechanics.mockResolvedValue([
    { id: 'm-1', name: 'Ahmed Hassan' },
    { id: 'm-2', name: 'Hassan Ali' },
  ]);
});

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
  resetAuthStore('unauthenticated');
});

describe('JobIntakePage', () => {
  it('creates a job from a searched customer/vehicle without ever sending status, garageId or jobNumber', async () => {
    mockedSearch.mockResolvedValue({
      items: [CUSTOMER],
      totalCount: 1,
      page: 1,
      pageSize: 8,
    } as CustomerListResponse);
    mockedListVehicles.mockResolvedValue([VEHICLE]);
    const createdJob: JobDto = {
      id: 'j-1',
      jobNumber: 'J-000001',
      customerId: 'c-1',
      vehicleId: 'v-1',
      primaryMechanicId: null,
      secondaryMechanicId: null,
      customerDisplayName: 'Amir Haddad',
      vehicleDisplay: 'Toyota Corolla',
      primaryMechanicName: null,
      secondaryMechanicName: null,
      status: 'checked_in',
      mileageAtIntake: 42500,
      customerComplaint: 'Squeaky brakes',
      advisorNotes: null,
      promisedAt: null,
      customerWaiting: false,
      source: 'walk_in',
      overnight: false,
      overnightNote: null,
      isWarrantyReturn: false,
      parentJobId: null,
      cancellationReason: null,
      deletionReason: null,
      createdAt: '2026-01-01T00:00:00.000Z',
      updatedAt: '2026-01-01T00:00:00.000Z',
    };
    mockedCreateJob.mockResolvedValue(createdJob);

    renderAt('/jobs/new');

    await userEvent.type(screen.getByTestId('job-intake-customer-search'), 'Amir');
    await userEvent.click(await screen.findByTestId('job-intake-customer-option-c-1'));

    const vehicleSelect = await screen.findByTestId('job-intake-vehicle-select');
    await userEvent.selectOptions(vehicleSelect, 'v-1');

    await userEvent.type(screen.getByLabelText(/mileage at intake/i), '42500');
    await userEvent.type(screen.getByLabelText(/customer complaint/i), 'Squeaky brakes');

    await userEvent.click(screen.getByTestId('create-job-submit'));

    await waitFor(() => expect(mockedCreateJob).toHaveBeenCalled());
    const payload = mockedCreateJob.mock.calls[0][0] as unknown as Record<string, unknown>;
    expect(payload).toEqual(
      expect.objectContaining({ customerId: 'c-1', vehicleId: 'v-1', mileageAtIntake: 42500, customerComplaint: 'Squeaky brakes' }),
    );
    // The server, not this form, is the sole source of status/garageId/jobNumber.
    expect(payload).not.toHaveProperty('status');
    expect(payload).not.toHaveProperty('garageId');
    expect(payload).not.toHaveProperty('jobNumber');

    // The server-generated JobNumber is what Job Detail shows next — this page
    // never invents or displays one itself before the response arrives.
    expect(await screen.findByTestId('job-detail-stub')).toBeInTheDocument();
  });

  it('blocks submission with a field error when no customer or vehicle is selected', async () => {
    mockedSearch.mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 8 } as CustomerListResponse);

    renderAt('/jobs/new');

    await userEvent.click(screen.getByTestId('create-job-submit'));

    expect(await screen.findByText(/select a customer first/i)).toBeInTheDocument();
    expect(mockedCreateJob).not.toHaveBeenCalled();
  });

  it('pre-selects the customer and vehicle from a Customer Detail deep link', async () => {
    mockedGetDetail.mockResolvedValue(DETAIL);

    renderAt('/jobs/new?customerId=c-1&vehicleId=v-1');

    expect(await screen.findByTestId('selected-customer')).toHaveTextContent('Amir Haddad');
    expect(await screen.findByTestId('job-intake-vehicle-select')).toHaveValue('v-1');
  });
  it('shows a read-only permission message instead of the form to roles that cannot create jobs', () => {
    signInAs('mechanic');

    renderAt('/jobs/new');

    expect(screen.getByTestId('job-intake-forbidden')).toHaveTextContent(/don't have permission to check in vehicles/i);
    expect(screen.queryByTestId('job-intake-form')).toBeNull();
    expect(mockedGetDetail).not.toHaveBeenCalled();
  });

  it('shows "No customers match" for an empty search result, distinct from a failed search', async () => {
    mockedSearch.mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 8 } as CustomerListResponse);

    renderAt('/jobs/new');
    await userEvent.type(screen.getByTestId('job-intake-customer-search'), 'Zed');

    expect(await screen.findByTestId('job-intake-no-customers')).toHaveTextContent(/no customers match/i);
    expect(screen.queryByTestId('job-intake-search-error')).toBeNull();
  });

  it('shows a retryable error when the customer search fails rather than claiming there are no matches', async () => {
    mockedSearch.mockRejectedValueOnce(new ApiError({ status: 500, title: 'boom' }));

    renderAt('/jobs/new');
    await userEvent.type(screen.getByTestId('job-intake-customer-search'), 'Amir');

    expect(await screen.findByTestId('job-intake-search-error')).toBeInTheDocument();
    expect(screen.queryByTestId('job-intake-no-customers')).toBeNull();

    mockedSearch.mockResolvedValue({ items: [CUSTOMER], totalCount: 1, page: 1, pageSize: 8 } as CustomerListResponse);
    await userEvent.click(screen.getByRole('button', { name: /try again/i }));

    expect(await screen.findByTestId('job-intake-customer-option-c-1')).toBeInTheDocument();
    expect(screen.queryByTestId('job-intake-search-error')).toBeNull();
  });

  it('shows an error with retry when the vehicle list fails to load instead of loading forever', async () => {
    mockedSearch.mockResolvedValue({ items: [CUSTOMER], totalCount: 1, page: 1, pageSize: 8 } as CustomerListResponse);
    mockedListVehicles.mockRejectedValueOnce(new ApiError({ status: 500, title: 'Vehicles are down.' }));

    renderAt('/jobs/new');
    await userEvent.type(screen.getByTestId('job-intake-customer-search'), 'Amir');
    await userEvent.click(await screen.findByTestId('job-intake-customer-option-c-1'));

    expect(await screen.findByTestId('job-intake-vehicles-error')).toHaveTextContent('Vehicles are down.');
    expect(screen.queryByText(/loading vehicles/i)).toBeNull();

    mockedListVehicles.mockResolvedValueOnce([VEHICLE]);
    await userEvent.click(within(screen.getByTestId('job-intake-vehicles-error')).getByRole('button', { name: /try again/i }));

    expect(await screen.findByTestId('job-intake-vehicle-select')).toBeInTheDocument();
    expect(screen.queryByTestId('job-intake-vehicles-error')).toBeNull();
  });

  it('ignores a slow vehicle response for a customer the user has already switched away from', async () => {
    const other = { ...CUSTOMER, id: 'c-2', firstName: 'Nadia', lastName: 'Fares' };
    mockedSearch.mockResolvedValue({ items: [CUSTOMER, other], totalCount: 2, page: 1, pageSize: 8 } as CustomerListResponse);
    let resolveSlow: (v: typeof VEHICLE[]) => void = () => {};
    mockedListVehicles.mockImplementation((customerId: string) =>
      customerId === 'c-1'
        ? new Promise((resolve) => {
            resolveSlow = resolve;
          })
        : Promise.resolve([{ ...VEHICLE, id: 'v-2', make: 'Kia', model: 'Sportage', plateNumber: '999888' }]),
    );

    renderAt('/jobs/new');
    await userEvent.type(screen.getByTestId('job-intake-customer-search'), 'a');
    await userEvent.click(await screen.findByTestId('job-intake-customer-option-c-1'));
    await userEvent.click(screen.getByRole('button', { name: /change/i }));
    await userEvent.click(await screen.findByTestId('job-intake-customer-option-c-2'));

    const select = await screen.findByTestId('job-intake-vehicle-select');
    expect(select).toHaveTextContent('Kia Sportage');

    // The first customer's response finally arrives: it must not replace the second customer's vehicles.
    resolveSlow([VEHICLE]);
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(screen.getByTestId('job-intake-vehicle-select')).toHaveTextContent('Kia Sportage');
    expect(screen.getByTestId('job-intake-vehicle-select')).not.toHaveTextContent('Toyota Corolla');
    expect(screen.getByTestId('selected-customer')).toHaveTextContent('Nadia Fares');
  });

  it('shows an error with retry when the deep-link customer cannot be loaded, and recovers on retry', async () => {
    mockedGetDetail.mockRejectedValueOnce(new ApiError({ status: 500, title: 'Customer lookup failed.' }));

    renderAt('/jobs/new?customerId=c-1&vehicleId=v-1');

    expect(await screen.findByTestId('job-intake-prefill-error')).toHaveTextContent('Customer lookup failed.');
    // Manual search stays available.
    expect(screen.getByTestId('job-intake-customer-search')).toBeInTheDocument();

    mockedGetDetail.mockResolvedValueOnce(DETAIL);
    await userEvent.click(within(screen.getByTestId('job-intake-prefill-error')).getByRole('button', { name: /try again/i }));

    expect(await screen.findByTestId('selected-customer')).toHaveTextContent('Amir Haddad');
    expect(await screen.findByTestId('job-intake-vehicle-select')).toHaveValue('v-1');
  });

  it('does not pre-select a deep-link vehicle that does not belong to the customer', async () => {
    mockedGetDetail.mockResolvedValue(DETAIL);

    renderAt('/jobs/new?customerId=c-1&vehicleId=v-foreign');

    expect(await screen.findByTestId('selected-customer')).toHaveTextContent('Amir Haddad');
    expect(await screen.findByTestId('job-intake-vehicle-select')).toHaveValue('');
  });

  describe('technician assignment (P2-WP5)', () => {
    const CREATED: JobDto = {
      id: 'j-1', jobNumber: 'J-000001', customerId: 'c-1', vehicleId: 'v-1', primaryMechanicId: 'm-2',
      secondaryMechanicId: 'm-1', customerDisplayName: 'Amir Haddad', vehicleDisplay: 'Toyota Corolla',
      primaryMechanicName: 'Hassan Ali', secondaryMechanicName: 'Ahmed Hassan', status: 'checked_in', mileageAtIntake: null, customerComplaint: null,
      advisorNotes: null, promisedAt: null, customerWaiting: false, source: 'walk_in', overnight: false,
      overnightNote: null, isWarrantyReturn: false, parentJobId: null, cancellationReason: null,
      deletionReason: null, createdAt: '2026-01-01T00:00:00.000Z', updatedAt: '2026-01-01T00:00:00.000Z',
    };

    it('sends the chosen primary and secondary technicians in the create request', async () => {
      mockedGetDetail.mockResolvedValue(DETAIL);
      mockedCreateJob.mockResolvedValue(CREATED);
      renderAt('/jobs/new?customerId=c-1&vehicleId=v-1');
      await screen.findByTestId('selected-customer');

      const primary = screen.getByTestId('job-intake-primary-mechanic-select');
      await waitFor(() => expect(within(primary).getByRole('option', { name: 'Hassan Ali' })).toBeInTheDocument());
      await userEvent.selectOptions(primary, 'm-2');
      await userEvent.selectOptions(screen.getByTestId('job-intake-secondary-mechanic-select'), 'm-1');
      expect(screen.getByTestId('job-intake-summary-technician')).toHaveTextContent('Hassan Ali + Ahmed Hassan');

      await userEvent.click(screen.getByTestId('create-job-submit'));
      await waitFor(() => expect(mockedCreateJob).toHaveBeenCalled());
      expect(mockedCreateJob.mock.calls[0][0]).toEqual(
        expect.objectContaining({ primaryMechanicId: 'm-2', secondaryMechanicId: 'm-1' }),
      );
    });

    it('sends null technicians when left unassigned', async () => {
      mockedGetDetail.mockResolvedValue(DETAIL);
      mockedCreateJob.mockResolvedValue({ ...CREATED, primaryMechanicId: null, secondaryMechanicId: null });
      renderAt('/jobs/new?customerId=c-1&vehicleId=v-1');
      await screen.findByTestId('selected-customer');
      await waitFor(() => expect(screen.getByTestId('job-intake-vehicle-select')).toHaveValue('v-1'));

      await userEvent.click(screen.getByTestId('create-job-submit'));
      await waitFor(() => expect(mockedCreateJob).toHaveBeenCalled());
      expect(mockedCreateJob.mock.calls[0][0]).toEqual(
        expect.objectContaining({ primaryMechanicId: null, secondaryMechanicId: null }),
      );
    });

    it('still creates the job, unassigned, when the technician list fails to load', async () => {
      mockedListMechanics.mockRejectedValue(new ApiError({ status: 500, title: 'Team service down.' }));
      mockedGetDetail.mockResolvedValue(DETAIL);
      mockedCreateJob.mockResolvedValue({ ...CREATED, primaryMechanicId: null, secondaryMechanicId: null });
      renderAt('/jobs/new?customerId=c-1&vehicleId=v-1');

      expect(await screen.findByTestId('job-intake-mechanics-error')).toHaveTextContent(/could not be loaded/i);
      await waitFor(() => expect(screen.getByTestId('job-intake-vehicle-select')).toHaveValue('v-1'));
      await userEvent.click(screen.getByTestId('create-job-submit'));

      await waitFor(() => expect(mockedCreateJob).toHaveBeenCalled());
      expect(mockedCreateJob.mock.calls[0][0]).toEqual(expect.objectContaining({ primaryMechanicId: null }));
      expect(await screen.findByTestId('job-detail-stub')).toBeInTheDocument();
    });

    it('does not load technicians for a role that cannot create jobs', () => {
      signInAs('mechanic');
      renderAt('/jobs/new');
      expect(mockedListMechanics).not.toHaveBeenCalled();
    });
  });
});
