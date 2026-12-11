import { describe, expect, it } from 'vitest';
import { validateJobPartForm, validateRepairTaskForm } from '@/validation/workItemForms';

const TASK = { name: 'Pads', description: '', assignedMechanicId: '', outsourced: false, outsourceSupplier: '', outsourceCost: '' };
const PART = { name: 'Pads', partNumber: '', quantity: '1', unitCost: '0', unitPrice: '0', supplierNameSnapshot: '', suppliedBy: 'garage' };

describe('validateRepairTaskForm', () => {
  it('accepts a named task with no outsource cost', () => {
    expect(validateRepairTaskForm(TASK)).toEqual({});
  });
  it('requires a non-blank name', () => {
    expect(validateRepairTaskForm({ ...TASK, name: '   ' }).name).toBeDefined();
  });
  it('rejects a negative, non-numeric or too-large outsource cost', () => {
    expect(validateRepairTaskForm({ ...TASK, outsourceCost: '-1' }).outsourceCost).toBeDefined();
    expect(validateRepairTaskForm({ ...TASK, outsourceCost: 'abc' }).outsourceCost).toBeDefined();
    expect(validateRepairTaskForm({ ...TASK, outsourceCost: '99999999999' }).outsourceCost).toBeDefined();
    expect(validateRepairTaskForm({ ...TASK, outsourceCost: '0' })).toEqual({});
  });
});

describe('validateJobPartForm', () => {
  it('accepts zero prices and a positive quantity', () => {
    expect(validateJobPartForm(PART)).toEqual({});
  });
  it('requires quantity > 0', () => {
    expect(validateJobPartForm({ ...PART, quantity: '0' }).quantity).toBeDefined();
    expect(validateJobPartForm({ ...PART, quantity: '' }).quantity).toBeDefined();
    expect(validateJobPartForm({ ...PART, quantity: '0.5' })).toEqual({});
  });
  it('requires non-negative prices', () => {
    expect(validateJobPartForm({ ...PART, unitCost: '-0.01' }).unitCost).toBeDefined();
    expect(validateJobPartForm({ ...PART, unitPrice: '-3' }).unitPrice).toBeDefined();
    expect(validateJobPartForm({ ...PART, unitPrice: '' }).unitPrice).toBeDefined();
  });
  it('requires a name', () => {
    expect(validateJobPartForm({ ...PART, name: '' }).name).toBeDefined();
  });
});
