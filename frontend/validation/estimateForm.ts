import type { EstimateItemRequest } from '@/types/api';

/**
 * Client-side estimate validation is a UX convenience ONLY — the backend
 * validates every request again and remains authoritative.
 */

export const ESTIMATE_VALIDATION_MESSAGES = {
  descriptionRequired: 'Description is required.',
  quantityPositive: 'Quantity must be greater than 0.',
  unitCostInvalid: 'Unit cost must be 0 or more.',
  unitPriceInvalid: 'Unit price must be 0 or more.',
  discountRange: 'Discount must be between 0 and 100.',
  // The server's three 400 titles for a partial approval, in the same meaning (client checks 1 and 3).
  approvedLinesRequired: 'Select the lines the customer approved.',
  declinedLineRequired: 'A partial approval must leave at least one line declined — record a full approval instead.',
} as const;

export interface EstimateItemErrors {
  description?: string;
  quantity?: string;
  unitCost?: string;
  unitPrice?: string;
}

/** A line being edited in the browser: the request fields plus a stable React key. */
export type DraftEstimateItem = EstimateItemRequest & { key: string };

/**
 * `costVisible`: the role can see cost on an estimate (owner, accountant). For
 * any other role (advisor) the cost field does not exist, so it is never validated.
 */
export function validateEstimateItem(item: EstimateItemRequest, costVisible = true): EstimateItemErrors {
  const errors: EstimateItemErrors = {};
  if (!item.description.trim()) errors.description = ESTIMATE_VALIDATION_MESSAGES.descriptionRequired;
  if (!Number.isFinite(item.quantity) || item.quantity <= 0) errors.quantity = ESTIMATE_VALIDATION_MESSAGES.quantityPositive;
  if (costVisible) {
    const cost = item.unitCost;
    if (typeof cost !== 'number' || !Number.isFinite(cost) || cost < 0) {
      errors.unitCost = ESTIMATE_VALIDATION_MESSAGES.unitCostInvalid;
    }
  }
  if (!Number.isFinite(item.unitPrice) || item.unitPrice < 0) errors.unitPrice = ESTIMATE_VALIDATION_MESSAGES.unitPriceInvalid;
  return errors;
}

/** Errors keyed by the draft row's stable key; rows without errors are omitted. */
export function validateEstimateItems(
  items: DraftEstimateItem[],
  costVisible = true,
): Record<string, EstimateItemErrors> {
  const result: Record<string, EstimateItemErrors> = {};
  for (const item of items) {
    const errors = validateEstimateItem(item, costVisible);
    if (Object.keys(errors).length > 0) result[item.key] = errors;
  }
  return result;
}

/** Returns an error message, or null when the text is a valid 0–100 percentage. */
export function validateDiscountPercent(text: string): string | null {
  const trimmed = text.trim();
  const value = Number(trimmed);
  if (trimmed === '' || !Number.isFinite(value) || value < 0 || value > 100) {
    return ESTIMATE_VALIDATION_MESSAGES.discountRange;
  }
  return null;
}

/**
 * A partial customer approval needs at least one approved line and at least one
 * declined line. Returns an error message, or null when the selection is valid.
 */
export function validatePartialApproval(approvedCount: number, totalCount: number): string | null {
  if (approvedCount <= 0) return ESTIMATE_VALIDATION_MESSAGES.approvedLinesRequired;
  if (approvedCount >= totalCount) return ESTIMATE_VALIDATION_MESSAGES.declinedLineRequired;
  return null;
}
