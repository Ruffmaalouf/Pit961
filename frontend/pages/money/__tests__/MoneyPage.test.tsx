import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { makeListItem } from '@/features/invoices/__tests__/invoiceFixtures';
import { signInAs } from '@/lib/test-utils';
import { MoneyPage } from '@/pages/money/MoneyPage';
import { ApiError } from '@/services/apiClient';
import { resetAuthStore } from '@/stores/authStore';

vi.mock('@/features/invoices/api', () => ({
  listInvoices: vi.fn(),
}));

import * as invoicesApi from '@/features/invoices/api';

const mockedList = vi.mocked(invoicesApi.listInvoices);

const ITEMS = [
  makeListItem({ id: 'a', invoiceNumber: 'INV-000003', jobNumber: 'J-000010', customerName: 'Hana Youssef', status: 'partial', total: 410, totalPaid: 150, balanceDue: 260 }),
  makeListItem({ id: 'b', invoiceNumber: 'INV-000002', jobNumber: 'J-000009', customerName: 'Maria Delgado', status: 'paid', total: 350, totalPaid: 350, balanceDue: 0 }),
  makeListItem({ id: 'c', invoiceNumber: 'INV-000001', jobNumber: 'J-000008', customerName: 'Omar Farouk', status: 'voided', total: 980, totalPaid: 0, balanceDue: 0 }),
];

function renderPage() {
  return render(
    <MemoryRouter initialEntries={['/money']}>
      <Routes>
        <Route path="/money" element={<MoneyPage />} />
        <Route path="/invoices/:id" element={<div data-testid="invoice-stub" />} />
      </Routes>
    </MemoryRouter>,
  );
}

beforeEach(() => {
  signInAs('accountant');
  mockedList.mockResolvedValue({ items: ITEMS, totalCount: 3, page: 1, pageSize: 25 });
});

afterEach(() => {
  vi.resetAllMocks();
  resetAuthStore('unauthenticated');
});

