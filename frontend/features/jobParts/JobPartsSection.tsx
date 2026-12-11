import { useCallback, useEffect, useId, useRef, useState } from 'react';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { FieldError } from '@/components/ui/field-error';
import { Label } from '@/components/ui/label';
import { Modal, ModalContent } from '@/components/ui/modal';
import { Spinner } from '@/components/ui/spinner';
import { Textarea } from '@/components/ui/textarea';
import * as jobPartsApi from '@/features/jobParts/api';
import { JobPartFormModal } from '@/features/jobParts/JobPartFormModal';
import { conflictMessage, isConcurrencyConflict } from '@/lib/conflict';
import { formatMoney, formatStamp } from '@/lib/format';
import { canManageJobParts, canTransitionJobPart, canViewPartCost, canViewPartPrice } from '@/lib/permissions';
import { ApiError } from '@/services/apiClient';
import { useAuthStore } from '@/stores/authStore';
import { useGarageCurrency } from '@/stores/garageStore';
import {
  JOB_PART_LIFECYCLE,
  JOB_PART_MANAGE_ONLY_TRANSITIONS,
  JOB_PART_STATUS_LABELS,
  JOB_PART_STATUS_UX_TRANSITIONS,
  JOB_STATUSES_ACTIVATED_FOR_WORK_ITEMS,
  JOB_STATUSES_LOCKED_FOR_WORK_ITEMS,
  type JobPartDto,
} from '@/types/api';

const GENERIC_ERROR = 'Something went wrong. Please try again.';
const CONFLICT_NOTICE = 'This part was updated by someone else. Refreshing…';
const INACTIVE_JOB_STATUSES = new Set(['cancelled', 'deleted']);
const BRANCH_STATUSES = new Set(['returned', 'issue_wrong_part', 'issue_damaged']);
const RETURN_REASON_REQUIRED = 'Enter why the part is being returned.';
const INVOICED_LOCK_NOTE = 'This job has been invoiced — tasks and parts are locked';

type Tone = 'neutral' | 'accent' | 'success' | 'warning' | 'critical';

export function jobPartTone(status: string): Tone {
  if (status === 'installed') return 'success';
  if (status === 'arrived') return 'accent';
  if (status === 'ordered' || status === 'searching') return 'warning';
  if (BRANCH_STATUSES.has(status)) return 'critical';
  return 'neutral';
}

/** Button copy for a part transition, from the current status. Dialog-backed actions end in "…". */
export function jobPartActionLabel(from: string, to: string): string {
  const fromIssue = from.startsWith('issue_');
  switch (to) {
    case 'searching':
      return fromIssue ? 'Search again' : 'Start search';
    case 'ordered':
      return fromIssue ? 'Re-order' : 'Mark ordered';
    case 'arrived':
      return 'Mark arrived';
    case 'installed':
      return 'Mark installed';
    case 'returned':
      return 'Return…';
    case 'issue_wrong_part':
      return 'Wrong part…';
    case 'issue_damaged':
      return 'Damaged…';
    default:
      return JOB_PART_STATUS_LABELS[to] ?? to;
  }
}

/** Index on the main lifecycle a part has reached; a branch state sits after the last real step. */
export function jobPartLifecyclePosition(part: Pick<JobPartDto, 'status' | 'arrivedAt' | 'installedAt'>): number {
  const direct = JOB_PART_LIFECYCLE.indexOf(part.status);
  if (direct >= 0) return direct;
  if (part.status === 'returned') return part.installedAt ? 4 : 3;
  // issue states are reachable from ordered or arrived
  return part.arrivedAt ? 3 : 2;
}

function needsDialog(target: string): boolean {
  return target === 'returned' || target === 'issue_wrong_part' || target === 'issue_damaged';
}

function errorMessage(err: unknown): string {
  return err instanceof ApiError ? err.title : GENERIC_ERROR;
}

function clock(value: string | null): string {
  if (!value) return '—';
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? '—' : date.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
}

function quantityText(quantity: number): string {
  return Number.isInteger(quantity) ? String(quantity) : String(Number(quantity.toFixed(3)));
}

function sortParts(parts: JobPartDto[]): JobPartDto[] {
  return [...parts].sort((a, b) => a.createdAt.localeCompare(b.createdAt));
}

