import type { InvoiceDetailDto, InvoiceListItemDto, PaymentDto } from '@/types/api';

/** Test-only fixtures for the P2-WP6 invoice screens. */

export function makePayment(overrides: Partial<PaymentDto> = {}): PaymentDto {
  return {
    id: 'p-1',
    amount: 100,
    method: 'cash',
    reference: null,
    notes: null,
    recordedBy: 'u-1',
    recordedByName: 'Rima Haddad',
    recordedAt: '2026-12-10T14:20:00.000Z',
    ...overrides,
  };
}

export function makeInvoice(overrides: Partial<InvoiceDetailDto> = {}): InvoiceDetailDto {
  return {
    id: 'inv-1',
    invoiceNumber: 'INV-000042',
    jobId: 'j-1',
    jobNumber: 'J-000001',
    customerId: 'c-1',
    customerName: 'Amir Haddad',
    vehicleDisplay: '2018 Toyota Corolla · 123456',
    estimateId: 'e-1',
    status: 'unpaid',
    subtotal: 250,
    discountAmount: 15,
    taxAmount: 0,
    total: 235,
    totalPaid: 0,
    balanceDue: 235,
    currency: 'USD',
    issuedAt: '2026-12-10T10:00:00.000Z',
    voidedAt: null,
    voidedBy: null,
    voidReason: null,
    createdBy: 'u-1',
    createdAt: '2026-12-10T10:00:00.000Z',
    updatedAt: '2026-12-10T10:00:00.000Z',
    lineItems: [
      {
        id: 'li-1', type: 'labor', description: 'Replace front control arms', partNumber: null,
        quantity: 2, unitPrice: 50, lineTotal: 100, approvalStatus: 'approved', sortOrder: 1,
      },
      {
        id: 'li-2', type: 'part', description: 'Front control arm', partNumber: 'OEM-31126769797',
        quantity: 2, unitPrice: 75, lineTotal: 150, approvalStatus: 'approved', sortOrder: 0,
      },
    ],
    payments: [],
    ...overrides,
  };
}

export function makeListItem(overrides: Partial<InvoiceListItemDto> = {}): InvoiceListItemDto {
  return {
    id: 'inv-1',
    invoiceNumber: 'INV-000042',
    jobId: 'j-1',
    jobNumber: 'J-000001',
    customerName: 'Amir Haddad',
    status: 'unpaid',
    total: 235,
    totalPaid: 0,
    balanceDue: 235,
    currency: 'USD',
    issuedAt: '2026-12-10T10:00:00.000Z',
    ...overrides,
  };
}
