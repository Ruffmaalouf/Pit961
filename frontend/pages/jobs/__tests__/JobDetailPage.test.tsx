import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { signInAs } from '@/lib/test-utils';
import { JobDetailPage } from '@/pages/jobs/JobDetailPage';
import { ApiError } from '@/services/apiClient';
import { resetAuthStore } from '@/stores/authStore';
import { useGarageStore } from '@/stores/garageStore';
import type { CustomerDetailResponse, EstimateDto, JobDto, JobHistoryEntryDto } from '@/types/api';

vi.mock('@/features/customers/api', () => ({
  getCustomerDetail: vi.fn(),
}));
vi.mock('@/features/jobs/api', () => ({
  getJob: vi.fn(),
  getJobHistory: vi.fn(),
  transitionJobStatus: vi.fn(),
  updateJobIntake: vi.fn(),
}));
// EstimateSection (P2-WP4) is now mounted inside JobDetailPage — stub its
// transport so these Job-focused tests stay hermetic. EstimateSection's own
// behavior is covered by features/estimates/__tests__/EstimateSection.test.tsx.
vi.mock('@/features/estimates/api', () => ({
  listEstimatesByJob: vi.fn().mockResolvedValue([]),
}));
// P2-WP5 sections and the technician lookup are mounted here too; their own
// behaviour is covered by RepairTasksSection/JobPartsSection tests.
vi.mock('@/features/repairTasks/api', () => ({
  listRepairTasksByJob: vi.fn().mockResolvedValue([]),
  transitionRepairTaskStatus: vi.fn(),
}));
vi.mock('@/features/jobParts/api', () => ({
  listJobPartsByJob: vi.fn().mockResolvedValue([]),
}));
vi.mock('@/features/team/api', () => ({
  listMechanics: vi.fn(),
}));
// P2-WP6: the job page loads GET /jobs/{id}/invoices (office roles) and can
// generate the invoice.
vi.mock('@/features/invoices/api', () => ({
  listInvoicesByJob: vi.fn().mockResolvedValue([]),
  generateInvoice: vi.fn(),
}));

import * as customersApi from '@/features/customers/api';
import * as estimatesApi from '@/features/estimates/api';
import * as invoicesApi from '@/features/invoices/api';
import { makeListItem } from '@/features/invoices/__tests__/invoiceFixtures';
import * as jobsApi from '@/features/jobs/api';
import * as jobPartsApi from '@/features/jobParts/api';
import * as repairTasksApi from '@/features/repairTasks/api';
import * as teamApi from '@/features/team/api';

const mockedGetJob = vi.mocked(jobsApi.getJob);
const mockedGetHistory = vi.mocked(jobsApi.getJobHistory);
const mockedTransition = vi.mocked(jobsApi.transitionJobStatus);
const mockedGetCustomerDetail = vi.mocked(customersApi.getCustomerDetail);
const mockedListEstimates = vi.mocked(estimatesApi.listEstimatesByJob);

function makeJob(overrides: Partial<JobDto> = {}): JobDto {
  return {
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
    ...overrides,
  };
}

const CUSTOMER_DETAIL: CustomerDetailResponse = {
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
  vehicles: [
    {
      id: 'v-1',
      plateNumber: '123456',
      plateCountry: 'LB',
      make: 'Toyota',
      model: 'Corolla',
      year: 2018,
      currentMileage: 42000,
    },
  ],
  jobsHistory: { recentJobs: [], totalJobCount: 0, moreAvailable: false },
  balanceSummary: { totalInvoiced: 0, totalPaid: 0, outstandingBalance: 0, currency: 'USD' },
};

function renderJob(id = 'j-1') {
  return render(
    <MemoryRouter initialEntries={[`/jobs/${id}`]}>
      <Routes>
        <Route path="/jobs/:id" element={<JobDetailPage />} />
        <Route path="/floor" element={<div data-testid="floor-stub" />} />
        <Route path="/invoices/:id" element={<div data-testid="invoice-page-stub" />} />
      </Routes>
    </MemoryRouter>,
  );
}

const NO_HISTORY: JobHistoryEntryDto[] = [];

const mockedListTasks = vi.mocked(repairTasksApi.listRepairTasksByJob);
const mockedListParts = vi.mocked(jobPartsApi.listJobPartsByJob);
const mockedListMechanics = vi.mocked(teamApi.listMechanics);
const mockedUpdateIntake = vi.mocked(jobsApi.updateJobIntake);
const mockedListInvoices = vi.mocked(invoicesApi.listInvoicesByJob);
const mockedGenerateInvoice = vi.mocked(invoicesApi.generateInvoice);

const MECHANICS = [
  { id: 'm-1', name: 'Ahmed Hassan' },
  { id: 'm-2', name: 'Hassan Ali' },
];

beforeEach(() => {
  signInAs('manager');
  mockedListEstimates.mockResolvedValue([]);
  mockedListTasks.mockResolvedValue([]);
  mockedListParts.mockResolvedValue([]);
  mockedListMechanics.mockResolvedValue(MECHANICS);
  mockedListInvoices.mockResolvedValue([]);
});

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
  resetAuthStore('unauthenticated');
  useGarageStore.getState().reset();
});