/**
 * P2-WP5. Job Detail's parts list — a sourcing workflow, not CRUD. Each part
 * shows where it is on needed → searching → ordered → arrived → installed
 * (the prototype's "Part in transit" stepper), with returned / wrong part /
 * damaged as visible branches, and offers only the next moves the server's
 * transition table and the caller's role allow.
 *
 * Role-aware (UX only; JobPartService is authoritative):
 *  - add/edit: owner, manager, advisor
 *  - sourcing moves (searching / ordered / arrived): owner, manager, advisor
 *  - installed: owner, manager, mechanic (the job page is only reachable for an assigned job)
 *  - flag wrong / damaged: owner, manager, advisor, mechanic
 *  - "returned" and resolving an issue: manager, owner (returned needs a reason)
 *  - accountant: read-only
 *  - cost price: owner, manager, accountant; selling price: + advisor; mechanic: neither
 */
export function JobPartsSection({
  jobId,
  jobStatus,
  onConflict,
}: {
  jobId: string;
  jobStatus: string;
  onConflict?: () => void;
}) {
  const role = useAuthStore((s) => s.user?.role);
  const canManage = canManageJobParts(role);
  const showCost = canViewPartCost(role);
  const showPrice = canViewPartPrice(role);
  const currency = useGarageCurrency();
  const activated = JOB_STATUSES_ACTIVATED_FOR_WORK_ITEMS.includes(jobStatus);
  const inactiveJob = INACTIVE_JOB_STATUSES.has(jobStatus);
  /** Invoiced/closed jobs: parts are read-only, except returning a part (manager/owner). */
  const locked = JOB_STATUSES_LOCKED_FOR_WORK_ITEMS.includes(jobStatus);
  const noteId = useId();

  const [parts, setParts] = useState<JobPartDto[] | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [announcement, setAnnouncement] = useState('');
  const [busy, setBusy] = useState<string | null>(null);
  const [formOpen, setFormOpen] = useState(false);
  const [editing, setEditing] = useState<JobPartDto | null>(null);
  const [dialog, setDialog] = useState<{ part: JobPartDto; target: string } | null>(null);
  const [dialogText, setDialogText] = useState('');
  const [dialogError, setDialogError] = useState<string | null>(null);
  const [dialogFailure, setDialogFailure] = useState<string | null>(null);
  const loadSeq = useRef(0);

  const load = useCallback(() => {
    const seq = ++loadSeq.current;
    setLoadError(null);
    jobPartsApi
      .listJobPartsByJob(jobId)
      .then((list) => {
        if (seq === loadSeq.current) setParts(sortParts(list));
      })
      .catch((err) => {
        if (seq === loadSeq.current) setLoadError(errorMessage(err));
      });
  }, [jobId]);

  useEffect(() => {
    setParts(null);
    setActionError(null);
    setNotice(null);
    load();
    return () => {
      loadSeq.current += 1;
    };
  }, [load]);

  function replacePart(updated: JobPartDto) {
    if (updated.jobId !== jobId) return;
    setParts((prev) => {
      const list = prev ?? [];
      const exists = list.some((p) => p.id === updated.id);
      return sortParts(exists ? list.map((p) => (p.id === updated.id ? updated : p)) : [...list, updated]);
    });
  }

  /** Reloads the list and the job. A 409's own message is shown verbatim; only a concurrency clash gets the generic wording. */
  function handleConflict(message: string = CONFLICT_NOTICE) {
    setActionError(null);
    setNotice(message);
    load();
    onConflict?.();
  }

  /** Reloads the list and the job without a notice (the message is shown elsewhere, e.g. inside a dialog). */
  function refreshQuietly() {
    load();
    onConflict?.();
  }

  /**
   * Runs a transition. Returns an error message only when the caller is a dialog that
   * must stay open (so the typed text is kept and the error shown inside it);
   * otherwise failures are reported in the section's banner and null is returned.
   */
  async function transition(
    part: JobPartDto,
    targetStatus: string,
    text?: string,
    inDialog = false,
  ): Promise<string | null> {
    if (busy) return null;
    setActionError(null);
    setNotice(null);
    setBusy(`${part.id}:${targetStatus}`);
    try {
      const updated = await jobPartsApi.transitionJobPartStatus(part.id, {
        targetStatus,
        returnReason: targetStatus === 'returned' ? text?.trim() || null : null,
        issueNote: targetStatus.startsWith('issue_') ? text?.trim() || null : null,
      });
      replacePart(updated);
      setAnnouncement(`${updated.name}: ${JOB_PART_STATUS_LABELS[updated.status] ?? updated.status}`);
      return null;
    } catch (err) {
      if (err instanceof ApiError && err.status === 409) {
        if (inDialog && !isConcurrencyConflict(err)) {
          refreshQuietly();
          return conflictMessage(err, CONFLICT_NOTICE);
        }
        handleConflict(conflictMessage(err, CONFLICT_NOTICE));
        return null;
      }
      if (inDialog) return errorMessage(err);
      setActionError(errorMessage(err));
      return null;
    } finally {
      setBusy(null);
    }
  }

  function requestTransition(part: JobPartDto, target: string) {
    if (needsDialog(target)) {
      setDialogText('');
      setDialogError(null);
      setDialogFailure(null);
      setDialog({ part, target });
      return;
    }
    void transition(part, target);
  }

  async function confirmDialog() {
    if (!dialog) return;
    if (dialog.target === 'returned' && dialogText.trim() === '') {
      setDialogError(RETURN_REASON_REQUIRED);
      return;
    }
    const failure = await transition(dialog.part, dialog.target, dialogText, true);
    // A failure keeps the dialog open with the typed text; only success (or a stale-row
    // concurrency clash, reported in the section's banner) closes it.
    if (failure) {
      setDialogFailure(failure);
      return;
    }
    setDialog(null);
  }

  const installedCount = (parts ?? []).filter((p) => p.status === 'installed').length;

  return (
    <section id="job-parts" className="job-panel job-work-section" data-testid="job-parts-section" aria-labelledby="job-parts-title">
      <div className="job-estimate-heading">
        <div>
          <h2 id="job-parts-title">Parts</h2>
          <span className="job-eyebrow">
            {parts && parts.length > 0 ? `${installedCount} of ${parts.length} installed` : 'Sourcing'}
          </span>
        </div>
        {canManage && activated && !locked && parts !== null ? (
          <button
            type="button"
            className="job-work-add"
            onClick={() => {
              setEditing(null);
              setFormOpen(true);
            }}
            data-testid="add-part-button"
          >
            ＋ Part
          </button>
        ) : null}
      </div>

      <p className="sr-only" aria-live="polite" data-testid="job-parts-announcer">
        {announcement}
      </p>

      {notice ? (
        <div role="status" className="job-work-banner is-warning" data-testid="job-parts-notice">
          {notice}
        </div>
      ) : null}
      {actionError ? (
        <div role="alert" className="job-work-banner is-critical" data-testid="job-parts-action-error">
          {actionError}
        </div>
      ) : null}

      {locked ? (
        <p className="job-locked-note" data-testid="job-parts-invoiced-note">
          {INVOICED_LOCK_NOTE}
        </p>
      ) : null}

      {!activated ? (
        <div className="job-work-locked" data-testid="job-parts-locked">
          <span className="job-work-lock-icon" aria-hidden="true">⌁</span>
          <div>
            <strong>{inactiveJob ? 'This job is no longer active' : 'Parts unlock once the job is approved'}</strong>
            <p>
              {inactiveJob
                ? 'Its parts are kept for the record but can no longer be changed.'
                : 'Parts can be added and sourced after the customer approves the estimate and the job moves to Approved.'}
            </p>
          </div>
        </div>
      ) : null}

      {loadError ? (
        <div className="job-work-state" data-testid="job-parts-error">
          <p className="text-status-critical">Parts could not be loaded: {loadError}</p>
          <Button variant="outline" size="sm" onClick={load}>
            Try again
          </Button>
        </div>
      ) : parts === null ? (
        <div className="job-work-state" data-testid="job-parts-loading">
          <Spinner />
          <span>Loading parts…</span>
        </div>
      ) : parts.length === 0 ? (
        activated ? (
          <div className="job-estimate-empty" data-testid="job-parts-empty">
            <div className="job-empty-line-icon" aria-hidden="true">＋</div>
            <h3>No parts on this job</h3>
            <p>
              {canManage
                ? 'Add each part the approved work needs, then track it from needed to installed.'
                : 'Parts added by the office appear here with their sourcing status.'}
            </p>
          </div>
        ) : null
      ) : (
        <ul className="job-work-list" aria-label="Parts">
          {parts.map((part) => {
            const targets = activated ? JOB_PART_STATUS_UX_TRANSITIONS[part.status] ?? [] : [];
            // On an invoiced/closed job only returning a part remains possible.
            const allowed = targets.filter(
              (target) =>
                (!locked || target === 'returned') &&
                canTransitionJobPart(role, part.status, target, JOB_PART_MANAGE_ONLY_TRANSITIONS),
            );
            const meta = [
              part.partNumber ? `PN ${part.partNumber}` : null,
              `Qty ${quantityText(part.quantity)}`,
              part.supplierNameSnapshot,
              part.suppliedBy === 'customer' ? 'Customer-supplied' : null,
            ].filter(Boolean);
            return (
              <li key={part.id} className="job-work-row job-part-row" data-testid={`part-${part.id}`}>
                <span className="job-line-kind is-part">Part</span>
                <div className="job-work-main">
                  <div className="job-work-name">{part.name}</div>
                  <div className="job-work-meta">
                    <span>{meta.join(' · ')}</span>
                  </div>
                  {part.status === 'returned' && part.returnReason ? (
                    <p className="job-work-note is-critical" data-testid={`part-return-reason-${part.id}`}>
                      Returned{part.returnDate ? ` ${part.returnDate}` : ''}: {part.returnReason}
                    </p>
                  ) : null}
                  {part.issueNote ? (
                    <p className="job-work-note is-warning" data-testid={`part-issue-note-${part.id}`}>
                      Issue: {part.issueNote}
                    </p>
                  ) : null}
                </div>
                <Badge tone={jobPartTone(part.status)} data-testid={`part-status-${part.id}`}>
                  {JOB_PART_STATUS_LABELS[part.status] ?? part.status}
                </Badge>
                {(showCost && part.lineCostTotal != null) || (showPrice && part.lineTotal != null) ? (
                  <div className="job-work-prices">
                    {showCost && part.unitCost === 0 ? (
                      <span className="job-cost-not-set" data-testid={`cost-not-set-${part.id}`}>Cost not set</span>
                    ) : null}
                    {showCost && part.lineCostTotal != null ? (
                      <span data-testid={`part-cost-${part.id}`} title="Cost price (line)">
                        {formatMoney(part.lineCostTotal, currency)}
                      </span>
                    ) : null}
                    {showPrice && part.lineTotal != null ? (
                      <strong data-testid={`part-price-${part.id}`} title="Selling price (line)">
                        {formatMoney(part.lineTotal, currency)}
                      </strong>
                    ) : null}
                  </div>
                ) : null}
                <PartLifecycle part={part} />
                {allowed.length > 0 || (canManage && activated && !locked) ? (
                  <div className="job-work-actions job-part-actions">
                    {allowed.map((target) => (
                      <Button
                        key={target}
                        size="sm"
                        variant={needsDialog(target) ? 'ghost' : 'outline'}
                        className={needsDialog(target) ? 'job-work-danger' : undefined}
                        disabled={Boolean(busy)}
                        onClick={() => requestTransition(part, target)}
                        aria-label={`${jobPartActionLabel(part.status, target).replace('…', '')} — ${part.name}`}
                        data-testid={`part-action-${part.id}-${target}`}
                      >
                        {busy === `${part.id}:${target}` ? <Spinner /> : jobPartActionLabel(part.status, target)}
                      </Button>
                    ))}
                    {canManage && activated && !locked ? (
                      <Button
                        size="sm"
                        variant="ghost"
                        disabled={Boolean(busy)}
                        onClick={() => {
                          setEditing(part);
                          setFormOpen(true);
                        }}
                        aria-label={`Edit ${part.name}`}
                        data-testid={`edit-part-${part.id}`}
                      >
                        Edit
                      </Button>
                    ) : null}
                  </div>
                ) : null}
              </li>
            );
          })}
        </ul>
      )}

      {canManage && !locked ? (
        <JobPartFormModal
          open={formOpen}
          onOpenChange={setFormOpen}
          jobId={jobId}
          part={editing}
          onSaved={(saved) => {
            setNotice(null);
            replacePart(saved);
            setAnnouncement(editing ? `${saved.name} updated` : `${saved.name} added`);
          }}
          onConflict={() => handleConflict()}
          onRefresh={refreshQuietly}
        />
      ) : null}

      <Modal
        open={dialog !== null}
        onOpenChange={(next) => {
          if (!next && !busy) setDialog(null);
        }}
      >
        {dialog ? (
          <ModalContent
            title={
              dialog.target === 'returned'
                ? 'Return this part?'
                : dialog.target === 'issue_wrong_part'
                  ? 'Flag as wrong part'
                  : 'Flag as damaged'
            }
            description={
              dialog.target === 'returned'
                ? `“${dialog.part.name}” will be marked returned. Say why — the reason is kept on the part.`
                : `“${dialog.part.name}” will be flagged until a manager or owner re-sources it.`
            }
          >
            <div data-testid="part-transition-dialog">
              <Label htmlFor={noteId}>{dialog.target === 'returned' ? 'Return reason' : 'Note (optional)'}</Label>
              <Textarea
                id={noteId}
                value={dialogText}
                invalid={Boolean(dialogError)}
                aria-required={dialog.target === 'returned' || undefined}
                disabled={Boolean(busy)}
                onChange={(e) => {
                  setDialogText(e.target.value);
                  setDialogError(null);
                  setDialogFailure(null);
                }}
                data-testid={dialog.target === 'returned' ? 'part-return-reason-input' : 'part-issue-note-input'}
              />
              {dialogError ? <FieldError message={dialogError} /> : null}
              {dialogFailure ? (
                <div role="alert" className="job-work-banner is-critical mt-3" data-testid="part-transition-error">
                  {dialogFailure}
                </div>
              ) : null}
              <div className="mt-5 flex justify-end gap-2">
                <Button variant="outline" disabled={Boolean(busy)} onClick={() => setDialog(null)}>
                  Keep as is
                </Button>
                <Button
                  className={dialog.target === 'returned' ? 'bg-status-critical text-white hover:bg-status-critical' : undefined}
                  disabled={Boolean(busy)}
                  onClick={() => void confirmDialog()}
                  data-testid="confirm-part-transition"
                >
                  {busy ? <Spinner /> : dialog.target === 'returned' ? 'Return part' : 'Flag part'}
                </Button>
              </div>
            </div>
          </ModalContent>
        ) : null}
      </Modal>
    </section>
  );
}

