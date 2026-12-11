import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { EstimateSection } from '@/features/estimates/EstimateSection';
import { ApiError } from '@/services/apiClient';
import { resetAuthStore, useAuthStore } from '@/stores/authStore';
import { useGarageStore } from '@/stores/garageStore';
import type { AuthUser, EstimateDto } from '@/types/api';

vi.mock('@/features/estimates/api', () => ({
  listEstimatesByJob: vi.fn(),
  createEstimate: vi.fn(),
  replaceEstimateItems: vi.fn(),
  applyDiscount: vi.fn(),
  submitEstimate: vi.fn(),
  clearOwnerApproval: vi.fn(),
  recordCustomerApproval: vi.fn(),
  createEstimateRevision: vi.fn(),
}));

import * as estimatesApi from '@/features/estimates/api';

const mockedList = vi.mocked(estimatesApi.listEstimatesByJob);
const mockedCreate = vi.mocked(estimatesApi.createEstimate);
const mockedReplaceItems = vi.mocked(estimatesApi.replaceEstimateItems);
const mockedApplyDiscount = vi.mocked(estimatesApi.applyDiscount);
const mockedSubmit = vi.mocked(estimatesApi.submitEstimate);
const mockedClearOwnerApproval = vi.mocked(estimatesApi.clearOwnerApproval);
const mockedRecordCustomerApproval = vi.mocked(estimatesApi.recordCustomerApproval);
const mockedCreateRevision = vi.mocked(estimatesApi.createEstimateRevision);

function makeUser(role: string): AuthUser {
  return { id: 'u-1', garageId: 'g-1', garageName: 'Test Garage', email: 'u@example.com', name: 'Test User', role };
}

function makeEstimate(overrides: Partial<EstimateDto> = {}): EstimateDto {
  return {
    id: 'e-1',
    jobId: 'j-1',
    type: 'standard',
    parentEstimateId: null,
    revisionNumber: 1,
    status: 'draft',
    approvalMethod: null,
    approvedByName: null,
    approvedAt: null,
    sentAt: null,
    subtotal: 300,
    taxAmount: 0,
    discountAmount: 0,
    total: 300,
    approvedTotal: null,
    notes: null,
    createdAt: '2026-01-01T00:00:00.000Z',
    updatedAt: '2026-01-01T00:00:00.000Z',
    items: [
      {
        id: 'i-1',
        type: 'part',
        description: 'Brake pads',
        partNumber: null,
        quantity: 2,
        unitCost: 50,
        unitPrice: 150,
        lineTotal: 300,
        lineCostTotal: 100,
        approvalStatus: 'pending',
        sortOrder: 0,
      },
    ],
    ...overrides,
  };
}

function setRole(role: string) {
  resetAuthStore('authenticated');
  useAuthStore.getState().setUser(makeUser(role));
}

beforeEach(() => {
  // The owner sees estimate cost (D5) and can do everything; role-specific blocks override this.
  setRole('owner');
});

afterEach(() => {
  cleanup();
  useGarageStore.getState().reset();
});

