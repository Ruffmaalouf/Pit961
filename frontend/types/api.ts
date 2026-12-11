/**
 * Wire types for the PIT961 backend.
 *
 * Casing matches ASP.NET Core's default camelCase JSON serialisation, so these
 * shapes are transcribed 1:1 from the backend contract — do not "tidy" them.
 */

/** GET /api/v1/auth/me, and the `user` object inside the login response. */
export interface AuthUser {
  id: string;
  garageId: string;
  garageName: string;
  email: string;
  name: string;
  role: string;
}

/** POST /api/v1/auth/login request body (C# `LoginRequest(string Email, string Password)`). */
export interface LoginRequest {
  email: string;
  password: string;
}

/** POST /api/v1/auth/login 200 body. Sets the httpOnly refresh cookie as a side effect. */
export interface LoginResponse {
  accessToken: string;
  accessTokenExpiresAt: string;
  user: AuthUser;
}

/** POST /api/v1/auth/refresh 200 body. Rotates the httpOnly refresh cookie as a side effect. */
export interface RefreshResponse {
  accessToken: string;
  accessTokenExpiresAt: string;
}

/** GET /api/config/branding — anonymous, fetched once at app boot. */
export interface BrandingConfig {
  productDisplayName: string;
  emailFromName: string;
  logoUrl: string;
  supportEmail: string;
}

/**
 * ASP.NET Core ProblemDetails. Only `status` and `title` are relied on —
 * everything else is optional and must never be assumed present.
 */
export interface ProblemDetails {
  status?: number;
  title?: string;
  type?: string;
  detail?: string;
  instance?: string;
  traceId?: string;
  [key: string]: unknown;
}

// ---------------------------------------------------------------------------
// P2-WP2/P2-WP3 (Milestone 1) — Customer, Vehicle, Job wire types.
// Transcribed 1:1 from GarageOS.Api/Contracts/{Customer,Vehicle,Job}Contracts.cs.
// ---------------------------------------------------------------------------

export interface CreateCustomerRequest {
  firstName: string;
  lastName?: string | null;
  phone: string;
  whatsapp?: string | null;
  email?: string | null;
  notes?: string | null;
  isFleet: boolean;
}

export type UpdateCustomerRequest = CreateCustomerRequest;

export interface CustomerDto {
  id: string;
  firstName: string;
  lastName: string | null;
  phone: string;
  whatsapp: string | null;
  email: string | null;
  notes: string | null;
  isFleet: boolean;
  createdAt: string;
  updatedAt: string;
}

export interface CustomerListItemDto {
  id: string;
  firstName: string;
  lastName: string | null;
  phone: string;
  email: string | null;
  isFleet: boolean;
  vehicleCount: number;
  createdAt: string;
}

export interface CustomerListResponse {
  items: CustomerListItemDto[];
  totalCount: number;
  page: number;
  pageSize: number;
}

export interface VehicleSummaryDto {
  id: string;
  plateNumber: string;
  plateCountry: string;
  make: string;
  model: string;
  year: number | null;
  currentMileage: number | null;
}

export interface CustomerJobHistoryItemDto {
  jobId: string;
  jobNumber: string;
  vehiclePlate: string | null;
  status: string;
  openedAt: string;
  closedAt: string | null;
  /** null for the mechanic role (server-side redaction) and for jobs with no invoice. */
  invoiceTotal: number | null;
}

export interface CustomerJobsHistorySummaryDto {
  recentJobs: CustomerJobHistoryItemDto[];
  totalJobCount: number;
  moreAvailable: boolean;
}

export interface CustomerBalanceSummaryDto {
  totalInvoiced: number;
  totalPaid: number;
  outstandingBalance: number;
  currency: string;
}

export interface CustomerDetailResponse {
  customer: CustomerDto;
  vehicles: VehicleSummaryDto[];
  jobsHistory: CustomerJobsHistorySummaryDto;
  /** null for the mechanic role (server-side redaction). */
  balanceSummary: CustomerBalanceSummaryDto | null;
}

export interface CustomerSoftDeleteResponse {
  hadOpenJobs: boolean;
}

export interface CreateVehicleRequest {
  customerId: string;
  plateNumber: string;
  plateCountry: string;
  make: string;
  model: string;
  year?: number | null;
  color?: string | null;
  vin?: string | null;
  engine?: string | null;
  engineCode?: string | null;
  transmission?: string | null;
  drivetrain?: string | null;
  fuelType?: string | null;
  currentMileage?: number | null;
}

