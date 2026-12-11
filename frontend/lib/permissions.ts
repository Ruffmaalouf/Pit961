/**
 * UX-only mirror of the server's role rules (06_permission_matrix.md and the
 * per-service role sets in the backend). The API is the sole authority — every
 * denied action still returns HTTP 403 — these helpers only decide which
 * controls to show so a role is not offered an action that can only fail.
 *
 * Role strings are the lower-case values of the JWT `role` claim. Anything
 * else (undefined, unknown, differently cased) is treated as having no rights.
 */

export type GarageRole = 'owner' | 'manager' | 'advisor' | 'mechanic' | 'accountant';

type RoleInput = string | null | undefined;

const OFFICE_WRITE_ROLES: ReadonlySet<string> = new Set(['owner', 'manager', 'advisor']);
const OWNER_MANAGER_ROLES: ReadonlySet<string> = new Set(['owner', 'manager']);
const OWNER_ONLY_ROLES: ReadonlySet<string> = new Set(['owner']);
const WORK_STAGE_ROLES: ReadonlySet<string> = new Set(['owner', 'manager', 'mechanic']);

function inSet(set: ReadonlySet<string>, role: RoleInput): boolean {
  return typeof role === 'string' && set.has(role);
}

/** Create/edit a customer or vehicle. */
export function canManageCustomers(role: RoleInput): boolean {
  return inSet(OFFICE_WRITE_ROLES, role);
}

/** Soft-delete a customer or vehicle (D1: owner only). */
export function canDeleteCustomer(role: RoleInput): boolean {
  return role === 'owner';
}

/** Customer records (list, detail, search) are never offered to technicians (D4). */
export function canViewCustomers(role: RoleInput): boolean {
  return typeof role === 'string' && role !== 'mechanic';
}

/** Job transitions that need a specific role set (D1, D2). Target -> allowed roles. */
const JOB_TRANSITION_ROLES: Record<string, ReadonlySet<string>> = {
  estimate_pending: OFFICE_WRITE_ROLES,
  awaiting_approval: OFFICE_WRITE_ROLES,
  approved: OFFICE_WRITE_ROLES,
  in_progress: WORK_STAGE_ROLES,
  completed: WORK_STAGE_ROLES,
  invoiced: OFFICE_WRITE_ROLES,
  closed: OFFICE_WRITE_ROLES,
  cancelled: OWNER_MANAGER_ROLES,
  deleted: OWNER_ONLY_ROLES,
};

/**
 * Whether `role` may move a job to `targetStatus` (D1/D2): work-stage moves
 * (-> in_progress, -> completed) are owner, manager and the mechanic on the job
 * (a mechanic only ever reaches the page of a job assigned to them); close is
 * owner, manager, advisor; cancel is owner, manager; delete is owner only.
 * The accountant is view-only. The server stays authoritative.
 */
export function canTransitionJob(role: RoleInput, targetStatus: string): boolean {
  const allowed = JOB_TRANSITION_ROLES[targetStatus];
  return allowed ? inSet(allowed, role) : false;
}

/** Create a job (check in a vehicle) and edit job intake details. */
export function canManageJobs(role: RoleInput): boolean {
  return inSet(OFFICE_WRITE_ROLES, role);
}

/** Create/edit estimate items, submit, record the customer's decision, re-quote. */
export function canManageEstimates(role: RoleInput): boolean {
  return inSet(OFFICE_WRITE_ROLES, role);
}

/** Apply an estimate discount (the manager's cap comes from the garage settings and is enforced server-side). */
export function canApplyDiscount(role: RoleInput): boolean {
  return inSet(OWNER_MANAGER_ROLES, role);
}

/** Clear `pending_owner_approval`. */
export function canClearOwnerApproval(role: RoleInput): boolean {
  return role === 'owner';
}

/** Selling prices and totals are hidden from technicians only. */
export function canViewPrices(role: RoleInput): boolean {
  return typeof role === 'string' && role !== 'mechanic';
}

const COST_ROLES: ReadonlySet<string> = new Set(['owner', 'manager', 'accountant']);
const ESTIMATE_COST_ROLES: ReadonlySet<string> = new Set(['owner', 'accountant']);

/**
 * Cost price of a part or a task's outsource cost: owner, manager and
 * accountant only. An advisor works with prices but never sees or edits cost —
 * the server redacts it (null) and ignores any cost they send.
 */
