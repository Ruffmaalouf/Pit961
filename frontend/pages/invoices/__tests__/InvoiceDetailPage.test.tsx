import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { makeInvoice, makePayment } from '@/features/invoices/__tests__/invoiceFixtures';
import { signInAs } from '@/lib/test-utils';
import { InvoiceDetailPage } from '@/pages/invoices/InvoiceDetailPage';
import { ApiError } from '@/services/apiClient';
import { resetAuthStore } from '@/stores/authStore';
import type { InvoiceDetailDto } from '@/types/api';

vi.mock('@/features/invoices/api', () => ({
  getInvoice: vi.fn(),
  createPaymentIntent: vi.fn(),
  recordPayment: vi.fn(),
  voidInvoice: vi.fn(),
}));

import * as invoicesApi from '@/features/invoices/api';

const mockedGet = vi.mocked(invoicesApi.getInvoice);
const mockedIntent = vi.mocked(invoicesApi.createPaymentIntent);
const mockedRecord = vi.mocked(invoicesApi.recordPayment);
const mockedVoid = vi.mocked(invoicesApi.voidInvoice);

const CONFLICT = 'This invoice was updated by someone else. Please refresh and try again.';
const networkError = () =>
  new ApiError({ status: 0, title: 'Could not reach the server. Check your connection and try again.', isNetworkError: true });

function intent(key: string) {
  return { idempotencyKey: key, invoiceId: 'inv-1', createdAt: '2026-12-11T10:00:00.000Z' };
}

function renderPage() {
  return render(
    <MemoryRouter initialEntries={['/invoices/inv-1']}>
      <Routes>
        <Route path="/invoices/:id" element={<InvoiceDetailPage />} />
        <Route path="/jobs/:id" element={<div data-testid="job-stub" />} />
        <Route path="/money" element={<div data-testid="money-stub" />} />
      </Routes>
    </MemoryRouter>,
  );
}

async function openPayment() {
  await userEvent.click(await screen.findByTestId('record-payment-button'));
  return screen.findByTestId('record-payment-dialog');
}

beforeEach(() => {
  signInAs('owner');
  mockedGet.mockResolvedValue(makeInvoice());
  mockedIntent.mockResolvedValueOnce(intent('key-1')).mockResolvedValueOnce(intent('key-2'));
});

afterEach(() => {
  vi.resetAllMocks();
  resetAuthStore('unauthenticated');
});

describe('InvoiceDetailPage — zero-total invoices and comma amounts', () => {
  it('treats a zero-total paid invoice as settled: no pay button, "Settled in full", Paid chip', async () => {
    mockedGet.mockResolvedValue(
      makeInvoice({ status: 'paid', subtotal: 0, discountAmount: 0, total: 0, totalPaid: 0, balanceDue: 0, lineItems: [] }),
    );
    renderPage();
    expect(await screen.findByTestId('invoice-status')).toHaveTextContent('Paid');
    expect(screen.getByTestId('invoice-settled')).toBeInTheDocument();
    expect(screen.queryByTestId('record-payment-button')).toBeNull();
  });

  it('shows a legacy zero-total invoice still stored as unpaid as Paid/settled rather than Unpaid with no way to pay', async () => {
    mockedGet.mockResolvedValue(
      makeInvoice({ status: 'unpaid', subtotal: 0, discountAmount: 0, total: 0, totalPaid: 0, balanceDue: 0, lineItems: [] }),
    );
    renderPage();
    expect(await screen.findByTestId('invoice-status')).toHaveTextContent('Paid');
    expect(screen.queryByText('Unpaid')).toBeNull();
    expect(screen.getByTestId('invoice-settled')).toBeInTheDocument();
  });

  it('accepts a comma decimal separator in the payment amount ("10,50" is 10.50)', async () => {
    mockedRecord.mockResolvedValueOnce(makeInvoice({ status: 'partial', totalPaid: 10.5, balanceDue: 224.5, payments: [makePayment({ id: 'p-c', amount: 10.5 })] }));
    renderPage();
    const dialog = await openPayment();
    const amount = within(dialog).getByTestId('payment-amount-input');
    await userEvent.clear(amount);
    await userEvent.type(amount, '10,50');
    await waitFor(() => expect(within(dialog).getByTestId('payment-submit')).toBeEnabled());
    await userEvent.click(within(dialog).getByTestId('payment-submit'));
    await waitFor(() => expect(mockedRecord).toHaveBeenCalledTimes(1));
    expect(mockedRecord.mock.calls[0][1]).toEqual(expect.objectContaining({ amount: 10.5 }));
  });

  it('still rejects an ambiguous thousands-style amount ("1,234.50") and a third decimal', async () => {
    renderPage();
    const dialog = await openPayment();
    const amount = within(dialog).getByTestId('payment-amount-input');
    await waitFor(() => expect(within(dialog).getByTestId('payment-submit')).toBeEnabled());
    await userEvent.clear(amount);
    await userEvent.type(amount, '1,234.50');
    await userEvent.click(within(dialog).getByTestId('payment-submit'));
    expect(await within(dialog).findByText('Enter an amount with at most two decimal places.')).toBeInTheDocument();
    await userEvent.clear(amount);
    await userEvent.type(amount, '10,505');
    await userEvent.click(within(dialog).getByTestId('payment-submit'));
    expect(await within(dialog).findByText('Enter an amount with at most two decimal places.')).toBeInTheDocument();
    expect(mockedRecord).not.toHaveBeenCalled();
  });
});

