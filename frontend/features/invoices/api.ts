import { INVOICE_ENDPOINTS, apiClient } from '@/services/apiClient';
import type {
  InvoiceDetailDto,
  InvoiceListItemDto,
  InvoiceListResponse,
  PaymentIntentDto,
  RecordPaymentRequest,
  VoidInvoiceRequest,
} from '@/types/api';

/**
 * Thin transport layer for the P2-WP6 Invoice & Payment endpoints — mirrors
 * features/estimates/api.ts. Totals, TotalPaid and Status are NEVER fields in a
 * request payload here: generation sends no body (amounts come from the
 * approved estimate), a void sends only its reason, and a payment sends only
 * the server-issued idempotency key, an amount and a method.
 */

/** Generates the invoice from the job's approved estimate; the server moves the
 * job completed -> invoiced in the same transaction. 409s carry a message
 * (already invoiced / not completed / no approved estimate / concurrency). */
export function generateInvoice(jobId: string): Promise<InvoiceDetailDto> {
  return apiClient.post<InvoiceDetailDto>(INVOICE_ENDPOINTS.generateForJob(jobId), undefined, { auth: true });
}

export function getInvoice(id: string, signal?: AbortSignal): Promise<InvoiceDetailDto> {
  return apiClient.get<InvoiceDetailDto>(INVOICE_ENDPOINTS.byId(id), { auth: true, signal });
}

/** Every invoice of a job, newest first, voided ones included. */
export function listInvoicesByJob(jobId: string, signal?: AbortSignal): Promise<InvoiceListItemDto[]> {
  return apiClient.get<InvoiceListItemDto[]>(INVOICE_ENDPOINTS.byJob(jobId), { auth: true, signal });
}

export function listInvoices(params: {
  status?: string;
  page?: number;
  pageSize?: number;
  signal?: AbortSignal;
}): Promise<InvoiceListResponse> {
  const query = new URLSearchParams();
  if (params.status) query.set('status', params.status);
  query.set('page', String(params.page ?? 1));
  query.set('pageSize', String(params.pageSize ?? 25));
  return apiClient.get<InvoiceListResponse>(`${INVOICE_ENDPOINTS.list}?${query.toString()}`, {
    auth: true,
    signal: params.signal,
  });
}

/** Owner only, reason required, rejected (409) while any payment exists. The
 * server moves the job back invoiced -> completed. */
export function voidInvoice(id: string, request: VoidInvoiceRequest): Promise<InvoiceDetailDto> {
  return apiClient.post<InvoiceDetailDto>(INVOICE_ENDPOINTS.void(id), request, { auth: true });
}

/** Step 1 of a payment: a one-time key bound to this invoice and the caller. */
export function createPaymentIntent(invoiceId: string): Promise<PaymentIntentDto> {
  return apiClient.post<PaymentIntentDto>(INVOICE_ENDPOINTS.paymentIntents(invoiceId), undefined, { auth: true });
}

/**
 * Step 2: records the payment. 201 on first use of the key, 200 with the same
 * invoice state on a replay — both resolve to the updated invoice, so callers
 * treat them identically. On a network failure/timeout the caller must resend
 * exactly the same body with the same key, never a new one.
 */
export function recordPayment(
  invoiceId: string,
  request: RecordPaymentRequest,
  signal?: AbortSignal,
): Promise<InvoiceDetailDto> {
  return apiClient.post<InvoiceDetailDto>(INVOICE_ENDPOINTS.payments(invoiceId), request, { auth: true, signal });
}