export function canSeeCost(role: RoleInput): boolean {
  return inSet(COST_ROLES, role);
}

/**
 * Cost price on estimate lines (D5): owner and accountant only. The manager is
 * cost-blind on estimates exactly like the advisor (no cost field; the server
 * keeps the stored cost of an unchanged line).
 */
export function canSeeEstimateCost(role: RoleInput): boolean {
  return inSet(ESTIMATE_COST_ROLES, role);
}

// --- P2-WP5: repair tasks and job parts (RepairTaskService / JobPartService) ---

/** Sourcing moves (searching / ordered / arrived): the office. */
const PART_SOURCING_ROLES: ReadonlySet<string> = new Set(['owner', 'manager', 'advisor']);
/** Marking a part installed: the people doing the work. */
const PART_INSTALL_ROLES: ReadonlySet<string> = new Set(['owner', 'manager', 'mechanic']);
/** Flagging a wrong/damaged part: anyone who handles the part. */
const PART_ISSUE_ROLES: ReadonlySet<string> = new Set(['owner', 'manager', 'advisor', 'mechanic']);
const PART_PRICE_ROLES: ReadonlySet<string> = new Set(['owner', 'manager', 'advisor', 'accountant']);

/** Create/edit a repair task (incl. assigning a technician) and cancel one. */
export function canManageRepairTasks(role: RoleInput): boolean {
  return inSet(OWNER_MANAGER_ROLES, role);
}

/**
 * Whether `role` may move a task to `targetStatus`. Owner/manager: any task,
 * any transition. Mechanic: only a task assigned to them, never cancel.
 * Advisor/accountant: never.
 */
export function canTransitionRepairTask(
  role: RoleInput,
  task: { assignedMechanicId: string | null },
  userId: string | null | undefined,
  targetStatus: string,
): boolean {
  if (inSet(OWNER_MANAGER_ROLES, role)) return true;
  if (role !== 'mechanic' || targetStatus === 'cancelled') return false;
  return Boolean(userId) && task.assignedMechanicId === userId;
}

/** Add a part to a job and edit its name/number/quantity/prices. */
export function canManageJobParts(role: RoleInput): boolean {
  return inSet(OFFICE_WRITE_ROLES, role);
}

/**
 * Whether `role` may move a part along `fromStatus -> toStatus` (D10): sourcing
 * moves are owner/manager/advisor, installed is owner/manager/mechanic, flagging
 * an issue is owner/manager/advisor/mechanic; the manage-only set (returned,
 * issue resolution) is owner/manager only. The accountant never moves a part.
 */
export function canTransitionJobPart(
  role: RoleInput,
  fromStatus: string,
  toStatus: string,
  manageOnlyTransitions: readonly string[],
): boolean {
  if (manageOnlyTransitions.includes(`${fromStatus}->${toStatus}`)) return inSet(OWNER_MANAGER_ROLES, role);
  if (toStatus === 'installed') return inSet(PART_INSTALL_ROLES, role);
  if (toStatus.startsWith('issue_')) return inSet(PART_ISSUE_ROLES, role);
  return inSet(PART_SOURCING_ROLES, role);
}

/** Part cost price (and a task's outsource cost). */
export function canViewPartCost(role: RoleInput): boolean {
  return canSeeCost(role);
}

/** Part selling price. */
export function canViewPartPrice(role: RoleInput): boolean {
  return inSet(PART_PRICE_ROLES, role);
}

// --- P2-WP6: invoices and payments (InvoiceService / PaymentService) ---

const INVOICE_VIEW_ROLES: ReadonlySet<string> = new Set(['owner', 'manager', 'advisor', 'accountant']);

/** View invoices, their payment history and the Money screen (mechanics get 403). */
export function canViewInvoices(role: RoleInput): boolean {
  return inSet(INVOICE_VIEW_ROLES, role);
}

/** Generate an invoice from a completed job's approved estimate. */
export function canCreateInvoice(role: RoleInput): boolean {
  return inSet(OFFICE_WRITE_ROLES, role);
}

/** Record a payment against an invoice. */
export function canRecordPayment(role: RoleInput): boolean {
  return inSet(OFFICE_WRITE_ROLES, role);
}

/** Void an invoice (only while it has no recorded payment — enforced server-side). */
export function canVoidInvoice(role: RoleInput): boolean {
  return role === 'owner';
}