describe('EstimateSection', () => {
  it('keeps the technician work list visible without financial values or quote controls', async () => {
    setRole('mechanic');
    mockedList.mockResolvedValue([makeEstimate()]);
    render(<EstimateSection jobId="j-1" />);

    expect(await screen.findByText('Brake pads × 2')).toBeInTheDocument();
    expect(screen.queryByText(/\$\d/)).not.toBeInTheDocument();
    expect(screen.queryByTestId('estimate-totals')).not.toBeInTheDocument();
    expect(screen.queryByTestId('edit-items')).not.toBeInTheDocument();
    expect(screen.queryByTestId('apply-discount')).not.toBeInTheDocument();
    expect(screen.queryByTestId('submit-for-approval')).not.toBeInTheDocument();
  });

  it('shows a loading state while fetching', () => {
    mockedList.mockReturnValue(new Promise(() => {}));
    render(<EstimateSection jobId="j-1" />);
    expect(screen.getByTestId('estimate-section-loading')).toBeInTheDocument();
  });

  it('shows an error state with retry on load failure', async () => {
    mockedList.mockRejectedValueOnce(new ApiError({ status: 500, title: 'Something went wrong. Please try again.' }));
    mockedList.mockResolvedValueOnce([]);
    render(<EstimateSection jobId="j-1" />);

    expect(await screen.findByTestId('estimate-section-error')).toBeInTheDocument();

    await userEvent.click(screen.getByRole('button', { name: /try again/i }));
    expect(await screen.findByTestId('estimate-empty-state')).toBeInTheDocument();
  });

  it('shows an empty state and creates a new estimate from entered line items', async () => {
    mockedList.mockResolvedValue([]);
    mockedCreate.mockResolvedValue(makeEstimate());
    render(<EstimateSection jobId="j-1" />);

    expect(await screen.findByTestId('estimate-empty-state')).toBeInTheDocument();

    await userEvent.click(screen.getByTestId('start-create-estimate'));
    const descriptionInput = screen.getByTestId('item-description-0');
    await userEvent.type(descriptionInput, 'Brake pads');
    await userEvent.clear(screen.getByTestId('item-quantity-0'));
    await userEvent.type(screen.getByTestId('item-quantity-0'), '2');
    await userEvent.clear(screen.getByTestId('item-unit-price-0'));
    await userEvent.type(screen.getByTestId('item-unit-price-0'), '150');

    await userEvent.click(screen.getByTestId('submit-create-estimate'));

    await waitFor(() => expect(mockedCreate).toHaveBeenCalledTimes(1));
    const payload = mockedCreate.mock.calls[0][0];
    expect(payload.jobId).toBe('j-1');
    expect(payload.items).toEqual([
      expect.objectContaining({ description: 'Brake pads', quantity: 2, unitPrice: 150, sortOrder: 0 }),
    ]);
    // Subtotal/Total/DiscountAmount/Status are never client-supplied fields.
    expect(payload).not.toHaveProperty('subtotal');
    expect(payload).not.toHaveProperty('total');
    expect(payload).not.toHaveProperty('status');

    expect(await screen.findByTestId('estimate-e-1')).toBeInTheDocument();
  });

  it('edits line items on an existing estimate via replace-items', async () => {
    mockedList.mockResolvedValue([makeEstimate()]);
    mockedReplaceItems.mockResolvedValue(makeEstimate({ subtotal: 450, total: 450 }));
    render(<EstimateSection jobId="j-1" />);

    await userEvent.click(await screen.findByTestId('edit-items'));
    await userEvent.clear(screen.getByTestId('item-quantity-0'));
    await userEvent.type(screen.getByTestId('item-quantity-0'), '3');
    await userEvent.click(screen.getByTestId('save-items'));

    await waitFor(() => expect(mockedReplaceItems).toHaveBeenCalledWith('e-1', {
      items: [expect.objectContaining({ quantity: 3, sortOrder: 0 })],
    }));
    expect(await screen.findByTestId('estimate-total')).toHaveTextContent('$450.00');
  });

  it('submits a draft for approval and reflects whichever status the server routed it to', async () => {
    mockedList.mockResolvedValue([makeEstimate({ status: 'draft' })]);
    mockedSubmit.mockResolvedValue(makeEstimate({ status: 'sent' }));
    render(<EstimateSection jobId="j-1" />);

    await userEvent.click(await screen.findByTestId('submit-for-approval'));

    await waitFor(() => expect(mockedSubmit).toHaveBeenCalledWith('e-1'));
    expect(await screen.findByText('Sent')).toBeInTheDocument();
    // Once sent, submitting again is no longer offered.
    expect(screen.queryByTestId('submit-for-approval')).not.toBeInTheDocument();
  });

  it('displays server-computed subtotal/discount/tax/total exactly as returned', async () => {
    mockedList.mockResolvedValue([
      makeEstimate({ subtotal: 1000, discountAmount: 150, taxAmount: 25, total: 875 }),
    ]);
    render(<EstimateSection jobId="j-1" />);

    expect(await screen.findByTestId('estimate-subtotal')).toHaveTextContent('$1,000.00');
    expect(screen.getByTestId('estimate-discount')).toHaveTextContent('-$150.00');
    expect(screen.getByTestId('estimate-total')).toHaveTextContent('$875.00');
  });

  it('warns a Manager and disables Apply above the 15% discount cap, but not an Owner', async () => {
    mockedList.mockResolvedValue([makeEstimate()]);
    setRole('manager');
    render(<EstimateSection jobId="j-1" />);

    await userEvent.type(await screen.findByTestId('discount-percent-input'), '20');
    expect(screen.getByTestId('manager-discount-cap-warning')).toBeInTheDocument();
    expect(screen.getByTestId('apply-discount')).toBeDisabled();

    cleanup();
    setRole('owner');
    mockedList.mockResolvedValue([makeEstimate()]);
    render(<EstimateSection jobId="j-1" />);
    await userEvent.type(await screen.findByTestId('discount-percent-input'), '20');
    expect(screen.queryByTestId('manager-discount-cap-warning')).not.toBeInTheDocument();
    expect(screen.getByTestId('apply-discount')).not.toBeDisabled();
  });

  it('surfaces the backend\'s discount-rejection message rather than crashing', async () => {
    mockedList.mockResolvedValue([makeEstimate()]);
    mockedApplyDiscount.mockRejectedValue(new ApiError({ status: 403, title: 'exceeds_manager_cap' }));
    render(<EstimateSection jobId="j-1" />);

    await userEvent.type(await screen.findByTestId('discount-percent-input'), '10');
    await userEvent.click(screen.getByTestId('apply-discount'));

    expect(await screen.findByTestId('estimate-action-error')).toHaveTextContent('exceeds_manager_cap');
  });

  it('shows a distinct PENDING OWNER APPROVAL banner, with the clear action only for the Owner', async () => {
    mockedList.mockResolvedValue([makeEstimate({ status: 'pending_owner_approval', subtotal: 900, total: 900 })]);
    setRole('manager');
    render(<EstimateSection jobId="j-1" />);

    expect(await screen.findByTestId('pending-owner-approval-banner')).toHaveTextContent('PENDING OWNER APPROVAL');
    expect(screen.getByTestId('owner-only-notice')).toBeInTheDocument();
    expect(screen.queryByTestId('clear-owner-approval')).not.toBeInTheDocument();
  });

  it('lets the Owner clear pending owner approval, and Manager cannot perform that action', async () => {
    mockedList.mockResolvedValue([makeEstimate({ status: 'pending_owner_approval', subtotal: 900, total: 900 })]);
    mockedClearOwnerApproval.mockResolvedValue(makeEstimate({ status: 'sent', subtotal: 900, total: 900 }));
    setRole('owner');
    render(<EstimateSection jobId="j-1" />);

    const clearButton = await screen.findByTestId('clear-owner-approval');
    await userEvent.click(clearButton);

    await waitFor(() => expect(mockedClearOwnerApproval).toHaveBeenCalledWith('e-1'));
    await waitFor(() => expect(screen.queryByTestId('pending-owner-approval-banner')).not.toBeInTheDocument());
  });

  it('records a customer approval decision independently of Owner approval', async () => {
    mockedList.mockResolvedValue([makeEstimate({ status: 'sent' })]);
    mockedRecordCustomerApproval.mockResolvedValue(
      makeEstimate({ status: 'approved', approvalMethod: 'whatsapp', approvedByName: 'Jane', approvedAt: '2026-01-02T00:00:00.000Z' }),
    );
    render(<EstimateSection jobId="j-1" />);

    const section = within(await screen.findByTestId('customer-approval-section'));
    await userEvent.selectOptions(section.getByTestId('customer-method-select'), 'whatsapp');
    await userEvent.type(section.getByTestId('customer-name-input'), 'Jane');
    await userEvent.click(section.getByTestId('record-customer-approval'));

    await waitFor(() =>
      expect(mockedRecordCustomerApproval).toHaveBeenCalledWith('e-1', {
        decision: 'approved',
        approvalMethod: 'whatsapp',
        approvedByName: 'Jane',
        approvedItemIds: null,
      }),
    );
    expect(await screen.findByTestId('customer-approval-status')).toHaveTextContent('whatsapp');
  });

  it('hides items/discount editing once the estimate is no longer draft (P2-WP4 QA gate B1)', async () => {
    mockedList.mockResolvedValue([makeEstimate({ status: 'sent' })]);
    render(<EstimateSection jobId="j-1" />);

    await screen.findByTestId(`estimate-e-1`);
    expect(screen.queryByTestId('edit-items')).not.toBeInTheDocument();
    expect(screen.queryByTestId('discount-percent-input')).not.toBeInTheDocument();
    expect(screen.queryByTestId('apply-discount')).not.toBeInTheDocument();
  });

  it('only offers the customer-decision form while the estimate is "sent", never before or after a decision', async () => {
    // Not yet sent -- pending_owner_approval -- recording a decision is not offered.
    mockedList.mockResolvedValue([makeEstimate({ status: 'pending_owner_approval', subtotal: 900, total: 900 })]);
    setRole('owner');
    render(<EstimateSection jobId="j-1" />);
    await screen.findByTestId('customer-approval-section');
    expect(screen.queryByTestId('customer-decision-select')).not.toBeInTheDocument();
    expect(screen.queryByTestId('record-customer-approval')).not.toBeInTheDocument();
    cleanup();

    // Already decided -- the recorded summary shows, but the form to record another
    // decision over it does not (that would silently overwrite the customer's real answer).
    mockedList.mockResolvedValue([
      makeEstimate({
        status: 'approved',
        approvalMethod: 'whatsapp',
        approvedByName: 'Jane',
        approvedAt: '2026-01-02T00:00:00.000Z',
      }),
    ]);
    render(<EstimateSection jobId="j-1" />);
    expect(await screen.findByTestId('customer-approval-status')).toHaveTextContent('whatsapp');
    expect(screen.queryByTestId('customer-decision-select')).not.toBeInTheDocument();
    expect(screen.queryByTestId('record-customer-approval')).not.toBeInTheDocument();
  });

  it('creates a new revision, superseding the current one', async () => {
    mockedList.mockResolvedValue([makeEstimate({ status: 'sent' })]);
    mockedCreateRevision.mockResolvedValue(
      makeEstimate({ id: 'e-2', revisionNumber: 2, status: 'draft', parentEstimateId: 'e-1' }),
    );
    render(<EstimateSection jobId="j-1" />);

    await userEvent.click(await screen.findByTestId('create-revision'));

    await waitFor(() => expect(mockedCreateRevision).toHaveBeenCalledWith('e-1'));
    expect(await screen.findByTestId('estimate-e-2')).toBeInTheDocument();
    expect(screen.getByTestId('superseded-revisions')).toBeInTheDocument();
    expect(screen.getByTestId('superseded-revision-e-1')).toHaveTextContent('SUPERSEDED');
  });

  it('renders a superseded revision read-only, with no edit/discount/submit controls', async () => {
    mockedList.mockResolvedValue([
      makeEstimate({ id: 'e-1', revisionNumber: 1, status: 'superseded' }),
      makeEstimate({ id: 'e-2', revisionNumber: 2, status: 'sent', parentEstimateId: 'e-1' }),
    ]);
    render(<EstimateSection jobId="j-1" />);

    await screen.findByTestId('superseded-revisions');
    const supersededRow = screen.getByTestId('superseded-revision-e-1');
    expect(within(supersededRow).queryByRole('button')).not.toBeInTheDocument();

    // The active (non-superseded) revision is the one with live controls.
    expect(screen.getByTestId('estimate-e-2')).toBeInTheDocument();
    expect(screen.getByTestId('create-revision')).toBeInTheDocument();
  });
  describe('line item editor', () => {
    it('offers exactly the backend item types, defaulting new lines to labor with no part number', async () => {
      mockedList.mockResolvedValue([]);
      render(<EstimateSection jobId="j-1" />);

      await userEvent.click(await screen.findByTestId('start-create-estimate'));

      const type = screen.getByTestId('item-type-0') as HTMLSelectElement;
      expect(type.value).toBe('labor');
      expect(Array.from(type.options).map((o) => o.value)).toEqual(['labor', 'part', 'service', 'misc']);
      expect(screen.queryByTestId('item-part-number-0')).not.toBeInTheDocument();
    });

    it('shows a part-number input for part lines only and sends the type and part number', async () => {
      mockedList.mockResolvedValue([]);
      mockedCreate.mockResolvedValue(makeEstimate());
      render(<EstimateSection jobId="j-1" />);

      await userEvent.click(await screen.findByTestId('start-create-estimate'));
      await userEvent.selectOptions(screen.getByTestId('item-type-0'), 'part');
      await userEvent.type(screen.getByTestId('item-part-number-0'), ' BP-123 ');
      await userEvent.type(screen.getByTestId('item-description-0'), 'Brake pads');
      await userEvent.click(screen.getByTestId('submit-create-estimate'));

      await waitFor(() => expect(mockedCreate).toHaveBeenCalledTimes(1));
      expect(mockedCreate.mock.calls[0][0].items).toEqual([
        { type: 'part', description: 'Brake pads', partNumber: 'BP-123', quantity: 1, unitCost: 0, unitPrice: 0, sortOrder: 0 },
      ]);
    });

    it('drops the part number when a line is switched away from part', async () => {
      mockedList.mockResolvedValue([]);
      mockedCreate.mockResolvedValue(makeEstimate());
      render(<EstimateSection jobId="j-1" />);

      await userEvent.click(await screen.findByTestId('start-create-estimate'));
      await userEvent.selectOptions(screen.getByTestId('item-type-0'), 'part');
      await userEvent.type(screen.getByTestId('item-part-number-0'), 'BP-123');
      await userEvent.selectOptions(screen.getByTestId('item-type-0'), 'service');
      expect(screen.queryByTestId('item-part-number-0')).not.toBeInTheDocument();
      await userEvent.type(screen.getByTestId('item-description-0'), 'Alignment');
      await userEvent.click(screen.getByTestId('submit-create-estimate'));

      await waitFor(() => expect(mockedCreate).toHaveBeenCalledTimes(1));
      expect(mockedCreate.mock.calls[0][0].items[0]).toMatchObject({ type: 'service', partNumber: null });
    });

    it('validates before sending: description, quantity, cost and price, with inline errors', async () => {
      mockedList.mockResolvedValue([]);
      render(<EstimateSection jobId="j-1" />);

      await userEvent.click(await screen.findByTestId('start-create-estimate'));
      await userEvent.clear(screen.getByTestId('item-quantity-0'));
      await userEvent.type(screen.getByTestId('item-quantity-0'), '0');
      fireEvent.change(screen.getByTestId('item-unit-cost-0'), { target: { value: '-5' } });
      fireEvent.change(screen.getByTestId('item-unit-price-0'), { target: { value: '-1' } });
      await userEvent.click(screen.getByTestId('submit-create-estimate'));

      const errors = await screen.findByTestId('item-errors-0');
      expect(errors).toHaveTextContent('Description is required.');
      expect(errors).toHaveTextContent('Quantity must be greater than 0.');
      expect(errors).toHaveTextContent('Unit cost must be 0 or more.');
      expect(errors).toHaveTextContent('Unit price must be 0 or more.');
      expect(mockedCreate).not.toHaveBeenCalled();

      // Fixing the fields clears the errors and lets the save through.
      mockedCreate.mockResolvedValue(makeEstimate());
      await userEvent.type(screen.getByTestId('item-description-0'), 'Brake pads');
      await userEvent.clear(screen.getByTestId('item-quantity-0'));
      await userEvent.type(screen.getByTestId('item-quantity-0'), '1');
      await userEvent.clear(screen.getByTestId('item-unit-cost-0'));
      await userEvent.type(screen.getByTestId('item-unit-cost-0'), '0');
      await userEvent.clear(screen.getByTestId('item-unit-price-0'));
      await userEvent.type(screen.getByTestId('item-unit-price-0'), '0');
      expect(screen.queryByTestId('item-errors-0')).not.toBeInTheDocument();
      await userEvent.click(screen.getByTestId('submit-create-estimate'));
      await waitFor(() => expect(mockedCreate).toHaveBeenCalledTimes(1));
    });

    it('also validates on edit and does not call replace-items with an invalid line', async () => {
      mockedList.mockResolvedValue([makeEstimate()]);
      render(<EstimateSection jobId="j-1" />);

      await userEvent.click(await screen.findByTestId('edit-items'));
      await userEvent.clear(screen.getByTestId('item-description-0'));
      await userEvent.click(screen.getByTestId('save-items'));

      expect(await screen.findByTestId('item-errors-0')).toHaveTextContent('Description is required.');
      expect(mockedReplaceItems).not.toHaveBeenCalled();
    });

    it('sends the line id and only the request fields when editing (no approvalStatus from the saved DTO)', async () => {
      mockedList.mockResolvedValue([makeEstimate()]);
      mockedReplaceItems.mockResolvedValue(makeEstimate());
      render(<EstimateSection jobId="j-1" />);

      await userEvent.click(await screen.findByTestId('edit-items'));
      await userEvent.click(screen.getByTestId('save-items'));

      await waitFor(() => expect(mockedReplaceItems).toHaveBeenCalledTimes(1));
      const sent = mockedReplaceItems.mock.calls[0][1].items[0];
      expect(Object.keys(sent).sort()).toEqual(
        ['description', 'id', 'partNumber', 'quantity', 'sortOrder', 'type', 'unitCost', 'unitPrice'],
      );
      expect(sent).toMatchObject({ id: 'i-1', type: 'part', description: 'Brake pads', quantity: 2, unitCost: 50, unitPrice: 150 });
    });

    it('keeps each draft row mounted under a stable key when an earlier row is removed', async () => {
      mockedList.mockResolvedValue([]);
      render(<EstimateSection jobId="j-1" />);

      await userEvent.click(await screen.findByTestId('start-create-estimate'));
      await userEvent.click(screen.getByTestId('add-item-row'));
      await userEvent.type(screen.getByTestId('item-description-0'), 'First');
      await userEvent.type(screen.getByTestId('item-description-1'), 'Second');
      const secondRowInput = screen.getByTestId('item-description-1');

      await userEvent.click(screen.getByTestId('remove-item-0'));

      // The surviving row is the same DOM node, now at index 0 — not a re-used neighbour.
      expect(secondRowInput).toBeInTheDocument();
      expect(screen.getByTestId('item-description-0')).toBe(secondRowInput);
      expect(secondRowInput).toHaveValue('Second');
    });

    it('gives every editor input an accessible name', async () => {
      mockedList.mockResolvedValue([]);
      render(<EstimateSection jobId="j-1" />);

      await userEvent.click(await screen.findByTestId('start-create-estimate'));

      for (const name of [/line 1 type/i, /line 1 description/i, /line 1 quantity/i, /line 1 unit cost/i, /line 1 unit price/i]) {
        expect(screen.getByLabelText(name)).toBeInTheDocument();
      }
      expect(screen.getByRole('button', { name: /remove line 1/i })).toBeInTheDocument();
    });
  });

  it('validates the discount percent range before calling the server', async () => {
    mockedList.mockResolvedValue([makeEstimate()]);
    setRole('owner');
    render(<EstimateSection jobId="j-1" />);

    await userEvent.type(await screen.findByTestId('discount-percent-input'), '101');
    await userEvent.click(screen.getByTestId('apply-discount'));

    expect(await screen.findByText('Discount must be between 0 and 100.')).toBeInTheDocument();
    expect(mockedApplyDiscount).not.toHaveBeenCalled();
  });

  it('labels the customer decision controls', async () => {
    mockedList.mockResolvedValue([makeEstimate({ status: 'sent' })]);
    render(<EstimateSection jobId="j-1" />);

    expect(await screen.findByLabelText('DECISION')).toBe(screen.getByTestId('customer-decision-select'));
    expect(screen.getByLabelText('CHANNEL')).toBe(screen.getByTestId('customer-method-select'));
    expect(screen.getByLabelText(/^NAME/)).toBe(screen.getByTestId('customer-name-input'));
  });

  it('ignores a slow estimate list for a previous job after the jobId changes', async () => {
    let resolveFirst: (v: EstimateDto[]) => void = () => {};
    mockedList.mockImplementation((jobId: string) =>
      jobId === 'j-1'
        ? new Promise((resolve) => {
            resolveFirst = resolve;
          })
        : Promise.resolve([makeEstimate({ id: 'e-2', jobId: 'j-2' })]),
    );

    const { rerender } = render(<EstimateSection jobId="j-1" />);
    rerender(<EstimateSection jobId="j-2" />);
    expect(await screen.findByTestId('estimate-e-2')).toBeInTheDocument();

    resolveFirst([makeEstimate({ id: 'e-1', jobId: 'j-1' })]);
    await new Promise((resolve) => setTimeout(resolve, 20));

    expect(screen.getByTestId('estimate-e-2')).toBeInTheDocument();
    expect(screen.queryByTestId('estimate-e-1')).not.toBeInTheDocument();
  });

  describe('role-aware controls', () => {
    it('gives an accountant a read-only view with prices and no write controls', async () => {
      setRole('accountant');
      mockedList.mockResolvedValue([makeEstimate()]);
      render(<EstimateSection jobId="j-1" />);

      expect(await screen.findByTestId('estimate-total')).toHaveTextContent('$300.00');
      expect(screen.getByTestId('items-table')).toHaveTextContent('$150.00');
      for (const id of ['edit-items', 'discount-percent-input', 'apply-discount', 'submit-for-approval', 'create-revision']) {
        expect(screen.queryByTestId(id)).not.toBeInTheDocument();
      }
    });

    it('does not offer an accountant (or mechanic) the Create Estimate action', async () => {
      setRole('accountant');
      mockedList.mockResolvedValue([]);
      render(<EstimateSection jobId="j-1" />);

      expect(await screen.findByTestId('estimate-empty-state')).toBeInTheDocument();
      expect(screen.queryByTestId('start-create-estimate')).not.toBeInTheDocument();
    });

    it('shows an accountant a recorded customer decision but not the form to record one', async () => {
      setRole('accountant');
      mockedList.mockResolvedValue([makeEstimate({ status: 'sent' })]);
      render(<EstimateSection jobId="j-1" />);

      await screen.findByTestId('estimate-e-1');
      expect(screen.queryByTestId('customer-approval-section')).not.toBeInTheDocument();
      cleanup();

      mockedList.mockResolvedValue([
        makeEstimate({ status: 'approved', approvalMethod: 'phone', approvedByName: 'Jane', approvedAt: '2026-01-02T00:00:00.000Z' }),
      ]);
      render(<EstimateSection jobId="j-1" />);
      expect(await screen.findByTestId('customer-approval-status')).toHaveTextContent('phone');
      expect(screen.queryByTestId('record-customer-approval')).not.toBeInTheDocument();
    });

    it('lets an advisor create, edit, submit and re-quote but not discount', async () => {
      setRole('advisor');
      mockedList.mockResolvedValue([makeEstimate()]);
      render(<EstimateSection jobId="j-1" />);

      expect(await screen.findByTestId('edit-items')).toBeInTheDocument();
      expect(screen.getByTestId('submit-for-approval')).toBeInTheDocument();
      expect(screen.getByTestId('create-revision')).toBeInTheDocument();
      expect(screen.queryByTestId('discount-percent-input')).not.toBeInTheDocument();
      expect(screen.queryByTestId('apply-discount')).not.toBeInTheDocument();
    });

    it('lets an advisor create an estimate from the empty state', async () => {
      setRole('advisor');
      mockedList.mockResolvedValue([]);
      render(<EstimateSection jobId="j-1" />);

      expect(await screen.findByTestId('start-create-estimate')).toBeInTheDocument();
    });

    it('keeps the discount control for owner and manager only', async () => {
      for (const role of ['owner', 'manager']) {
        setRole(role);
        mockedList.mockResolvedValue([makeEstimate()]);
        render(<EstimateSection jobId="j-1" />);
        expect(await screen.findByTestId('discount-percent-input')).toBeInTheDocument();
        cleanup();
      }
    });

    it('keeps the mechanic view free of prices and write controls', async () => {
      setRole('mechanic');
      mockedList.mockResolvedValue([]);
      render(<EstimateSection jobId="j-1" />);

      await screen.findByTestId('estimate-section');
      expect(screen.queryByTestId('start-create-estimate')).not.toBeInTheDocument();
    });

    it("shows the server's title in the error banner when a write still returns 403", async () => {
      mockedList.mockResolvedValue([makeEstimate()]);
      mockedSubmit.mockRejectedValue(new ApiError({ status: 403, title: 'Your role may not submit estimates.' }));
      render(<EstimateSection jobId="j-1" />);

      await userEvent.click(await screen.findByTestId('submit-for-approval'));

      expect(await screen.findByTestId('estimate-action-error')).toHaveTextContent('Your role may not submit estimates.');
      expect(screen.getByTestId('submit-for-approval')).toBeEnabled();
    });
  });
});

