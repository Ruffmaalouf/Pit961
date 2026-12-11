import { useEffect, useRef, useState } from 'react';
import { Button } from '@/components/ui/button';
import { FieldError } from '@/components/ui/field-error';
import { FormErrorBanner } from '@/components/ui/form-error-banner';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { Modal, ModalContent } from '@/components/ui/modal';
import { Select } from '@/components/ui/select';
import { Spinner } from '@/components/ui/spinner';
import { Textarea } from '@/components/ui/textarea';
import * as invoicesApi from '@/features/invoices/api';
import { formatMoney, normalizeDecimalInput } from '@/lib/format';
import { ApiError } from '@/services/apiClient';
import { PAYMENT_METHODS, type InvoiceDetailDto, type RecordPaymentRequest } from '@/types/api';

const GENERIC_ERROR = 'Something went wrong. Please try again.';
/** A payment request that has not answered within this window is treated as a network failure. */
export const PAYMENT_TIMEOUT_MS = 20000;
const UNCERTAIN_NOTICE =
  'The payment may not have reached the server. Retry to send exactly the same payment again — it will not be recorded twice.';
/** Server messages that mean the issued key can no longer be used for this payment. */
const KEY_INVALID_MESSAGES = [
  'This idempotency key was already used for a different payment.',
  'The idempotency key is not valid for this invoice.',
  'An idempotency key is required. Request one from the payment-intents endpoint first.',
];
const AMOUNT_PATTERN = /^\d+(\.\d{1,2})?$/;

const toCents = (value: number) => Math.round(value * 100);

interface FieldErrors {
  amount?: string;
  method?: string;
  reference?: string;
  notes?: string;
}

/**
 * "Record payment" panel (prototype.html's right-hand payment drawer, rendered
 * through the shared Modal). Implements the server's two-step idempotency flow:
 *
 *  1. On open, POST /payment-intents and keep the server-issued key.
 *  2. Submit POST /payments with that key, the amount and the method.
 *  3. On a network failure or timeout the exact same body (same key) is kept and
 *     the amount/method fields are locked, so "Retry" can only resend the
 *     identical payment — the server answers 200 with the original payment if
 *     the first attempt had in fact landed, never a second row.
 *  4. After a 201 or 200 the key is discarded with the form; the next payment
 *     opens with a fresh intent.
 */
