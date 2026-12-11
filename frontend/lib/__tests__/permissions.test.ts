import { describe, expect, it } from 'vitest';
import {
  canApplyDiscount,
  canSeeCost,
  canSeeEstimateCost,
  canTransitionJob,
  canViewCustomers,
  canClearOwnerApproval,
  canDeleteCustomer,
  canManageCustomers,
  canManageEstimates,
  canManageJobs,
  canViewPrices,
  canManageJobParts,
  canManageRepairTasks,
  canTransitionJobPart,
  canTransitionRepairTask,
  canViewPartCost,
  canViewPartPrice,
  canViewInvoices,
  canCreateInvoice,
  canRecordPayment,
  canVoidInvoice,
} from '@/lib/permissions';

const ALL = ['owner', 'manager', 'advisor', 'mechanic', 'accountant'];

function allowed(fn: (role: string) => boolean) {
  return ALL.filter((role) => fn(role));
}

describe('permissions', () => {
  it('cost is visible to owner, manager and accountant only (never advisor or mechanic)', () => {
    expect(allowed(canSeeCost)).toEqual(['owner', 'manager', 'accountant']);
    expect(allowed(canViewPartCost)).toEqual(allowed(canSeeCost));
    expect(canSeeCost(undefined)).toBe(false);
    expect(canSeeCost('Owner')).toBe(false);
  });

  it('customer/vehicle writes are owner, manager and advisor', () => {
    expect(allowed(canManageCustomers)).toEqual(['owner', 'manager', 'advisor']);
  });

  it('estimate line cost is owner and accountant only — the manager is cost-blind like the advisor (D5)', () => {
    expect(allowed(canSeeEstimateCost)).toEqual(['owner', 'accountant']);
    expect(canSeeEstimateCost(undefined)).toBe(false);
  });

  it('customer delete is owner only (D1)', () => {
    expect(allowed(canDeleteCustomer)).toEqual(['owner']);
  });

  it('customer records are not offered to a mechanic (D4)', () => {
    expect(allowed(canViewCustomers)).toEqual(['owner', 'manager', 'advisor', 'accountant']);
    expect(canViewCustomers(undefined)).toBe(false);
  });

  it('job transitions follow D1/D2 per target status', () => {
    const who = (target: string) => allowed((role) => canTransitionJob(role, target));
    for (const target of ['estimate_pending', 'awaiting_approval', 'approved']) {
      expect(who(target)).toEqual(['owner', 'manager', 'advisor']);
    }
    expect(who('in_progress')).toEqual(['owner', 'manager', 'mechanic']);
    expect(who('completed')).toEqual(['owner', 'manager', 'mechanic']);
    expect(who('closed')).toEqual(['owner', 'manager', 'advisor']);
    expect(who('cancelled')).toEqual(['owner', 'manager']);
    expect(who('deleted')).toEqual(['owner']);
    expect(canTransitionJob('owner', 'not_a_status')).toBe(false);
    expect(canTransitionJob(undefined, 'closed')).toBe(false);
  });

  it('job creation/intake edits are owner, manager and advisor', () => {
    expect(allowed(canManageJobs)).toEqual(['owner', 'manager', 'advisor']);
  });

  it('estimate writes are owner, manager and advisor', () => {
    expect(allowed(canManageEstimates)).toEqual(['owner', 'manager', 'advisor']);
  });

  it('discounts are owner and manager only', () => {
    expect(allowed(canApplyDiscount)).toEqual(['owner', 'manager']);
  });

  it('only the owner clears owner approval', () => {
    expect(allowed(canClearOwnerApproval)).toEqual(['owner']);
  });

  it('prices are hidden from mechanics only', () => {
    expect(allowed(canViewPrices)).toEqual(['owner', 'manager', 'advisor', 'accountant']);
  });

  it('treats missing, unknown and wrongly cased roles as having no rights', () => {
    for (const role of [undefined, null, '', 'staff', 'Owner', 'OWNER']) {
      expect(canManageCustomers(role)).toBe(false);
      expect(canDeleteCustomer(role)).toBe(false);
      expect(canTransitionJob(role, 'closed')).toBe(false);
      expect(canSeeEstimateCost(role)).toBe(false);
      expect(canManageJobs(role)).toBe(false);
      expect(canManageEstimates(role)).toBe(false);
      expect(canApplyDiscount(role)).toBe(false);
      expect(canClearOwnerApproval(role)).toBe(false);
    }
    expect(canViewPrices(undefined)).toBe(false);
  });
});