describe('EstimateSection — mechanic view with server-redacted money', () => {
  it('renders the work list with no money, NaN or $0.00 when every amount is null', async () => {
    setRole('mechanic');
    const onEstimateChange = vi.fn();
    mockedList.mockResolvedValue([
      makeEstimate({
        subtotal: null,
        taxAmount: null,
        discountAmount: null,
        total: null,
        items: [
          { id: 'i-1', type: 'part', description: 'Brake pads', partNumber: null, quantity: 2, unitCost: null, unitPrice: null, lineTotal: null, lineCostTotal: null, approvalStatus: 'pending', sortOrder: 0 },
          { id: 'i-2', type: 'labor', description: 'Fit pads', partNumber: null, quantity: 1, unitCost: null, unitPrice: null, lineTotal: null, lineCostTotal: null, approvalStatus: 'pending', sortOrder: 1 },
        ],
      }),
    ]);
    render(<EstimateSection jobId="j-1" onEstimateChange={onEstimateChange} />);
    const section = await screen.findByTestId('estimate-section');
    expect(section).toHaveTextContent('Brake pads');
    expect(section).toHaveTextContent('Fit pads');
    expect(section.textContent).not.toMatch(/NaN|\$/);
    expect(screen.queryByTestId('estimate-totals')).toBeNull();
    expect(onEstimateChange).toHaveBeenLastCalledWith(expect.objectContaining({ total: null, subtotal: null }));
  });

  it('does not offer to edit lines whose prices are redacted, and shows no totals rows for null figures', async () => {
    setRole('manager');
    mockedList.mockResolvedValue([
      makeEstimate({
        subtotal: null, taxAmount: null, discountAmount: null, total: null,
        items: [{ id: 'i-1', type: 'part', description: 'Brake pads', partNumber: null, quantity: 2, unitCost: null, unitPrice: null, lineTotal: null, lineCostTotal: null, approvalStatus: 'pending', sortOrder: 0 }],
      }),
    ]);
    render(<EstimateSection jobId="j-1" />);
    await screen.findByTestId('estimate-section');
    expect(screen.queryByTestId('edit-items')).toBeNull();
    expect(screen.queryByTestId('estimate-total')).toBeNull();
    expect(screen.getByTestId('estimate-section').textContent).not.toMatch(/NaN|\$0\.00/);
  });
});

