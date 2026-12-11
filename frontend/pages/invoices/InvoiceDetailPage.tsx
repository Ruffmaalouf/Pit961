import { useCallback, useEffect, useRef, useState } from 'react';
import { Link, useParams } from 'react-router-dom';
import { Button } from '@/components/ui/button';
import { Spinner } from '@/components/ui/spinner';
import * as invoicesApi from '@/features/invoices/api';
import { InvoiceNoAccess, InvoiceStatusChip, effectiveInvoiceStatus, isPayableStatus } from '@/features/invoices/invoiceUi';
import { RecordPaymentModal } from '@/features/invoices/RecordPaymentModal';
import { VoidInvoiceModal } from '@/features/invoices/VoidInvoiceModal';
import { useCrumb } from '@/hooks/useCrumb';
import { formatDate, formatMoney, formatStamp } from '@/lib/format';
import { canRecordPayment, canViewInvoices, canVoidInvoice } from '@/lib/permissions';
import { ApiError } from '@/services/apiClient';
import { useAuthStore } from '@/stores/authStore';
import { ESTIMATE_ITEM_TYPES, PAYMENT_METHOD_LABELS, type InvoiceDetailDto } from '@/types/api';
import '@/pages/jobs/jobs.css';
import './invoices.css';

const GENERIC_ERROR = 'Something went wrong. Please try again.';
const TYPE_LABELS: Record<string, string> = Object.fromEntries(ESTIMATE_ITEM_TYPES.map((t) => [t.value, t.label]));

type LoadState = 'loading' | 'ready' | 'not-found' | 'forbidden' | 'error';

