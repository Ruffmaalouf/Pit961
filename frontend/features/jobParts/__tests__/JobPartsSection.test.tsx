import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { JobPartsSection, jobPartLifecyclePosition } from '@/features/jobParts/JobPartsSection';
import { signInAs } from '@/lib/test-utils';
import { ApiError } from '@/services/apiClient';
import { resetAuthStore } from '@/stores/authStore';
import { useGarageStore } from '@/stores/garageStore';
import type { JobPartDto } from '@/types/api';

vi.mock('@/features/jobParts/api', () => ({
  listJobPartsByJob: vi.fn(),
  createJobPart: vi.fn(),
  updateJobPart: vi.fn(),
  transitionJobPartStatus: vi.fn(),
}));

import * as jobPartsApi from '@/features/jobParts/api';

const mockedList = vi.mocked(jobPartsApi.listJobPartsByJob);
const mockedCreate = vi.mocked(jobPartsApi.createJobPart);
const mockedUpdate = vi.mocked(jobPartsApi.updateJobPart);
const mockedTransition = vi.mocked(jobPartsApi.transitionJobPartStatus);

function makePart(overrides: Partial<JobPartDto> = {}): JobPartDto {
  const merged = { quantity: 2, unitCost: 55 as number | null, unitPrice: 80 as number | null, ...overrides };
  return {
    lineTotal: merged.unitPrice == null ? null : Math.round(merged.quantity * merged.unitPrice * 100) / 100,
    lineCostTotal: merged.unitCost == null ? null : Math.round(merged.quantity * merged.unitCost * 100) / 100,
    id: 'p-1',
    jobId: 'j-1',
    name: 'Front control arm',
    partNumber: '31126769797',
    supplierId: null,
    supplierNameSnapshot: 'Midway Auto Parts',
    quantity: 2,
    unitCost: 55,
    unitPrice: 80,
    suppliedBy: 'garage',
    status: 'needed',
    orderedAt: null,
    expectedAt: null,
    arrivedAt: null,
    installedAt: null,
    returnDate: null,
    returnReason: null,
    issueNote: null,
    createdAt: '2026-01-01T09:00:00.000Z',
    updatedAt: '2026-01-01T09:00:00.000Z',
    ...overrides,
  };
}

function renderSection(props: Partial<Parameters<typeof JobPartsSection>[0]> = {}) {
  return render(<JobPartsSection jobId="j-1" jobStatus="in_progress" {...props} />);
}

beforeEach(() => {
  signInAs('manager');
});

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
  resetAuthStore('unauthenticated');
  useGarageStore.getState().reset();
});

describe('JobPartsSection — states', () => {
  it('shows a loading state, then each part with number, quantity, supplier and status', async () => {
    let resolve: (parts: JobPartDto[]) => void = () => {};
    mockedList.mockReturnValue(new Promise((r) => { resolve = r; }));
    renderSection();
    expect(screen.getByTestId('job-parts-loading')).toBeInTheDocument();

    resolve([makePart({ status: 'ordered', orderedAt: '2026-01-01T11:24:00.000Z' })]);
    const row = await screen.findByTestId('part-p-1');
    expect(row).toHaveTextContent('Front control arm');
    expect(row).toHaveTextContent('PN 31126769797');
    expect(row).toHaveTextContent('Qty 2');
    expect(row).toHaveTextContent('Midway Auto Parts');
    expect(screen.getByTestId('part-status-p-1')).toHaveTextContent('Ordered');
  });

  it('shows an error with retry, and recovers', async () => {
    mockedList.mockRejectedValueOnce(new ApiError({ status: 500, title: 'Parts are down.' }));
    renderSection();
    expect(await screen.findByTestId('job-parts-error')).toHaveTextContent('Parts are down.');
    mockedList.mockResolvedValueOnce([makePart()]);
    await userEvent.click(screen.getByRole('button', { name: /try again/i }));
    expect(await screen.findByTestId('part-p-1')).toBeInTheDocument();
  });

  it('shows the empty state with an add action for owner/manager/advisor only', async () => {
    mockedList.mockResolvedValue([]);
    for (const role of ['owner', 'manager', 'advisor']) {
      signInAs(role);
      renderSection();
      expect(await screen.findByTestId('job-parts-empty')).toBeInTheDocument();
      expect(screen.getByTestId('add-part-button')).toBeInTheDocument();
      cleanup();
    }
    for (const role of ['mechanic', 'accountant']) {
      signInAs(role);
      renderSection();
      expect(await screen.findByTestId('job-parts-empty')).toBeInTheDocument();
      expect(screen.queryByTestId('add-part-button')).toBeNull();
      cleanup();
    }
  });

  it.each(['checked_in', 'estimate_pending', 'awaiting_approval'])('is locked while the job is %s', async (jobStatus) => {
    mockedList.mockResolvedValue([makePart()]);
    renderSection({ jobStatus });
    expect(await screen.findByTestId('job-parts-locked')).toHaveTextContent('Parts unlock once the job is approved');
    await screen.findByTestId('part-p-1');
    expect(screen.queryByTestId('add-part-button')).toBeNull();
    expect(screen.queryByTestId(/^part-action-/)).toBeNull();
    expect(screen.queryByTestId(/^edit-part-/)).toBeNull();
  });

  it('explains that a deleted job is no longer active', async () => {
    mockedList.mockResolvedValue([]);
    renderSection({ jobStatus: 'deleted' });
    expect(await screen.findByTestId('job-parts-locked')).toHaveTextContent('This job is no longer active');
  });
});