describe('InvoiceDetailPage — document and states', () => {
  it('renders the invoice document from the server: number, status, job link, lines, totals and balance', async () => {
    renderPage();
    expect(await screen.findByTestId('invoice-number')).toHaveTextContent('INV-000042');
    expect(screen.getByTestId('invoice-status')).toHaveTextContent('Unpaid');
    expect(screen.getByTestId('invoice-job-link')).toHaveAttribute('href', '/jobs/j-1');
    expect(screen.getByTestId('invoice-job-link')).toHaveTextContent('J-000001');
    expect(screen.getByTestId('invoice-customer-link')).toHaveAttribute('href', '/customers/c-1');
    expect(screen.getByTestId('invoice-vehicle')).toHaveTextContent('2018 Toyota Corolla · 123456');

    const rows = within(screen.getByTestId('invoice-line-items')).getAllByRole('row').slice(1);
    // Sorted by sortOrder: the part (0) before the labor line (1).
    expect(rows[0]).toHaveTextContent('Front control arm');
    expect(rows[0]).toHaveTextContent('OEM-31126769797');
    expect(rows[0]).toHaveTextContent('$75.00');
    expect(rows[0]).toHaveTextContent('$150.00');
    expect(rows[1]).toHaveTextContent('Replace front control arms');

    expect(screen.getByTestId('invoice-subtotal')).toHaveTextContent('$250.00');
    expect(screen.getByTestId('invoice-discount')).toHaveTextContent('-$15.00');
    expect(screen.getByTestId('invoice-tax')).toHaveTextContent('$0.00');
    expect(screen.getByTestId('invoice-total')).toHaveTextContent('$235.00');
    expect(screen.getByTestId('invoice-total-paid')).toHaveTextContent('$0.00');
    expect(screen.getByTestId('invoice-balance-due')).toHaveTextContent('$235.00');
    expect(screen.getByTestId('invoice-payments-empty')).toBeInTheDocument();
    expect(mockedGet).toHaveBeenCalledWith('inv-1');
  });

  it('shows the loading state first', () => {
    mockedGet.mockReturnValue(new Promise(() => {}));
    renderPage();
    expect(screen.getByTestId('invoice-loading')).toBeInTheDocument();
  });

  it('shows not-found for a 404', async () => {
    mockedGet.mockRejectedValue(new ApiError({ status: 404, title: 'Not found.' }));
    renderPage();
    expect(await screen.findByTestId('invoice-not-found')).toBeInTheDocument();
  });

  it('shows the no-access state for a 403', async () => {
    mockedGet.mockRejectedValue(new ApiError({ status: 403, title: 'Forbidden.' }));
    renderPage();
    expect(await screen.findByTestId('invoice-no-access')).toHaveTextContent("You don't have access to invoices");
  });

  it('shows an error with retry for other failures', async () => {
    mockedGet.mockRejectedValueOnce(new ApiError({ status: 500, title: 'Server down.' }));
    renderPage();
    expect(await screen.findByTestId('invoice-error')).toHaveTextContent('Server down.');
    await userEvent.click(screen.getByRole('button', { name: /try again/i }));
    expect(await screen.findByTestId('invoice-number')).toHaveTextContent('INV-000042');
  });

  it('never requests the invoice for a mechanic and shows the no-access state', () => {
    signInAs('mechanic');
    renderPage();
    expect(screen.getByTestId('invoice-no-access')).toHaveTextContent("You don't have access to invoices");
    expect(mockedGet).not.toHaveBeenCalled();
  });

  it('lists the payment history with amount, method label, reference, notes, recorder and time', async () => {
    mockedGet.mockResolvedValue(
      makeInvoice({
        status: 'partial', totalPaid: 100, balanceDue: 135,
        payments: [makePayment({ id: 'p-9', amount: 100, method: 'bank_transfer', reference: 'TRX-77', notes: 'Deposit' })],
      }),
    );
    renderPage();
    const row = await screen.findByTestId('payment-p-9');
    expect(row).toHaveTextContent('$100.00');
    expect(row).toHaveTextContent('Bank transfer');
    expect(row).toHaveTextContent('Ref TRX-77');
    expect(row).toHaveTextContent('Deposit');
    expect(row).toHaveTextContent('Rima Haddad');
  });

  it('marks a voided invoice with its reason and offers no payment or void action', async () => {
    mockedGet.mockResolvedValue(
      makeInvoice({ status: 'voided', balanceDue: 0, voidReason: 'Wrong labor rate', voidedAt: '2026-12-11T09:00:00.000Z' }),
    );
    renderPage();
    expect(await screen.findByTestId('invoice-voided-banner')).toHaveTextContent('Wrong labor rate');
    expect(screen.getByTestId('invoice-status')).toHaveTextContent('Voided');
    expect(screen.queryByTestId('record-payment-button')).toBeNull();
    expect(screen.queryByTestId('void-invoice-button')).toBeNull();
  });

  it('shows "Settled in full" and no payment action on a paid invoice', async () => {
    mockedGet.mockResolvedValue(
      makeInvoice({ status: 'paid', totalPaid: 235, balanceDue: 0, payments: [makePayment({ amount: 235 })] }),
    );
    renderPage();
    expect(await screen.findByTestId('invoice-settled')).toBeInTheDocument();
    expect(screen.queryByTestId('record-payment-button')).toBeNull();
    expect(screen.queryByTestId('void-invoice-button')).toBeNull();
  });
});