function twoLineEstimate(overrides: Partial<EstimateDto> = {}): EstimateDto {
  const base = makeEstimate();
  return {
    ...base,
    subtotal: 300,
    total: 300,
    items: [
      { id: 'i-1', type: 'part', description: 'Brake pads', partNumber: null, quantity: 2, unitCost: 50, unitPrice: 100, lineTotal: 200, lineCostTotal: 100, approvalStatus: 'pending', sortOrder: 0 },
      { id: 'i-2', type: 'labor', description: 'Fit pads', partNumber: null, quantity: 1, unitCost: 20, unitPrice: 100, lineTotal: 100, lineCostTotal: 20, approvalStatus: 'pending', sortOrder: 1 },
    ],
    ...overrides,
  };
}

describe('EstimateSection — cost visibility by role', () => {
  it('an advisor creates an estimate with no cost input and sends no unitCost', async () => {
    setRole('advisor');
    mockedList.mockResolvedValue([]);
    mockedCreate.mockResolvedValue(makeEstimate());
    render(<EstimateSection jobId="j-1" />);

    await userEvent.click(await screen.findByTestId('start-create-estimate'));
    expect(screen.queryByTestId('item-unit-cost-0')).toBeNull();
    expect(screen.queryByLabelText(/unit cost/i)).toBeNull();
    expect(screen.getByTestId('items-editor')).not.toHaveTextContent(/cost/i);

    await userEvent.type(screen.getByTestId('item-description-0'), 'Brake pads');
    await userEvent.clear(screen.getByTestId('item-unit-price-0'));
    await userEvent.type(screen.getByTestId('item-unit-price-0'), '150');
    await userEvent.click(screen.getByTestId('submit-create-estimate'));

    await waitFor(() => expect(mockedCreate).toHaveBeenCalledTimes(1));
    const line = mockedCreate.mock.calls[0][0].items[0];
    expect(line).not.toHaveProperty('unitCost');
    expect(line).not.toHaveProperty('id');
    expect(line).toMatchObject({ description: 'Brake pads', unitPrice: 150 });
  });

  it('an advisor can edit lines whose cost is null: ids are sent, cost is not, new lines have no id', async () => {
    setRole('advisor');
    mockedList.mockResolvedValue([
      twoLineEstimate({
        items: twoLineEstimate().items.map((item) => ({ ...item, unitCost: null, lineCostTotal: null })),
      }),
    ]);
    mockedReplaceItems.mockResolvedValue(twoLineEstimate());
    render(<EstimateSection jobId="j-1" />);

    // No cost column or cost figure in the saved list either.
    await screen.findByTestId('items-table');
    expect(screen.queryByTestId('estimate-line-cost-i-1')).toBeNull();

    await userEvent.click(screen.getByTestId('edit-items'));
    expect(screen.queryByTestId('item-unit-cost-0')).toBeNull();
    await userEvent.click(screen.getByTestId('add-item-row'));
    await userEvent.type(screen.getByTestId('item-description-2'), 'Wash');
    await userEvent.click(screen.getByTestId('save-items'));

    await waitFor(() => expect(mockedReplaceItems).toHaveBeenCalledTimes(1));
    const sent = mockedReplaceItems.mock.calls[0][1].items;
    expect(sent.map((l) => l.id)).toEqual(['i-1', 'i-2', undefined]);
    for (const line of sent) expect(line).not.toHaveProperty('unitCost');
  });

  it('does not offer editing when a PRICE is redacted, even for an office role', async () => {
    setRole('advisor');
    mockedList.mockResolvedValue([
      twoLineEstimate({ items: twoLineEstimate().items.map((item) => ({ ...item, unitCost: null, unitPrice: null, lineTotal: null, lineCostTotal: null })) }),
    ]);
    render(<EstimateSection jobId="j-1" />);
    await screen.findByTestId('items-table');
    expect(screen.queryByTestId('edit-items')).toBeNull();
  });

  it.each(['owner', 'accountant'])('%s sees the per-line cost and cost input (D5)', async (role) => {
    setRole(role);
    mockedList.mockResolvedValue([twoLineEstimate()]);
    render(<EstimateSection jobId="j-1" />);
    expect(await screen.findByTestId('estimate-line-cost-i-1')).toHaveTextContent('$100.00');
    if (role !== 'accountant') {
      await userEvent.click(screen.getByTestId('edit-items'));
      expect(screen.getByTestId('item-unit-cost-0')).toHaveValue(50);
    }
  });

  it('a manager is cost-blind on estimates like the advisor: no cost shown, id sent, unitCost omitted (D5)', async () => {
    setRole('manager');
    mockedList.mockResolvedValue([
      twoLineEstimate({
        items: twoLineEstimate().items.map((item) => ({ ...item, unitCost: null, lineCostTotal: null })),
      }),
    ]);
    mockedReplaceItems.mockResolvedValue(twoLineEstimate());
    render(<EstimateSection jobId="j-1" />);
    await screen.findByTestId('items-table');
    expect(screen.queryByTestId('estimate-line-cost-i-1')).toBeNull();
    expect(screen.queryByTestId('cost-not-set-i-1')).toBeNull();
    await userEvent.click(screen.getByTestId('edit-items'));
    expect(screen.queryByTestId('item-unit-cost-0')).toBeNull();
    await userEvent.click(screen.getByTestId('save-items'));
    await waitFor(() => expect(mockedReplaceItems).toHaveBeenCalledTimes(1));
    const sent = mockedReplaceItems.mock.calls[0][1].items;
    expect(sent.map((l) => l.id)).toEqual(['i-1', 'i-2']);
    for (const line of sent) expect(line).not.toHaveProperty('unitCost');
  });

  it('shows a "Cost not set" chip on zero-cost lines to owner and accountant only', async () => {
    const zeroCost = twoLineEstimate({
      items: twoLineEstimate().items.map((item, index) => (index === 0 ? { ...item, unitCost: 0, lineCostTotal: 0 } : item)),
    });
    for (const role of ['owner', 'accountant']) {
      setRole(role);
      mockedList.mockResolvedValue([zeroCost]);
      render(<EstimateSection jobId="j-1" />);
      expect(await screen.findByTestId('cost-not-set-i-1')).toHaveTextContent('Cost not set');
      expect(screen.queryByTestId('cost-not-set-i-2')).toBeNull();
      cleanup();
    }
    for (const role of ['manager', 'advisor']) {
      setRole(role);
      mockedList.mockResolvedValue([
        twoLineEstimate({ items: zeroCost.items.map((item) => ({ ...item, unitCost: null, lineCostTotal: null })) }),
      ]);
      render(<EstimateSection jobId="j-1" />);
      await screen.findByTestId('items-table');
      expect(screen.queryByTestId('cost-not-set-i-1')).toBeNull();
      cleanup();
    }
  });

  it('a role that sees cost keeps sending unitCost together with the line id', async () => {
    setRole('owner');
    mockedList.mockResolvedValue([twoLineEstimate()]);
    mockedReplaceItems.mockResolvedValue(twoLineEstimate());
    render(<EstimateSection jobId="j-1" />);
    await userEvent.click(await screen.findByTestId('edit-items'));
    await userEvent.click(screen.getByTestId('save-items'));
    await waitFor(() => expect(mockedReplaceItems).toHaveBeenCalledTimes(1));
    expect(mockedReplaceItems.mock.calls[0][1].items).toEqual([
      expect.objectContaining({ id: 'i-1', unitCost: 50 }),
      expect.objectContaining({ id: 'i-2', unitCost: 20 }),
    ]);
  });

  it('validates cost only when the role can see it', async () => {
    setRole('owner');
    mockedList.mockResolvedValue([]);
    render(<EstimateSection jobId="j-1" />);
    await userEvent.click(await screen.findByTestId('start-create-estimate'));
    await userEvent.type(screen.getByTestId('item-description-0'), 'Pads');
    fireEvent.change(screen.getByTestId('item-unit-cost-0'), { target: { value: '-5' } });
    await userEvent.click(screen.getByTestId('submit-create-estimate'));
    expect(await screen.findByTestId('item-errors-0')).toHaveTextContent('Unit cost must be 0 or more.');
    expect(mockedCreate).not.toHaveBeenCalled();
  });
});