describe('JobPartsSection — lifecycle display', () => {
  it('marks the current step on the main path', async () => {
    mockedList.mockResolvedValue([makePart({ status: 'arrived', orderedAt: '2026-01-01T11:24:00.000Z', arrivedAt: '2026-01-01T14:05:00.000Z' })]);
    renderSection();
    const steps = within(await screen.findByTestId('part-lifecycle-p-1')).getAllByRole('listitem');
    expect(steps.map((s) => s.textContent?.replace(/[\d:—APM\s]+$/, ''))).toEqual([
      'Needed', 'Searching', 'Ordered', 'Arrived', 'Installed',
    ]);
    expect(steps[3]).toHaveAttribute('aria-current', 'step');
    expect(steps[3]).toHaveClass('is-current');
    expect(steps[2]).toHaveClass('is-reached');
    expect(steps[4]).not.toHaveClass('is-reached');
    expect(screen.queryByTestId('part-branch-p-1')).toBeNull();
  });

  it('shows returned and issue states as branches, with the reason / note', async () => {
    mockedList.mockResolvedValue([
      makePart({ id: 'p-1', status: 'returned', installedAt: '2026-01-01T15:00:00.000Z', returnDate: '2026-01-02', returnReason: 'Wrong side', createdAt: '2026-01-01T09:00:00.000Z' }),
      makePart({ id: 'p-2', status: 'issue_damaged', issueNote: 'Cracked housing', createdAt: '2026-01-01T09:01:00.000Z' }),
    ]);
    renderSection();
    expect(await screen.findByTestId('part-branch-p-1')).toHaveTextContent('Returned');
    expect(screen.getByTestId('part-return-reason-p-1')).toHaveTextContent('Returned 2026-01-02: Wrong side');
    expect(screen.getByTestId('part-status-p-2')).toHaveTextContent('Damaged');
    expect(screen.getByTestId('part-issue-note-p-2')).toHaveTextContent('Issue: Cracked housing');
    expect(screen.getByTestId('part-branch-p-2')).toHaveTextContent('Damaged');
  });

  it('places branch states after the last real step', () => {
    expect(jobPartLifecyclePosition({ status: 'returned', arrivedAt: 'x', installedAt: 'y' })).toBe(4);
    expect(jobPartLifecyclePosition({ status: 'returned', arrivedAt: 'x', installedAt: null })).toBe(3);
    expect(jobPartLifecyclePosition({ status: 'issue_wrong_part', arrivedAt: null, installedAt: null })).toBe(2);
    expect(jobPartLifecyclePosition({ status: 'issue_damaged', arrivedAt: 'x', installedAt: null })).toBe(3);
    expect(jobPartLifecyclePosition({ status: 'searching', arrivedAt: null, installedAt: null })).toBe(1);
  });
});

