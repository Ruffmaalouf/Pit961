import { describe, expect, it } from 'vitest';
import {
  JOB_PART_LIFECYCLE,
  JOB_PART_MANAGE_ONLY_TRANSITIONS,
  JOB_PART_STATUS_LABELS,
  JOB_PART_STATUS_UX_TRANSITIONS,
  JOB_STATUSES_ACTIVATED_FOR_WORK_ITEMS,
  JOB_STATUS_UX_TRANSITIONS,
  INVOICE_STATUS_LABELS,
  PAYMENT_METHODS,
  REPAIR_TASK_STATUS_LABELS,
  REPAIR_TASK_STATUS_UX_TRANSITIONS,
} from '@/types/api';

/**
 * Drift guards. The literals below are transcribed from the server's own
 * tables — if the backend changes one, this test is the reminder to change
 * the UX mirror in types/api.ts too:
 *  - RepairTaskService.AllowedTransitions (GarageOS.Application/RepairTasks/RepairTaskService.cs)
 *  - JobPartService.AllowedTransitions / ManageOnlyTransitions (GarageOS.Application/JobParts/JobPartService.cs)
 *  - JobStatuses.ActivatedForWorkItems (GarageOS.Domain/Common/JobStatuses.cs)
 *  - RepairTaskStatuses / JobPartStatuses (GarageOS.Domain/Common)
 */

const sorted = (map: Record<string, string[]>) =>
  Object.fromEntries(Object.entries(map).map(([k, v]) => [k, [...v].sort()]));

describe('work-item transition mirrors', () => {
  it('repair task transitions match RepairTaskService.AllowedTransitions', () => {
    expect(sorted(REPAIR_TASK_STATUS_UX_TRANSITIONS)).toEqual(
      sorted({
        pending: ['in_progress', 'cancelled'],
        in_progress: ['paused', 'completed', 'cancelled'],
        paused: ['in_progress', 'cancelled'],
        completed: [],
        cancelled: [],
      }),
    );
  });

  it('job part transitions match JobPartService.AllowedTransitions', () => {
    expect(sorted(JOB_PART_STATUS_UX_TRANSITIONS)).toEqual(
      sorted({
        needed: ['searching', 'ordered'],
        searching: ['ordered'],
        ordered: ['arrived', 'issue_wrong_part', 'issue_damaged'],
        arrived: ['installed', 'returned', 'issue_wrong_part', 'issue_damaged'],
        installed: ['returned'],
        returned: [],
        issue_wrong_part: ['searching', 'ordered'],
        issue_damaged: ['searching', 'ordered'],
      }),
    );
  });

  it('manager/owner-only part transitions match JobPartService.ManageOnlyTransitions', () => {
    expect([...JOB_PART_MANAGE_ONLY_TRANSITIONS].sort()).toEqual(
      [
        'arrived->returned',
        'installed->returned',
        'issue_wrong_part->searching',
        'issue_wrong_part->ordered',
        'issue_damaged->searching',
        'issue_damaged->ordered',
      ].sort(),
    );
    // Every manage-only pair must also be a legal transition.
    for (const pair of JOB_PART_MANAGE_ONLY_TRANSITIONS) {
      const [from, to] = pair.split('->');
      expect(JOB_PART_STATUS_UX_TRANSITIONS[from]).toContain(to);
    }
  });

  it('activation set matches JobStatuses.ActivatedForWorkItems', () => {
    expect([...JOB_STATUSES_ACTIVATED_FOR_WORK_ITEMS].sort()).toEqual(
      ['approved', 'in_progress', 'completed', 'invoiced', 'closed'].sort(),
    );
  });

  it('labels and lifecycle cover exactly the server status vocabularies', () => {
    expect(Object.keys(REPAIR_TASK_STATUS_LABELS).sort()).toEqual(
      ['pending', 'in_progress', 'paused', 'completed', 'cancelled'].sort(),
    );
    expect(Object.keys(JOB_PART_STATUS_LABELS).sort()).toEqual(
      ['needed', 'searching', 'ordered', 'arrived', 'installed', 'returned', 'issue_wrong_part', 'issue_damaged'].sort(),
    );
    expect(Object.keys(REPAIR_TASK_STATUS_UX_TRANSITIONS).sort()).toEqual(Object.keys(REPAIR_TASK_STATUS_LABELS).sort());
    expect(Object.keys(JOB_PART_STATUS_UX_TRANSITIONS).sort()).toEqual(Object.keys(JOB_PART_STATUS_LABELS).sort());
    expect(JOB_PART_LIFECYCLE).toEqual(['needed', 'searching', 'ordered', 'arrived', 'installed']);
  });

  it('job transitions mirror JobStatusService.AllowedTransitions, minus the invoice-only completed -> invoiced move', () => {
    expect(sorted(JOB_STATUS_UX_TRANSITIONS)).toEqual(
      sorted({
        checked_in: ['estimate_pending', 'cancelled', 'deleted'],
        estimate_pending: ['awaiting_approval', 'cancelled', 'deleted'],
        awaiting_approval: ['approved', 'cancelled', 'deleted'],
        approved: ['in_progress', 'cancelled', 'deleted'],
        in_progress: ['completed', 'cancelled', 'deleted'],
        // P2-WP6: the server rejects a manual completed -> invoiced (400);
        // "invoiced" is reachable only by creating the invoice.
        completed: ['cancelled', 'deleted'],
        invoiced: ['closed'],
        closed: [],
        cancelled: ['deleted'],
        deleted: [],
      }),
    );
  });

  it('invoice statuses and payment methods match the server vocabularies', () => {
    expect(Object.keys(INVOICE_STATUS_LABELS).sort()).toEqual(['paid', 'partial', 'unpaid', 'voided', 'written_off']);
    expect(PAYMENT_METHODS.map((m) => m.value)).toEqual(['cash', 'card', 'bank_transfer', 'cheque', 'other']);
  });
});
