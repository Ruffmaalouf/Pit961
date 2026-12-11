import { Link } from 'react-router-dom';
import { Button } from '@/components/ui/button';
import { Spinner } from '@/components/ui/spinner';
import { InvoiceStatusChip, effectiveInvoiceStatus, isPayableStatus } from '@/features/invoices/invoiceUi';
import { formatAmount } from '@/lib/format';
import { canRecordPayment } from '@/lib/permissions';
import { useAuthStore } from '@/stores/authStore';
import type { InvoiceListItemDto } from '@/types/api';

/** Mirror of InvoiceQueryRepository.HasSettledActiveInvoiceAsync: paid, or nothing left to pay. */
export function isSettledInvoice(invoice: InvoiceListItemDto): boolean {
  return invoice.status !== 'voided' && (invoice.status === 'paid' || invoice.totalPaid >= invoice.total);
}

/**
 * Job detail "Invoices" panel — the prototype's job-view Money card
 * ("Approved total / Collected / Balance" + "Take payment · $X due") driven by
 * GET /jobs/{id}/invoices, followed by every invoice of the job (voided ones
 * struck through). Rendered only for roles that may view invoices.
 */
export function JobInvoicesPanel({
  invoices,
  error,
  onRetry,
}: {
  invoices: InvoiceListItemDto[] | null;
  error: string | null;
  onRetry: () => void;
}) {
  const role = useAuthStore((state) => state.user?.role);
  const active = invoices?.find((invoice) => invoice.status !== 'voided') ?? null;

  return (
    <section className="job-panel job-sidebar-panel" data-testid="job-invoices-panel" aria-labelledby="job-invoices-title">
      <div className="job-panel-title">
        <h2 id="job-invoices-title">Invoices</h2>
        {invoices && invoices.length > 0 ? <span className="job-eyebrow">{invoices.length} on file</span> : null}
      </div>

      {error ? (
        <div className="job-invoices-state" data-testid="job-invoices-error">
          <p className="text-status-critical">Invoices could not be loaded: {error}</p>
          <Button variant="outline" size="sm" onClick={onRetry}>Try again</Button>
        </div>
      ) : invoices === null ? (
        <div className="job-invoices-state" data-testid="job-invoices-loading"><Spinner /><span>Loading invoices…</span></div>
      ) : invoices.length === 0 ? (
        <p className="job-muted-note" data-testid="job-invoices-empty">
          No invoice yet. Once the job is completed and its estimate approved, create the invoice from the workflow panel.
        </p>
      ) : (
        <>
          {active ? (
            <>
              <dl className="job-money-summary" data-testid="job-active-invoice">
                <div><dt>Invoice total</dt><dd>{formatAmount(active.total, active.currency)}</dd></div>
                <div><dt>Collected</dt><dd className="job-invoice-paid">{formatAmount(active.totalPaid, active.currency)}</dd></div>
                <div className="job-money-balance">
                  <dt>Balance</dt>
                  <dd className={active.balanceDue > 0 ? 'job-invoice-due' : 'is-approved'} data-testid="job-active-invoice-balance">
                    {formatAmount(active.balanceDue, active.currency)}
                  </dd>
                </div>
              </dl>
              {canRecordPayment(role) && isPayableStatus(active.status) && active.balanceDue > 0 ? (
                <Link to={`/invoices/${active.id}`} className="job-invoice-pay" data-testid="job-take-payment-link">
                  Take payment · {formatAmount(active.balanceDue, active.currency)} due
                </Link>
              ) : isSettledInvoice(active) ? (
                <div className="job-invoice-settled">Settled in full</div>
              ) : null}
            </>
          ) : null}
          <ul className="job-invoice-list" data-testid="job-invoice-list">
            {invoices.map((invoice) => (
              <li key={invoice.id} className={invoice.status === 'voided' ? 'is-voided' : ''} data-testid={`job-invoice-${invoice.id}`}>
                <div className="job-invoice-head">
                  <Link to={`/invoices/${invoice.id}`} className="job-invoice-number" data-testid={`job-invoice-link-${invoice.id}`}>
                    {invoice.invoiceNumber}
                  </Link>
                  <InvoiceStatusChip status={effectiveInvoiceStatus(invoice)} data-testid={`job-invoice-status-${invoice.id}`} />
                </div>
                <dl className="job-invoice-figures">
                  <div><dt>Total</dt><dd>{formatAmount(invoice.total, invoice.currency)}</dd></div>
                  <div><dt>Paid</dt><dd>{formatAmount(invoice.totalPaid, invoice.currency)}</dd></div>
                  <div><dt>Balance</dt><dd>{formatAmount(invoice.balanceDue, invoice.currency)}</dd></div>
                </dl>
              </li>
            ))}
          </ul>
        </>
      )}
    </section>
  );
}
