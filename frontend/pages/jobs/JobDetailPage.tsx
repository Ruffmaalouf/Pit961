import { useCallback, useEffect, useRef, useState } from 'react';
import { Link, useNavigate, useParams } from 'react-router-dom';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Label } from '@/components/ui/label';
import { Modal, ModalContent } from '@/components/ui/modal';
import { Spinner } from '@/components/ui/spinner';
import { Textarea } from '@/components/ui/textarea';
import * as customersApi from '@/features/customers/api';
import { EstimateSection } from '@/features/estimates/EstimateSection';
import * as invoicesApi from '@/features/invoices/api';
import { JobInvoicesPanel, isSettledInvoice } from '@/features/invoices/JobInvoicesPanel';
import { JobPartsSection } from '@/features/jobParts/JobPartsSection';
import * as jobsApi from '@/features/jobs/api';
import { EditJobIntakeModal } from '@/features/jobs/EditJobIntakeModal';
import { RepairTasksSection } from '@/features/repairTasks/RepairTasksSection';
import { jobMechanicNames, mechanicName, useMechanics } from '@/features/team/useMechanics';
import { useCrumb } from '@/hooks/useCrumb';
import { conflictMessage, isConcurrencyConflict } from '@/lib/conflict';
import { formatMoney } from '@/lib/format';
import {
  canCreateInvoice,
  canManageJobs,
  canTransitionJob,
  canViewCustomers,
  canViewInvoices,
  canViewPrices,
} from '@/lib/permissions';
import { ApiError } from '@/services/apiClient';
import { useAuthStore } from '@/stores/authStore';
import { useGarageCurrency } from '@/stores/garageStore';
import {
  JOB_STATUS_LABELS,
  JOB_STATUS_UX_TRANSITIONS,
  type CustomerDetailResponse,
  type JobDto,
  type JobHistoryEntryDto,
  type EstimateDto,
  type InvoiceListItemDto,
} from '@/types/api';
import './jobs.css';

const CLOSED_SET = new Set(['closed', 'cancelled', 'deleted']);
/** Transitions that end a job early: confirmed first, with a required reason. */
const CONFIRM_TRANSITIONS: Record<string, { title: string; confirm: string; description: string }> = {
  cancelled: {
    title: 'Cancel this job?',
    confirm: 'Cancel job',
    description: 'The job will be marked as cancelled. Record why — the reason is kept in the job history.',
  },
  deleted: {
    title: 'Delete this job?',
    confirm: 'Delete job',
    description: 'The job will be marked as deleted and removed from the floor. Record why — the reason is kept in the job history.',
  },
};
const APPROVAL_HINT = "Record the customer's approval on the estimate first";
const INVOICE_HINT = 'Create the invoice once the customer has approved the estimate';
const CLOSE_HINT = 'Close the job once its invoice is fully paid';
const OPEN_TASKS_HINT = 'Finish or cancel the open repair tasks first';
const JOB_CONFLICT_NOTICE = 'This job was updated by someone else. Refreshing…';
const GENERIC_ERROR = 'Something went wrong. Please try again.';
const WORKFLOW = [
  ['checked_in', 'Check-in'], ['estimate_pending', 'Estimate preparation'],
  ['awaiting_approval', 'Approval decision'], ['approved', 'Work authorized'],
  ['in_progress', 'Repair in progress'], ['completed', 'Work completed'],
  ['invoiced', 'Invoice'], ['closed', 'Handover'],
];

function clockTime(value: string) {
  return new Date(value).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
}

function promiseTime(promisedAt: string | null, now: number) {
  if (!promisedAt) return { value: '—', detail: 'No promise time set', overdue: false };
  const minutes = Math.ceil((new Date(promisedAt).getTime() - now) / 60000);
  const absolute = Math.abs(minutes);
  return {
    value: `${Math.floor(absolute / 60)}h ${absolute % 60}m`,
    detail: `${minutes < 0 ? 'overdue · ' : 'due '}${new Date(promisedAt).toLocaleString([], { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' })}`,
    overdue: minutes < 0,
  };
}