/** The prototype's "Part in transit" stepper, laid out horizontally per row. */
function PartLifecycle({ part }: { part: JobPartDto }) {
  const position = jobPartLifecyclePosition(part);
  const branch = BRANCH_STATUSES.has(part.status);
  const times: Record<string, string | null> = {
    needed: part.createdAt,
    searching: null,
    ordered: part.orderedAt,
    arrived: part.arrivedAt,
    installed: part.installedAt,
  };
  return (
    <div className="job-part-lifecycle">
      <ol className="job-part-steps" aria-label={`${part.name} sourcing progress`} data-testid={`part-lifecycle-${part.id}`}>
        {JOB_PART_LIFECYCLE.map((step, index) => {
          const isCurrent = !branch && index === position;
          const reached = index < position || (branch && index === position);
          return (
            <li
              key={step}
              className={`job-part-step ${isCurrent ? 'is-current' : reached ? 'is-reached' : ''}`}
              aria-current={isCurrent ? 'step' : undefined}
            >
              <span className="job-part-dot" aria-hidden="true" />
              <span className="job-part-step-label">{JOB_PART_STATUS_LABELS[step]}</span>
              <time title={times[step] ? formatStamp(times[step]) : undefined}>
                {index <= position ? clock(times[step]) : '—'}
              </time>
            </li>
          );
        })}
      </ol>
      {branch ? (
        <div className="job-part-branch" data-testid={`part-branch-${part.id}`}>
          <span aria-hidden="true">↳</span> {JOB_PART_STATUS_LABELS[part.status]}
          {part.status === 'returned' ? ' — off the main path' : ' — waiting on a manager to re-source'}
        </div>
      ) : null}
    </div>
  );
}