describe('JobPartsSection — price visibility', () => {
  it.each([
    ['owner', true, true],
    ['manager', true, true],
    ['accountant', true, true],
    ['advisor', false, true],
    ['mechanic', false, false],
  ])('%s: cost shown=%s, selling price shown=%s', async (role, cost, price) => {
    signInAs(role);
    mockedList.mockResolvedValue([makePart()]);
    renderSection();
    await screen.findByTestId('part-p-1');
    if (cost) expect(screen.getByTestId('part-cost-p-1')).toHaveTextContent('$110.00');
    else expect(screen.queryByTestId('part-cost-p-1')).toBeNull();
    if (price) expect(screen.getByTestId('part-price-p-1')).toHaveTextContent('$160.00');
    else expect(screen.queryByTestId('part-price-p-1')).toBeNull();
    if (role === 'mechanic') expect(screen.getByTestId('job-parts-section').textContent).not.toMatch(/\$/);
  });
});

describe('JobPartsSection — role matrix for transitions', () => {
  it.each(['owner', 'manager', 'advisor'])('%s gets the sourcing moves from needed (D10)', async (role) => {
    signInAs(role);
    mockedList.mockResolvedValue([makePart({ status: 'needed' })]);
    renderSection();
    expect(await screen.findByTestId('part-action-p-1-searching')).toHaveTextContent('Start search');
    expect(screen.getByTestId('part-action-p-1-ordered')).toHaveTextContent('Mark ordered');
  });

  it.each(['mechanic', 'accountant'])('%s gets no sourcing move from needed', async (role) => {
    signInAs(role);
    mockedList.mockResolvedValue([makePart({ status: 'needed' })]);
    renderSection();
    await screen.findByTestId('part-p-1');
    expect(screen.queryByTestId(/^part-action-/)).toBeNull();
  });

  it('marking arrived is owner/manager/advisor; a mechanic can only flag an ordered part', async () => {
    for (const role of ['owner', 'manager', 'advisor']) {
      signInAs(role);
      mockedList.mockResolvedValue([makePart({ status: 'ordered' })]);
      renderSection();
      expect(await screen.findByTestId('part-action-p-1-arrived')).toBeInTheDocument();
      cleanup();
    }
    signInAs('mechanic');
    mockedList.mockResolvedValue([makePart({ status: 'ordered' })]);
    renderSection();
    await screen.findByTestId('part-p-1');
    expect(screen.queryByTestId('part-action-p-1-arrived')).toBeNull();
    expect(screen.getByTestId('part-action-p-1-issue_damaged')).toBeInTheDocument();
  });

  it('installed is owner/manager/mechanic only: an advisor can flag an arrived part but not install it (D10)', async () => {
    mockedList.mockResolvedValue([makePart({ status: 'arrived' })]);
    for (const role of ['owner', 'manager', 'mechanic']) {
      signInAs(role);
      renderSection();
      expect(await screen.findByTestId('part-action-p-1-installed')).toBeInTheDocument();
      cleanup();
    }
    signInAs('advisor');
    renderSection();
    await screen.findByTestId('part-p-1');
    expect(screen.queryByTestId('part-action-p-1-installed')).toBeNull();
    expect(screen.queryByTestId('part-action-p-1-returned')).toBeNull();
    expect(screen.getByTestId('part-action-p-1-issue_wrong_part')).toBeInTheDocument();
    expect(screen.getByTestId('part-action-p-1-issue_damaged')).toBeInTheDocument();
  });

  it('the accountant is view-only: no transition, add or edit control on any part', async () => {
    signInAs('accountant');
    mockedList.mockResolvedValue([makePart({ status: 'arrived' }), makePart({ id: 'p-2', status: 'ordered' })]);
    renderSection();
    await screen.findByTestId('part-p-1');
    expect(screen.queryByTestId(/^part-action-/)).toBeNull();
    expect(screen.queryByTestId('add-part-button')).toBeNull();
    expect(screen.queryByTestId(/^edit-part-/)).toBeNull();
  });

  it('shows "Cost not set" on a saved zero-cost part only to roles that can see part cost', async () => {
    mockedList.mockResolvedValue([makePart({ unitCost: 0 })]);
    for (const role of ['owner', 'manager', 'accountant']) {
      signInAs(role);
      renderSection();
      expect(await screen.findByTestId('cost-not-set-p-1')).toHaveTextContent('Cost not set');
      cleanup();
    }
    mockedList.mockResolvedValue([makePart({ unitCost: null })]);
    for (const role of ['advisor', 'mechanic']) {
      signInAs(role);
      renderSection();
      await screen.findByTestId('part-p-1');
      expect(screen.queryByTestId('cost-not-set-p-1')).toBeNull();
      cleanup();
    }
    mockedList.mockResolvedValue([makePart({ unitCost: 55 })]);
    signInAs('owner');
    renderSection();
    await screen.findByTestId('part-p-1');
    expect(screen.queryByTestId('cost-not-set-p-1')).toBeNull();
  });

  it('advisor can edit but accountant and mechanic cannot', async () => {
    mockedList.mockResolvedValue([makePart()]);
    signInAs('advisor');
    renderSection();
    expect(await screen.findByTestId('edit-part-p-1')).toBeInTheDocument();
    cleanup();
    for (const role of ['accountant', 'mechanic']) {
      signInAs(role);
      renderSection();
      await screen.findByTestId('part-p-1');
      expect(screen.queryByTestId('edit-part-p-1')).toBeNull();
      cleanup();
    }
  });

  it('a mechanic can install or flag an arrived part but not return it', async () => {
    signInAs('mechanic');
    mockedList.mockResolvedValue([makePart({ status: 'arrived' })]);
    renderSection();
    expect(await screen.findByTestId('part-action-p-1-installed')).toBeInTheDocument();
    expect(screen.getByTestId('part-action-p-1-issue_wrong_part')).toBeInTheDocument();
    expect(screen.getByTestId('part-action-p-1-issue_damaged')).toBeInTheDocument();
    expect(screen.queryByTestId('part-action-p-1-returned')).toBeNull();
  });

  it('a mechanic cannot resolve an issue state; a manager can', async () => {
    mockedList.mockResolvedValue([makePart({ status: 'issue_wrong_part' })]);
    signInAs('mechanic');
    renderSection();
    await screen.findByTestId('part-p-1');
    expect(screen.queryByTestId(/^part-action-/)).toBeNull();
    cleanup();

    signInAs('manager');
    renderSection();
    expect(await screen.findByTestId('part-action-p-1-searching')).toHaveTextContent('Search again');
    expect(screen.getByTestId('part-action-p-1-ordered')).toHaveTextContent('Re-order');
  });

  it('offers nothing for a returned part', async () => {
    signInAs('owner');
    mockedList.mockResolvedValue([makePart({ status: 'returned', returnReason: 'x' })]);
    renderSection();
    await screen.findByTestId('part-p-1');
    expect(screen.queryByTestId(/^part-action-/)).toBeNull();
  });
});