function statusTone(status: string): 'neutral' | 'accent' | 'success' | 'warning' | 'critical' {
  if (status === 'cancelled' || status === 'deleted') return 'critical';
  if (status === 'awaiting_approval' || status === 'estimate_pending') return 'warning';
  if (status === 'invoiced' || status === 'closed') return 'success';
  return 'accent';
}

export function JobDetailPage() {
  const { id } = useParams<{ id: string }>();

  const [job, setJob] = useState<JobDto | null>(null);
  const [history, setHistory] = useState<JobHistoryEntryDto[]>([]);
  const [customer, setCustomer] = useState<CustomerDetailResponse['customer'] | null>(null);
  const [vehicle, setVehicle] = useState<{
    make: string;
    model: string;
    year: number | null;
    plateNumber: string;
  } | null>(null);
  const [notFound, setNotFound] = useState(false);
  const [error, setError] = useState<string | null>(null);
  // Non-blocking: a failed history/customer lookup must not hide a job that loaded.
  const [historyError, setHistoryError] = useState<string | null>(null);
  const [customerError, setCustomerError] = useState<string | null>(null);
  const [confirmTarget, setConfirmTarget] = useState<string | null>(null);
  const [reason, setReason] = useState('');
  const [confirmError, setConfirmError] = useState<string | null>(null);
  /** Tasks still pending/in progress/paused (null until the task list has loaded); completing the job waits on this. */
  const [openTaskCount, setOpenTaskCount] = useState<number | null>(null);
  const loadSeq = useRef(0);
  const [conflictNotice, setConflictNotice] = useState<string | null>(null);
  const [pendingTransition, setPendingTransition] = useState<string | null>(null);
  const [estimate, setEstimate] = useState<EstimateDto | null>(null);
  /** Bumped after an invoice 409 so the estimate / tasks / parts panels remount and re-read the server state. */
  const [panelsKey, setPanelsKey] = useState(0);
  const [now, setNow] = useState(Date.now);
  const [intakeOpen, setIntakeOpen] = useState(false);
  const user = useAuthStore((state) => state.user);
  const role = user?.role;
  const showMoney = canViewPrices(role);
  /** D3/D4: a technician never calls customer or estimate endpoints; the job DTO carries the names they need. */
  const isTechnician = role === 'mechanic';
  const showCustomer = canViewCustomers(role);
  const currency = useGarageCurrency();
  const money = (value: number) => formatMoney(value, currency);
  const canEditIntake = canManageJobs(role);
  const { mechanics, error: mechanicsError } = useMechanics();
  const navigate = useNavigate();
  const showInvoices = canViewInvoices(role);
  const [invoices, setInvoices] = useState<InvoiceListItemDto[] | null>(null);
  const [invoicesError, setInvoicesError] = useState<string | null>(null);
  const [creatingInvoice, setCreatingInvoice] = useState(false);

  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 60000);
    return () => window.clearInterval(timer);
  }, []);

  const vehicleTitle = vehicle ? `${vehicle.make} ${vehicle.model}` : job?.vehicleDisplay ?? '';
  useCrumb(job ? `${job.jobNumber} · ${vehicleTitle.toUpperCase()}` : 'JOB');

  const loadHistory = useCallback((jobId: string, isCurrent: () => boolean) => {
    setHistoryError(null);
    jobsApi
      .getJobHistory(jobId)
      .then((entries) => {
        if (isCurrent()) setHistory(entries);
      })
      .catch((err) => {
        if (isCurrent()) setHistoryError(err instanceof ApiError ? err.title : 'Could not load the job history.');
      });
  }, []);

  const loadCustomer = useCallback((customerId: string, vehicleId: string, isCurrent: () => boolean) => {
    setCustomerError(null);
    customersApi
      .getCustomerDetail(customerId)
      .then((customerDetail) => {
        if (!isCurrent()) return;
        setCustomer(customerDetail.customer);
        const matchedVehicle = customerDetail.vehicles.find((v) => v.id === vehicleId);
        setVehicle(
          matchedVehicle
            ? {
                make: matchedVehicle.make,
                model: matchedVehicle.model,
                year: matchedVehicle.year,
                plateNumber: matchedVehicle.plateNumber,
              }
            : null,
        );
      })
      .catch((err) => {
        if (isCurrent()) setCustomerError(err instanceof ApiError ? err.title : 'Could not load the customer details.');
      });
  }, []);

  // Mechanics get 403 on every invoice route, so the request is skipped for them.
  const loadInvoices = useCallback((jobId: string, isCurrent: () => boolean) => {
    if (!showInvoices) return;
    setInvoicesError(null);
    invoicesApi
      .listInvoicesByJob(jobId)
      .then((list) => {
        if (isCurrent()) setInvoices(list);
      })
      .catch((err) => {
        if (isCurrent()) setInvoicesError(err instanceof ApiError ? err.title : 'Could not load the invoices.');
      });
  }, [showInvoices]);

  const load = useCallback(() => {
    if (!id) return;
    // Sequence guard: a response for a previous job id (or a superseded reload)
    // must never overwrite what is on screen now.
    const seq = ++loadSeq.current;
    const isCurrent = () => seq === loadSeq.current;
    setError(null);
    setNotFound(false);
    jobsApi
      .getJob(id)
      .then((loadedJob) => {
        if (!isCurrent()) return;
        setJob(loadedJob);
        loadHistory(id, isCurrent);
        if (showCustomer) loadCustomer(loadedJob.customerId, loadedJob.vehicleId, isCurrent);
        loadInvoices(id, isCurrent);
      })
      .catch((err) => {
        if (!isCurrent()) return;
        // Only a 404 from the job itself means "not found".
        if (err instanceof ApiError && err.status === 404) {
          setNotFound(true);
          return;
        }
        setError(err instanceof ApiError ? err.title : GENERIC_ERROR);
      });
  }, [id, showCustomer, loadHistory, loadCustomer, loadInvoices]);

  useEffect(() => {
    setJob(null);
    setHistory([]);
    setCustomer(null);
    setVehicle(null);
    setEstimate(null);
    setOpenTaskCount(null);
    setInvoices(null);
    setInvoicesError(null);
    setHistoryError(null);
    setCustomerError(null);
    load();
  }, [load]);

  function retryContext() {
    if (!job || !id) return;
    const seq = loadSeq.current;
    const isCurrent = () => seq === loadSeq.current;
    if (historyError) loadHistory(id, isCurrent);
    if (customerError && showCustomer) loadCustomer(job.customerId, job.vehicleId, isCurrent);
  }

  function requestTransition(targetStatus: string) {
    if (CONFIRM_TRANSITIONS[targetStatus]) {
      setReason('');
      setConfirmError(null);
      setConfirmTarget(targetStatus);
      return;
    }
    void handleTransition(targetStatus);
  }

  async function confirmTransition() {
    if (!confirmTarget || !reason.trim()) return;
    const done = await handleTransition(confirmTarget, reason.trim(), true);
    // A failure keeps the dialog open with the typed reason and shows the error inside it.
    if (!done) return;
    setConfirmTarget(null);
    setReason('');
  }

  /**
   * Returns true when the dialog (if any) may close: the transition applied, or the job turned out to
   * have been changed by someone else and was reloaded. A server rejection returns false and, for a
   * confirmation dialog, is reported inside that dialog instead of the page banner.
   */
  async function handleTransition(targetStatus: string, transitionReason?: string, inDialog = false): Promise<boolean> {
    if (!id || pendingTransition) return false;
    setConflictNotice(null);
    setError(null);
    setConfirmError(null);
    setPendingTransition(targetStatus);
    try {
      const updated = await jobsApi.transitionJobStatus(
        id,
        transitionReason ? { targetStatus, reason: transitionReason } : { targetStatus },
      );
      setJob(updated);
      const seq = loadSeq.current;
      loadHistory(id, () => seq === loadSeq.current);
      return true;
    } catch (err) {
      const message = err instanceof ApiError ? err.title : GENERIC_ERROR;
      if (err instanceof ApiError && err.status === 409) {
        // Real, expected outcome — another actor changed this job first.
        // Never silently overwrite: reload the actual current server state
        // instead of assuming our attempted transition applied.
        load();
        if (isConcurrencyConflict(err)) {
          setConflictNotice(conflictMessage(err, JOB_CONFLICT_NOTICE));
          return true;
        }
        // Any other 409 carries its own explanation: show it verbatim.
        if (inDialog) setConfirmError(message);
        else setError(message);
        return false;
      }
      // 400 (e.g. customer approval not recorded), 403 and anything else:
      // show the server's own ProblemDetails title.
      if (inDialog) setConfirmError(message);
      else setError(message);
      return false;
    } finally {
      setPendingTransition(null);
    }
  }

  function retryInvoices() {
    if (!id) return;
    const seq = loadSeq.current;
    loadInvoices(id, () => seq === loadSeq.current);
  }

  /** POST /jobs/{id}/invoices — the only way a job becomes "invoiced". */
  async function handleCreateInvoice() {
    if (!id || creatingInvoice || pendingTransition) return;
    setConflictNotice(null);
    setError(null);
    setCreatingInvoice(true);
    const seq = loadSeq.current;
    try {
      const invoice = await invoicesApi.generateInvoice(id);
      if (seq !== loadSeq.current) return;
      navigate(`/invoices/${invoice.id}`);
    } catch (err) {
      if (seq !== loadSeq.current) return;
      // 409s (already invoiced / not completed / no approved estimate / concurrency),
      // 403 and 404 all carry a server message that is shown verbatim.
      setError(err instanceof ApiError ? err.title : GENERIC_ERROR);
      if (err instanceof ApiError && err.status === 409) {
        retryInvoices();
        setPanelsKey((k) => k + 1);
      }
    } finally {
      if (seq === loadSeq.current) setCreatingInvoice(false);
    }
  }

  /** An intake 409 means the job changed underneath the form: re-read it. */
  function handleStaleJob() {
    setConflictNotice(JOB_CONFLICT_NOTICE);
    load();
  }

  if (notFound) {
    return (
      <div className="p-10 text-center" data-testid="job-not-found">
        <p className="font-sans text-[14px] text-text-muted-1">This job could not be found.</p>
        <Link to="/floor" className="mt-3 inline-block font-sans text-[13px] text-accent-primary">
          Back to floor
        </Link>
      </div>
    );
  }

  if (error && !job) {
    return (
      <div className="p-10 text-center" data-testid="job-detail-error">
        <p className="font-sans text-[13.5px] text-status-critical">{error}</p>
        <Button variant="outline" size="sm" className="mt-3" onClick={load}>
          Try again
        </Button>
      </div>
    );
  }

  if (!job) {
    return (
      <div className="flex items-center justify-center gap-2 p-10 text-text-muted-2" data-testid="job-detail-loading">
        <Spinner />
        <span className="font-sans text-[13px]">Loading…</span>
      </div>
    );
  }

  // Only the moves this role may make (D1/D2); the server stays authoritative.
  const allowedTransitions = (JOB_STATUS_UX_TRANSITIONS[job.status] ?? []).filter((target) =>
    canTransitionJob(role, target),
  );
  // The server rejects awaiting_approval -> approved (400) until the active
  // estimate records the customer's approval; mirror that so the action is not offered early.
  const customerApprovalRecorded = estimate?.status === 'approved' || estimate?.status === 'partially_approved';
  const approvalBlocked = (target: string) =>
    job.status === 'awaiting_approval' && target === 'approved' && !customerApprovalRecorded;
  // The server refuses invoiced -> closed (400) until the job's non-voided invoice is
  // settled; mirror its rule (paid, or nothing left to pay) so Close is not offered early.
  const activeInvoice = invoices?.find((invoice) => invoice.status !== 'voided') ?? null;
  const closeBlocked = (target: string) =>
    job.status === 'invoiced' && target === 'closed' && !(activeInvoice && isSettledInvoice(activeInvoice));
  // The server refuses ->completed (400) while any repair task is pending, in progress or paused.
  const openTasksBlocked = (target: string) => target === 'completed' && (openTaskCount ?? 0) > 0;
  const blockedHint = (target: string) =>
    approvalBlocked(target)
      ? 'transition-approval-hint'
      : closeBlocked(target)
        ? 'transition-close-hint'
        : openTasksBlocked(target)
          ? 'transition-open-tasks-hint'
          : undefined;
  const offerCreateInvoice = job.status === 'completed' && canCreateInvoice(role);
  const isTerminal = CLOSED_SET.has(job.status);
  const currentStep = WORKFLOW.findIndex(([status]) => status === job.status);
  const promise = promiseTime(job.promisedAt, now);
  const primaryTransition = allowedTransitions.find((status) => !CLOSED_SET.has(status) || status === 'closed');
  const secondaryTransitions = allowedTransitions.filter((status) => status !== primaryTransition);
  const technicians = [job.primaryMechanicId, job.secondaryMechanicId]
    .map((mechanicId) => mechanicName(mechanicId, mechanics, user, jobMechanicNames(job)))
    .filter((name): name is string => Boolean(name));

  return (
    <div className="job-cockpit" data-testid="job-detail">
      <aside className="job-panel job-workflow">
        <div className="job-eyebrow">Workflow</div>
        <ol className="job-workflow-steps" aria-label="Job workflow">
          {WORKFLOW.map(([status, label], index) => {
            const isCurrent = status === job.status;
            const reached = currentStep >= index;
            const stamp = status === 'checked_in' ? clockTime(job.createdAt)
              : isCurrent ? clockTime(job.updatedAt) : reached ? 'Earlier stage' : '—';
            return (
              <li key={status} className={`job-workflow-step ${isCurrent ? 'is-current' : reached ? 'is-reached' : ''}`} aria-current={isCurrent ? 'step' : undefined}>
                <span className="job-workflow-track"><span className="job-workflow-dot">{reached && !isCurrent ? '✓' : ''}</span></span>
                <div><div className="job-step-label">{label}</div><div className="job-step-time">{stamp}</div></div>
              </li>
            );
          })}
        </ol>

        {conflictNotice ? (
          <div role="status" data-testid="conflict-notice" className="mt-3 rounded-control border border-status-warning bg-[var(--status-warning-soft)] px-2.5 py-2 font-sans text-[11.5px] text-status-warning">
            {conflictNotice}
          </div>
        ) : null}

        {isTerminal ? (
          <p className="mt-3 font-sans text-[12px] text-text-muted-2">No further actions — this job is closed.</p>
        ) : (
          <div className="job-workflow-actions">
            {offerCreateInvoice ? (
              <button
                type="button"
                disabled={creatingInvoice || Boolean(pendingTransition) || !customerApprovalRecorded}
                aria-describedby={!customerApprovalRecorded ? 'create-invoice-hint' : undefined}
                onClick={() => void handleCreateInvoice()}
                data-testid="create-invoice-button"
                className="job-transition job-transition-primary"
              >
                {creatingInvoice ? <Spinner /> : 'Create invoice'}
              </button>
            ) : null}
            {offerCreateInvoice && !customerApprovalRecorded ? (
              <p id="create-invoice-hint" data-testid="create-invoice-hint" className="w-full font-sans text-[11.5px] text-status-warning">
                {INVOICE_HINT}
              </p>
            ) : null}
            {[primaryTransition, ...secondaryTransitions].filter((target): target is string => Boolean(target)).map((target) => (
              <button
                key={target}
                type="button"
                disabled={Boolean(pendingTransition) || creatingInvoice || approvalBlocked(target) || closeBlocked(target) || openTasksBlocked(target)}
                aria-describedby={blockedHint(target)}
                onClick={() => requestTransition(target)}
                data-testid={`transition-${target}`}
                className={`job-transition ${target === primaryTransition ? 'job-transition-primary' : 'job-transition-secondary'}`}
              >
                {pendingTransition === target ? <Spinner /> : `Move to ${JOB_STATUS_LABELS[target] ?? target}`}
              </button>
            ))}
            {allowedTransitions.some(approvalBlocked) ? (
              <p id="transition-approval-hint" data-testid="transition-approval-hint" className="w-full font-sans text-[11.5px] text-status-warning">
                {APPROVAL_HINT}
              </p>
            ) : null}
            {allowedTransitions.some(closeBlocked) ? (
              <p id="transition-close-hint" data-testid="transition-close-hint" className="w-full font-sans text-[11.5px] text-status-warning">
                {CLOSE_HINT}
              </p>
            ) : null}
            {allowedTransitions.some(openTasksBlocked) ? (
              <p id="transition-open-tasks-hint" data-testid="transition-open-tasks-hint" className="w-full font-sans text-[11.5px] text-status-warning">
                {OPEN_TASKS_HINT}
              </p>
            ) : null}
          </div>
        )}
        <Link to="/floor" className="job-back-link">← Back to floor</Link>
      </aside>

      <div className="job-main">
        {error ? (
          <div role="alert" data-testid="job-error" className="rounded-control border border-status-critical bg-[var(--status-critical-soft)] px-[14px] py-[10px] font-sans text-[12.5px] font-medium text-status-critical">
            {error}
          </div>
        ) : null}
        {customerError ? (
          <div role="alert" data-testid="job-customer-error" className="flex items-center justify-between gap-3 rounded-control border border-status-warning bg-[var(--status-warning-soft)] px-[14px] py-[10px] font-sans text-[12.5px] font-medium text-status-warning">
            <span>Customer and vehicle details could not be loaded: {customerError}</span>
            <Button variant="outline" size="sm" onClick={retryContext}>Retry</Button>
          </div>
        ) : null}

        <section className="job-panel job-vehicle-header">
          <div className="job-identity">
          <div className="job-identity-title">
            <h1>
              {vehicleTitle || 'Vehicle'}
            </h1>
            <span className="rounded-control border border-border-subtle bg-surface-card-item px-[7px] py-[3px] font-mono text-[11px] text-text-muted-1">
              {job.jobNumber}
            </span>
            <Badge data-testid="job-current-status" tone={statusTone(job.status)}>{JOB_STATUS_LABELS[job.status] ?? job.status}</Badge>
          </div>
          <div className="mt-2 flex flex-wrap gap-4 font-sans text-[12.5px] text-text-muted-1">
            {vehicle ? (
              <span>
                {vehicle.year ? `${vehicle.year} · ` : ''}
                <span className="font-mono text-text-primary">{vehicle.plateNumber}</span>
              </span>
            ) : null}
            {job.mileageAtIntake != null ? <span>{job.mileageAtIntake.toLocaleString()} km</span> : null}
            <span className="job-technicians" data-testid="job-technicians">
              {technicians.length > 0 ? `Tech: ${technicians.join(' + ')}` : 'No technician assigned'}
            </span>
            {showCustomer && customer ? (
              <Link to={`/customers/${customer.id}`} className="text-accent-primary">
                {customer.firstName} {customer.lastName ?? ''} · {customer.phone}
              </Link>
            ) : null}
            {isTechnician && job.customerDisplayName ? (
              <span data-testid="job-customer-name">{job.customerDisplayName}</span>
            ) : null}
            {job.customerWaiting ? <Badge tone="warning">Waiting</Badge> : null}
            {job.overnight ? <Badge tone="neutral">Overnight</Badge> : null}
            {job.isWarrantyReturn ? <Badge tone="accent">Warranty</Badge> : null}
          </div>
          </div>
          <div className={`job-promise ${promise.overdue && !isTerminal ? 'is-overdue' : ''}`}>
            <div className="job-eyebrow">{isTerminal ? 'Promise time' : 'Time to promise'}</div>
            <div className="job-promise-value">{isTerminal ? (job.promisedAt ? clockTime(job.promisedAt) : '—') : promise.value}</div>
            <div className="job-promise-detail">{isTerminal ? 'Job no longer active' : promise.detail}</div>
          </div>
        </section>

          <section className="job-panel job-notes">
            <div className="job-notes-grid">
                <div>
                  <div className="job-eyebrow">Customer complaint</div>
                  <div className={`job-note-text ${!job.customerComplaint ? 'is-empty' : ''}`}>
                    {job.customerComplaint || 'No complaint recorded.'}
                  </div>
                </div>
                <div>
                  <div className="job-eyebrow">Advisor notes</div>
                  <div className={`job-note-text job-note-diagnosis ${!job.advisorNotes ? 'is-empty' : ''}`}>
                    {job.advisorNotes || 'No advisor notes recorded.'}
                  </div>
                </div>
            </div>
            <div className="job-intake-strip"><span className="job-eyebrow">Checked in</span><span>{new Date(job.createdAt).toLocaleString([], { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' })}</span><span className="job-intake-source">{job.source.replaceAll('_', ' ')}</span>{canEditIntake && !isTerminal ? <button type="button" className="job-intake-edit" onClick={() => setIntakeOpen(true)} data-testid="edit-intake-button">Edit intake details</button> : null}</div>
          </section>

        {isTechnician ? null : (
          <EstimateSection key={`estimate-${panelsKey}`} jobId={job.id} onEstimateChange={setEstimate} />
        )}
        <RepairTasksSection
          key={`tasks-${panelsKey}`}
          jobId={job.id}
          jobStatus={job.status}
          mechanics={mechanics}
          mechanicsError={mechanicsError}
          knownMechanicNames={jobMechanicNames(job)}
          onConflict={load}
          onTaskStarted={load}
          onOpenTaskCountChange={setOpenTaskCount}
        />
        <JobPartsSection key={`parts-${panelsKey}`} jobId={job.id} jobStatus={job.status} onConflict={load} />
      </div>

      {canEditIntake ? (
        <EditJobIntakeModal
          open={intakeOpen}
          onOpenChange={setIntakeOpen}
          job={job}
          mechanics={mechanics}
          mechanicsError={mechanicsError}
          onSaved={(saved) => {
            setConflictNotice(null);
            setJob(saved);
            const seq = loadSeq.current;
            loadHistory(saved.id, () => seq === loadSeq.current);
          }}
          onConflict={handleStaleJob}
          onRefresh={load}
        />
      ) : null}

      <Modal
        open={confirmTarget !== null}
        onOpenChange={(next) => {
          if (!next && !pendingTransition) setConfirmTarget(null);
        }}
      >
        {confirmTarget && CONFIRM_TRANSITIONS[confirmTarget] ? (
          <ModalContent
            title={CONFIRM_TRANSITIONS[confirmTarget].title}
            description={CONFIRM_TRANSITIONS[confirmTarget].description}
          >
            <Label htmlFor="transition-reason">Reason (required)</Label>
            <Textarea
              id="transition-reason"
              value={reason}
              onChange={(e) => {
                setReason(e.target.value);
                setConfirmError(null);
              }}
              disabled={Boolean(pendingTransition)}
              data-testid="transition-reason-input"
            />
            {confirmError ? (
              <div role="alert" data-testid="confirm-transition-error" className="mt-3 rounded-control border border-status-critical bg-[var(--status-critical-soft)] px-[12px] py-[8px] font-sans text-[12.5px] font-medium text-status-critical">
                {confirmError}
              </div>
            ) : null}
            <div className="mt-5 flex justify-end gap-2">
              <Button variant="outline" disabled={Boolean(pendingTransition)} onClick={() => setConfirmTarget(null)}>
                Keep job
              </Button>
              <Button
                className="bg-status-critical text-white hover:bg-status-critical"
                disabled={Boolean(pendingTransition) || !reason.trim()}
                onClick={() => void confirmTransition()}
                data-testid="confirm-transition-submit"
              >
                {pendingTransition ? <Spinner /> : CONFIRM_TRANSITIONS[confirmTarget].confirm}
              </Button>
            </div>
          </ModalContent>
        ) : null}
      </Modal>

      <aside className="job-right-column">
        {isTechnician ? null : (
        <section className="job-panel job-sidebar-panel">
          <div className="job-panel-title"><h2>Money</h2><span className="job-role-tag">{role || 'Garage'}</span></div>
          {showMoney ? <>
            <dl className="job-money-summary">
              <div><dt>Estimate total</dt><dd>{estimate?.total != null ? money(estimate.total) : '—'}</dd></div>
              <div><dt>Discount</dt><dd>{estimate?.discountAmount != null ? money(estimate.discountAmount) : '—'}</dd></div>
              <div className="job-money-balance"><dt>Customer approved</dt><dd data-testid="job-money-approved" className={estimate?.approvedTotal != null && estimate.approvedTotal > 0 ? 'is-approved' : ''}>{estimate?.approvedTotal != null ? money(estimate.approvedTotal) : '—'}</dd></div>
            </dl>
            <a className="job-quote-link" href="#job-estimate">{estimate ? 'View estimate & approval' : 'Prepare an estimate'} <span>↗</span></a>
          </> : null}
        </section>
        )}

        {showInvoices ? (
          <JobInvoicesPanel invoices={invoices} error={invoicesError} onRetry={retryInvoices} />
        ) : null}

        {isTechnician ? null : (
        <section className="job-panel job-sidebar-panel">
          <div className="job-panel-title"><h2>Quote progress</h2>{estimate ? <span className="job-eyebrow">Rev {estimate.revisionNumber}</span> : null}</div>
          <ol className="job-quote-steps">
            <li className={estimate ? 'is-done' : ''}><span className="job-quote-dot"/><span>Estimate prepared</span><time>{estimate ? clockTime(estimate.createdAt) : '—'}</time></li>
            <li className={estimate?.sentAt ? 'is-done' : estimate?.status === 'pending_owner_approval' ? 'is-pending' : ''}><span className="job-quote-dot"/><span>{estimate?.status === 'pending_owner_approval' ? 'Owner approval needed' : 'Sent to customer'}</span><time>{estimate?.sentAt ? clockTime(estimate.sentAt) : '—'}</time></li>
            <li className={estimate?.approvedAt ? 'is-done' : ''}><span className="job-quote-dot"/><span>Customer decision</span><time>{estimate?.approvedAt ? clockTime(estimate.approvedAt) : '—'}</time></li>
          </ol>
          {estimate?.approvalMethod ? <div className="job-quote-channel">Recorded via {estimate.approvalMethod.replaceAll('_', ' ')}</div> : null}
        </section>
        )}

        <section className="job-panel job-sidebar-panel">
        <div className="job-panel-title"><h2>Live feed</h2><span className="job-live-dot" title="Recorded job activity" /></div>
        <div className="job-history" data-testid="job-history-feed">
          {historyError ? (
            <div role="alert" data-testid="job-history-error" className="mb-2 font-sans text-[12px] text-status-warning">
              History could not be loaded: {historyError}{' '}
              <button type="button" onClick={retryContext} className="underline">Retry</button>
            </div>
          ) : null}
          {history.length === 0 ? (
            historyError ? null : <p className="font-sans text-[12px] text-text-muted-2">No history yet.</p>
          ) : (
            history.map((entry) => (
              <div key={entry.id} className="job-history-entry">
                <div className="job-history-time" title={new Date(entry.createdAt).toLocaleString()}>
                  {clockTime(entry.createdAt)}
                </div>
                <div className="job-history-track"><span /></div>
                <div className="job-history-text">
                  {entry.summary}
                  <div className="job-history-actor">{entry.actorName}</div>
                </div>
              </div>
            ))
          )}
        </div>
        </section>
      </aside>
    </div>
  );
}
