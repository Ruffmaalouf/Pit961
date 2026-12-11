import type { HTMLAttributes } from 'react';
import { Link } from 'react-router-dom';
import { Badge } from '@/components/ui/badge';
import { cn } from '@/lib/utils';
import { INVOICE_STATUS_LABELS } from '@/types/api';

type Tone = 'neutral' | 'accent' | 'success' | 'warning' | 'critical';

/** Prototype colours: unpaid red, partial amber, paid green; voided/written-off are muted. */
export function invoiceTone(status: string): Tone {
  if (status === 'paid') return 'success';
  if (status === 'partial') return 'warning';
  if (status === 'unpaid') return 'critical';
  return 'neutral';
}

export function invoiceStatusLabel(status: string): string {
  return INVOICE_STATUS_LABELS[status] ?? status;
}

/**
 * The status to display. The server creates a zero-total invoice as `paid` (nothing
 * to collect); a zero-total row still carrying unpaid/partial (legacy data) is shown
 * as paid too, so no invoice reads "Unpaid" while offering no way to pay it.
 */
export function effectiveInvoiceStatus(invoice: { status: string; total: number }): string {
  return invoice.total === 0 && isPayableStatus(invoice.status) ? 'paid' : invoice.status;
}

/** Whether the server would accept a payment intent for this status (it re-checks). */
export function isPayableStatus(status: string): boolean {
  return status === 'unpaid' || status === 'partial';
}

export function InvoiceStatusChip({ status, className, ...props }: { status: string; className?: string } & HTMLAttributes<HTMLSpanElement>) {
  return (
    <Badge tone={invoiceTone(status)} className={cn(status === 'voided' && 'line-through', className)} {...props}>
      {invoiceStatusLabel(status)}
    </Badge>
  );
}

/** Shown to a role the permission matrix gives no invoice access (mechanics) — no request is made. */
export function InvoiceNoAccess({ testId }: { testId: string }) {
  return (
    <div className="invoice-state" data-testid={testId} role="status">
      <strong>You don&apos;t have access to invoices</strong>
      <p>Invoices and payments are visible to the office team. Ask a manager if you need billing details.</p>
      <Link to="/floor">Back to floor</Link>
    </div>
  );
}