describe('JobPartsSection — transitions', () => {
  it.each([
    ['needed', 'searching', 'Searching'],
    ['needed', 'ordered', 'Ordered'],
    ['searching', 'ordered', 'Ordered'],
    ['ordered', 'arrived', 'Arrived'],
    ['arrived', 'installed', 'Installed'],
    ['issue_damaged', 'ordered', 'Ordered'],
  ])('from %s to %s calls the API (no reason/note) and replaces the row', async (from, target, label) => {
    mockedList.mockResolvedValue([makePart({ status: from })]);
    mockedTransition.mockResolvedValue(makePart({ status: target }));
    renderSection();

    await userEvent.click(await screen.findByTestId(`part-action-p-1-${target}`));
    expect(mockedTransition).toHaveBeenCalledWith('p-1', { targetStatus: target, returnReason: null, issueNote: null });
    await waitFor(() => expect(screen.getByTestId('part-status-p-1')).toHaveTextContent(label));
    expect(screen.getByTestId('job-parts-announcer')).toHaveTextContent(`Front control arm: ${label}`);
    expect(mockedList).toHaveBeenCalledTimes(1);
  });

  it('requires a reason before returning a part, then sends it', async () => {
    mockedList.mockResolvedValue([makePart({ status: 'installed' })]);
    mockedTransition.mockResolvedValue(makePart({ status: 'returned', returnReason: 'Wrong side', returnDate: '2026-01-02' }));
    renderSection();

    await userEvent.click(await screen.findByTestId('part-action-p-1-returned'));
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByTestId('confirm-part-transition'));
    expect(await within(dialog).findByText('Enter why the part is being returned.')).toBeInTheDocument();
    expect(mockedTransition).not.toHaveBeenCalled();

    await userEvent.type(within(dialog).getByTestId('part-return-reason-input'), '  Wrong side ');
    await userEvent.click(within(dialog).getByTestId('confirm-part-transition'));
    await waitFor(() =>
      expect(mockedTransition).toHaveBeenCalledWith('p-1', { targetStatus: 'returned', returnReason: 'Wrong side', issueNote: null }),
    );
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(await screen.findByTestId('part-return-reason-p-1')).toHaveTextContent('Wrong side');
  });

  it('collects an optional note when flagging a wrong part', async () => {
    signInAs('mechanic');
    mockedList.mockResolvedValue([makePart({ status: 'ordered' })]);
    mockedTransition.mockResolvedValue(makePart({ status: 'issue_wrong_part', issueNote: 'Left-hand drive part' }));
    renderSection();

    await userEvent.click(await screen.findByTestId('part-action-p-1-issue_wrong_part'));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByTestId('part-issue-note-input'), 'Left-hand drive part');
    await userEvent.click(within(dialog).getByTestId('confirm-part-transition'));

    await waitFor(() =>
      expect(mockedTransition).toHaveBeenCalledWith('p-1', {
        targetStatus: 'issue_wrong_part',
        returnReason: null,
        issueNote: 'Left-hand drive part',
      }),
    );
    expect(await screen.findByTestId('part-issue-note-p-1')).toHaveTextContent('Left-hand drive part');
  });

  it('on a 409 says someone else changed it, reloads, and tells the page', async () => {
    const onConflict = vi.fn();
    mockedList.mockResolvedValueOnce([makePart()]).mockResolvedValueOnce([makePart({ status: 'ordered' })]);
    mockedTransition.mockRejectedValue(new ApiError({ status: 409, title: 'Conflict' }));
    renderSection({ onConflict });

    await userEvent.click(await screen.findByTestId('part-action-p-1-searching'));
    expect(await screen.findByTestId('job-parts-notice')).toHaveTextContent('This part was updated by someone else. Refreshing…');
    await waitFor(() => expect(mockedList).toHaveBeenCalledTimes(2));
    await waitFor(() => expect(screen.getByTestId('part-status-p-1')).toHaveTextContent('Ordered'));
    expect(onConflict).toHaveBeenCalledTimes(1);
  });

  it.each([
    [403, 'Your role cannot return parts.'],
    [400, 'A ReturnReason is required to transition a part to "returned".'],
  ])('surfaces a %s title in the section banner', async (status, title) => {
    mockedList.mockResolvedValue([makePart({ status: 'ordered' })]);
    mockedTransition.mockRejectedValue(new ApiError({ status, title }));
    renderSection();

    await userEvent.click(await screen.findByTestId('part-action-p-1-arrived'));
    expect(await screen.findByTestId('job-parts-action-error')).toHaveTextContent(title);
    expect(screen.getByTestId('part-status-p-1')).toHaveTextContent('Ordered');
  });
});