describe('EstimateSection — per-line customer approval', () => {
  async function openPartial() {
    mockedList.mockResolvedValue([twoLineEstimate({ status: 'sent' })]);
    render(<EstimateSection jobId="j-1" />);
    await userEvent.selectOptions(await screen.findByTestId('customer-decision-select'), 'partially_approved');
  }

  it('shows the line checklist only for a partial approval', async () => {
    mockedList.mockResolvedValue([twoLineEstimate({ status: 'sent' })]);
    render(<EstimateSection jobId="j-1" />);
    await screen.findByTestId('customer-decision-select');
    expect(screen.queryByTestId('partial-approval-lines')).toBeNull();
    await userEvent.selectOptions(screen.getByTestId('customer-decision-select'), 'partially_approved');
    expect(screen.getByTestId('partial-approval-lines')).toBeInTheDocument();
    expect(screen.getByTestId('approve-line-i-1')).not.toBeChecked();
    expect(screen.getByTestId('approve-line-i-2')).not.toBeChecked();
  });

  it('requires at least one approved line', async () => {
    await openPartial();
    await userEvent.click(screen.getByTestId('record-customer-approval'));
    expect(await screen.findByTestId('partial-approval-error')).toHaveTextContent('Select the lines the customer approved.');
    expect(mockedRecordCustomerApproval).not.toHaveBeenCalled();
  });

  it('requires at least one declined line', async () => {
    await openPartial();
    await userEvent.click(screen.getByTestId('approve-line-i-1'));
    await userEvent.click(screen.getByTestId('approve-line-i-2'));
    await userEvent.click(screen.getByTestId('record-customer-approval'));
    expect(await screen.findByTestId('partial-approval-error')).toHaveTextContent(
      'A partial approval must leave at least one line declined',
    );
    expect(mockedRecordCustomerApproval).not.toHaveBeenCalled();
    // Changing the selection clears the message.
    await userEvent.click(screen.getByTestId('approve-line-i-2'));
    expect(screen.queryByTestId('partial-approval-error')).toBeNull();
  });

  it('sends approvedItemIds for a partial approval and shows per-line state and the approved total', async () => {
    await openPartial();
    mockedRecordCustomerApproval.mockResolvedValue(
      twoLineEstimate({
        status: 'partially_approved',
        approvalMethod: 'phone',
        approvedAt: '2026-01-02T00:00:00.000Z',
        approvedTotal: 200,
        items: twoLineEstimate().items.map((item) => ({
          ...item,
          approvalStatus: item.id === 'i-1' ? ('approved' as const) : ('rejected' as const),
        })),
      }),
    );
    await userEvent.click(screen.getByTestId('approve-line-i-1'));
    await userEvent.click(screen.getByTestId('record-customer-approval'));

    await waitFor(() => expect(mockedRecordCustomerApproval).toHaveBeenCalledTimes(1));
    expect(mockedRecordCustomerApproval.mock.calls[0][1]).toMatchObject({
      decision: 'partially_approved',
      approvedItemIds: ['i-1'],
    });
    expect(await screen.findByTestId('estimate-line-status-i-1')).toHaveTextContent('approved');
    expect(screen.getByTestId('estimate-line-status-i-2')).toHaveTextContent('declined');
    expect(screen.getByTestId('estimate-line-i-2')).toHaveClass('is-declined');
    expect(screen.getByTestId('estimate-line-i-1')).not.toHaveClass('is-declined');
    expect(screen.getByTestId('estimate-approved-total')).toHaveTextContent('$200.00');
  });

  it.each(['approved', 'rejected'])('sends approvedItemIds null for a %s decision', async (decision) => {
    mockedList.mockResolvedValue([twoLineEstimate({ status: 'sent' })]);
    mockedRecordCustomerApproval.mockResolvedValue(twoLineEstimate({ status: decision === 'approved' ? 'approved' : 'rejected' }));
    render(<EstimateSection jobId="j-1" />);
    await userEvent.selectOptions(await screen.findByTestId('customer-decision-select'), decision);
    await userEvent.click(screen.getByTestId('record-customer-approval'));
    await waitFor(() => expect(mockedRecordCustomerApproval).toHaveBeenCalledTimes(1));
    expect(mockedRecordCustomerApproval.mock.calls[0][1]).toMatchObject({ decision, approvedItemIds: null });
  });

  it('shows a zero approved total for a rejected estimate and nothing before a decision', async () => {
    mockedList.mockResolvedValue([twoLineEstimate({ status: 'sent', approvedTotal: null })]);
    const { unmount } = render(<EstimateSection jobId="j-1" />);
    await screen.findByTestId('estimate-totals');
    expect(screen.queryByTestId('estimate-approved-total')).toBeNull();
    unmount();

    mockedList.mockResolvedValue([twoLineEstimate({ status: 'rejected', approvedTotal: 0, approvedAt: '2026-01-02T00:00:00.000Z' })]);
    render(<EstimateSection jobId="j-1" />);
    expect(await screen.findByTestId('estimate-approved-total')).toHaveTextContent('$0.00');
  });

  it('surfaces the server\'s 400 title for a bad partial approval', async () => {
    await openPartial();
    mockedRecordCustomerApproval.mockRejectedValue(
      new ApiError({ status: 400, title: 'An approved line is not part of this estimate.' }),
    );
    await userEvent.click(screen.getByTestId('approve-line-i-1'));
    await userEvent.click(screen.getByTestId('record-customer-approval'));
    expect(await screen.findByTestId('estimate-action-error')).toHaveTextContent(
      'An approved line is not part of this estimate.',
    );
  });
});

