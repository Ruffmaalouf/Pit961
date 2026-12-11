/**
 * Client-side validation for the P2-WP5 repair-task and job-part forms. A UX
 * convenience only — it mirrors RepairTaskService.ValidateFields /
 * JobPartService.ValidateFields / RequestValidation so a user sees the same
 * rule before submitting, but the server re-checks everything (400 + title).
 */

/** numeric(12,2) / numeric(12,3) limits (RequestValidation.MaxMoney / MaxQuantity). */
export const MAX_MONEY = 9_999_999_999.99;
export const MAX_QUANTITY = 999_999_999.999;

export interface RepairTaskFormValues {
  name: string;
  description: string;
  /** '' = unassigned. */
  assignedMechanicId: string;
  outsourced: boolean;
  outsourceSupplier: string;
  /** '' = not set. */
  outsourceCost: string;
}

export type RepairTaskFormErrors = Partial<Record<'name' | 'outsourceCost', string>>;

export const WORK_ITEM_VALIDATION_MESSAGES = {
  taskNameRequired: 'Enter a task name.',
  outsourceCostInvalid: 'Enter a cost of zero or more.',
  partNameRequired: 'Enter a part name.',
  quantityInvalid: 'Quantity must be greater than zero.',
  unitCostInvalid: 'Cost price must be zero or more.',
  unitPriceInvalid: 'Selling price must be zero or more.',
  tooLarge: 'This number is too large.',
} as const;

function parseNumber(value: string): number | null {
  if (value.trim() === '') return null;
  const n = Number(value);
  return Number.isFinite(n) ? n : Number.NaN;
}

export function validateRepairTaskForm(values: RepairTaskFormValues): RepairTaskFormErrors {
  const errors: RepairTaskFormErrors = {};
  if (values.name.trim() === '') errors.name = WORK_ITEM_VALIDATION_MESSAGES.taskNameRequired;
  const cost = parseNumber(values.outsourceCost);
  if (cost !== null) {
    if (Number.isNaN(cost) || cost < 0) errors.outsourceCost = WORK_ITEM_VALIDATION_MESSAGES.outsourceCostInvalid;
    else if (cost > MAX_MONEY) errors.outsourceCost = WORK_ITEM_VALIDATION_MESSAGES.tooLarge;
  }
  return errors;
}

export interface JobPartFormValues {
  name: string;
  partNumber: string;
  quantity: string;
  unitCost: string;
  unitPrice: string;
  supplierNameSnapshot: string;
  suppliedBy: string;
}

export type JobPartFormErrors = Partial<Record<'name' | 'quantity' | 'unitCost' | 'unitPrice', string>>;

/** `costHidden`: the role never sees/edits the cost price (advisor), so the field is not validated. */
export function validateJobPartForm(values: JobPartFormValues, options: { costHidden?: boolean } = {}): JobPartFormErrors {
  const errors: JobPartFormErrors = {};
  if (values.name.trim() === '') errors.name = WORK_ITEM_VALIDATION_MESSAGES.partNameRequired;

  const quantity = parseNumber(values.quantity);
  if (quantity === null || Number.isNaN(quantity) || quantity <= 0) {
    errors.quantity = WORK_ITEM_VALIDATION_MESSAGES.quantityInvalid;
  } else if (quantity > MAX_QUANTITY) {
    errors.quantity = WORK_ITEM_VALIDATION_MESSAGES.tooLarge;
  }

  if (!options.costHidden) {
    const cost = parseNumber(values.unitCost);
    if (cost === null || Number.isNaN(cost) || cost < 0) errors.unitCost = WORK_ITEM_VALIDATION_MESSAGES.unitCostInvalid;
    else if (cost > MAX_MONEY) errors.unitCost = WORK_ITEM_VALIDATION_MESSAGES.tooLarge;
  }

  const price = parseNumber(values.unitPrice);
  if (price === null || Number.isNaN(price) || price < 0) errors.unitPrice = WORK_ITEM_VALIDATION_MESSAGES.unitPriceInvalid;
  else if (price > MAX_MONEY) errors.unitPrice = WORK_ITEM_VALIDATION_MESSAGES.tooLarge;

  return errors;
}

export function hasFormErrors(errors: object): boolean {
  return Object.keys(errors).length > 0;
}