describe('JobPartsSection — add / edit', () => {
  it('adds a part with every create field and appends the server row', async () => {
    mockedList.mockResolvedValue([]);
    mockedCreate.mockResolvedValue(makePart({ id: 'p-9', name: 'Brake pads' }));
    renderSection();

    await userEvent.click(await screen.findByTestId('add-part-button'));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByTestId('part-name-input'), 'Brake pads');
    await userEvent.type(within(dialog).getByTestId('part-number-input'), 'BP-1');
    const qty = within(dialog).getByTestId('part-quantity-input');
    await userEvent.clear(qty);
    await userEvent.type(qty, '2');
    const cost = within(dialog).getByTestId('part-unit-cost-input');
    await userEvent.clear(cost);
    await userEvent.type(cost, '20.5');
    const price = within(dialog).getByTestId('part-unit-price-input');
    await userEvent.clear(price);
    await userEvent.type(price, '45');
    await userEvent.type(within(dialog).getByTestId('part-supplier-input'), 'Midway');
    await userEvent.selectOptions(within(dialog).getByTestId('part-supplied-by-select'), 'customer');
    await userEvent.click(within(dialog).getByTestId('part-form-submit'));

    await waitFor(() =>
      expect(mockedCreate).toHaveBeenCalledWith({
        jobId: 'j-1',
        name: 'Brake pads',
        partNumber: 'BP-1',
        quantity: 2,
        unitCost: 20.5,
        unitPrice: 45,
        supplierId: null,
        supplierNameSnapshot: 'Midway',
        suppliedBy: 'customer',
      }),
    );
    expect(await screen.findByTestId('part-p-9')).toHaveTextContent('Brake pads');
  });

  it('validates quantity > 0 and non-negative prices before calling the API', async () => {
    mockedList.mockResolvedValue([]);
    renderSection();
    await userEvent.click(await screen.findByTestId('add-part-button'));
    const dialog = await screen.findByRole('dialog');
    const qty = within(dialog).getByTestId('part-quantity-input');
    await userEvent.clear(qty);
    await userEvent.type(qty, '0');
    const cost = within(dialog).getByTestId('part-unit-cost-input');
    await userEvent.clear(cost);
    await userEvent.type(cost, '-1');
    await userEvent.click(within(dialog).getByTestId('part-form-submit'));

    expect(await within(dialog).findByText('Enter a part name.')).toBeInTheDocument();
    expect(within(dialog).getByText('Quantity must be greater than zero.')).toBeInTheDocument();
    expect(within(dialog).getByText('Cost price must be zero or more.')).toBeInTheDocument();
    expect(mockedCreate).not.toHaveBeenCalled();
  });

  it('an advisor never sees the cost field; a new part is sent with cost 0', async () => {
    signInAs('advisor');
    mockedList.mockResolvedValue([]);
    mockedCreate.mockResolvedValue(makePart({ id: 'p-9' }));
    renderSection();
    await userEvent.click(await screen.findByTestId('add-part-button'));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).queryByTestId('part-unit-cost-input')).toBeNull();
    expect(within(dialog).getByTestId('part-cost-hidden-note')).toBeInTheDocument();
    await userEvent.type(within(dialog).getByTestId('part-name-input'), 'Wiper blades');
    await userEvent.click(within(dialog).getByTestId('part-form-submit'));
    await waitFor(() => expect(mockedCreate).toHaveBeenCalled());
    expect(mockedCreate.mock.calls[0][0].unitCost).toBe(0);
  });

  it('an advisor editing a part (cost redacted to null) sends no real cost — only the 0 placeholder the server ignores', async () => {
    signInAs('advisor');
    mockedList.mockResolvedValue([makePart({ unitCost: null })]);
    mockedUpdate.mockResolvedValue(makePart({ quantity: 4 }));
    renderSection();
    await userEvent.click(await screen.findByTestId('edit-part-p-1'));
    const dialog = await screen.findByRole('dialog');
    const qty = within(dialog).getByTestId('part-quantity-input');
    await userEvent.clear(qty);
    await userEvent.type(qty, '4');
    await userEvent.click(within(dialog).getByTestId('part-form-submit'));

    await waitFor(() =>
      expect(mockedUpdate).toHaveBeenCalledWith('p-1', {
        name: 'Front control arm',
        partNumber: '31126769797',
        quantity: 4,
        unitCost: 0,
        unitPrice: 80,
      }),
    );
    await waitFor(() => expect(screen.getByTestId('part-p-1')).toHaveTextContent('Qty 4'));
  });

  it('shows the server title in the form on a 403 and keeps the form open with the typed input on a concurrency 409 (R6)', async () => {
    mockedList.mockResolvedValue([makePart()]);
    mockedUpdate.mockRejectedValueOnce(new ApiError({ status: 403, title: 'Forbidden for this role.' }));
    renderSection();
    await userEvent.click(await screen.findByTestId('edit-part-p-1'));
    let dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByTestId('part-form-submit'));
    expect(await within(dialog).findByTestId('form-error-banner')).toHaveTextContent('Forbidden for this role.');

    mockedUpdate.mockRejectedValueOnce(new ApiError({ status: 409, title: 'Conflict' }));
    dialog = screen.getByRole('dialog');
    const nameInput = within(dialog).getByTestId('part-name-input');
    await userEvent.clear(nameInput);
    await userEvent.type(nameInput, 'Typed name');
    await userEvent.click(within(dialog).getByTestId('part-form-submit'));
    expect(await within(dialog).findByTestId('form-error-banner')).toHaveTextContent(/updated by someone else/);
    // The dialog is still open and the typed input survived the refresh behind it.
    expect(screen.getByRole('dialog')).toBeInTheDocument();
    expect(within(screen.getByRole('dialog')).getByTestId('part-name-input')).toHaveValue('Typed name');
    await waitFor(() => expect(mockedList).toHaveBeenCalledTimes(2));
  });
});