describe('EstimateSection — garage currency', () => {
  it('formats estimate figures and the owner-approval threshold in the garage currency', async () => {
    useGarageStore.getState().setProfile({
      name: 'G', currency: 'EUR', timezone: 'Europe/Paris', discountLimitPercent: 15, estimateApprovalThreshold: 500,
    });
    setRole('owner');
    mockedList.mockResolvedValue([
      twoLineEstimate({ status: 'pending_owner_approval', subtotal: 900, total: 900, approvedTotal: null }),
    ]);
    render(<EstimateSection jobId="j-1" />);
    expect(await screen.findByTestId('estimate-total')).toHaveTextContent('€900.00');
    expect(screen.getByTestId('pending-owner-approval-banner')).toHaveTextContent('€500.00');
    expect(screen.getByTestId('estimate-section').textContent).not.toContain('$');
  });
});

describe('EstimateSection — 409 handling', () => {
  it('shows a business 409 message verbatim and a concurrency 409 with the generic wording', async () => {
    mockedList.mockResolvedValue([makeEstimate()]);
    mockedSubmit.mockRejectedValueOnce(new ApiError({ status: 409, title: 'This job has more than one approved estimate.' }));
    render(<EstimateSection jobId="j-1" />);
    await userEvent.click(await screen.findByTestId('submit-for-approval'));
    expect(await screen.findByTestId('estimate-action-error')).toHaveTextContent('This job has more than one approved estimate.');

    mockedSubmit.mockRejectedValueOnce(
      new ApiError({ status: 409, title: 'This estimate was updated by someone else. Please refresh and try again.' }),
    );
    await userEvent.click(await screen.findByTestId('submit-for-approval'));
    await waitFor(() =>
      expect(screen.getByTestId('estimate-action-error')).toHaveTextContent('This estimate was updated by someone else. Refreshing…'),
    );
  });

  it('reloads the estimate from the server after a 409 and keeps the typed discount', async () => {
    setRole('owner');
    mockedList.mockResolvedValueOnce([makeEstimate()]);
    mockedApplyDiscount.mockRejectedValueOnce(
      new ApiError({ status: 409, title: 'This estimate was updated by someone else. Please refresh and try again.' }),
    );
    render(<EstimateSection jobId="j-1" />);
    await userEvent.type(await screen.findByTestId('discount-percent-input'), '10');
    mockedList.mockResolvedValueOnce([makeEstimate({ total: 777, subtotal: 777 })]);
    await userEvent.click(screen.getByTestId('apply-discount'));

    await waitFor(() => expect(mockedList).toHaveBeenCalledTimes(2));
    expect(await screen.findByTestId('estimate-total')).toHaveTextContent('$777.00');
    expect(screen.getByTestId('estimate-action-error')).toHaveTextContent('Refreshing');
    expect(screen.getByTestId('discount-percent-input')).toHaveValue(10);
  });

  it('reloads after a 409 on save items without wiping the open editor', async () => {
    setRole('advisor');
    mockedList.mockResolvedValueOnce([makeEstimate()]);
    mockedReplaceItems.mockRejectedValueOnce(new ApiError({ status: 409, title: 'This estimate has already been sent to the customer.' }));
    render(<EstimateSection jobId="j-1" />);
    await userEvent.click(await screen.findByTestId('edit-items'));
    await userEvent.clear(screen.getByTestId('item-quantity-0'));
    await userEvent.type(screen.getByTestId('item-quantity-0'), '7');
    mockedList.mockResolvedValueOnce([makeEstimate({ status: 'sent' })]);
    await userEvent.click(screen.getByTestId('save-items'));

    expect(await screen.findByTestId('estimate-action-error')).toHaveTextContent('This estimate has already been sent to the customer.');
    await waitFor(() => expect(mockedList).toHaveBeenCalledTimes(2));
    expect(screen.getByTestId('item-quantity-0')).toHaveValue(7);
  });
});