export function InvoiceDetailPage() {
  const { id } = useParams<{ id: string }>();
  const role = useAuthStore((state) => state.user?.role);
  const allowed = canViewInvoices(role);
  const [invoice, setInvoice] = useState<InvoiceDetailDto | null>(null);
  const [state, setState] = useState<LoadState>('loading');
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [announcement, setAnnouncement] = useState('');
  const [payOpen, setPayOpen] = useState(false);
  const [voidOpen, setVoidOpen] = useState(false);
  const loadSeq = useRef(0);

  useCrumb(invoice ? `${invoice.invoiceNumber} · ${invoice.customerName}`.toUpperCase() : 'INVOICE');

  /** `background` keeps the current document on screen while re-reading it. */
  const load = useCallback(
    (background = false) => {
      if (!id || !allowed) return;
      const seq = ++loadSeq.current;
      if (!background) {
        setState('loading');
        setError(null);
      }
      invoicesApi
        .getInvoice(id)
        .then((loaded) => {
          if (seq !== loadSeq.current) return;
          setInvoice(loaded);
          setState('ready');
          if (background) setNotice(null);
        })
        .catch((err) => {
          if (seq !== loadSeq.current) return;
          if (background) {
            setNotice(null);
            setError(err instanceof ApiError ? `The invoice could not be refreshed: ${err.title}` : GENERIC_ERROR);
            return;
          }
          if (err instanceof ApiError && err.status === 404) setState('not-found');
          else if (err instanceof ApiError && err.status === 403) setState('forbidden');
          else {
            setError(err instanceof ApiError ? err.title : GENERIC_ERROR);
            setState('error');
          }
        });
    },
    [id, allowed],
  );

  useEffect(() => {
    setInvoice(null);
    setNotice(null);
    setAnnouncement('');
    setPayOpen(false);
    setVoidOpen(false);
    load();
    return () => {
      loadSeq.current += 1;
    };
  }, [load]);

  function refreshStale() {
    setNotice('Refreshing the invoice from the server…');
    load(true);
  }

  if (!allowed || state === 'forbidden') return <div className="invoice-page"><InvoiceNoAccess testId="invoice-no-access" /></div>;

  if (state === 'not-found') {
    return (
      <div className="invoice-page">
        <div className="invoice-state" data-testid="invoice-not-found">
          <strong>This invoice could not be found.</strong>
          <Link to="/money">Back to Money</Link>
        </div>
      </div>
    );
  }

  if (state === 'error' && !invoice) {
    return (
      <div className="invoice-page">
        <div className="invoice-state is-error" data-testid="invoice-error">
          <p>{error}</p>
          <Button variant="outline" size="sm" onClick={() => load()}>Try again</Button>
        </div>
      </div>
    );
  }

  if (!invoice) {
    return (
      <div className="invoice-page">
        <div className="invoice-state" data-testid="invoice-loading"><Spinner /><span>Loading invoice…</span></div>
      </div>
    );
  }

  const money = (value: number) => formatMoney(value, invoice.currency);
  const voided = invoice.status === 'voided';
  const showRecordPayment = canRecordPayment(role) && isPayableStatus(invoice.status) && invoice.balanceDue > 0;
  const showVoid = canVoidInvoice(role) && !voided && invoice.payments.length === 0;
  const lines = [...invoice.lineItems].sort((a, b) => a.sortOrder - b.sortOrder);

  return (
    <div className="invoice-page" data-testid="invoice-page">
      <Link to="/money" className="invoice-back invoice-no-print">← Money</Link>

      <div aria-live="polite" role="status" data-testid="payment-result" className={announcement ? 'invoice-banner is-success invoice-no-print' : 'sr-only'}>{announcement}</div>
      {notice ? <div role="status" className="invoice-banner is-warning invoice-no-print" data-testid="invoice-notice">{notice}</div> : null}
      {error ? <div role="alert" className="invoice-banner is-critical invoice-no-print" data-testid="invoice-action-error">{error}</div> : null}

      <div className="invoice-layout">
        <article className={`job-panel invoice-document${voided ? ' is-voided' : ''}`} aria-labelledby="invoice-title">
          <header className="invoice-doc-header">
            <div>
              <div className="job-eyebrow">Invoice</div>
              <h1 id="invoice-title" data-testid="invoice-number">{invoice.invoiceNumber}</h1>
              <div className="invoice-doc-meta">
                <span>Issued {formatDate(invoice.issuedAt)}</span>
                <span>
                  Job <Link to={`/jobs/${invoice.jobId}`} data-testid="invoice-job-link">{invoice.jobNumber}</Link>
                </span>
              </div>
            </div>
            <InvoiceStatusChip status={effectiveInvoiceStatus(invoice)} data-testid="invoice-status" />
          </header>

          {voided ? (
            <div className="invoice-banner is-muted" data-testid="invoice-voided-banner">
              <strong>Voided {formatStamp(invoice.voidedAt)}</strong>
              {invoice.voidReason ? <span> — {invoice.voidReason}</span> : null}
            </div>
          ) : null}

          <dl className="invoice-parties">
            <div>
              <dt className="job-eyebrow">Billed to</dt>
              <dd><Link to={`/customers/${invoice.customerId}`} data-testid="invoice-customer-link">{invoice.customerName}</Link></dd>
            </div>
            <div>
              <dt className="job-eyebrow">Vehicle</dt>
              <dd data-testid="invoice-vehicle">{invoice.vehicleDisplay || '—'}</dd>
            </div>
          </dl>

          <div className="invoice-lines" role="table" aria-label="Line items" data-testid="invoice-line-items">
            <div className="invoice-line invoice-line-head" role="row">
              <span role="columnheader">Type</span>
              <span role="columnheader">Description</span>
              <span role="columnheader" className="is-num">Qty</span>
              <span role="columnheader" className="is-num">Unit price</span>
              <span role="columnheader" className="is-num">Line total</span>
            </div>
            {lines.length === 0 ? (
              <div className="invoice-line-empty" role="row"><span role="cell">No line items.</span></div>
            ) : (
              lines.map((line) => (
                <div key={line.id} className="invoice-line" role="row" data-testid={`invoice-line-${line.id}`}>
                  <span role="cell"><span className={`job-line-kind${line.type === 'part' ? ' is-part' : ''}`}>{TYPE_LABELS[line.type] ?? line.type}</span></span>
                  <span role="cell" className="invoice-line-description">
                    {line.description}
                    {line.partNumber ? <small>{line.partNumber}</small> : null}
                  </span>
                  <span role="cell" className="is-num">{line.quantity}</span>
                  <span role="cell" className="is-num">{money(line.unitPrice)}</span>
                  <span role="cell" className="is-num is-strong">{money(line.lineTotal)}</span>
                </div>
              ))
            )}
          </div>

          <dl className="invoice-totals">
            <div><dt>Subtotal</dt><dd data-testid="invoice-subtotal">{money(invoice.subtotal)}</dd></div>
            {invoice.discountAmount > 0 ? <div><dt>Discount</dt><dd data-testid="invoice-discount">-{money(invoice.discountAmount)}</dd></div> : null}
            <div><dt>Tax</dt><dd data-testid="invoice-tax">{money(invoice.taxAmount)}</dd></div>
            <div className="is-total"><dt>Total</dt><dd data-testid="invoice-total">{money(invoice.total)}</dd></div>
            <div><dt>Paid</dt><dd className="is-paid" data-testid="invoice-total-paid">{money(invoice.totalPaid)}</dd></div>
            <div className="is-balance"><dt>Balance due</dt><dd className={invoice.balanceDue > 0 ? 'is-due' : 'is-settled'} data-testid="invoice-balance-due">{money(invoice.balanceDue)}</dd></div>
          </dl>
        </article>

        <aside className="invoice-side">
          <section className="job-panel job-sidebar-panel">
            <div className="job-panel-title"><h2>Money</h2><span className="job-role-tag">{invoice.currency}</span></div>
            <dl className="job-money-summary">
              <div><dt>Invoice total</dt><dd>{money(invoice.total)}</dd></div>
              <div><dt>Collected</dt><dd className="invoice-collected">{money(invoice.totalPaid)}</dd></div>
              <div className="job-money-balance"><dt>Balance</dt><dd className={invoice.balanceDue > 0 ? 'invoice-due' : 'is-approved'}>{money(invoice.balanceDue)}</dd></div>
            </dl>
            <div className="invoice-actions invoice-no-print">
              {showRecordPayment ? (
                <button type="button" className="invoice-pay-button" onClick={() => setPayOpen(true)} data-testid="record-payment-button">
                  Take payment · {money(invoice.balanceDue)} due
                </button>
              ) : effectiveInvoiceStatus(invoice) === 'paid' ? (
                <div className="invoice-settled" data-testid="invoice-settled">Settled in full</div>
              ) : null}
              <button type="button" className="job-transition job-transition-secondary" onClick={() => window.print()} data-testid="print-invoice-button">
                Print
              </button>
              {showVoid ? (
                <button type="button" className="job-transition job-transition-secondary invoice-void-button" onClick={() => setVoidOpen(true)} data-testid="void-invoice-button">
                  Void invoice…
                </button>
              ) : null}
            </div>
          </section>

          <section className="job-panel job-sidebar-panel" aria-labelledby="invoice-payments-title">
            <div className="job-panel-title"><h2 id="invoice-payments-title">Payments</h2><span className="job-eyebrow">{invoice.payments.length} recorded</span></div>
            {invoice.payments.length === 0 ? (
              <p className="invoice-muted" data-testid="invoice-payments-empty">No payments recorded yet.</p>
            ) : (
              <ol className="invoice-payments" data-testid="invoice-payments">
                {invoice.payments.map((payment) => (
                  <li key={payment.id} data-testid={`payment-${payment.id}`}>
                    <div className="invoice-payment-head">
                      <strong>{money(payment.amount)}</strong>
                      <span>{PAYMENT_METHOD_LABELS[payment.method] ?? payment.method}</span>
                    </div>
                    {payment.reference ? <div className="invoice-payment-ref">Ref {payment.reference}</div> : null}
                    {payment.notes ? <p className="invoice-payment-notes">{payment.notes}</p> : null}
                    <div className="invoice-payment-meta">
                      {formatStamp(payment.recordedAt)} · {payment.recordedByName ?? 'Unknown user'}
                    </div>
                  </li>
                ))}
              </ol>
            )}
          </section>
        </aside>
      </div>

      {showRecordPayment || payOpen ? (
        <RecordPaymentModal
          open={payOpen}
          onOpenChange={setPayOpen}
          invoice={invoice}
          onRecorded={(updated, amount) => {
            setNotice(null);
            setError(null);
            setInvoice(updated);
            setAnnouncement(
              `Payment of ${formatMoney(amount, updated.currency)} recorded. Balance due ${formatMoney(updated.balanceDue, updated.currency)}.`,
            );
          }}
          onInvoiceStale={refreshStale}
        />
      ) : null}
      {showVoid || voidOpen ? (
        <VoidInvoiceModal
          open={voidOpen}
          onOpenChange={setVoidOpen}
          invoice={invoice}
          onVoided={(updated) => {
            setNotice(null);
            setError(null);
            setInvoice(updated);
            setAnnouncement('Invoice voided. The job is back to Completed so a corrected invoice can be issued.');
          }}
          onInvoiceStale={refreshStale}
        />
      ) : null}
    </div>
  );
}