describe('JobDetailPage', () => {
  it('shows the not-found state for a 404', async () => {
    mockedGetJob.mockRejectedValue(new ApiError({ status: 404, title: 'Not found.' }));

    renderJob();

    expect(await screen.findByTestId('job-not-found')).toBeInTheDocument();
  });

  it('shows the real server-generated job number, status and vehicle/customer identity', async () => {
    mockedGetJob.mockResolvedValue(makeJob());
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);

    renderJob();

    expect(await screen.findByText('J-000001')).toBeInTheDocument();
    expect(screen.getByText('Checked In')).toBeInTheDocument();
    expect(screen.getByText(/Toyota Corolla/)).toBeInTheDocument();
    expect(screen.getByText(/Amir Haddad/)).toBeInTheDocument();
  });

  it('offers only the allowed UX transitions for the current status', async () => {
    mockedGetJob.mockResolvedValue(makeJob({ status: 'checked_in' }));
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);

    renderJob();

    await screen.findByText('J-000001');
    expect(screen.getByTestId('transition-estimate_pending')).toBeInTheDocument();
    expect(screen.getByTestId('transition-cancelled')).toBeInTheDocument();
    // D1: deleting a job is owner-only, so the manager is not offered it.
    expect(screen.queryByTestId('transition-deleted')).toBeNull();
    // approved/in_progress/etc are not legal from checked_in.
    expect(screen.queryByTestId('transition-approved')).toBeNull();
    expect(screen.queryByTestId('transition-in_progress')).toBeNull();
  });

  it('shows no further actions for a terminal status', async () => {
    mockedGetJob.mockResolvedValue(makeJob({ status: 'closed' }));
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);

    renderJob();

    await screen.findByText('J-000001');
    expect(screen.getByText(/no further actions/i)).toBeInTheDocument();
    expect(screen.queryByTestId(/^transition-/)).toBeNull();
  });

  it('performs an allowed transition and reflects the new status from the server response', async () => {
    mockedGetJob.mockResolvedValue(makeJob({ status: 'checked_in' }));
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
    mockedTransition.mockResolvedValue(makeJob({ status: 'estimate_pending' }));

    renderJob();

    await screen.findByText('J-000001');
    await userEvent.click(screen.getByTestId('transition-estimate_pending'));

    expect(mockedTransition).toHaveBeenCalledWith('j-1', { targetStatus: 'estimate_pending' });
    expect(await screen.findByText('Estimate Pending')).toBeInTheDocument();
  });

  it('shows the real conflict response on a 409 and reloads rather than assuming success', async () => {
    mockedGetJob
      .mockResolvedValueOnce(makeJob({ status: 'checked_in' }))
      .mockResolvedValueOnce(makeJob({ status: 'cancelled' }));
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
    mockedTransition.mockRejectedValue(new ApiError({ status: 409, title: 'Conflict' }));

    renderJob();

    await screen.findByText('J-000001');
    await userEvent.click(screen.getByTestId('transition-estimate_pending'));

    const notice = await screen.findByTestId('conflict-notice');
    expect(notice).toHaveTextContent(/updated by someone else/i);

    // Never silently overwrites with the failed target — reloads real server state.
    await waitFor(() => expect(mockedGetJob).toHaveBeenCalledTimes(2));
    expect(await screen.findByText('Cancelled')).toBeInTheDocument();
  });
  it('shows a generic error, not "not found", when the job request fails with a non-404 error', async () => {
    mockedGetJob.mockRejectedValue(new ApiError({ status: 500, title: 'Server exploded.' }));

    renderJob();

    expect(await screen.findByTestId('job-detail-error')).toHaveTextContent('Server exploded.');
    expect(screen.queryByTestId('job-not-found')).toBeNull();
  });

  it('still shows a loaded job when the customer lookup 404s, with a non-blocking error', async () => {
    mockedGetJob.mockResolvedValue(makeJob());
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockRejectedValue(new ApiError({ status: 404, title: 'Customer not found.' }));

    renderJob();

    expect(await screen.findByText('J-000001')).toBeInTheDocument();
    expect(await screen.findByTestId('job-customer-error')).toHaveTextContent('Customer not found.');
    expect(screen.queryByTestId('job-not-found')).toBeNull();
    expect(screen.getByTestId('job-detail')).toBeInTheDocument();
  });

  it('still shows a loaded job when the history lookup fails, and can retry it', async () => {
    mockedGetJob.mockResolvedValue(makeJob());
    mockedGetHistory.mockRejectedValueOnce(new ApiError({ status: 500, title: 'History down.' }));
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);

    renderJob();

    expect(await screen.findByText('J-000001')).toBeInTheDocument();
    expect(await screen.findByTestId('job-history-error')).toHaveTextContent('History down.');
    expect(screen.queryByTestId('job-not-found')).toBeNull();
    expect(screen.queryByTestId('job-detail-error')).toBeNull();
    expect(screen.getByText(/Amir Haddad/)).toBeInTheDocument();

    mockedGetHistory.mockResolvedValueOnce([
      {
        id: 'h-1', actorId: null, actorName: 'Ralph', actorRole: 'owner', eventType: 'created',
        summary: 'Job checked in', detail: null, createdAt: '2026-01-01T00:00:00.000Z',
      },
    ]);
    await userEvent.click(within(screen.getByTestId('job-history-error')).getByRole('button', { name: /retry/i }));

    expect(await screen.findByText('Job checked in')).toBeInTheDocument();
    expect(screen.queryByTestId('job-history-error')).toBeNull();
  });

  it('handles a failing history refresh after a transition without an unhandled rejection', async () => {
    mockedGetJob.mockResolvedValue(makeJob({ status: 'checked_in' }));
    mockedGetHistory
      .mockResolvedValueOnce(NO_HISTORY)
      .mockRejectedValueOnce(new ApiError({ status: 500, title: 'History refresh failed.' }));
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
    mockedTransition.mockResolvedValue(makeJob({ status: 'estimate_pending' }));

    renderJob();
    await screen.findByText('J-000001');
    await userEvent.click(screen.getByTestId('transition-estimate_pending'));

    expect(await screen.findByText('Estimate Pending')).toBeInTheDocument();
    expect(await screen.findByTestId('job-history-error')).toHaveTextContent('History refresh failed.');
  });

  it.each([
    ['cancelled', 'Cancel job', 'Customer changed their mind'],
    ['deleted', 'Delete job', 'Created by mistake'],
  ])('asks for confirmation (with an optional reason) before moving a job to %s', async (target, confirmLabel, why) => {
    signInAs(target === 'deleted' ? 'owner' : 'manager');
    mockedGetJob.mockResolvedValue(makeJob({ status: 'checked_in' }));
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
    mockedTransition.mockResolvedValue(makeJob({ status: target }));

    renderJob();
    await screen.findByText('J-000001');
    await userEvent.click(screen.getByTestId(`transition-${target}`));

    // One click only opens the dialog.
    const dialog = await screen.findByRole('dialog');
    expect(mockedTransition).not.toHaveBeenCalled();

    await userEvent.type(within(dialog).getByTestId('transition-reason-input'), why);
    await userEvent.click(within(dialog).getByRole('button', { name: confirmLabel }));

    await waitFor(() => expect(mockedTransition).toHaveBeenCalledWith('j-1', { targetStatus: target, reason: why }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  it('requires a reason before the confirmation can be submitted, and sends nothing when it is dismissed', async () => {
    mockedGetJob.mockResolvedValue(makeJob({ status: 'checked_in' }));
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
    mockedTransition.mockResolvedValue(makeJob({ status: 'cancelled' }));

    renderJob();
    await screen.findByText('J-000001');

    await userEvent.click(screen.getByTestId('transition-cancelled'));
    await userEvent.click(await screen.findByRole('button', { name: /keep job/i }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(mockedTransition).not.toHaveBeenCalled();

    await userEvent.click(screen.getByTestId('transition-cancelled'));
    const submit = await screen.findByTestId('confirm-transition-submit');
    expect(screen.getByLabelText('Reason (required)')).toBeInTheDocument();
    expect(submit).toBeDisabled();
    await userEvent.type(screen.getByTestId('transition-reason-input'), '   ');
    expect(submit).toBeDisabled();
    expect(mockedTransition).not.toHaveBeenCalled();

    await userEvent.type(screen.getByTestId('transition-reason-input'), 'Customer changed their mind');
    expect(submit).toBeEnabled();
    await userEvent.click(submit);
    await waitFor(() =>
      expect(mockedTransition).toHaveBeenCalledWith('j-1', { targetStatus: 'cancelled', reason: 'Customer changed their mind' }),
    );
  });

  describe('Move to Approved', () => {
    function arrange(estimateStatus: string | null) {
      mockedGetJob.mockResolvedValue(makeJob({ status: 'awaiting_approval' }));
      mockedGetHistory.mockResolvedValue(NO_HISTORY);
      mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
      mockedListEstimates.mockResolvedValue(
        estimateStatus
          ? [
              {
                id: 'e-1', jobId: 'j-1', type: 'standard', parentEstimateId: null, revisionNumber: 1,
                status: estimateStatus, approvalMethod: null, approvedByName: null, approvedAt: null, sentAt: null,
                subtotal: 100, taxAmount: 0, discountAmount: 0, total: 100, approvedTotal: null, notes: null,
                createdAt: '2026-01-01T00:00:00.000Z', updatedAt: '2026-01-01T00:00:00.000Z', items: [],
              },
            ]
          : [],
      );
    }

    it.each([null, 'draft', 'sent', 'rejected'])('is disabled with a hint while the active estimate is %s', async (status) => {
      arrange(status);
      renderJob();
      await screen.findByText('J-000001');
      // Let the estimate load settle.
      await screen.findByTestId('estimate-section');

      expect(screen.getByTestId('transition-approved')).toBeDisabled();
      expect(screen.getByTestId('transition-approval-hint')).toHaveTextContent(
        "Record the customer's approval on the estimate first",
      );
    });

    it.each(['approved', 'partially_approved'])('is enabled once the active estimate is %s', async (status) => {
      arrange(status);
      mockedTransition.mockResolvedValue(makeJob({ status: 'approved' }));
      renderJob();
      await screen.findByText('J-000001');

      await waitFor(() => expect(screen.getByTestId('transition-approved')).toBeEnabled());
      expect(screen.queryByTestId('transition-approval-hint')).toBeNull();

      await userEvent.click(screen.getByTestId('transition-approved'));
      await waitFor(() => expect(mockedTransition).toHaveBeenCalledWith('j-1', { targetStatus: 'approved' }));
    });
  });

  it.each([
    [400, 'Customer approval has not been recorded.'],
    [403, 'Your role cannot do this.'],
  ])("shows the server's title in the error area for a %s on a transition", async (status, title) => {
    mockedGetJob.mockResolvedValue(makeJob({ status: 'checked_in' }));
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
    mockedTransition.mockRejectedValue(new ApiError({ status, title }));

    renderJob();
    await screen.findByText('J-000001');
    await userEvent.click(screen.getByTestId('transition-estimate_pending'));

    expect(await screen.findByTestId('job-error')).toHaveTextContent(title);
    expect(screen.queryByTestId('conflict-notice')).toBeNull();
    // The job on screen is unchanged.
    expect(screen.getByTestId('job-current-status')).toHaveTextContent('Checked In');
  });

  describe('technicians and intake details (P2-WP5)', () => {
    const FULL_JOB = makeJob({
      primaryMechanicId: 'm-1',
      secondaryMechanicId: null,
      mileageAtIntake: 42500,
      customerComplaint: 'Squeaky brakes',
      advisorNotes: 'Check rear pads too',
      promisedAt: '2026-03-04T15:30:45.000Z',
      customerWaiting: true,
      overnight: true,
      overnightNote: 'Keys in drop box',
    });

    function arrangeJob(job: JobDto = FULL_JOB) {
      mockedGetJob.mockResolvedValue(job);
      mockedGetHistory.mockResolvedValue(NO_HISTORY);
      mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
    }

    it('shows the assigned technician by name, and says so when nobody is assigned', async () => {
      arrangeJob();
      renderJob();
      expect(await screen.findByText('Tech: Ahmed Hassan')).toBeInTheDocument();

      cleanup();
      arrangeJob(makeJob());
      renderJob();
      expect(await screen.findByTestId('job-technicians')).toHaveTextContent('No technician assigned');
    });

    it('mounts the repair-task and parts sections, locked until the job is approved', async () => {
      arrangeJob(makeJob({ status: 'awaiting_approval' }));
      renderJob();
      expect(await screen.findByTestId('repair-tasks-locked')).toHaveTextContent('Tasks unlock once the job is approved');
      expect(screen.getByTestId('job-parts-locked')).toBeInTheDocument();
      expect(mockedListTasks).toHaveBeenCalledWith('j-1');
      expect(mockedListParts).toHaveBeenCalledWith('j-1');
    });

    it.each(['mechanic', 'accountant'])('does not offer "Edit intake details" to a %s', async (role) => {
      signInAs(role);
      arrangeJob();
      renderJob();
      await screen.findByText('J-000001');
      expect(screen.queryByTestId('edit-intake-button')).toBeNull();
    });

    it('edits intake details sending the complete field set, so untouched fields are preserved', async () => {
      signInAs('advisor');
      arrangeJob();
      mockedUpdateIntake.mockResolvedValue({ ...FULL_JOB, primaryMechanicId: 'm-2' });
      renderJob();

      await userEvent.click(await screen.findByTestId('edit-intake-button'));
      const dialog = await screen.findByRole('dialog');
      await waitFor(() =>
        expect(within(dialog).getByTestId('edit-intake-primary-mechanic-select')).toHaveValue('m-1'),
      );
      await userEvent.selectOptions(within(dialog).getByTestId('edit-intake-primary-mechanic-select'), 'm-2');
      await userEvent.click(within(dialog).getByTestId('edit-intake-submit'));

      await waitFor(() => expect(mockedUpdateIntake).toHaveBeenCalledTimes(1));
      expect(mockedUpdateIntake).toHaveBeenCalledWith('j-1', {
        primaryMechanicId: 'm-2',
        secondaryMechanicId: null,
        mileageAtIntake: 42500,
        customerComplaint: 'Squeaky brakes',
        advisorNotes: 'Check rear pads too',
        // Untouched: the server's exact instant is re-sent, never minute-rounded.
        promisedAt: '2026-03-04T15:30:45.000Z',
        customerWaiting: true,
        overnight: true,
        overnightNote: 'Keys in drop box',
      });
      await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
      expect(await screen.findByText('Tech: Hassan Ali')).toBeInTheDocument();
    });

    it('keeps a saved technician who is not in the active list when saving other edits', async () => {
      arrangeJob(makeJob({ primaryMechanicId: 'm-gone', advisorNotes: null }));
      mockedUpdateIntake.mockResolvedValue(makeJob({ primaryMechanicId: 'm-gone', advisorNotes: 'Called customer' }));
      renderJob();

      await userEvent.click(await screen.findByTestId('edit-intake-button'));
      const dialog = await screen.findByRole('dialog');
      await userEvent.type(within(dialog).getByTestId('edit-intake-notes-input'), 'Called customer');
      await userEvent.click(within(dialog).getByTestId('edit-intake-submit'));

      await waitFor(() => expect(mockedUpdateIntake).toHaveBeenCalled());
      expect(mockedUpdateIntake.mock.calls[0][1]).toEqual(
        expect.objectContaining({ primaryMechanicId: 'm-gone', advisorNotes: 'Called customer' }),
      );
    });

    it('still lets the intake form save when the technician list fails to load', async () => {
      mockedListMechanics.mockRejectedValue(new ApiError({ status: 500, title: 'Team service down.' }));
      arrangeJob();
      mockedUpdateIntake.mockResolvedValue(FULL_JOB);
      renderJob();

      await userEvent.click(await screen.findByTestId('edit-intake-button'));
      const dialog = await screen.findByRole('dialog');
      expect(await within(dialog).findByTestId('edit-intake-mechanics-error')).toHaveTextContent('Team service down.');
      await userEvent.click(within(dialog).getByTestId('edit-intake-submit'));
      await waitFor(() => expect(mockedUpdateIntake).toHaveBeenCalled());
      expect(mockedUpdateIntake.mock.calls[0][1].primaryMechanicId).toBe('m-1');
    });

    it('rejects a non-integer mileage before calling the API', async () => {
      arrangeJob();
      renderJob();
      await userEvent.click(await screen.findByTestId('edit-intake-button'));
      const dialog = await screen.findByRole('dialog');
      const mileage = within(dialog).getByTestId('edit-intake-mileage-input');
      await userEvent.clear(mileage);
      await userEvent.type(mileage, '12.5');
      await userEvent.click(within(dialog).getByTestId('edit-intake-submit'));
      expect(await within(dialog).findByText('Enter a valid mileage.')).toBeInTheDocument();
      expect(mockedUpdateIntake).not.toHaveBeenCalled();
    });

    it.each([
      [400, 'Primary mechanic must be an active mechanic in this garage.'],
      [403, 'Your role cannot do this.'],
    ])("shows the server's title inside the intake form for a %s", async (status, title) => {
      arrangeJob();
      mockedUpdateIntake.mockRejectedValue(new ApiError({ status, title }));
      renderJob();
      await userEvent.click(await screen.findByTestId('edit-intake-button'));
      const dialog = await screen.findByRole('dialog');
      await userEvent.click(within(dialog).getByTestId('edit-intake-submit'));
      expect(await within(dialog).findByTestId('form-error-banner')).toHaveTextContent(title);
    });

    it('keeps the intake form open with the typed input on a concurrency 409 and reloads the job behind it (R6)', async () => {
      arrangeJob();
      mockedUpdateIntake.mockRejectedValue(new ApiError({ status: 409, title: 'Conflict' }));
      renderJob();
      await userEvent.click(await screen.findByTestId('edit-intake-button'));
      const dialog = await screen.findByRole('dialog');
      await userEvent.clear(within(dialog).getByTestId('edit-intake-notes-input'));
      await userEvent.type(within(dialog).getByTestId('edit-intake-notes-input'), 'Typed note');
      await userEvent.click(within(dialog).getByTestId('edit-intake-submit'));

      expect(await within(dialog).findByTestId('form-error-banner')).toHaveTextContent(/updated by someone else/i);
      expect(screen.getByRole('dialog')).toBeInTheDocument();
      expect(within(screen.getByRole('dialog')).getByTestId('edit-intake-notes-input')).toHaveValue('Typed note');
      expect(await screen.findByTestId('conflict-notice')).toHaveTextContent(/updated by someone else/i);
      await waitFor(() => expect(mockedGetJob).toHaveBeenCalledTimes(2));
      // The reload behind the open form must not wipe what was typed.
      expect(within(screen.getByRole('dialog')).getByTestId('edit-intake-notes-input')).toHaveValue('Typed note');
    });
  });

  describe('invoicing (P2-WP6)', () => {
    function estimate(status: string) {
      return {
        id: 'e-1', jobId: 'j-1', type: 'standard', parentEstimateId: null, revisionNumber: 1,
        status, approvalMethod: null, approvedByName: null, approvedAt: null, sentAt: null,
        subtotal: 235, taxAmount: 0, discountAmount: 0, total: 235, approvedTotal: null, notes: null,
        createdAt: '2026-01-01T00:00:00.000Z', updatedAt: '2026-01-01T00:00:00.000Z', items: [],
      };
    }

    function arrange(jobStatus: string, estimateStatus: string | null = 'approved') {
      mockedGetJob.mockResolvedValue(makeJob({ status: jobStatus }));
      mockedGetHistory.mockResolvedValue(NO_HISTORY);
      mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
      mockedListEstimates.mockResolvedValue(estimateStatus ? [estimate(estimateStatus)] : []);
    }

    it('replaces the manual "Move to Invoiced" with a primary "Create invoice" action on a completed job', async () => {
      arrange('completed');
      renderJob();
      await screen.findByText('J-000001');
      await waitFor(() => expect(screen.getByTestId('create-invoice-button')).toBeEnabled());
      expect(screen.getByTestId('create-invoice-button')).toHaveTextContent('Create invoice');
      expect(screen.queryByTestId('transition-invoiced')).toBeNull();
      expect(screen.getByTestId('transition-cancelled')).toBeInTheDocument();
      expect(screen.queryByTestId('transition-deleted')).toBeNull();
      expect(screen.queryByTestId('create-invoice-hint')).toBeNull();
    });

    it('generates the invoice and navigates to it', async () => {
      arrange('completed', 'partially_approved');
      mockedGenerateInvoice.mockResolvedValue({ id: 'inv-7' } as Awaited<ReturnType<typeof invoicesApi.generateInvoice>>);
      renderJob();
      await screen.findByText('J-000001');
      await waitFor(() => expect(screen.getByTestId('create-invoice-button')).toBeEnabled());
      await userEvent.click(screen.getByTestId('create-invoice-button'));
      expect(mockedGenerateInvoice).toHaveBeenCalledWith('j-1');
      expect(mockedGenerateInvoice).toHaveBeenCalledTimes(1);
      expect(await screen.findByTestId('invoice-page-stub')).toBeInTheDocument();
    });

    it.each([null, 'draft', 'sent', 'rejected'])('disables "Create invoice" with a hint while the estimate is %s', async (status) => {
      arrange('completed', status);
      renderJob();
      await screen.findByTestId('estimate-section');
      expect(screen.getByTestId('create-invoice-button')).toBeDisabled();
      expect(screen.getByTestId('create-invoice-hint')).toHaveTextContent(
        'Create the invoice once the customer has approved the estimate',
      );
    });

    it.each(['owner', 'manager', 'advisor'])('offers "Create invoice" to a %s', async (role) => {
      signInAs(role);
      arrange('completed');
      renderJob();
      expect(await screen.findByTestId('create-invoice-button')).toBeInTheDocument();
    });

    it.each(['accountant', 'mechanic'])('does not offer "Create invoice" to a %s', async (role) => {
      signInAs(role);
      arrange('completed');
      renderJob();
      await screen.findByText('J-000001');
      expect(screen.queryByTestId('create-invoice-button')).toBeNull();
      expect(screen.queryByTestId('transition-invoiced')).toBeNull();
    });

    it.each(['checked_in', 'in_progress', 'invoiced', 'closed'])('does not offer "Create invoice" on a %s job', async (status) => {
      arrange(status);
      renderJob();
      await screen.findByText('J-000001');
      expect(screen.queryByTestId('create-invoice-button')).toBeNull();
    });

    it.each([
      'This job already has an active invoice. Void it before issuing a new one.',
      'An invoice can only be generated from an approved estimate.',
      'Only a completed job can be invoiced.',
    ])('surfaces the 409 "%s" verbatim and stays on the job', async (message) => {
      arrange('completed');
      mockedGenerateInvoice.mockRejectedValue(new ApiError({ status: 409, title: message }));
      renderJob();
      await screen.findByText('J-000001');
      await waitFor(() => expect(screen.getByTestId('create-invoice-button')).toBeEnabled());
      await userEvent.click(screen.getByTestId('create-invoice-button'));
      expect(await screen.findByTestId('job-error')).toHaveTextContent(message);
      expect(screen.queryByTestId('invoice-page-stub')).toBeNull();
      await waitFor(() => expect(mockedListInvoices).toHaveBeenCalledTimes(2));
    });

    it('shows the open-repair-tasks 409 verbatim and re-reads the estimate and tasks', async () => {
      const message = 'Finish or cancel the open repair tasks before invoicing the job.';
      arrange('completed');
      mockedGenerateInvoice.mockRejectedValue(new ApiError({ status: 409, title: message }));
      renderJob();
      await screen.findByText('J-000001');
      await waitFor(() => expect(screen.getByTestId('create-invoice-button')).toBeEnabled());
      const estimateCalls = mockedListEstimates.mock.calls.length;
      const taskCalls = mockedListTasks.mock.calls.length;
      await userEvent.click(screen.getByTestId('create-invoice-button'));
      expect(await screen.findByTestId('job-error')).toHaveTextContent(message);
      await waitFor(() => expect(mockedListEstimates.mock.calls.length).toBeGreaterThan(estimateCalls));
      expect(mockedListTasks.mock.calls.length).toBeGreaterThan(taskCalls);
    });

    describe('closing an invoiced job', () => {
      it.each([
        ['unpaid', 0],
        ['partial', 100],
      ])('is disabled with a hint while the invoice is %s', async (status, paid) => {
        arrange('invoiced');
        mockedListInvoices.mockResolvedValue([makeListItem({ status, totalPaid: paid, balanceDue: 235 - paid })]);
        renderJob();
        await screen.findByTestId('job-invoice-list');
        expect(screen.getByTestId('transition-closed')).toBeDisabled();
        expect(screen.getByTestId('transition-close-hint')).toHaveTextContent('Close the job once its invoice is fully paid');
      });

      it('is disabled when only a voided invoice exists, or the invoices could not be loaded', async () => {
        arrange('invoiced');
        mockedListInvoices.mockResolvedValue([makeListItem({ status: 'voided', balanceDue: 0 })]);
        renderJob();
        await screen.findByTestId('job-invoice-list');
        expect(screen.getByTestId('transition-closed')).toBeDisabled();

        cleanup();
        mockedListInvoices.mockRejectedValue(new ApiError({ status: 500, title: 'Invoices down.' }));
        renderJob();
        await screen.findByTestId('job-invoices-error');
        expect(screen.getByTestId('transition-closed')).toBeDisabled();
      });

      it('is offered once the active invoice is paid, and closes the job', async () => {
        arrange('invoiced');
        mockedListInvoices.mockResolvedValue([
          makeListItem({ id: 'inv-2', status: 'paid', totalPaid: 235, balanceDue: 0 }),
          makeListItem({ id: 'inv-1', invoiceNumber: 'INV-000041', status: 'voided', balanceDue: 0 }),
        ]);
        mockedTransition.mockResolvedValue(makeJob({ status: 'closed' }));
        renderJob();
        await waitFor(() => expect(screen.getByTestId('transition-closed')).toBeEnabled());
        expect(screen.queryByTestId('transition-close-hint')).toBeNull();
        await userEvent.click(screen.getByTestId('transition-closed'));
        await waitFor(() => expect(mockedTransition).toHaveBeenCalledWith('j-1', { targetStatus: 'closed' }));
        expect(await screen.findByTestId('job-current-status')).toHaveTextContent('Closed');
      });

      it("still shows the server's 400 title if closing is refused", async () => {
        arrange('invoiced');
        mockedListInvoices.mockResolvedValue([makeListItem({ status: 'paid', totalPaid: 235, balanceDue: 0 })]);
        mockedTransition.mockRejectedValue(
          new ApiError({ status: 400, title: 'The job cannot be closed until its invoice is fully paid.' }),
        );
        renderJob();
        await waitFor(() => expect(screen.getByTestId('transition-closed')).toBeEnabled());
        await userEvent.click(screen.getByTestId('transition-closed'));
        expect(await screen.findByTestId('job-error')).toHaveTextContent(
          'The job cannot be closed until its invoice is fully paid.',
        );
      });
    });

    describe('invoices panel', () => {
      it('shows each invoice with number, status, total, paid and balance, linking to the invoice; voided ones struck', async () => {
        arrange('invoiced');
        mockedListInvoices.mockResolvedValue([
          makeListItem({ id: 'inv-2', invoiceNumber: 'INV-000043', status: 'partial', totalPaid: 100, balanceDue: 135 }),
          makeListItem({ id: 'inv-1', invoiceNumber: 'INV-000042', status: 'voided', balanceDue: 0 }),
        ]);
        renderJob();
        const active = await screen.findByTestId('job-invoice-inv-2');
        expect(mockedListInvoices).toHaveBeenCalledWith('j-1');
        expect(within(active).getByTestId('job-invoice-link-inv-2')).toHaveAttribute('href', '/invoices/inv-2');
        expect(within(active).getByTestId('job-invoice-status-inv-2')).toHaveTextContent('Partial');
        expect(active).toHaveTextContent('235.00');
        expect(active).toHaveTextContent('100.00');
        expect(active).toHaveTextContent('135.00');
        expect(screen.getByTestId('job-invoice-inv-1')).toHaveClass('is-voided');
        expect(screen.getByTestId('job-active-invoice-balance')).toHaveTextContent('135.00');
        expect(screen.getByTestId('job-take-payment-link')).toHaveAttribute('href', '/invoices/inv-2');
      });

      it('does not offer "Take payment" to an accountant (read-only)', async () => {
        signInAs('accountant');
        arrange('invoiced');
        mockedListInvoices.mockResolvedValue([makeListItem({ status: 'unpaid' })]);
        renderJob();
        await screen.findByTestId('job-invoice-list');
        expect(screen.queryByTestId('job-take-payment-link')).toBeNull();
      });

      it('shows loading, then the empty state', async () => {
        arrange('in_progress');
        let resolve: (v: Awaited<ReturnType<typeof invoicesApi.listInvoicesByJob>>) => void = () => {};
        mockedListInvoices.mockReturnValue(new Promise((r) => { resolve = r; }));
        renderJob();
        expect(await screen.findByTestId('job-invoices-loading')).toBeInTheDocument();
        resolve([]);
        expect(await screen.findByTestId('job-invoices-empty')).toBeInTheDocument();
      });

      it('shows an error with retry', async () => {
        arrange('invoiced');
        mockedListInvoices
          .mockRejectedValueOnce(new ApiError({ status: 500, title: 'Invoices down.' }))
          .mockResolvedValueOnce([makeListItem()]);
        renderJob();
        expect(await screen.findByTestId('job-invoices-error')).toHaveTextContent('Invoices down.');
        await userEvent.click(within(screen.getByTestId('job-invoices-error')).getByRole('button', { name: /try again/i }));
        expect(await screen.findByTestId('job-invoice-inv-1')).toBeInTheDocument();
      });

      it('skips the invoices request entirely for a mechanic and shows no invoices panel', async () => {
        signInAs('mechanic');
        arrange('invoiced');
        renderJob();
        await screen.findByText('J-000001');
        expect(mockedListInvoices).not.toHaveBeenCalled();
        expect(screen.queryByTestId('job-invoices-panel')).toBeNull();
      });
    });
  });
});

describe('JobDetailPage — server-redacted money', () => {
  function redactedEstimate(status: string): EstimateDto {
    return {
      id: 'e-1', jobId: 'j-1', type: 'standard', parentEstimateId: null, revisionNumber: 1,
      status, approvalMethod: null, approvedByName: null, approvedAt: null, sentAt: null,
      subtotal: null, taxAmount: null, discountAmount: null, total: null, approvedTotal: null, notes: null,
      createdAt: '2026-01-01T00:00:00.000Z', updatedAt: '2026-01-01T00:00:00.000Z',
      items: [
        { id: 'i-1', type: 'part', description: 'Brake pads', partNumber: null, quantity: 2, unitCost: null, unitPrice: null, lineTotal: null, lineCostTotal: null, approvalStatus: 'approved' as const, sortOrder: 0 },
      ],
    };
  }

  it('mechanic payload: the job page renders work with no money, NaN or $0.00 and never loads estimates or customers (D3/D4)', async () => {
    signInAs('mechanic');
    mockedGetJob.mockResolvedValue(
      makeJob({ status: 'in_progress', customerDisplayName: 'Amir', vehicleDisplay: 'Toyota Corolla' }),
    );
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedListTasks.mockResolvedValue([
      {
        id: 't-1', jobId: 'j-1', name: 'Replace pads', description: null, assignedMechanicId: null, status: 'pending',
        outsourced: true, outsourceSupplier: 'Bodyshop Co', outsourceCost: null, outsourceBilled: null,
        startedAt: null, completedAt: null, sortOrder: 0, createdAt: '2026-01-01T00:00:00.000Z', updatedAt: '2026-01-01T00:00:00.000Z',
      },
    ]);
    mockedListParts.mockResolvedValue([
      {
        id: 'p-1', jobId: 'j-1', name: 'Pads', partNumber: null, supplierId: null, supplierNameSnapshot: null, quantity: 2,
        unitCost: null, unitPrice: null, lineTotal: null, lineCostTotal: null, suppliedBy: 'garage', status: 'needed', orderedAt: null, expectedAt: null,
        arrivedAt: null, installedAt: null, returnDate: null, returnReason: null, issueNote: null,
        createdAt: '2026-01-01T00:00:00.000Z', updatedAt: '2026-01-01T00:00:00.000Z',
      },
    ]);
    renderJob();
    await screen.findByText('J-000001');
    expect(await screen.findByText('Replace pads')).toBeInTheDocument();
    expect(await screen.findByText('Pads')).toBeInTheDocument();
    expect(mockedListEstimates).not.toHaveBeenCalled();
    expect(mockedGetCustomerDetail).not.toHaveBeenCalled();
    expect(mockedListInvoices).not.toHaveBeenCalled();
    expect(document.body.textContent).not.toMatch(/NaN|\$/);
  });

  it('Create invoice is gated on the estimate STATUS, not amounts: an approved estimate with a null total still enables it', async () => {
    signInAs('manager');
    mockedGetJob.mockResolvedValue(makeJob({ status: 'completed' }));
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
    mockedListEstimates.mockResolvedValue([redactedEstimate('approved')]);
    renderJob();
    await screen.findByText('J-000001');
    await waitFor(() => expect(screen.getByTestId('create-invoice-button')).toBeEnabled());
    expect(document.body.textContent).not.toMatch(/NaN/);
  });

  it('prints job-page invoice amounts in the list row currency when the server supplies one', async () => {
    signInAs('manager');
    mockedGetJob.mockResolvedValue(makeJob({ status: 'invoiced' }));
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
    mockedListEstimates.mockResolvedValue([]);
    mockedListInvoices.mockResolvedValue([makeListItem({ total: 235, balanceDue: 235, currency: 'EUR' })]);
    renderJob();
    const panel = await screen.findByTestId('job-invoices-panel');
    expect(panel).toHaveTextContent('€235.00');
  });
});

function taskFixture(overrides: Record<string, unknown> = {}) {
  return {
    id: 't-1', jobId: 'j-1', name: 'Replace pads', description: null, assignedMechanicId: null, status: 'pending',
    outsourced: false, outsourceSupplier: null, outsourceCost: null, outsourceBilled: null,
    startedAt: null, completedAt: null, sortOrder: 0, createdAt: '2026-01-01T00:00:00.000Z', updatedAt: '2026-01-01T00:00:00.000Z',
    ...overrides,
  };
}

function estimateFixture(overrides: Partial<EstimateDto> = {}): EstimateDto {
  return {
    id: 'e-1', jobId: 'j-1', type: 'standard', parentEstimateId: null, revisionNumber: 1,
    status: 'approved', approvalMethod: 'phone', approvedByName: null, approvedAt: '2026-01-02T00:00:00.000Z', sentAt: '2026-01-01T12:00:00.000Z',
    subtotal: 300, taxAmount: 0, discountAmount: 0, total: 300, approvedTotal: 300, notes: null,
    createdAt: '2026-01-01T00:00:00.000Z', updatedAt: '2026-01-01T00:00:00.000Z',
    items: [],
    ...overrides,
  };
}

describe('JobDetailPage — Money card', () => {
  async function renderWithEstimate(estimate: EstimateDto) {
    mockedGetJob.mockResolvedValue(makeJob({ status: 'approved' }));
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
    mockedListEstimates.mockResolvedValue([estimate]);
    renderJob();
    await screen.findByText('J-000001');
    await screen.findByTestId('estimate-section');
  }

  it('shows the server approvedTotal for a partially approved estimate', async () => {
    await renderWithEstimate(estimateFixture({ status: 'partially_approved', total: 300, approvedTotal: 200 }));
    await waitFor(() => expect(screen.getByTestId('job-money-approved')).toHaveTextContent('$200.00'));
  });

  it('shows the approvedTotal for a fully approved estimate too', async () => {
    await renderWithEstimate(estimateFixture({ status: 'approved', total: 300, approvedTotal: 300 }));
    await waitFor(() => expect(screen.getByTestId('job-money-approved')).toHaveTextContent('$300.00'));
  });

  it('shows a dash before any customer decision (approvedTotal null)', async () => {
    await renderWithEstimate(estimateFixture({ status: 'sent', approvedAt: null, approvedTotal: null }));
    await waitFor(() => expect(screen.getByTestId('job-money-approved')).toHaveTextContent('—'));
  });

  it('formats the Money card in the garage currency', async () => {
    useGarageStore.getState().setProfile({ name: 'G', currency: 'EUR', timezone: 'Europe/Paris', discountLimitPercent: 15, estimateApprovalThreshold: 500 });
    await renderWithEstimate(estimateFixture({ status: 'partially_approved', total: 300, discountAmount: 30, approvedTotal: 180 }));
    await waitFor(() => expect(screen.getByTestId('job-money-approved')).toHaveTextContent('€180.00'));
    const card = screen.getByTestId('job-money-approved').closest('dl');
    expect(card).toHaveTextContent('€300.00');
    expect(card).toHaveTextContent('€30.00');
    expect(card?.textContent).not.toContain('$');
  });

  it('falls back to USD when the garage profile has not loaded', async () => {
    await renderWithEstimate(estimateFixture({ approvedTotal: 120 }));
    await waitFor(() => expect(screen.getByTestId('job-money-approved')).toHaveTextContent('$120.00'));
  });
});

describe('JobDetailPage — open repair tasks and completing', () => {
  async function renderInProgress(tasks: ReturnType<typeof taskFixture>[]) {
    mockedGetJob.mockResolvedValue(makeJob({ status: 'in_progress' }));
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
    mockedListTasks.mockResolvedValue(tasks as never);
    renderJob();
    await screen.findByText('J-000001');
  }

  it.each(['pending', 'in_progress', 'paused'])('disables "Move to Completed" with a hint while a task is %s', async (status) => {
    await renderInProgress([taskFixture({ status })]);
    await waitFor(() => expect(screen.getByTestId('transition-completed')).toBeDisabled());
    expect(screen.getByTestId('transition-open-tasks-hint')).toHaveTextContent('Finish or cancel the open repair tasks first');
    expect(screen.getByTestId('transition-completed')).toHaveAttribute('aria-describedby', 'transition-open-tasks-hint');
  });

  it('enables completing once every task is completed or cancelled, or there are none', async () => {
    await renderInProgress([taskFixture({ status: 'completed' }), taskFixture({ id: 't-2', status: 'cancelled' })]);
    await screen.findByTestId('task-t-1');
    expect(screen.getByTestId('transition-completed')).toBeEnabled();
    expect(screen.queryByTestId('transition-open-tasks-hint')).toBeNull();
  });

  it('enables completing again after the last open task is cancelled (no extra fetch of the list)', async () => {
    vi.mocked(repairTasksApi.transitionRepairTaskStatus).mockResolvedValue(taskFixture({ status: 'cancelled' }) as never);
    await renderInProgress([taskFixture({ status: 'pending' })]);
    await waitFor(() => expect(screen.getByTestId('transition-completed')).toBeDisabled());
    await userEvent.click(await screen.findByTestId('task-action-t-1-cancelled'));
    await userEvent.click(await screen.findByTestId('confirm-cancel-task'));
    await waitFor(() => expect(screen.getByTestId('transition-completed')).toBeEnabled());
    expect(mockedListTasks).toHaveBeenCalledTimes(1);
  });

  it('shows the server title when completing is still rejected with a 400', async () => {
    await renderInProgress([]);
    mockedTransition.mockRejectedValue(new ApiError({ status: 400, title: 'Finish or cancel the open repair tasks before completing the job.' }));
    await userEvent.click(screen.getByTestId('transition-completed'));
    expect(await screen.findByTestId('job-error')).toHaveTextContent('Finish or cancel the open repair tasks before completing the job.');
  });

  it('reloads the job after a task is started (the server may have moved it to In Progress)', async () => {
    vi.mocked(repairTasksApi.transitionRepairTaskStatus).mockResolvedValue(taskFixture({ status: 'in_progress' }) as never);
    mockedGetJob
      .mockResolvedValueOnce(makeJob({ status: 'approved' }))
      .mockResolvedValue(makeJob({ status: 'in_progress' }));
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
    mockedListTasks.mockResolvedValue([taskFixture()] as never);
    renderJob();
    await screen.findByText('J-000001');
    expect(screen.getByTestId('job-current-status')).toHaveTextContent('Approved');

    await userEvent.click(await screen.findByTestId('task-action-t-1-in_progress'));
    await waitFor(() => expect(mockedGetJob).toHaveBeenCalledTimes(2));
    await waitFor(() => expect(screen.getByTestId('job-current-status')).toHaveTextContent('In Progress'));
  });
});

describe('JobDetailPage — invoiced job locks tasks and parts', () => {
  it('hides task and part add/edit/transitions and shows the locked note', async () => {
    mockedGetJob.mockResolvedValue(makeJob({ status: 'invoiced' }));
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
    mockedListTasks.mockResolvedValue([taskFixture({ status: 'completed' })] as never);
    renderJob();
    await screen.findByText('J-000001');
    await screen.findByTestId('task-t-1');
    expect(screen.getByTestId('repair-tasks-invoiced-note')).toBeInTheDocument();
    expect(screen.getByTestId('job-parts-invoiced-note')).toBeInTheDocument();
    expect(screen.queryByTestId('add-task-button')).toBeNull();
    expect(screen.queryByTestId('add-part-button')).toBeNull();
  });

  it.each(['closed', 'cancelled', 'deleted'])('does not offer "Edit intake details" on a %s job', async (status) => {
    mockedGetJob.mockResolvedValue(makeJob({ status }));
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
    renderJob();
    await screen.findByText('J-000001');
    expect(screen.queryByTestId('edit-intake-button')).toBeNull();
  });
});

describe('JobDetailPage — dialogs keep their input when the call fails', () => {
  it('keeps the cancel dialog open with the typed reason and shows the server error inside it', async () => {
    mockedGetJob.mockResolvedValue(makeJob({ status: 'checked_in' }));
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
    mockedTransition.mockRejectedValueOnce(new ApiError({ status: 403, title: 'Your role may not cancel jobs.' }));
    renderJob();
    await screen.findByText('J-000001');

    await userEvent.click(screen.getByTestId('transition-cancelled'));
    await userEvent.type(await screen.findByTestId('transition-reason-input'), 'Customer left');
    await userEvent.click(screen.getByTestId('confirm-transition-submit'));

    const failure = await screen.findByTestId('confirm-transition-error');
    expect(failure).toHaveTextContent('Your role may not cancel jobs.');
    expect(screen.getByRole('dialog')).toContainElement(failure);
    expect(screen.getByTestId('transition-reason-input')).toHaveValue('Customer left');
    expect(screen.queryByTestId('job-error')).toBeNull();

    mockedTransition.mockResolvedValueOnce(makeJob({ status: 'cancelled' }));
    await userEvent.click(screen.getByTestId('confirm-transition-submit'));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(mockedTransition).toHaveBeenLastCalledWith('j-1', { targetStatus: 'cancelled', reason: 'Customer left' });
  });

  it('closes the dialog and reloads on a concurrency 409', async () => {
    mockedGetJob.mockResolvedValue(makeJob({ status: 'checked_in' }));
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
    mockedTransition.mockRejectedValue(new ApiError({ status: 409, title: 'This job was updated by someone else. Please refresh and try again.' }));
    renderJob();
    await screen.findByText('J-000001');
    await userEvent.click(screen.getByTestId('transition-cancelled'));
    await userEvent.type(await screen.findByTestId('transition-reason-input'), 'Customer left');
    await userEvent.click(screen.getByTestId('confirm-transition-submit'));
    expect(await screen.findByTestId('conflict-notice')).toHaveTextContent('This job was updated by someone else. Refreshing…');
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  it('keeps the intake form open and shows a business 409 verbatim', async () => {
    const message = 'This job is closed and its intake details can no longer be edited.';
    mockedGetJob.mockResolvedValue(makeJob({ status: 'completed' }));
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
    mockedUpdateIntake.mockRejectedValue(new ApiError({ status: 409, title: message }));
    renderJob();
    await screen.findByText('J-000001');
    await userEvent.click(screen.getByTestId('edit-intake-button'));
    await userEvent.click(await screen.findByRole('button', { name: /save/i }));
    expect(await screen.findByTestId('edit-intake-form')).toHaveTextContent(message);
    expect(screen.queryByTestId('conflict-notice')).toBeNull();
    await waitFor(() => expect(mockedGetJob).toHaveBeenCalledTimes(2));
  });
});

describe('JobDetailPage — technician view (D3, D4, R7)', () => {
  function arrangeMechanicJob(overrides: Partial<JobDto> = {}) {
    signInAs('mechanic');
    mockedGetJob.mockResolvedValue(
      makeJob({ status: 'approved', customerDisplayName: 'Amir', vehicleDisplay: 'Toyota Corolla', ...overrides }),
    );
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
  }

  it('names the job from the job DTO: first name only, no phone, no customer link, no customer request', async () => {
    arrangeMechanicJob();
    renderJob();
    await screen.findByText('J-000001');
    expect(screen.getByRole('heading', { level: 1 })).toHaveTextContent('Toyota Corolla');
    expect(screen.getByTestId('job-customer-name')).toHaveTextContent(/^Amir$/);
    expect(mockedGetCustomerDetail).not.toHaveBeenCalled();
    expect(screen.queryByRole('link', { name: /Amir/ })).toBeNull();
    expect(document.body.textContent).not.toMatch(/Haddad|\+961/);
  });

  it('hides the estimate section, the Money card, the quote progress and the invoices panel', async () => {
    arrangeMechanicJob();
    renderJob();
    await screen.findByText('J-000001');
    expect(screen.queryByTestId('estimate-section')).toBeNull();
    expect(screen.queryByText('Money')).toBeNull();
    expect(screen.queryByText('Quote progress')).toBeNull();
    expect(screen.queryByTestId('job-invoices-panel')).toBeNull();
    expect(mockedListEstimates).not.toHaveBeenCalled();
    // The work sections remain.
    expect(await screen.findByTestId('repair-tasks-section')).toBeInTheDocument();
    expect(screen.getByTestId('job-parts-section')).toBeInTheDocument();
  });

  it('offers the work-stage move (D2) but never cancel, delete, estimate or close moves', async () => {
    arrangeMechanicJob({ status: 'approved' });
    renderJob();
    await screen.findByText('J-000001');
    expect(screen.getByTestId('transition-in_progress')).toBeInTheDocument();
    expect(screen.queryByTestId('transition-cancelled')).toBeNull();
    expect(screen.queryByTestId('transition-deleted')).toBeNull();
    cleanup();

    arrangeMechanicJob({ status: 'in_progress' });
    renderJob();
    await screen.findByText('J-000001');
    expect(await screen.findByTestId('transition-completed')).toBeInTheDocument();
    cleanup();

    arrangeMechanicJob({ status: 'checked_in' });
    renderJob();
    await screen.findByText('J-000001');
    expect(screen.queryByTestId(/^transition-/)).toBeNull();
  });

  it('shows the existing not-found state for a job that is not assigned to them (404)', async () => {
    signInAs('mechanic');
    mockedGetJob.mockRejectedValue(new ApiError({ status: 404, title: 'Not found.' }));
    renderJob();
    expect(await screen.findByTestId('job-not-found')).toBeInTheDocument();
    expect(mockedGetCustomerDetail).not.toHaveBeenCalled();
  });

  it('shows the job DTO mechanic names for technicians missing from the active list, not "Assigned technician" (R7)', async () => {
    signInAs('manager');
    mockedListMechanics.mockResolvedValue(MECHANICS);
    mockedGetJob.mockResolvedValue(
      makeJob({
        primaryMechanicId: 'gone-1', primaryMechanicName: 'Rami Haddad',
        secondaryMechanicId: 'm-1', secondaryMechanicName: 'Ahmed Hassan',
      }),
    );
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
    renderJob();
    await screen.findByText('J-000001');
    await waitFor(() => expect(screen.getByTestId('job-technicians')).toHaveTextContent('Tech: Rami Haddad + Ahmed Hassan'));
    expect(screen.getByTestId('job-technicians').textContent).not.toContain('Assigned technician');
  });
});

describe('JobDetailPage — role matrix for job moves (D1, D2, D9)', () => {
  function arrange(status: string) {
    mockedGetJob.mockResolvedValue(makeJob({ status }));
    mockedGetHistory.mockResolvedValue(NO_HISTORY);
    mockedGetCustomerDetail.mockResolvedValue(CUSTOMER_DETAIL);
    mockedListInvoices.mockResolvedValue([makeListItem({ status: 'paid', balanceDue: 0, totalPaid: 235 })]);
  }

  async function movesFor(role: string, status: string): Promise<string[]> {
    signInAs(role);
    arrange(status);
    renderJob();
    await screen.findByText('J-000001');
    // Let the invoice list settle so "Close" is not merely blocked for lack of data.
    if (role !== 'mechanic') await waitFor(() => expect(mockedListInvoices).toHaveBeenCalled());
    await new Promise((r) => setTimeout(r, 0));
    const ids = screen
      .queryAllByTestId(/^transition-(?!.*hint)/)
      .map((el) => el.getAttribute('data-testid')!.replace('transition-', ''));
    cleanup();
    vi.clearAllMocks();
    mockedListEstimates.mockResolvedValue([]);
    mockedListTasks.mockResolvedValue([]);
    mockedListParts.mockResolvedValue([]);
    mockedListMechanics.mockResolvedValue(MECHANICS);
    return ids.sort();
  }

  it('checked_in: office moves for owner/manager/advisor; delete only the owner; cancel owner+manager; accountant and mechanic none', async () => {
    expect(await movesFor('owner', 'checked_in')).toEqual(['cancelled', 'deleted', 'estimate_pending']);
    expect(await movesFor('manager', 'checked_in')).toEqual(['cancelled', 'estimate_pending']);
    expect(await movesFor('advisor', 'checked_in')).toEqual(['estimate_pending']);
    expect(await movesFor('accountant', 'checked_in')).toEqual([]);
    expect(await movesFor('mechanic', 'checked_in')).toEqual([]);
  });

  it('approved -> in_progress and in_progress -> completed: owner, manager, mechanic; not advisor or accountant', async () => {
    expect(await movesFor('owner', 'approved')).toContain('in_progress');
    expect(await movesFor('manager', 'approved')).toContain('in_progress');
    expect(await movesFor('mechanic', 'approved')).toEqual(['in_progress']);
    expect(await movesFor('advisor', 'approved')).not.toContain('in_progress');
    expect(await movesFor('accountant', 'approved')).toEqual([]);

    expect(await movesFor('manager', 'in_progress')).toContain('completed');
    expect(await movesFor('mechanic', 'in_progress')).toEqual(['completed']);
    expect(await movesFor('advisor', 'in_progress')).not.toContain('completed');
    expect(await movesFor('accountant', 'in_progress')).toEqual([]);
  });

  it('invoiced -> closed: owner, manager, advisor; the accountant (and mechanic) are not offered Close', async () => {
    for (const role of ['owner', 'manager', 'advisor']) {
      expect(await movesFor(role, 'invoiced')).toEqual(['closed']);
    }
    expect(await movesFor('accountant', 'invoiced')).toEqual([]);
    expect(await movesFor('mechanic', 'invoiced')).toEqual([]);
  });

  it('the accountant is offered no mutating control on the job page at all', async () => {
    signInAs('accountant');
    arrange('completed');
    renderJob();
    await screen.findByText('J-000001');
    expect(screen.queryByTestId('create-invoice-button')).toBeNull();
    expect(screen.queryByTestId('edit-intake-button')).toBeNull();
    expect(screen.queryByTestId(/^transition-/)).toBeNull();
    expect(screen.queryByTestId('add-task-button')).toBeNull();
    expect(screen.queryByTestId('add-part-button')).toBeNull();
    // Reads stay: the estimate section and the Money card are visible.
    expect(await screen.findByTestId('estimate-section')).toBeInTheDocument();
    expect(screen.getByText('Money')).toBeInTheDocument();
  });
});