describe('EstimateSection — server line totals', () => {
  it('renders the server lineTotal (0.53), not a float product, for 1.5 x 0.35', async () => {
    setRole('owner');
    mockedList.mockResolvedValue([
      makeEstimate({
        items: [
          { id: 'i-1', type: 'part', description: 'Clip', partNumber: null, quantity: 1.5, unitCost: 0.2, unitPrice: 0.35, lineTotal: 0.53, lineCostTotal: 0.3, approvalStatus: 'pending', sortOrder: 0 },
        ],
      }),
    ]);
    render(<EstimateSection jobId="j-1" />);
    const table = await screen.findByTestId('items-table');
    expect(table).toHaveTextContent('$0.53');
    expect(table).not.toHaveTextContent('$0.52');
    expect(screen.getByTestId('estimate-line-cost-i-1')).toHaveTextContent('$0.30');
  });

  it('shows no line money when the server hides it (lineTotal null)', async () => {
    setRole('mechanic');
    mockedList.mockResolvedValue([
      makeEstimate({
        items: [
          { id: 'i-1', type: 'part', description: 'Clip', partNumber: null, quantity: 2, unitCost: null, unitPrice: null, lineTotal: null, lineCostTotal: null, approvalStatus: 'pending', sortOrder: 0 },
        ],
      }),
    ]);
    render(<EstimateSection jobId="j-1" />);
    expect((await screen.findByTestId('items-table')).textContent).not.toMatch(/\$|NaN/);
  });
});

