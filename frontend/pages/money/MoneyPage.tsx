import { useEffect, useState } from 'react';
import { Link } from 'react-router-dom';
import { Button } from '@/components/ui/button';
import { Spinner } from '@/components/ui/spinner';
import * as invoicesApi from '@/features/invoices/api';
import { InvoiceNoAccess, InvoiceStatusChip, effectiveInvoiceStatus, invoiceStatusLabel } from '@/features/invoices/invoiceUi';
import { useCrumb } from '@/hooks/useCrumb';
import { formatAmount, formatDate } from '@/lib/format';
import { canViewInvoices } from '@/lib/permissions';
import { ApiError } from '@/services/apiClient';
import { useAuthStore } from '@/stores/authStore';
import type { InvoiceListItemDto } from '@/types/api';
import '@/pages/customers/customers.css';
import '@/pages/invoices/invoices.css';

export const MONEY_PAGE_SIZE = 25;

export const MONEY_FILTERS: { key: string; label: string; status?: string }[] = [
  { key: 'all', label: 'All' },
  { key: 'unpaid', label: 'Unpaid', status: 'unpaid' },
  { key: 'partial', label: 'Partial', status: 'partial' },
  { key: 'paid', label: 'Paid', status: 'paid' },
  { key: 'voided', label: 'Voided', status: 'voided' },
];

/**
 * Money — "INVOICES, PAYMENTS AND RECEIVABLES" (prototype.html Money screen).
 * KPI tiles only show what the loaded data actually supports: the server's
 * total count for the current filter, and sums over the rows on this page
 * (labelled as such). Aged receivables / days-to-pay / collected-today have no
 * backing API and are shown as "not available yet".
 */