export type UpdateVehicleRequest = Omit<CreateVehicleRequest, 'customerId'>;

export interface VehicleDto {
  id: string;
  customerId: string;
  plateNumber: string;
  plateCountry: string;
  make: string;
  model: string;
  year: number | null;
  color: string | null;
  vin: string | null;
  engine: string | null;
  engineCode: string | null;
  transmission: string | null;
  drivetrain: string | null;
  fuelType: string | null;
  currentMileage: number | null;
  createdAt: string;
  updatedAt: string;
}

export interface DuplicateVehicleMatchDto {
  vehicleId: string;
  customerId: string;
  customerName: string;
  plateNumber: string;
  plateCountry: string;
  make: string;
  model: string;
}

export interface DuplicateWarningDto {
  hasDuplicates: boolean;
  matches: DuplicateVehicleMatchDto[];
}

/** HTTP status is always 201/200 regardless of hasDuplicates — never a 409. */
export interface VehicleMutationResponse {
  vehicle: VehicleDto;
  duplicateWarning: DuplicateWarningDto;
}

export interface VehicleSoftDeleteResponse {
  hadOpenJobs: boolean;
}

export interface DuplicatePlateCheckResponse {
  duplicateWarning: DuplicateWarningDto;
}

export interface CreateJobRequest {
  customerId: string;
  vehicleId: string;
  primaryMechanicId?: string | null;
  secondaryMechanicId?: string | null;
  mileageAtIntake?: number | null;
  customerComplaint?: string | null;
  advisorNotes?: string | null;
  promisedAt?: string | null;
  customerWaiting: boolean;
  source: string;
  overnight: boolean;
  overnightNote?: string | null;
  isWarrantyReturn: boolean;
  parentJobId?: string | null;
}

export interface UpdateJobIntakeRequest {
  primaryMechanicId?: string | null;
  secondaryMechanicId?: string | null;
  mileageAtIntake?: number | null;
  customerComplaint?: string | null;
  advisorNotes?: string | null;
  promisedAt?: string | null;
  customerWaiting: boolean;
  overnight: boolean;
  overnightNote?: string | null;
}

export interface TransitionJobStatusRequest {
  targetStatus: string;
  reason?: string | null;
}