export function RecordPaymentModal({
  open,
  onOpenChange,
  invoice,
  onRecorded,
  onInvoiceStale,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  invoice: InvoiceDetailDto;
  /** 201 or 200 — the server's updated invoice. */
  onRecorded: (updated: InvoiceDetailDto, amount: number) => void;
  /** The invoice on screen may be out of date (409, or the form was closed with an unconfirmed payment). */
  onInvoiceStale: () => void;
}) {
  const [intentKey, setIntentKey] = useState<string | null>(null);
  const [intentLoading, setIntentLoading] = useState(false);
  const [intentError, setIntentError] = useState<string | null>(null);
  const [amount, setAmount] = useState('');
  const [method, setMethod] = useState('cash');
  const [reference, setReference] = useState('');
  const [notes, setNotes] = useState('');
  const [errors, setErrors] = useState<FieldErrors>({});
  const [submitError, setSubmitError] = useState<string | null>(null);
  const [submitting, setSubmitting] = useState(false);
  /** The exact body of a request whose outcome is unknown (network failure/timeout). */
  const [pendingRetry, setPendingRetry] = useState<RecordPaymentRequest | null>(null);
  const inFlight = useRef(false);
  /** Bumped on every open/close so late responses from a previous session of the form are ignored. */
  const session = useRef(0);
  const invoiceId = invoice.id;

  function requestIntent() {
    const current = session.current;
    setIntentKey(null);
    setIntentError(null);
    setIntentLoading(true);
    invoicesApi
      .createPaymentIntent(invoiceId)
      .then((intent) => {
        if (current === session.current) setIntentKey(intent.idempotencyKey);
      })
      .catch((err) => {
        if (current === session.current) setIntentError(err instanceof ApiError ? err.title : GENERIC_ERROR);
      })
      .finally(() => {
        if (current === session.current) setIntentLoading(false);
      });
  }

  // Reset and request a fresh intent each time the form opens. Deliberately keyed on
  // `open` only: a background reload of the invoice must not discard the key.
  useEffect(() => {
    session.current += 1;
    if (!open) return;
    setAmount(invoice.balanceDue > 0 ? invoice.balanceDue.toFixed(2) : '');
    setMethod('cash');
    setReference('');
    setNotes('');
    setErrors({});
    setSubmitError(null);
    setSubmitting(false);
    setPendingRetry(null);
    inFlight.current = false;
    requestIntent();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open]);

  function validate(): { body: Omit<RecordPaymentRequest, 'idempotencyKey'> } | null {
    const next: FieldErrors = {};
    // A comma decimal separator ("10,50") is accepted and read as 10.50.
    const trimmed = normalizeDecimalInput(amount);
    const value = Number(trimmed);
    if (!trimmed) next.amount = 'Enter the amount received.';
    else if (!AMOUNT_PATTERN.test(trimmed)) next.amount = 'Enter an amount with at most two decimal places.';
    else if (!(value > 0)) next.amount = 'The amount must be greater than zero.';
    else if (toCents(value) > toCents(invoice.balanceDue))
      next.amount = `The amount cannot exceed the balance due (${formatMoney(invoice.balanceDue, invoice.currency)}).`;
    if (!PAYMENT_METHODS.some((m) => m.value === method)) next.method = 'Choose a payment method.';
    if (reference.trim().length > 200) next.reference = 'Reference must be 200 characters or fewer.';
    if (notes.trim().length > 2000) next.notes = 'Notes must be 2000 characters or fewer.';
    setErrors(next);
    if (Object.keys(next).length > 0) return null;
    return {
      body: { amount: value, method, reference: reference.trim() || null, notes: notes.trim() || null },
    };
  }

  async function submit() {
    if (inFlight.current || submitting) return;
    let body: RecordPaymentRequest;
    if (pendingRetry) {
      body = pendingRetry;
    } else {
      if (!intentKey) return;
      const valid = validate();
      if (!valid) return;
      body = { idempotencyKey: intentKey, ...valid.body };
    }

    const current = session.current;
    inFlight.current = true;
    setSubmitting(true);
    setSubmitError(null);
    const controller = new AbortController();
    const timer = window.setTimeout(() => controller.abort(), PAYMENT_TIMEOUT_MS);
    try {
      const updated = await invoicesApi.recordPayment(invoiceId, body, controller.signal);
      if (current !== session.current) return;
      // 201 (new) and 200 (replay of the same key) are handled identically.
      setIntentKey(null);
      setPendingRetry(null);
      onRecorded(updated, body.amount);
      onOpenChange(false);
    } catch (err) {
      if (current !== session.current) return;
      if (err instanceof ApiError && err.isNetworkError) {
        // Outcome unknown: keep the SAME key and body for an identical retry.
        setPendingRetry(body);
        setSubmitError(UNCERTAIN_NOTICE);
        return;
      }
      // The server answered, so nothing was recorded by this attempt.
      setPendingRetry(null);
      const title = err instanceof ApiError ? err.title : GENERIC_ERROR;
      setSubmitError(title);
      if (err instanceof ApiError && KEY_INVALID_MESSAGES.includes(title)) {
        requestIntent();
      }
      if (err instanceof ApiError && err.status === 409) {
        onInvoiceStale();
      }
    } finally {
      window.clearTimeout(timer);
      if (current === session.current) {
        inFlight.current = false;
        setSubmitting(false);
      }
    }
  }

  function close() {
    if (submitting) return;
    // A payment whose outcome is unknown may have landed: make the page re-read the
    // invoice so the balance shown (and the next payment's default) is the server's.
    if (pendingRetry) onInvoiceStale();
    onOpenChange(false);
  }

  const locked = submitting || pendingRetry !== null;
  const canSubmit = !submitting && (pendingRetry !== null || (intentKey !== null && !intentLoading));

  return (
    <Modal open={open} onOpenChange={(next) => (next ? onOpenChange(true) : close())}>
      <ModalContent
        title="Record payment"
        description={`${invoice.invoiceNumber} · ${invoice.customerName}`}
        data-testid="record-payment-dialog"
      >
        <dl className="invoice-pay-summary">
          <div><dt>Invoice</dt><dd>{formatMoney(invoice.total, invoice.currency)}</dd></div>
          <div><dt>Paid</dt><dd>{formatMoney(invoice.totalPaid, invoice.currency)}</dd></div>
          <div className="is-remaining"><dt>Remaining</dt><dd data-testid="payment-remaining">{formatMoney(invoice.balanceDue, invoice.currency)}</dd></div>
        </dl>

        {intentError ? (
          <div role="alert" className="invoice-banner is-critical mt-4" data-testid="payment-intent-error">
            <span>Payment could not be started: {intentError}</span>
            <Button variant="outline" size="sm" onClick={requestIntent} data-testid="payment-intent-retry">Try again</Button>
          </div>
        ) : null}

        <form
          className="mt-4 flex flex-col gap-4"
          noValidate
          onSubmit={(event) => {
            event.preventDefault();
            void submit();
          }}
        >
          <div>
            <div className="flex items-end justify-between gap-2">
              <Label htmlFor="payment-amount">Amount</Label>
              <button
                type="button"
                className="invoice-chip-button"
                disabled={locked || invoice.balanceDue <= 0}
                onClick={() => setAmount(invoice.balanceDue.toFixed(2))}
                data-testid="payment-amount-full"
              >
                Full balance
              </button>
            </div>
            <Input
              id="payment-amount"
              inputMode="decimal"
              autoComplete="off"
              value={amount}
              onChange={(e) => setAmount(e.target.value)}
              disabled={locked}
              invalid={Boolean(errors.amount)}
              aria-describedby={errors.amount ? 'payment-amount-error' : undefined}
              className="mt-1.5 font-mono text-[18px]"
              data-testid="payment-amount-input"
            />
            {errors.amount ? <FieldError id="payment-amount-error" message={errors.amount} /> : null}
          </div>

          <div>
            <Label htmlFor="payment-method">Method</Label>
            <Select
              id="payment-method"
              value={method}
              onChange={(e) => setMethod(e.target.value)}
              disabled={locked}
              invalid={Boolean(errors.method)}
              className="mt-1.5"
              data-testid="payment-method-select"
            >
              {PAYMENT_METHODS.map((m) => (
                <option key={m.value} value={m.value}>{m.label}</option>
              ))}
            </Select>
            {errors.method ? <FieldError message={errors.method} /> : null}
          </div>

          <div>
            <Label htmlFor="payment-reference">Reference (optional)</Label>
            <Input
              id="payment-reference"
              value={reference}
              onChange={(e) => setReference(e.target.value)}
              disabled={locked}
              maxLength={200}
              invalid={Boolean(errors.reference)}
              placeholder="Card slip, transfer or cheque number"
              className="mt-1.5"
              data-testid="payment-reference-input"
            />
            {errors.reference ? <FieldError message={errors.reference} /> : null}
          </div>

          <div>
            <Label htmlFor="payment-notes">Notes (optional)</Label>
            <Textarea
              id="payment-notes"
              value={notes}
              onChange={(e) => setNotes(e.target.value)}
              disabled={locked}
              maxLength={2000}
              className="mt-1.5"
              data-testid="payment-notes-input"
            />
            {errors.notes ? <FieldError message={errors.notes} /> : null}
          </div>

          {submitError ? <FormErrorBanner message={submitError} /> : null}

          <div className="flex justify-end gap-2">
            <Button type="button" variant="outline" disabled={submitting} onClick={close}>
              Cancel
            </Button>
            <Button
              type="submit"
              disabled={!canSubmit}
              className="invoice-pay-submit"
              data-testid={pendingRetry ? 'payment-retry' : 'payment-submit'}
            >
              {submitting || (intentLoading && !pendingRetry) ? <Spinner /> : pendingRetry ? 'Retry same payment' : 'Record payment'}
            </Button>
          </div>
        </form>
      </ModalContent>
    </Modal>
  );
}