describe('EstimateSection — discount cap and approval threshold come from the garage profile (D6)', () => {
  function loadProfile(discountLimitPercent: number, estimateApprovalThreshold: number) {
    useGarageStore.getState().setProfile({
      name: 'G', currency: 'USD', timezone: 'UTC', discountLimitPercent, estimateApprovalThreshold,
    });
  }

  it('uses the profile cap for the manager warning and the profile threshold in the banner', async () => {
    loadProfile(8, 750);
    setRole('manager');
    mockedList.mockResolvedValue([makeEstimate({ status: 'pending_owner_approval', subtotal: 900, total: 900 })]);
    render(<EstimateSection jobId="j-1" />);
    expect(await screen.findByTestId('pending-owner-approval-banner')).toHaveTextContent('$750.00');
    expect(screen.getByTestId('pending-owner-approval-banner')).not.toHaveTextContent('$500.00');
    cleanup();

    mockedList.mockResolvedValue([makeEstimate()]);
    render(<EstimateSection jobId="j-1" />);
    const input = await screen.findByTestId('discount-percent-input');
    await userEvent.type(input, '10');
    expect(screen.getByTestId('manager-discount-cap-warning')).toHaveTextContent('up to 8%');
    expect(screen.getByTestId('apply-discount')).toBeDisabled();
    await userEvent.clear(input);
    await userEvent.type(input, '8');
    expect(screen.queryByTestId('manager-discount-cap-warning')).toBeNull();
  });

  it('falls back to 15% and 500 until the profile has loaded', async () => {
    setRole('manager');
    mockedList.mockResolvedValue([makeEstimate()]);
    render(<EstimateSection jobId="j-1" />);
    await userEvent.type(await screen.findByTestId('discount-percent-input'), '16');
    expect(screen.getByTestId('manager-discount-cap-warning')).toHaveTextContent('up to 15%');
    cleanup();
    mockedList.mockResolvedValue([makeEstimate({ status: 'pending_owner_approval', subtotal: 900, total: 900 })]);
    render(<EstimateSection jobId="j-1" />);
    expect(await screen.findByTestId('pending-owner-approval-banner')).toHaveTextContent('$500.00');
  });
});