export interface JobDto {
  id: string;
  jobNumber: string;
  customerId: string;
  vehicleId: string;
  primaryMechanicId: string | null;
  secondaryMechanicId: string | null;
  /**
   * Resolved server-side so a technician (who may not read customer endpoints)
   * can still name the job. For a mechanic the customer name is the first name only.
   */
  customerDisplayName: string;
  /** "Make Model" for the job's vehicle. */
  vehicleDisplay: string;
  /** Resolved even if the user was later deactivated; null when unassigned. */
  primaryMechanicName: string | null;
  secondaryMechanicName: string | null;
  status: string;
  mileageAtIntake: number | null;
  customerComplaint: string | null;
  advisorNotes: string | null;
  promisedAt: string | null;
  customerWaiting: boolean;
  source: string;
  overnight: boolean;
  overnightNote: string | null;
  isWarrantyReturn: boolean;
  parentJobId: string | null;
  cancellationReason: string | null;
  deletionReason: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface JobHistoryEntryDto {
  id: string;
  actorId: string | null;
  actorName: string;
  actorRole: string;
  eventType: string;
  summary: string;
  detail: string | null;
  createdAt: string;
}

export interface FloorBoardCardDto {
  jobId: string;
  jobNumber: string;
  customerDisplayName: string;
  vehicleDisplay: string;
  primaryMechanicId: string | null;
  primaryMechanicName: string | null;
  checkedInAt: string;
  promisedAt: string | null;
  customerWaiting: boolean;
  overnight: boolean;
  isWarrantyReturn: boolean;
  statusUpdatedAt: string;
}

export interface FloorBoardColumnDto {
  status: string;
  cards: FloorBoardCardDto[];
}

export interface FloorBoardResponse {
  columns: FloorBoardColumnDto[];
}

/**
 * Job.Status vocabulary (DECISIONS.md #12 Decision #1). Frontend never
 * decides transition legality — this is display-only (labels, ordering
 * fallback). The backend's AllowedTransitions/RolesFor tables remain the
 * sole authority; the UI only shows/hides using what the API returns.
 */
export const JOB_STATUS_LABELS: Record<string, string> = {
  checked_in: 'Checked In',
  estimate_pending: 'Estimate Pending',
  awaiting_approval: 'Awaiting Approval',
  approved: 'Approved',
  in_progress: 'In Progress',
  completed: 'Completed',
  invoiced: 'Invoiced',
  closed: 'Closed',
  cancelled: 'Cancelled',
  deleted: 'Deleted',
};

/**
 * UX-ONLY mirror of JobStatusService.AllowedTransitions (GarageOS.Application/
 * Jobs/JobStatusService.cs). This exists purely to decide which status-action
 * buttons Job Detail offers — it is NOT authoritative. Every transition still
 * goes through POST /status-transitions, and the backend independently
 * re-validates fromStatus/role and can reject with 400 (invalid transition)
 * or 403 (role) regardless of what this table shows. If this table ever
 * drifts from the backend's real table, the worst case is a button that 400s
 * or 403s — never a transition that skips backend validation.
 */
export const JOB_STATUS_UX_TRANSITIONS: Record<string, string[]> = {
  checked_in: ['estimate_pending', 'cancelled', 'deleted'],
  estimate_pending: ['awaiting_approval', 'cancelled', 'deleted'],
  awaiting_approval: ['approved', 'cancelled', 'deleted'],
  approved: ['in_progress', 'cancelled', 'deleted'],
  in_progress: ['completed', 'cancelled', 'deleted'],
  // P2-WP6: completed -> invoiced is no longer a manual transition (the server
  // answers 400 "Create the invoice to mark this job invoiced."). The only way
  // into "invoiced" is POST /jobs/{id}/invoices, offered as "Create invoice".
  completed: ['cancelled', 'deleted'],
  invoiced: ['closed'],
  closed: [],
  cancelled: ['deleted'],
  deleted: [],
};

/**
 * P2-WP4 — Estimate/Money wire types. Casing matches ASP.NET Core's default
 * camelCase serialisation of GarageOS.Api.Contracts.EstimateContracts, transcribed
 * 1:1 — do not "tidy" them. Request shapes deliberately carry no Subtotal/Total/
 * DiscountAmount/Status field: the backend computes/writes every authoritative
 * value itself (EstimateManagementService/EstimateDiscountService/
 * EstimateApprovalService) — the client only ever sends intent.
 */

export interface EstimateItemDto {
  id: string;
  type: string;
  description: string;
  partNumber: string | null;
  quantity: number;
  /** null for every role except owner and accountant (server-side redaction). */
  unitCost: number | null;
  /** null for the mechanic role (server-side redaction). */
  unitPrice: number | null;
  /** Server-rounded quantity x unitPrice; null when the price is hidden from the caller's role. */
  lineTotal: number | null;
  /** Server-rounded quantity x unitCost; null when the cost is hidden from the caller's role. */
  lineCostTotal: number | null;
  /** Set by the customer's decision: pending until recorded, then approved or rejected per line. */
  approvalStatus: EstimateItemApprovalStatus;
  sortOrder: number;
}

/** EstimateItem.ApprovalStatus vocabulary (fix-round contract §2). */
export type EstimateItemApprovalStatus = 'pending' | 'approved' | 'rejected';

export interface EstimateDto {
  id: string;
  jobId: string;
  type: string;
  parentEstimateId: string | null;
  revisionNumber: number;
  status: string;
  approvalMethod: string | null;
  approvedByName: string | null;
  approvedAt: string | null;
  sentAt: string | null;
  /** subtotal/taxAmount/discountAmount/total are null for the mechanic role (server-side redaction). */
  subtotal: number | null;
  taxAmount: number | null;
  discountAmount: number | null;
  total: number | null;
  /**
   * What the customer agreed to (approved lines less the estimate discount, plus tax).
   * null until a customer decision is recorded, and for the mechanic role; 0 when rejected.
   */
  approvedTotal: number | null;
  notes: string | null;
  createdAt: string;
  updatedAt: string;
  items: EstimateItemDto[];
}

/** Allowed EstimateItem.Type values — exactly the backend's ck_estimate_items_type
 * CHECK constraint (part, labor, service, misc). Labels are display-only. */
export const ESTIMATE_ITEM_TYPES: { value: string; label: string }[] = [
  { value: 'labor', label: 'Labor' },
  { value: 'part', label: 'Part' },
  { value: 'service', label: 'Service' },
  { value: 'misc', label: 'Misc' },
];

/** A line item as the client proposes it — no ApprovalStatus field: the
 * backend always sets new/replaced items to "pending" itself. `id` is the id of
 * an existing line of THIS estimate (omitted for a new line); `unitCost` is
 * omitted (or null) by roles that cannot see cost — the server then keeps the
 * stored cost of an existing line and stores 0 for a new one. */
export interface EstimateItemRequest {
  id?: string;
  type: string;
  description: string;
  partNumber: string | null;
  quantity: number;
  unitCost?: number | null;
  unitPrice: number;
  sortOrder: number;
}

export interface CreateEstimateRequest {
  jobId: string;
  type: string;
  notes: string | null;
  items: EstimateItemRequest[];
}

export interface ReplaceEstimateItemsRequest {
  items: EstimateItemRequest[];
}

/** Intent only — a percentage. The server computes and writes the
 * authoritative DiscountAmount/Total from this; it never accepts either
 * directly from the client. */
export interface ApplyDiscountRequest {
  discountPercent: number;
}

/** "decision" is one of approved / partially_approved / rejected — what the
 * customer actually said, recorded entirely independently of Owner approval
 * (see EstimatesController.RecordCustomerApproval / Owner Decision context). */
export interface RecordCustomerApprovalRequest {
  decision: string;
  approvalMethod: string;
  approvedByName: string | null;
  /** Required (and only used) for partially_approved: the lines the customer approved. null otherwise. */
  approvedItemIds: string[] | null;
}

/** Estimate.Status vocabulary (ck_estimates_status). Display-only — the
 * backend remains the sole authority on which transitions are legal. */
export const ESTIMATE_STATUS_LABELS: Record<string, string> = {
  draft: 'Draft',
  sent: 'Sent',
  pending_owner_approval: 'Pending Owner Approval',
  approved: 'Customer Approved',
  partially_approved: 'Partially Approved',
  rejected: 'Customer Rejected',
  superseded: 'Superseded',
};

/** UX-only picker of channels a customer's approval/decision came through —
 * mirrors prototype.html's feed "channel: WhatsApp" annotation. Free text on
 * the backend; this is just the set the UI offers. */
export const ESTIMATE_APPROVAL_METHODS: { value: string; label: string }[] = [
  { value: 'in_person', label: 'In person' },
  { value: 'whatsapp', label: 'WhatsApp' },
  { value: 'phone', label: 'Phone' },
  { value: 'email', label: 'Email' },
];

// ---------------------------------------------------------------------------
// P2-WP5 (Milestone 3) — Repair Task / Job Part / team wire types.
// Transcribed 1:1 from GarageOS.Api/Contracts/{RepairTask,JobPart}Contracts.cs.
// Request shapes deliberately carry no Status/StartedAt/CompletedAt/OrderedAt/
// ArrivedAt/InstalledAt/ReturnDate field: the server owns every one of them.
// ---------------------------------------------------------------------------

/** GET /api/v1/users/mechanics — active mechanics of the caller's garage, sorted by name. */
export interface MechanicDto {
  id: string;
  name: string;
}

export interface RepairTaskDto {
  id: string;
  jobId: string;
  name: string;
  description: string | null;
  assignedMechanicId: string | null;
  status: string;
  outsourced: boolean;
  outsourceSupplier: string | null;
  /** null for mechanic and advisor (server-side redaction), and when not set. */
  outsourceCost: number | null;
  /** null for the mechanic role (server-side redaction), and when not set. */
  outsourceBilled: number | null;
  startedAt: string | null;
  completedAt: string | null;
  sortOrder: number;
  createdAt: string;
  updatedAt: string;
}

export interface CreateRepairTaskRequest {
  jobId: string;
  name: string;
  description: string | null;
  assignedMechanicId: string | null;
  outsourced: boolean;
  outsourceSupplier: string | null;
  outsourceCost: number | null;
  sortOrder: number;
}

export type UpdateRepairTaskRequest = Omit<CreateRepairTaskRequest, 'jobId'>;

export interface TransitionRepairTaskStatusRequest {
  targetStatus: string;
}

export interface JobPartDto {
  id: string;
  jobId: string;
  name: string;
  partNumber: string | null;
  supplierId: string | null;
  supplierNameSnapshot: string | null;
  quantity: number;
  /** null for mechanic and advisor (server-side redaction). */
  unitCost: number | null;
  /** null for the mechanic role (server-side redaction). */
  unitPrice: number | null;
  /** Server-rounded quantity x unitPrice; null when the price is hidden from the caller's role. */
  lineTotal: number | null;
  /** Server-rounded quantity x unitCost; null when the cost is hidden from the caller's role. */
  lineCostTotal: number | null;
  suppliedBy: string;
  status: string;
  orderedAt: string | null;
  expectedAt: string | null;
  arrivedAt: string | null;
  installedAt: string | null;
  /** C# DateOnly — serialised as "yyyy-MM-dd". */
  returnDate: string | null;
  returnReason: string | null;
  issueNote: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface CreateJobPartRequest {
  jobId: string;
  name: string;
  partNumber: string | null;
  supplierId: string | null;
  supplierNameSnapshot: string | null;
  quantity: number;
  unitCost: number;
  unitPrice: number;
  suppliedBy: string;
}

/** PUT replaces exactly these five fields (supplier/suppliedBy are create-only). */
export interface UpdateJobPartRequest {
  name: string;
  partNumber: string | null;
  quantity: number;
  unitCost: number;
  unitPrice: number;
}

export interface TransitionJobPartStatusRequest {
  targetStatus: string;
  /** Required by the server when targetStatus is "returned". */
  returnReason: string | null;
  /** Optional context for the two issue states. */
  issueNote: string | null;
}

/** UX mirror of JobStatuses.ActivatedForWorkItems (GarageOS.Domain/Common/JobStatuses.cs):
 * the job statuses in which repair tasks and parts can be created, edited or moved.
 * The server re-checks this on every write and answers 409 otherwise. */
export const JOB_STATUSES_LOCKED_FOR_WORK_ITEMS: readonly string[] = ['invoiced', 'closed'];

export const JOB_STATUSES_ACTIVATED_FOR_WORK_ITEMS: readonly string[] = [
  'approved',
  'in_progress',
  'completed',
  'invoiced',
  'closed',
];

/** RepairTask.Status vocabulary (ck_repair_tasks_status). Display-only. */
export const REPAIR_TASK_STATUS_LABELS: Record<string, string> = {
  pending: 'Not started',
  in_progress: 'In progress',
  paused: 'Paused',
  completed: 'Done',
  cancelled: 'Cancelled',
};

/**
 * UX-ONLY mirror of RepairTaskService.AllowedTransitions (GarageOS.Application/
 * RepairTasks/RepairTaskService.cs). Decides which buttons are offered; the
 * server re-validates every transition (400 invalid, 403 role/ownership).
 */
export const REPAIR_TASK_STATUS_UX_TRANSITIONS: Record<string, string[]> = {
  pending: ['in_progress', 'cancelled'],
  in_progress: ['paused', 'completed', 'cancelled'],
  paused: ['in_progress', 'cancelled'],
  completed: [],
  cancelled: [],
};

/** JobPart.Status vocabulary (ck_job_parts_status). Display-only. */
export const JOB_PART_STATUS_LABELS: Record<string, string> = {
  needed: 'Needed',
  searching: 'Searching',
  ordered: 'Ordered',
  arrived: 'Arrived',
  installed: 'Installed',
  returned: 'Returned',
  issue_wrong_part: 'Wrong part',
  issue_damaged: 'Damaged',
};

/** The main sourcing path, in order; `returned` and the two issue states are branches off it. */
export const JOB_PART_LIFECYCLE: readonly string[] = ['needed', 'searching', 'ordered', 'arrived', 'installed'];

/**
 * UX-ONLY mirror of JobPartService.AllowedTransitions (GarageOS.Application/
 * JobParts/JobPartService.cs). The server re-validates every transition.
 */
export const JOB_PART_STATUS_UX_TRANSITIONS: Record<string, string[]> = {
  needed: ['searching', 'ordered'],
  searching: ['ordered'],
  ordered: ['arrived', 'issue_wrong_part', 'issue_damaged'],
  arrived: ['installed', 'returned', 'issue_wrong_part', 'issue_damaged'],
  installed: ['returned'],
  returned: [],
  issue_wrong_part: ['searching', 'ordered'],
  issue_damaged: ['searching', 'ordered'],
};

/** UX-ONLY mirror of JobPartService.ManageOnlyTransitions: the "returned" branch
 * and issue resolution are Manager/Owner only. Keys are `${from}->${to}`. */
export const JOB_PART_MANAGE_ONLY_TRANSITIONS: readonly string[] = [
  'arrived->returned',
  'installed->returned',
  'issue_wrong_part->searching',
  'issue_wrong_part->ordered',
  'issue_damaged->searching',
  'issue_damaged->ordered',
];

/** JobPart.SuppliedBy is free text on the server (default "garage"); the
 * design documents name exactly these two values (07_edge_cases.md). */
export const JOB_PART_SUPPLIED_BY: { value: string; label: string }[] = [
  { value: 'garage', label: 'Garage' },
  { value: 'customer', label: 'Customer' },
];

// ---------------------------------------------------------------------------
// P2-WP6 (Milestone 4) — Invoice & Payment wire types.
// Transcribed 1:1 from GarageOS.Api/Contracts/InvoiceContracts.cs. Requests
// never carry a total, TotalPaid, Status or a client-invented idempotency key:
// generation has no body, a void carries only its reason, and a payment carries
// only amount + method (+ optional reference/notes) and the key the server
// issued through POST /invoices/{id}/payment-intents.
// ---------------------------------------------------------------------------

export interface InvoiceLineItemDto {
  id: string;
  type: string;
  description: string;
  partNumber: string | null;
  quantity: number;
  unitPrice: number;
  lineTotal: number;
  approvalStatus: string;
  sortOrder: number;
}

export interface PaymentDto {
  id: string;
  amount: number;
  method: string;
  reference: string | null;
  notes: string | null;
  recordedBy: string | null;
  recordedByName: string | null;
  recordedAt: string;
}

export interface InvoiceDetailDto {
  id: string;
  invoiceNumber: string;
  jobId: string;
  jobNumber: string;
  customerId: string;
  customerName: string;
  vehicleDisplay: string;
  estimateId: string | null;
  status: string;
  subtotal: number;
  discountAmount: number;
  taxAmount: number;
  total: number;
  totalPaid: number;
  /** total − totalPaid, or 0 when voided — computed by the server. */
  balanceDue: number;
  currency: string;
  issuedAt: string;
  voidedAt: string | null;
  voidedBy: string | null;
  voidReason: string | null;
  createdBy: string | null;
  createdAt: string;
  updatedAt: string;
  lineItems: InvoiceLineItemDto[];
  /** Oldest first. */
  payments: PaymentDto[];
}

export interface InvoiceListItemDto {
  id: string;
  invoiceNumber: string;
  jobId: string;
  jobNumber: string;
  customerName: string;
  status: string;
  total: number;
  totalPaid: number;
  balanceDue: number;
  /** ISO currency code (always sent by the server). */
  currency: string;
  issuedAt: string;
}

export interface InvoiceListResponse {
  items: InvoiceListItemDto[];
  totalCount: number;
  page: number;
  pageSize: number;
}

export interface PaymentIntentDto {
  idempotencyKey: string;
  invoiceId: string;
  createdAt: string;
}

export interface RecordPaymentRequest {
  idempotencyKey: string;
  amount: number;
  method: string;
  reference: string | null;
  notes: string | null;
}

export interface VoidInvoiceRequest {
  reason: string;
}

/** Invoice.Status vocabulary (server-owned). Display-only. */
export const INVOICE_STATUS_LABELS: Record<string, string> = {
  unpaid: 'Unpaid',
  partial: 'Partial',
  paid: 'Paid',
  voided: 'Voided',
  written_off: 'Written off',
};

/** Payment.Method values the server accepts (case-sensitive), with display labels. */
export const PAYMENT_METHODS: { value: string; label: string }[] = [
  { value: 'cash', label: 'Cash' },
  { value: 'card', label: 'Card' },
  { value: 'bank_transfer', label: 'Bank transfer' },
  { value: 'cheque', label: 'Cheque' },
  { value: 'other', label: 'Other' },
];

export const PAYMENT_METHOD_LABELS: Record<string, string> = Object.fromEntries(
  PAYMENT_METHODS.map((m) => [m.value, m.label]),
);

/** GET /api/v1/garage/profile — the caller's garage (fix-round contract §5). */
export interface GarageProfileDto {
  name: string;
  /** ISO 4217 code used for every money figure outside the invoice screens. */
  currency: string;
  timezone: string;
  /** Manager discount cap in percent (D6). Read-only in Phase 2. */
  discountLimitPercent: number;
  /** An estimate whose pre-discount subtotal is strictly above this needs owner approval (D6). */
  estimateApprovalThreshold: number;
}