describe('JobPartsSection — server-redacted money', () => {
  it('advisor payload (unitCost null): shows the selling price, no cost, no NaN', async () => {
    signInAs('advisor');
    mockedList.mockResolvedValue([makePart({ unitCost: null })]);
    renderSection();
    await screen.findByTestId('part-p-1');
    expect(screen.queryByTestId('part-cost-p-1')).toBeNull();
    expect(screen.getByTestId('part-price-p-1')).toHaveTextContent('$160.00');
    expect(screen.getByTestId('job-parts-section').textContent).not.toMatch(/NaN|\$0\.00/);
  });

  it('mechanic payload (unitCost and unitPrice null): renders the part without any money', async () => {
    signInAs('mechanic');
    mockedList.mockResolvedValue([makePart({ unitCost: null, unitPrice: null })]);
    renderSection();
    const row = await screen.findByTestId('part-p-1');
    expect(row).toHaveTextContent('Front control arm');
    expect(screen.getByTestId('job-parts-section').textContent).not.toMatch(/NaN|\$/);
  });

  it('never shows a figure for a null cost or price even to a role that normally sees them', async () => {
    signInAs('manager');
    mockedList.mockResolvedValue([makePart({ unitCost: null, unitPrice: null })]);
    renderSection();
    await screen.findByTestId('part-p-1');
    expect(screen.queryByTestId('part-cost-p-1')).toBeNull();
    expect(screen.queryByTestId('part-price-p-1')).toBeNull();
    expect(screen.getByTestId('job-parts-section').textContent).not.toMatch(/NaN|\$/);
  });
});