describe('InvoiceDetailPage — role matrix', () => {
  it.each([
    ['owner', true, true],
    ['manager', true, false],
    ['advisor', true, false],
    ['accountant', false, false],
  ])('%s: record payment %s, void %s, print always', async (role, canPay, canVoid) => {
    signInAs(role);
    renderPage();
    await screen.findByTestId('invoice-number');
    expect(Boolean(screen.queryByTestId('record-payment-button'))).toBe(canPay);
    expect(Boolean(screen.queryByTestId('void-invoice-button'))).toBe(canVoid);
    expect(screen.getByTestId('print-invoice-button')).toBeInTheDocument();
  });

  it('hides Void from the owner once any payment exists', async () => {
    mockedGet.mockResolvedValue(
      makeInvoice({ status: 'partial', totalPaid: 50, balanceDue: 185, payments: [makePayment({ amount: 50 })] }),
    );
    renderPage();
    await screen.findByTestId('invoice-number');
    expect(screen.getByTestId('record-payment-button')).toBeInTheDocument();
    expect(screen.queryByTestId('void-invoice-button')).toBeNull();
  });

  it('prints through window.print', async () => {
    const print = vi.spyOn(window, 'print').mockImplementation(() => {});
    renderPage();
    await userEvent.click(await screen.findByTestId('print-invoice-button'));
    expect(print).toHaveBeenCalledTimes(1);
    print.mockRestore();
  });
});