describe('MoneyPage', () => {
  it('lists invoices newest first with number, job, customer, status, total, paid, balance and issued date', async () => {
    renderPage();
    const row = await screen.findByTestId('invoice-row-a');
    expect(mockedList).toHaveBeenCalledWith(expect.objectContaining({ status: undefined, page: 1, pageSize: 25 }));
    expect(row).toHaveAttribute('href', '/invoices/a');
    for (const text of ['INV-000003', 'J-000010', 'Hana Youssef', 'Partial', '410.00', '150.00', '260.00', 'Dec 10, 2026']) {
      expect(row).toHaveTextContent(text);
    }
    expect(screen.getByTestId('invoice-row-c')).toHaveClass('is-voided');
    expect(screen.getByTestId('invoice-row-status-c')).toHaveTextContent('Voided');
  });

  it('opens the invoice page from a row', async () => {
    renderPage();
    await userEvent.click(await screen.findByTestId('invoice-row-b'));
    expect(await screen.findByTestId('invoice-stub')).toBeInTheDocument();
  });

  it('shows only figures the data supports: server count, page sums labelled as such, and no invented metrics', async () => {
    renderPage();
    await screen.findByTestId('invoice-row-a');
    expect(screen.getByTestId('money-kpi-count')).toHaveTextContent('3');
    expect(screen.getByTestId('money-kpi-page-balance')).toHaveTextContent('260.00');
    expect(screen.getByText('BALANCE DUE · THIS PAGE')).toBeInTheDocument();
    expect(screen.getByTestId('money-kpi-page-collected')).toHaveTextContent('500.00');
    expect(screen.getByText('COLLECTED · THIS PAGE')).toBeInTheDocument();
    expect(screen.getByText('payment-timing report not available yet')).toBeInTheDocument();
    // Prototype figures with no backing API never appear.
    expect(screen.queryByText(/\$2,340|\$1,980|1\.4d/)).toBeNull();
  });

  it('filters by status and resets to page 1', async () => {
    mockedList.mockResolvedValue({ items: ITEMS, totalCount: 60, page: 1, pageSize: 25 });
    renderPage();
    await screen.findByTestId('invoice-row-a');
    await userEvent.click(screen.getByTestId('money-page-next'));
    await waitFor(() => expect(mockedList).toHaveBeenLastCalledWith(expect.objectContaining({ page: 2 })));

    await userEvent.click(await screen.findByTestId('money-filter-unpaid'));
    await waitFor(() =>
      expect(mockedList).toHaveBeenLastCalledWith(expect.objectContaining({ status: 'unpaid', page: 1 })),
    );
    expect(screen.getByTestId('money-filter-unpaid')).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByTestId('money-filter-all')).toHaveAttribute('aria-pressed', 'false');

    for (const [key, status] of [['partial', 'partial'], ['paid', 'paid'], ['voided', 'voided']]) {
      await userEvent.click(screen.getByTestId(`money-filter-${key}`));
      await waitFor(() => expect(mockedList).toHaveBeenLastCalledWith(expect.objectContaining({ status })));
    }
    await userEvent.click(screen.getByTestId('money-filter-all'));
    await waitFor(() => expect(mockedList).toHaveBeenLastCalledWith(expect.objectContaining({ status: undefined })));
  });

  it('pages through results like the customers list', async () => {
    mockedList.mockResolvedValue({ items: ITEMS, totalCount: 60, page: 1, pageSize: 25 });
    renderPage();
    const pagination = await screen.findByTestId('money-pagination');
    expect(pagination).toHaveTextContent('Page 1 of 3 · 60 invoices');
    expect(within(pagination).getByTestId('money-page-prev')).toBeDisabled();
    await userEvent.click(within(pagination).getByTestId('money-page-next'));
    expect(await screen.findByTestId('money-pagination')).toHaveTextContent('Page 2 of 3');
    expect(mockedList).toHaveBeenLastCalledWith(expect.objectContaining({ page: 2 }));
  });

  it('hides pagination when everything fits on one page', async () => {
    renderPage();
    await screen.findByTestId('invoice-row-a');
    expect(screen.queryByTestId('money-pagination')).toBeNull();
  });

  it('shows loading, then an empty state', async () => {
    let resolve: (v: Awaited<ReturnType<typeof invoicesApi.listInvoices>>) => void = () => {};
    mockedList.mockReturnValueOnce(new Promise((r) => { resolve = r; }));
    renderPage();
    expect(screen.getByTestId('money-loading')).toBeInTheDocument();
    expect(screen.getByTestId('money-kpi-count')).toHaveTextContent('—');
    resolve({ items: [], totalCount: 0, page: 1, pageSize: 25 });
    expect(await screen.findByTestId('money-empty')).toHaveTextContent('No invoices yet');
  });

  it('shows an error with retry', async () => {
    mockedList.mockRejectedValueOnce(new ApiError({ status: 500, title: 'Ledger unavailable.' }));
    renderPage();
    expect(await screen.findByTestId('money-error')).toHaveTextContent('Ledger unavailable.');
    expect(screen.getByTestId('money-kpi-count')).toHaveTextContent('—');
    await userEvent.click(screen.getByRole('button', { name: /try again/i }));
    expect(await screen.findByTestId('invoice-row-a')).toBeInTheDocument();
  });

  it('shows the no-access state on a 403', async () => {
    mockedList.mockRejectedValueOnce(new ApiError({ status: 403, title: 'Forbidden.' }));
    renderPage();
    expect(await screen.findByTestId('money-no-access')).toBeInTheDocument();
  });

  it('never requests invoices for a mechanic', () => {
    signInAs('mechanic');
    renderPage();
    expect(screen.getByTestId('money-no-access')).toHaveTextContent("You don't have access to invoices");
    expect(mockedList).not.toHaveBeenCalled();
  });

  it.each(['owner', 'manager', 'advisor', 'accountant'])('is available to a %s', async (role) => {
    signInAs(role);
    renderPage();
    expect(await screen.findByTestId('invoice-row-a')).toBeInTheDocument();
  });
});

describe('MoneyPage — row currency', () => {
  it('formats every row in its own invoice currency and shows plain page totals when the page mixes currencies', async () => {
    signInAs('accountant');
    mockedList.mockResolvedValue({
      items: [
        makeListItem({ id: 'eur', invoiceNumber: 'INV-000010', total: 410, totalPaid: 0, balanceDue: 410, currency: 'EUR' }),
        makeListItem({ id: 'usd', invoiceNumber: 'INV-000011', total: 120, totalPaid: 0, balanceDue: 120, currency: 'USD' }),
      ],
      totalCount: 2,
      page: 1,
      pageSize: 25,
    });
    renderPage();
    expect(await screen.findByTestId('invoice-row-eur')).toHaveTextContent('€410.00');
    expect(screen.getByTestId('invoice-row-usd')).toHaveTextContent('$120.00');
    expect(screen.getByTestId('money-kpi-page-balance').textContent).toBe('530.00');
  });
});