describe('JobPartsSection — invoiced and closed jobs', () => {
  it.each(['invoiced', 'closed'])('on a %s job hides add/edit and every transition except Return', async (jobStatus) => {
    mockedList.mockResolvedValue([makePart({ status: 'installed', installedAt: '2026-01-02T09:00:00.000Z', arrivedAt: '2026-01-02T08:00:00.000Z' })]);
    renderSection({ jobStatus });

    expect(await screen.findByTestId('part-p-1')).toBeInTheDocument();
    expect(screen.getByTestId('job-parts-invoiced-note')).toHaveTextContent(
      'This job has been invoiced — tasks and parts are locked',
    );
    expect(screen.queryByTestId('add-part-button')).toBeNull();
    expect(screen.queryByTestId('edit-part-p-1')).toBeNull();
    const actions = screen.queryAllByTestId(/^part-action-p-1-/).map((el) => el.getAttribute('data-testid'));
    expect(actions).toEqual(['part-action-p-1-returned']);
  });

  it('keeps Return manager/owner only on a locked job and offers nothing to a mechanic', async () => {
    signInAs('mechanic');
    mockedList.mockResolvedValue([makePart({ status: 'installed', installedAt: '2026-01-02T09:00:00.000Z', arrivedAt: '2026-01-02T08:00:00.000Z' })]);
    renderSection({ jobStatus: 'invoiced' });
    await screen.findByTestId('part-p-1');
    expect(screen.queryAllByTestId(/^part-action-p-1-/)).toHaveLength(0);
  });

  it('can still return a part on an invoiced job', async () => {
    mockedList.mockResolvedValue([makePart({ status: 'installed', installedAt: '2026-01-02T09:00:00.000Z', arrivedAt: '2026-01-02T08:00:00.000Z' })]);
    mockedTransition.mockResolvedValue(makePart({ status: 'returned', returnReason: 'Faulty' }));
    renderSection({ jobStatus: 'invoiced' });
    await userEvent.click(await screen.findByTestId('part-action-p-1-returned'));
    await userEvent.type(await screen.findByTestId('part-return-reason-input'), 'Faulty');
    await userEvent.click(screen.getByTestId('confirm-part-transition'));
    await waitFor(() => expect(mockedTransition).toHaveBeenCalledWith('p-1', { targetStatus: 'returned', returnReason: 'Faulty', issueNote: null }));
  });
});