describe('InvoiceDetailPage — record payment (idempotency flow)', () => {
  const partial = (key?: string): InvoiceDetailDto =>
    makeInvoice({
      status: 'partial', totalPaid: 100, balanceDue: 135,
      payments: [makePayment({ id: key ?? 'p-new', amount: 100, method: 'card' })],
    });

  it('requests a payment intent when the form opens and defaults the amount to the balance due', async () => {
    renderPage();
    const dialog = await openPayment();
    await waitFor(() => expect(mockedIntent).toHaveBeenCalledTimes(1));
    expect(mockedIntent).toHaveBeenCalledWith('inv-1');
    expect(within(dialog).getByTestId('payment-amount-input')).toHaveValue('235.00');
    expect(within(dialog).getByTestId('payment-remaining')).toHaveTextContent('$235.00');
    const methods = within(dialog).getAllByRole('option').map((o) => [o.getAttribute('value'), o.textContent]);
    expect(methods).toEqual([
      ['cash', 'Cash'], ['card', 'Card'], ['bank_transfer', 'Bank transfer'], ['cheque', 'Cheque'], ['other', 'Other'],
    ]);
  });

  it('records with the issued key, replaces the invoice, announces the result and discards the key', async () => {
    mockedRecord.mockResolvedValueOnce(partial());
    renderPage();
    const dialog = await openPayment();
    const amount = within(dialog).getByTestId('payment-amount-input');
    await userEvent.clear(amount);
    await userEvent.type(amount, '100');
    await userEvent.selectOptions(within(dialog).getByTestId('payment-method-select'), 'card');
    await userEvent.type(within(dialog).getByTestId('payment-reference-input'), 'SLIP-1');
    await waitFor(() => expect(within(dialog).getByTestId('payment-submit')).toBeEnabled());
    await userEvent.click(within(dialog).getByTestId('payment-submit'));

    await waitFor(() => expect(mockedRecord).toHaveBeenCalledTimes(1));
    expect(mockedRecord.mock.calls[0][0]).toBe('inv-1');
    expect(mockedRecord.mock.calls[0][1]).toEqual({
      idempotencyKey: 'key-1', amount: 100, method: 'card', reference: 'SLIP-1', notes: null,
    });
    expect(mockedRecord.mock.calls[0][2]).toBeInstanceOf(AbortSignal);

    await waitFor(() => expect(screen.queryByTestId('record-payment-dialog')).toBeNull());
    expect(screen.getByTestId('invoice-status')).toHaveTextContent('Partial');
    expect(screen.getByTestId('invoice-balance-due')).toHaveTextContent('$135.00');
    expect(screen.getByTestId('payment-result')).toHaveTextContent('Payment of $100.00 recorded. Balance due $135.00.');

    // The next payment starts from a fresh intent: the used key is gone.
    mockedRecord.mockResolvedValueOnce(makeInvoice({ status: 'paid', totalPaid: 235, balanceDue: 0 }));
    const second = await openPayment();
    await waitFor(() => expect(mockedIntent).toHaveBeenCalledTimes(2));
    expect(within(second).getByTestId('payment-amount-input')).toHaveValue('135.00');
    await waitFor(() => expect(within(second).getByTestId('payment-submit')).toBeEnabled());
    await userEvent.click(within(second).getByTestId('payment-submit'));
    await waitFor(() => expect(mockedRecord).toHaveBeenCalledTimes(2));
    expect(mockedRecord.mock.calls[1][1]).toEqual(expect.objectContaining({ idempotencyKey: 'key-2', amount: 135 }));
    expect(await screen.findByTestId('invoice-settled')).toBeInTheDocument();
  });

  it('treats a 200 replay exactly like a 201: the returned invoice replaces the page and the form closes', async () => {
    // The API module resolves 200 and 201 alike; a replay returns the original payment state.
    mockedRecord.mockResolvedValueOnce(partial('p-original'));
    renderPage();
    const dialog = await openPayment();
    const amount = within(dialog).getByTestId('payment-amount-input');
    await userEvent.clear(amount);
    await userEvent.type(amount, '100');
    await waitFor(() => expect(within(dialog).getByTestId('payment-submit')).toBeEnabled());
    await userEvent.click(within(dialog).getByTestId('payment-submit'));
    await waitFor(() => expect(screen.queryByTestId('record-payment-dialog')).toBeNull());
    expect(screen.getByTestId('payment-p-original')).toBeInTheDocument();
  });

  it('keeps the SAME key and body after a network failure, locks the fields, and retries the identical payment', async () => {
    mockedRecord.mockRejectedValueOnce(networkError()).mockResolvedValueOnce(partial());
    renderPage();
    const dialog = await openPayment();
    const amount = within(dialog).getByTestId('payment-amount-input');
    await userEvent.clear(amount);
    await userEvent.type(amount, '100');
    await userEvent.selectOptions(within(dialog).getByTestId('payment-method-select'), 'cheque');
    await waitFor(() => expect(within(dialog).getByTestId('payment-submit')).toBeEnabled());
    await userEvent.click(within(dialog).getByTestId('payment-submit'));

    const retry = await within(dialog).findByTestId('payment-retry');
    expect(within(dialog).getByTestId('form-error-banner')).toHaveTextContent(/may not have reached the server/i);
    expect(within(dialog).getByTestId('payment-amount-input')).toBeDisabled();
    expect(within(dialog).getByTestId('payment-method-select')).toBeDisabled();

    await userEvent.click(retry);
    await waitFor(() => expect(mockedRecord).toHaveBeenCalledTimes(2));
    expect(mockedRecord.mock.calls[1][1]).toEqual(mockedRecord.mock.calls[0][1]);
    expect(mockedRecord.mock.calls[1][1]).toEqual({
      idempotencyKey: 'key-1', amount: 100, method: 'cheque', reference: null, notes: null,
    });
    // No new intent was fetched for the retry.
    expect(mockedIntent).toHaveBeenCalledTimes(1);
    await waitFor(() => expect(screen.queryByTestId('record-payment-dialog')).toBeNull());
  });

  it('re-reads the invoice when the form is closed while a payment outcome is unknown', async () => {
    mockedRecord.mockRejectedValueOnce(networkError());
    renderPage();
    const dialog = await openPayment();
    await waitFor(() => expect(within(dialog).getByTestId('payment-submit')).toBeEnabled());
    await userEvent.click(within(dialog).getByTestId('payment-submit'));
    await within(dialog).findByTestId('payment-retry');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(mockedGet).toHaveBeenCalledTimes(2));
  });

  it('cannot double-submit while the request is in flight', async () => {
    let resolve: (value: InvoiceDetailDto) => void = () => {};
    mockedRecord.mockReturnValueOnce(new Promise((r) => { resolve = r; }));
    renderPage();
    const dialog = await openPayment();
    await waitFor(() => expect(within(dialog).getByTestId('payment-submit')).toBeEnabled());
    const submit = within(dialog).getByTestId('payment-submit');
    await userEvent.click(submit);
    await userEvent.click(submit);
    await userEvent.dblClick(submit);
    expect(mockedRecord).toHaveBeenCalledTimes(1);
    expect(submit).toBeDisabled();
    resolve(partial());
    await waitFor(() => expect(screen.queryByTestId('record-payment-dialog')).toBeNull());
    expect(mockedRecord).toHaveBeenCalledTimes(1);
  });

  it.each([
    ['', 'Enter the amount received.'],
    ['0', 'The amount must be greater than zero.'],
    ['10.555', 'Enter an amount with at most two decimal places.'],
    ['abc', 'Enter an amount with at most two decimal places.'],
    ['235.01', 'The amount cannot exceed the balance due ($235.00).'],
  ])('rejects amount "%s" before calling the API', async (value, message) => {
    renderPage();
    const dialog = await openPayment();
    const amount = within(dialog).getByTestId('payment-amount-input');
    await userEvent.clear(amount);
    if (value) await userEvent.type(amount, value);
    await waitFor(() => expect(within(dialog).getByTestId('payment-submit')).toBeEnabled());
    await userEvent.click(within(dialog).getByTestId('payment-submit'));
    expect(await within(dialog).findByText(message)).toBeInTheDocument();
    expect(mockedRecord).not.toHaveBeenCalled();
  });

  it('accepts exactly the balance due with two decimals', async () => {
    mockedRecord.mockResolvedValueOnce(makeInvoice({ status: 'paid', totalPaid: 235, balanceDue: 0 }));
    renderPage();
    const dialog = await openPayment();
    await waitFor(() => expect(within(dialog).getByTestId('payment-submit')).toBeEnabled());
    await userEvent.click(within(dialog).getByTestId('payment-submit'));
    await waitFor(() => expect(mockedRecord).toHaveBeenCalledTimes(1));
    expect(mockedRecord.mock.calls[0][1].amount).toBe(235);
  });

  it('shows an intent failure with a retry, and blocks submitting until a key is issued', async () => {
    mockedIntent.mockReset();
    mockedIntent
      .mockRejectedValueOnce(new ApiError({ status: 409, title: 'This invoice is already fully paid.' }))
      .mockResolvedValueOnce(intent('key-9'));
    renderPage();
    const dialog = await openPayment();
    expect(await within(dialog).findByTestId('payment-intent-error')).toHaveTextContent('This invoice is already fully paid.');
    expect(within(dialog).getByTestId('payment-submit')).toBeDisabled();
    await userEvent.click(within(dialog).getByTestId('payment-intent-retry'));
    await waitFor(() => expect(within(dialog).getByTestId('payment-submit')).toBeEnabled());
    expect(within(dialog).queryByTestId('payment-intent-error')).toBeNull();
    expect(mockedIntent).toHaveBeenCalledTimes(2);
  });

  it('shows a 400 title verbatim, unlocks the form and keeps the same key', async () => {
    mockedRecord
      .mockRejectedValueOnce(new ApiError({ status: 400, title: 'Amount is too large.' }))
      .mockResolvedValueOnce(partial());
    renderPage();
    const dialog = await openPayment();
    await waitFor(() => expect(within(dialog).getByTestId('payment-submit')).toBeEnabled());
    await userEvent.click(within(dialog).getByTestId('payment-submit'));
    expect(await within(dialog).findByTestId('form-error-banner')).toHaveTextContent('Amount is too large.');
    expect(within(dialog).getByTestId('payment-amount-input')).toBeEnabled();
    const amount = within(dialog).getByTestId('payment-amount-input');
    await userEvent.clear(amount);
    await userEvent.type(amount, '100');
    await userEvent.click(within(dialog).getByTestId('payment-submit'));
    await waitFor(() => expect(mockedRecord).toHaveBeenCalledTimes(2));
    expect(mockedRecord.mock.calls[1][1]).toEqual(expect.objectContaining({ idempotencyKey: 'key-1', amount: 100 }));
    expect(mockedIntent).toHaveBeenCalledTimes(1);
  });

  it('shows the "updated by someone else" 409 verbatim and reloads the invoice', async () => {
    mockedRecord.mockRejectedValueOnce(new ApiError({ status: 409, title: CONFLICT }));
    mockedGet.mockResolvedValueOnce(makeInvoice()).mockResolvedValueOnce(
      makeInvoice({ status: 'partial', totalPaid: 35, balanceDue: 200, payments: [makePayment({ amount: 35 })] }),
    );
    renderPage();
    const dialog = await openPayment();
    await waitFor(() => expect(within(dialog).getByTestId('payment-submit')).toBeEnabled());
    await userEvent.click(within(dialog).getByTestId('payment-submit'));
    expect(await within(dialog).findByTestId('form-error-banner')).toHaveTextContent(CONFLICT);
    await waitFor(() => expect(mockedGet).toHaveBeenCalledTimes(2));
    expect(await within(dialog).findByTestId('payment-remaining')).toHaveTextContent('$200.00');
  });

  it('shows an overpayment 409 verbatim', async () => {
    mockedRecord.mockRejectedValueOnce(new ApiError({ status: 409, title: 'The payment exceeds the balance due (35.00).' }));
    renderPage();
    const dialog = await openPayment();
    await waitFor(() => expect(within(dialog).getByTestId('payment-submit')).toBeEnabled());
    await userEvent.click(within(dialog).getByTestId('payment-submit'));
    expect(await within(dialog).findByTestId('form-error-banner')).toHaveTextContent('The payment exceeds the balance due (35.00).');
  });

  it('fetches a new intent when the server says the key was used for a different payment', async () => {
    mockedRecord.mockRejectedValueOnce(
      new ApiError({ status: 409, title: 'This idempotency key was already used for a different payment.' }),
    );
    renderPage();
    const dialog = await openPayment();
    await waitFor(() => expect(within(dialog).getByTestId('payment-submit')).toBeEnabled());
    await userEvent.click(within(dialog).getByTestId('payment-submit'));
    expect(await within(dialog).findByTestId('form-error-banner')).toHaveTextContent('already used for a different payment');
    await waitFor(() => expect(mockedIntent).toHaveBeenCalledTimes(2));
  });
});