describe('P2-WP5 work-item permissions', () => {
  const MANAGE_ONLY = ['arrived->returned', 'issue_damaged->ordered'];

  it('repair task add/edit/cancel is owner and manager', () => {
    expect(allowed(canManageRepairTasks)).toEqual(['owner', 'manager']);
  });

  it('task transitions: owner/manager any task; mechanic only their own and never cancel', () => {
    const mine = { assignedMechanicId: 'me' };
    const theirs = { assignedMechanicId: 'other' };
    expect(allowed((role) => canTransitionRepairTask(role, theirs, 'me', 'completed'))).toEqual(['owner', 'manager']);
    expect(allowed((role) => canTransitionRepairTask(role, mine, 'me', 'completed'))).toEqual(['owner', 'manager', 'mechanic']);
    expect(allowed((role) => canTransitionRepairTask(role, mine, 'me', 'cancelled'))).toEqual(['owner', 'manager']);
    expect(canTransitionRepairTask('mechanic', { assignedMechanicId: null }, null, 'in_progress')).toBe(false);
  });

  it('part add/edit is owner, manager and advisor', () => {
    expect(allowed(canManageJobParts)).toEqual(['owner', 'manager', 'advisor']);
  });

  it('part moves follow D10: sourcing = office, installed = work crew, issue flag = both, manage-only = owner/manager', () => {
    const part = (from: string, to: string) =>
      allowed((role) => canTransitionJobPart(role, from, to, MANAGE_ONLY));
    expect(part('needed', 'searching')).toEqual(['owner', 'manager', 'advisor']);
    expect(part('searching', 'ordered')).toEqual(['owner', 'manager', 'advisor']);
    expect(part('ordered', 'arrived')).toEqual(['owner', 'manager', 'advisor']);
    expect(part('arrived', 'installed')).toEqual(['owner', 'manager', 'mechanic']);
    expect(part('arrived', 'issue_damaged')).toEqual(['owner', 'manager', 'advisor', 'mechanic']);
    expect(part('ordered', 'issue_wrong_part')).toEqual(['owner', 'manager', 'advisor', 'mechanic']);
    expect(part('arrived', 'returned')).toEqual(['owner', 'manager']);
    expect(part('issue_damaged', 'ordered')).toEqual(['owner', 'manager']);
  });

  it('part cost is owner/manager/accountant; selling price adds advisor; mechanic sees neither', () => {
    expect(allowed(canViewPartCost)).toEqual(['owner', 'manager', 'accountant']);
    expect(allowed(canViewPartPrice)).toEqual(['owner', 'manager', 'advisor', 'accountant']);
  });

  it('invoices are visible to owner, manager, advisor and accountant — never a mechanic', () => {
    expect(allowed(canViewInvoices)).toEqual(['owner', 'manager', 'advisor', 'accountant']);
  });

  it('creating an invoice and recording a payment are owner, manager and advisor', () => {
    expect(allowed(canCreateInvoice)).toEqual(['owner', 'manager', 'advisor']);
    expect(allowed(canRecordPayment)).toEqual(['owner', 'manager', 'advisor']);
  });

  it('voiding an invoice is owner only; unknown or differently cased roles get nothing', () => {
    expect(allowed(canVoidInvoice)).toEqual(['owner']);
    expect(canVoidInvoice(undefined)).toBe(false);
    expect(canViewInvoices('Owner')).toBe(false);
  });
});
