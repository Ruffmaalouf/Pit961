import { describe, expect, it } from 'vitest';
import {
  validateDiscountPercent,
  validateEstimateItem,
  validateEstimateItems,
  validatePartialApproval,
  type DraftEstimateItem,
} from '@/validation/estimateForm';

const valid = { type: 'labor', description: 'Brake pads', partNumber: null, quantity: 1, unitCost: 0, unitPrice: 0, sortOrder: 0 };

describe('estimate item validation', () => {
  it('accepts a valid line, including zero cost and price', () => {
    expect(validateEstimateItem(valid)).toEqual({});
  });

  it('requires a description, a positive quantity and non-negative money', () => {
    expect(validateEstimateItem({ ...valid, description: '   ' }).description).toBeDefined();
    expect(validateEstimateItem({ ...valid, quantity: 0 }).quantity).toBeDefined();
    expect(validateEstimateItem({ ...valid, quantity: -1 }).quantity).toBeDefined();
    expect(validateEstimateItem({ ...valid, unitCost: -0.01 }).unitCost).toBeDefined();
    expect(validateEstimateItem({ ...valid, unitPrice: -5 }).unitPrice).toBeDefined();
    expect(validateEstimateItem({ ...valid, unitPrice: Number.NaN }).unitPrice).toBeDefined();
  });

  it('keys errors by the draft row key and omits valid rows', () => {
    const items: DraftEstimateItem[] = [
      { ...valid, key: 'a' },
      { ...valid, key: 'b', description: '' },
    ];
    expect(Object.keys(validateEstimateItems(items))).toEqual(['b']);
  });
});

describe('discount percent validation', () => {
  it('accepts 0 through 100 inclusive', () => {
    for (const text of ['0', '15', '100', '12.5']) expect(validateDiscountPercent(text)).toBeNull();
  });

  it('rejects blank, negative, above 100 and non-numeric text', () => {
    for (const text of ['', '  ', '-1', '100.01', '150', 'abc']) expect(validateDiscountPercent(text)).not.toBeNull();
  });
});

describe('cost validation is role-aware', () => {
  it('does not validate cost when the role cannot see it', () => {
    const noCost = { type: 'labor', description: 'Brake pads', partNumber: null, quantity: 1, unitPrice: 10, sortOrder: 0 };
    expect(validateEstimateItem(noCost, false)).toEqual({});
    expect(validateEstimateItem({ ...noCost, unitCost: null }, false)).toEqual({});
    expect(validateEstimateItem({ ...noCost, unitCost: -4 }, false)).toEqual({});
  });

  it('requires a valid cost when the role can see it', () => {
    const noCost = { type: 'labor', description: 'Brake pads', partNumber: null, quantity: 1, unitPrice: 10, sortOrder: 0 };
    expect(validateEstimateItem(noCost, true).unitCost).toBeDefined();
    expect(validateEstimateItem({ ...noCost, unitCost: null }).unitCost).toBeDefined();
    expect(validateEstimateItem({ ...noCost, unitCost: 0 })).toEqual({});
  });

  it('still validates description, quantity and price without cost', () => {
    const errors = validateEstimateItems(
      [{ key: 'a', type: 'labor', description: '', partNumber: null, quantity: 0, unitPrice: -1, sortOrder: 0 }],
      false,
    );
    expect(Object.keys(errors.a).sort()).toEqual(['description', 'quantity', 'unitPrice']);
  });
});

describe('validatePartialApproval', () => {
  it('needs at least one approved line', () => {
    expect(validatePartialApproval(0, 3)).toBe('Select the lines the customer approved.');
  });
  it('needs at least one declined line', () => {
    expect(validatePartialApproval(3, 3)).toMatch(/at least one line declined/);
    expect(validatePartialApproval(1, 1)).toMatch(/at least one line declined/);
  });
  it('accepts a proper subset', () => {
    expect(validatePartialApproval(1, 3)).toBeNull();
    expect(validatePartialApproval(2, 3)).toBeNull();
  });
});