describe('InvoiceDetailPage — void', () => {
  it('requires a reason, states that the job returns to Completed, and voids with the trimmed reason', async () => {
    mockedVoid.mockResolvedValueOnce(
      makeInvoice({ status: 'voided', balanceDue: 0, voidReason: 'Wrong labor rate', voidedAt: '2026-12-11T09:00:00.000Z' }),
    );
    renderPage();
    await userEvent.click(await screen.findByTestId('void-invoice-button'));
    const dialog = await screen.findByTestId('void-invoice-dialog');
    expect(within(dialog).getByTestId('void-invoice-statement')).toHaveTextContent(
      'The job returns to Completed so a corrected invoice can be issued.',
    );
    expect(within(dialog).getByTestId('void-reason-input')).toHaveAttribute('maxLength', '500');

    await userEvent.click(within(dialog).getByTestId('void-invoice-submit'));
    expect(await within(dialog).findByText('Enter why this invoice is being voided.')).toBeInTheDocument();
    expect(mockedVoid).not.toHaveBeenCalled();

    await userEvent.type(within(dialog).getByTestId('void-reason-input'), '  Wrong labor rate  ');
    await userEvent.click(within(dialog).getByTestId('void-invoice-submit'));
    await waitFor(() => expect(mockedVoid).toHaveBeenCalledWith('inv-1', { reason: 'Wrong labor rate' }));
    await waitFor(() => expect(screen.queryByTestId('void-invoice-dialog')).toBeNull());
    expect(screen.getByTestId('invoice-voided-banner')).toHaveTextContent('Wrong labor rate');
    expect(screen.queryByTestId('void-invoice-button')).toBeNull();
    expect(screen.queryByTestId('record-payment-button')).toBeNull();
  });

  it('shows a void 409 verbatim and reloads the invoice', async () => {
    mockedVoid.mockRejectedValueOnce(new ApiError({ status: 409, title: 'An invoice with recorded payments cannot be voided.' }));
    renderPage();
    await userEvent.click(await screen.findByTestId('void-invoice-button'));
    const dialog = await screen.findByTestId('void-invoice-dialog');
    await userEvent.type(within(dialog).getByTestId('void-reason-input'), 'Duplicate');
    await userEvent.click(within(dialog).getByTestId('void-invoice-submit'));
    expect(await within(dialog).findByTestId('form-error-banner')).toHaveTextContent(
      'An invoice with recorded payments cannot be voided.',
    );
    await waitFor(() => expect(mockedGet).toHaveBeenCalledTimes(2));
  });
});
