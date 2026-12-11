import { useEffect, useRef, useState } from 'react';
import { Button } from '@/components/ui/button';
import { FieldError } from '@/components/ui/field-error';
import { FormErrorBanner } from '@/components/ui/form-error-banner';
import { Label } from '@/components/ui/label';
import { Modal, ModalContent } from '@/components/ui/modal';
import { Spinner } from '@/components/ui/spinner';
import { Textarea } from '@/components/ui/textarea';
import * as invoicesApi from '@/features/invoices/api';
import { ApiError } from '@/services/apiClient';
import type { InvoiceDetailDto } from '@/types/api';

const GENERIC_ERROR = 'Something went wrong. Please try again.';
export const VOID_REASON_MAX = 500;

/**
 * Owner-only void confirmation (DESIGN_IMPLEMENTATION_DIFFERENCES.md entry 14):
 * a "Record payment"-style panel with the invoice number, the customer and a
 * required reason. The server re-checks role, reason and the no-payments rule.
 */
export function VoidInvoiceModal({
  open,
  onOpenChange,
  invoice,
  onVoided,
  onInvoiceStale,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  invoice: InvoiceDetailDto;
  onVoided: (updated: InvoiceDetailDto) => void;
  onInvoiceStale: () => void;
}) {
  const [reason, setReason] = useState('');
  const [reasonError, setReasonError] = useState<string | null>(null);
  const [submitError, setSubmitError] = useState<string | null>(null);
  const [submitting, setSubmitting] = useState(false);
  const inFlight = useRef(false);

  useEffect(() => {
    if (!open) return;
    setReason('');
    setReasonError(null);
    setSubmitError(null);
    setSubmitting(false);
    inFlight.current = false;
  }, [open]);

  async function submit() {
    if (inFlight.current) return;
    const trimmed = reason.trim();
    if (!trimmed) {
      setReasonError('Enter why this invoice is being voided.');
      return;
    }
    if (trimmed.length > VOID_REASON_MAX) {
      setReasonError(`The reason must be ${VOID_REASON_MAX} characters or fewer.`);
      return;
    }
    setReasonError(null);
    setSubmitError(null);
    inFlight.current = true;
    setSubmitting(true);
    try {
      const updated = await invoicesApi.voidInvoice(invoice.id, { reason: trimmed });
      onVoided(updated);
      onOpenChange(false);
    } catch (err) {
      setSubmitError(err instanceof ApiError ? err.title : GENERIC_ERROR);
      if (err instanceof ApiError && err.status === 409) onInvoiceStale();
    } finally {
      inFlight.current = false;
      setSubmitting(false);
    }
  }

  return (
    <Modal open={open} onOpenChange={(next) => { if (!submitting) onOpenChange(next); }}>
      <ModalContent title="Void this invoice?" description={`${invoice.invoiceNumber} · ${invoice.customerName}`} data-testid="void-invoice-dialog">
        <p className="invoice-void-statement" data-testid="void-invoice-statement">
          Voiding cancels this invoice permanently — it stays on record marked as voided. The job returns to
          Completed so a corrected invoice can be issued.
        </p>
        <form
          className="mt-4"
          noValidate
          onSubmit={(event) => {
            event.preventDefault();
            void submit();
          }}
        >
          <Label htmlFor="void-reason">Reason (required)</Label>
          <Textarea
            id="void-reason"
            value={reason}
            onChange={(e) => setReason(e.target.value)}
            disabled={submitting}
            maxLength={VOID_REASON_MAX}
            aria-invalid={reasonError ? true : undefined}
            aria-describedby={reasonError ? 'void-reason-error' : 'void-reason-count'}
            className="mt-1.5"
            data-testid="void-reason-input"
          />
          <p id="void-reason-count" className="mt-1 text-right font-mono text-[10px] text-text-muted-2">
            {reason.trim().length}/{VOID_REASON_MAX}
          </p>
          {reasonError ? <FieldError id="void-reason-error" message={reasonError} /> : null}
          {submitError ? <FormErrorBanner message={submitError} className="mt-3" /> : null}
          <div className="mt-5 flex justify-end gap-2">
            <Button type="button" variant="outline" disabled={submitting} onClick={() => onOpenChange(false)}>
              Keep invoice
            </Button>
            <Button
              type="submit"
              className="bg-status-critical text-white hover:bg-status-critical"
              disabled={submitting}
              data-testid="void-invoice-submit"
            >
              {submitting ? <Spinner /> : 'Void invoice'}
            </Button>
          </div>
        </form>
      </ModalContent>
    </Modal>
  );
}