describe('JobPartsSection — 409 wording and dialog failures', () => {
  it('shows a business 409 verbatim, not "updated by someone else"', async () => {
    const message = 'This job has been invoiced, so its tasks and parts can no longer be changed.';
    const onConflict = vi.fn();
    mockedList.mockResolvedValue([makePart()]);
    mockedTransition.mockRejectedValue(new ApiError({ status: 409, title: message }));
    renderSection({ onConflict });
    await userEvent.click(await screen.findByTestId('part-action-p-1-searching'));
    const notice = await screen.findByTestId('job-parts-notice');
    expect(notice).toHaveTextContent(message);
    expect(notice).not.toHaveTextContent(/someone else/i);
    await waitFor(() => expect(mockedList).toHaveBeenCalledTimes(2));
    expect(onConflict).toHaveBeenCalledTimes(1);
  });

  it('keeps the return dialog open with the typed reason and the error inside it when the call fails', async () => {
    mockedList.mockResolvedValue([makePart({ status: 'arrived', arrivedAt: '2026-01-01T12:00:00.000Z' })]);
    mockedTransition.mockRejectedValueOnce(new ApiError({ status: 400, title: 'The return window has closed.' }));
    renderSection();

    await userEvent.click(await screen.findByTestId('part-action-p-1-returned'));
    await userEvent.type(await screen.findByTestId('part-return-reason-input'), 'Wrong side');
    await userEvent.click(screen.getByTestId('confirm-part-transition'));

    const failure = await screen.findByTestId('part-transition-error');
    expect(failure).toHaveTextContent('The return window has closed.');
    expect(screen.getByRole('dialog')).toContainElement(failure);
    expect(screen.getByTestId('part-return-reason-input')).toHaveValue('Wrong side');
    expect(screen.queryByTestId('job-parts-action-error')).toBeNull();

    mockedTransition.mockResolvedValueOnce(makePart({ status: 'returned', returnReason: 'Wrong side' }));
    await userEvent.click(screen.getByTestId('confirm-part-transition'));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(screen.getByTestId('part-status-p-1')).toHaveTextContent('Returned');
  });

  it('keeps the issue-note dialog open on a business 409 and shows it verbatim', async () => {
    const message = 'This job has been invoiced, so its tasks and parts can no longer be changed.';
    mockedList.mockResolvedValue([makePart({ status: 'arrived', arrivedAt: '2026-01-01T12:00:00.000Z' })]);
    mockedTransition.mockRejectedValue(new ApiError({ status: 409, title: message }));
    renderSection();
    await userEvent.click(await screen.findByTestId('part-action-p-1-issue_damaged'));
    await userEvent.type(await screen.findByTestId('part-issue-note-input'), 'Cracked');
    await userEvent.click(screen.getByTestId('confirm-part-transition'));
    expect(await screen.findByTestId('part-transition-error')).toHaveTextContent(message);
    expect(screen.getByTestId('part-issue-note-input')).toHaveValue('Cracked');
  });
});

describe('JobPartsSection — garage currency', () => {
  it('formats cost and price in the garage currency', async () => {
    useGarageStore.getState().setProfile({ name: 'G', currency: 'EUR', timezone: 'Europe/Paris', discountLimitPercent: 15, estimateApprovalThreshold: 500 });
    mockedList.mockResolvedValue([makePart()]);
    renderSection();
    expect(await screen.findByTestId('part-cost-p-1')).toHaveTextContent('€110.00');
    expect(screen.getByTestId('part-price-p-1')).toHaveTextContent('€160.00');
    expect(screen.getByTestId('job-parts-section').textContent).not.toContain('$');
  });
});

describe('JobPartsSection — server line totals', () => {
  it('renders the server lineTotal (0.53) for 1.5 x 0.35, not a float product', async () => {
    signInAs('owner');
    mockedList.mockResolvedValue([makePart({ quantity: 1.5, unitCost: 0.2, unitPrice: 0.35, lineTotal: 0.53, lineCostTotal: 0.3 })]);
    renderSection();
    await screen.findByTestId('part-p-1');
    expect(screen.getByTestId('part-price-p-1')).toHaveTextContent('$0.53');
    expect(screen.getByTestId('part-cost-p-1')).toHaveTextContent('$0.30');
  });
});
