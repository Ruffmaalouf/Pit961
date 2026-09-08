import { useCallback, useEffect, useState } from 'react';
import { Link, useParams } from 'react-router-dom';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Spinner } from '@/components/ui/spinner';
import * as customersApi from '@/features/customers/api';
import { EstimateSection } from '@/features/estimates/EstimateSection';
import * as jobsApi from '@/features/jobs/api';
import { useCrumb } from '@/hooks/useCrumb';
import { ApiError } from '@/services/apiClient';
import { useAuthStore } from '@/stores/authStore';
import {
  JOB_STATUS_LABELS,
  JOB_STATUS_UX_TRANSITIONS,
  type CustomerDetailResponse,
  type JobDto,
  type JobHistoryEntryDto,
  type EstimateDto,
} from '@/types/api';
import './jobs.css';

const CLOSED_SET = new Set(['closed', 'cancelled', 'deleted']);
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
  const [conflictNotice, setConflictNotice] = useState<string | null>(null);
  const [pendingTransition, setPendingTransition] = useState<string | null>(null);
  const [estimate, setEstimate] = useState<EstimateDto | null>(null);
  const [now, setNow] = useState(Date.now);
  const role = useAuthStore((state) => state.user?.role);
  const showMoney = role !== 'mechanic';

  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 60000);
    return () => window.clearInterval(timer);
  }, []);

  useCrumb(job ? `${job.jobNumber} · ${vehicle ? `${vehicle.make} ${vehicle.model}`.toUpperCase() : ''}` : 'JOB');

  const load = useCallback(() => {
    if (!id) return;
    setError(null);
    setNotFound(false);
    jobsApi
      .getJob(id)
      .then((loadedJob) => {
        setJob(loadedJob);
        return Promise.all([
          jobsApi.getJobHistory(id),
          customersApi.getCustomerDetail(loadedJob.customerId),
        ]).then(([historyEntries, customerDetail]) => {
          setHistory(historyEntries);
          setCustomer(customerDetail.customer);
          const matchedVehicle = customerDetail.vehicles.find((v) => v.id === loadedJob.vehicleId);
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
        });
      })
      .catch((err) => {
        if (err instanceof ApiError && err.status === 404) {
          setNotFound(true);
          return;
        }
        setError(err instanceof ApiError ? err.title : 'Something went wrong. Please try again.');
      });
  }, [id]);

  useEffect(() => {
    setJob(null);
    load();
  }, [load]);

  async function handleTransition(targetStatus: string) {
    if (!id || pendingTransition) return;
    setConflictNotice(null);
    setError(null);
    setPendingTransition(targetStatus);
    try {
      const updated = await jobsApi.transitionJobStatus(id, { targetStatus });
      setJob(updated);
      jobsApi.getJobHistory(id).then(setHistory);
    } catch (err) {
      if (err instanceof ApiError && err.status === 409) {
        // Real, expected outcome — another actor changed this job first.
        // Never silently overwrite: reload the actual current server state
        // instead of assuming our attempted transition applied.
        setConflictNotice('This job was updated by someone else. Refreshing…');
        load();
      } else {
        setError(err instanceof ApiError ? err.title : 'Something went wrong. Please try again.');
      }
    } finally {
      setPendingTransition(null);
    }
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

  const allowedTransitions = JOB_STATUS_UX_TRANSITIONS[job.status] ?? [];
  const isTerminal = CLOSED_SET.has(job.status);
  const currentStep = WORKFLOW.findIndex(([status]) => status === job.status);
  const promise = promiseTime(job.promisedAt, now);
  const primaryTransition = allowedTransitions.find((status) => !CLOSED_SET.has(status) || status === 'closed');
  const secondaryTransitions = allowedTransitions.filter((status) => status !== primaryTransition);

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
            {[primaryTransition, ...secondaryTransitions].filter((target): target is string => Boolean(target)).map((target) => (
              <button
                key={target}
                type="button"
                disabled={Boolean(pendingTransition)}
                onClick={() => handleTransition(target)}
                data-testid={`transition-${target}`}
                className={`job-transition ${target === primaryTransition ? 'job-transition-primary' : 'job-transition-secondary'}`}
              >
                {pendingTransition === target ? <Spinner /> : `Move to ${JOB_STATUS_LABELS[target] ?? target}`}
              </button>
            ))}
          </div>
        )}
        <Link to="/floor" className="job-back-link">← Back to floor</Link>
      </aside>

      <div className="job-main">
        {error ? (
          <div className="rounded-control border border-status-critical bg-[var(--status-critical-soft)] px-[14px] py-[10px] font-sans text-[12.5px] font-medium text-status-critical">
            {error}
          </div>
        ) : null}

        <section className="job-panel job-vehicle-header">
          <div className="job-identity">
          <div className="job-identity-title">
            <h1>
              {vehicle ? `${vehicle.make} ${vehicle.model}` : 'Vehicle'}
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
            {customer ? (
              <Link to={`/customers/${customer.id}`} className="text-accent-primary">
                {customer.firstName} {customer.lastName ?? ''} · {customer.phone}
              </Link>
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
            <div className="job-intake-strip"><span className="job-eyebrow">Checked in</span><span>{new Date(job.createdAt).toLocaleString([], { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' })}</span><span className="job-intake-source">{job.source.replaceAll('_', ' ')}</span></div>
          </section>

        <EstimateSection jobId={job.id} onEstimateChange={setEstimate} />
      </div>

      <aside className="job-right-column">
        <section className="job-panel job-sidebar-panel">
          <div className="job-panel-title"><h2>Money</h2><span className="job-role-tag">{role || 'Garage'}</span></div>
          {showMoney ? <>
            <dl className="job-money-summary">
              <div><dt>Estimate total</dt><dd>{estimate ? `$${estimate.total.toFixed(2)}` : '—'}</dd></div>
              <div><dt>Discount</dt><dd>{estimate ? `$${estimate.discountAmount.toFixed(2)}` : '—'}</dd></div>
              <div className="job-money-balance"><dt>Customer approved</dt><dd className={estimate?.status === 'approved' ? 'is-approved' : ''}>{estimate?.status === 'approved' ? `$${estimate.total.toFixed(2)}` : '—'}</dd></div>
            </dl>
            <a className="job-quote-link" href="#job-estimate">{estimate ? 'View estimate & approval' : 'Prepare an estimate'} <span>↗</span></a>
          </> : <p className="job-muted-note">Prices and margins are hidden for technicians.</p>}
        </section>

        <section className="job-panel job-sidebar-panel">
          <div className="job-panel-title"><h2>Quote progress</h2>{estimate ? <span className="job-eyebrow">Rev {estimate.revisionNumber}</span> : null}</div>
          <ol className="job-quote-steps">
            <li className={estimate ? 'is-done' : ''}><span className="job-quote-dot"/><span>Estimate prepared</span><time>{estimate ? clockTime(estimate.createdAt) : '—'}</time></li>
            <li className={estimate?.sentAt ? 'is-done' : estimate?.status === 'pending_owner_approval' ? 'is-pending' : ''}><span className="job-quote-dot"/><span>{estimate?.status === 'pending_owner_approval' ? 'Owner approval needed' : 'Sent to customer'}</span><time>{estimate?.sentAt ? clockTime(estimate.sentAt) : '—'}</time></li>
            <li className={estimate?.approvedAt ? 'is-done' : ''}><span className="job-quote-dot"/><span>Customer decision</span><time>{estimate?.approvedAt ? clockTime(estimate.approvedAt) : '—'}</time></li>
          </ol>
          {estimate?.approvalMethod ? <div className="job-quote-channel">Recorded via {estimate.approvalMethod.replaceAll('_', ' ')}</div> : null}
        </section>

        <section className="job-panel job-sidebar-panel">
        <div className="job-panel-title"><h2>Live feed</h2><span className="job-live-dot" title="Recorded job activity" /></div>
        <div className="job-history" data-testid="job-history-feed">
          {history.length === 0 ? (
            <p className="font-sans text-[12px] text-text-muted-2">No history yet.</p>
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