export function MoneyPage() {
  useCrumb('MONEY');
  const role = useAuthStore((state) => state.user?.role);
  const allowed = canViewInvoices(role);
  const [filter, setFilter] = useState('all');
  const [page, setPage] = useState(1);
  const [retry, setRetry] = useState(0);
  const [items, setItems] = useState<InvoiceListItemDto[] | null>(null);
  const [totalCount, setTotalCount] = useState(0);
  const [error, setError] = useState<string | null>(null);
  const [forbidden, setForbidden] = useState(false);

  useEffect(() => {
    if (!allowed) return;
    const controller = new AbortController();
    setItems(null);
    setError(null);
    const status = MONEY_FILTERS.find((f) => f.key === filter)?.status;
    invoicesApi
      .listInvoices({ status, page, pageSize: MONEY_PAGE_SIZE, signal: controller.signal })
      .then((response) => {
        if (controller.signal.aborted) return;
        setItems(response.items);
        setTotalCount(response.totalCount);
      })
      .catch((err) => {
        if (controller.signal.aborted) return;
        if (err instanceof ApiError && err.status === 403) {
          setForbidden(true);
          return;
        }
        setError(err instanceof ApiError ? err.title : 'Something went wrong. Please try again.');
        setItems([]);
      });
    return () => controller.abort();
  }, [allowed, filter, page, retry]);

  if (!allowed || forbidden) {
    return <div className="money-page"><InvoiceNoAccess testId="money-no-access" /></div>;
  }

  const filterLabel = MONEY_FILTERS.find((f) => f.key === filter)?.label ?? 'All';
  const loaded = items !== null && !error;
  const pageCount = Math.max(1, Math.ceil(totalCount / MONEY_PAGE_SIZE));
  const shown = items?.length ?? 0;
  const currencies = new Set((items ?? []).map((item) => item.currency));
  const pageCurrency = currencies.size === 1 ? [...currencies][0] : undefined;
  const pageBalance = (items ?? []).reduce((sum, item) => sum + item.balanceDue, 0);
  const pageCollected = (items ?? []).reduce((sum, item) => sum + item.totalPaid, 0);
  const openOnPage = (items ?? []).filter((item) => item.balanceDue > 0).length;

  return (
    <div className="customer-page money-page" data-testid="money-page">
      <div className="customer-page-heading">
        <div>
          <div className="customer-chapter"><span aria-hidden="true">///</span> THE GARAGE LEDGER</div>
          <h1>Money</h1>
          <p className="customer-page-subtitle">INVOICES, PAYMENTS AND RECEIVABLES</p>
        </div>
      </div>

      <div className="customer-kpis" aria-label="Money overview" data-testid="money-kpis">
        <div className="customer-kpi">
          <span>{filter === 'all' ? 'INVOICES' : `${filterLabel.toUpperCase()} INVOICES`}</span>
          <strong data-testid="money-kpi-count">{loaded ? totalCount : '—'}</strong>
          <small>{filter === 'all' ? 'issued, all time' : 'with this status, all time'}</small>
        </div>
        <div className="customer-kpi customer-kpi-amber">
          <span>BALANCE DUE · THIS PAGE</span>
          <strong data-testid="money-kpi-page-balance">{loaded ? formatAmount(pageBalance, pageCurrency) : '—'}</strong>
          <small>{loaded ? `${openOnPage} open of ${shown} shown` : 'awaiting invoices'}</small>
        </div>
        <div className="customer-kpi customer-kpi-green">
          <span>COLLECTED · THIS PAGE</span>
          <strong data-testid="money-kpi-page-collected">{loaded ? formatAmount(pageCollected, pageCurrency) : '—'}</strong>
          <small>{loaded ? `paid against the ${shown} shown` : 'awaiting invoices'}</small>
        </div>
        <div className="customer-kpi money-kpi-unavailable">
          <span>AVG DAYS TO PAY</span>
          <strong>—</strong>
          <small>payment-timing report not available yet</small>
        </div>
      </div>

      <div className="customer-list-toolbar">
        <div className="money-filters" role="group" aria-label="Filter invoices by status">
          {MONEY_FILTERS.map((option) => (
            <button
              key={option.key}
              type="button"
              className="money-filter"
              aria-pressed={filter === option.key}
              onClick={() => {
                setFilter(option.key);
                setPage(1);
              }}
              data-testid={`money-filter-${option.key}`}
            >
              {option.label}
            </button>
          ))}
        </div>
        <span className="customer-results-note">{loaded ? `${shown} SHOWN · NEWEST FIRST` : 'INVOICES'}</span>
      </div>

      <div className="customer-directory" data-testid="money-invoice-list">
        {items === null ? (
          <div className="customer-state" data-testid="money-loading"><Spinner /><span>Loading invoices…</span></div>
        ) : error ? (
          <div className="customer-state customer-state-error" data-testid="money-error">
            <p>{error}</p>
            <Button variant="outline" size="sm" onClick={() => setRetry((value) => value + 1)}>Try again</Button>
          </div>
        ) : items.length === 0 ? (
          <div className="customer-state" data-testid="money-empty">
            <p>{filter === 'all' ? 'No invoices yet. Invoices appear here once a completed job is invoiced.' : `No ${filterLabel.toLowerCase()} invoices.`}</p>
          </div>
        ) : (
          <>
            <div className="money-labels" aria-hidden="true">
              <span>INVOICE</span>
              <span className="money-col-job">JOB</span>
              <span className="money-col-customer">CUSTOMER</span>
              <span>STATUS</span>
              <span className="is-num money-col-total">TOTAL</span>
              <span className="is-num money-col-paid">PAID</span>
              <span className="is-num">BALANCE</span>
              <span className="is-num money-col-date">ISSUED</span>
            </div>
            {items.map((item) => {
              const currency = item.currency;
              return (
                <Link
                  key={item.id}
                  to={`/invoices/${item.id}`}
                  className={`money-row${item.status === 'voided' ? ' is-voided' : ''}`}
                  data-testid={`invoice-row-${item.id}`}
                  aria-label={`${item.invoiceNumber}, ${item.customerName}, ${invoiceStatusLabel(effectiveInvoiceStatus(item))}, balance ${formatAmount(item.balanceDue, currency)}`}
                >
                  <span className="money-number">{item.invoiceNumber}</span>
                  <span className="money-job">{item.jobNumber}</span>
                  <span className="money-customer">{item.customerName}</span>
                  <span><InvoiceStatusChip status={effectiveInvoiceStatus(item)} data-testid={`invoice-row-status-${item.id}`} /></span>
                  <span className="money-num money-total">{formatAmount(item.total, currency)}</span>
                  <span className="money-num money-paid is-paid">{formatAmount(item.totalPaid, currency)}</span>
                  <span className={`money-num${item.balanceDue > 0 ? ' is-due' : ''}`}>{formatAmount(item.balanceDue, currency)}</span>
                  <span className="money-date">{formatDate(item.issuedAt)}</span>
                </Link>
              );
            })}
          </>
        )}
      </div>
      {loaded && !pageCurrency && shown > 0 ? (
        <p className="money-currency-note">THIS PAGE MIXES CURRENCIES — THE TOTALS ABOVE ARE PLAIN NUMBERS, NOT AMOUNTS IN ONE CURRENCY</p>
      ) : null}
      {loaded && totalCount > MONEY_PAGE_SIZE ? (
        <div className="customer-pagination" data-testid="money-pagination">
          <span>Page {page} of {pageCount} · {totalCount} invoices</span>
          <div>
            <Button variant="outline" size="sm" disabled={page <= 1} onClick={() => setPage((value) => value - 1)} data-testid="money-page-prev">Previous</Button>
            <Button variant="outline" size="sm" disabled={page >= pageCount} onClick={() => setPage((value) => value + 1)} data-testid="money-page-next">Next</Button>
          </div>
        </div>
      ) : null}
    </div>
  );
}
