import { useCallback, useEffect, useRef, useState } from 'react';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Modal, ModalContent } from '@/components/ui/modal';
import { Spinner } from '@/components/ui/spinner';
import * as repairTasksApi from '@/features/repairTasks/api';
import { RepairTaskFormModal } from '@/features/repairTasks/RepairTaskFormModal';
import { mechanicName } from '@/features/team/useMechanics';
import { conflictMessage, isConcurrencyConflict } from '@/lib/conflict';
import { formatMoney, formatStamp } from '@/lib/format';
import { canManageRepairTasks, canTransitionRepairTask, canViewPartCost } from '@/lib/permissions';
import { ApiError } from '@/services/apiClient';
import { useAuthStore } from '@/stores/authStore';
import { useGarageCurrency } from '@/stores/garageStore';
import {
  JOB_STATUSES_ACTIVATED_FOR_WORK_ITEMS,
  JOB_STATUSES_LOCKED_FOR_WORK_ITEMS,
  REPAIR_TASK_STATUS_LABELS,
  REPAIR_TASK_STATUS_UX_TRANSITIONS,
  type MechanicDto,
  type RepairTaskDto,
} from '@/types/api';

const GENERIC_ERROR = 'Something went wrong. Please try again.';
const CONFLICT_NOTICE = 'This task was updated by someone else. Refreshing…';
const INACTIVE_JOB_STATUSES = new Set(['cancelled', 'deleted']);
const OPEN_TASK_STATUSES = new Set(['pending', 'in_progress', 'paused']);
export const INVOICED_LOCK_NOTE = 'This job has been invoiced — tasks and parts are locked';

type Tone = 'neutral' | 'accent' | 'success' | 'warning' | 'critical';

export function repairTaskTone(status: string): Tone {
  if (status === 'in_progress') return 'accent';
  if (status === 'paused') return 'warning';
  if (status === 'completed') return 'success';
  if (status === 'cancelled') return 'critical';
  return 'neutral';
}

/** Button copy for a task transition, from the current status. */
export function repairTaskActionLabel(from: string, to: string): string {
  if (to === 'in_progress') return from === 'paused' ? 'Resume' : 'Start';
  if (to === 'paused') return 'Pause';
  if (to === 'completed') return 'Complete';
  if (to === 'cancelled') return 'Cancel';
  return REPAIR_TASK_STATUS_LABELS[to] ?? to;
}

function errorMessage(err: unknown): string {
  return err instanceof ApiError ? err.title : GENERIC_ERROR;
}

function sortTasks(tasks: RepairTaskDto[]): RepairTaskDto[] {
  return [...tasks].sort((a, b) => a.sortOrder - b.sortOrder || a.createdAt.localeCompare(b.createdAt));
}

/**
 * P2-WP5. Job Detail's repair-task list: the approved estimate turned into
 * actionable work. Follows EstimateSection's model — load/empty/error states,
 * mutation then replace-the-row-from-the-server-response, 409 = "someone else
 * changed it, refreshing" + reload, 400/403 = the server's title in a banner.
 *
 * Role-aware (UX only; RepairTaskService is authoritative):
 *  - owner/manager: add, edit, assign, any transition, cancel (confirmed)
 *  - mechanic: Start/Pause/Resume/Complete on tasks assigned to them, never cancel
 *  - advisor/accountant: read-only (the accountant is view-only everywhere)
 * A mechanic never sees money (the outsource cost is cost-price data).
 */
export function RepairTasksSection({
  jobId,
  jobStatus,
  mechanics,
  mechanicsError,
  knownMechanicNames,
  onConflict,
  onTaskStarted,
  onOpenTaskCountChange,
}: {
  jobId: string;
  jobStatus: string;
  mechanics: MechanicDto[] | null;
  mechanicsError?: string | null;
  /** Server-resolved names (job.primaryMechanicName / secondaryMechanicName) for mechanics missing from the active list. */
  knownMechanicNames?: Readonly<Record<string, string | null | undefined>>;
  /** Called after a 409 so the page can refresh the job (its status may have moved). */
  onConflict?: () => void;
  /** Called after a task moved into in_progress: the server may have moved the job Approved -> In Progress. */
  onTaskStarted?: () => void;
  /** Reports how many tasks are pending/in_progress/paused (null until the list has loaded). */
  onOpenTaskCountChange?: (count: number | null) => void;
}) {
  const user = useAuthStore((s) => s.user);
  const role = user?.role;
  const canManage = canManageRepairTasks(role);
  const showCost = canViewPartCost(role);
  const currency = useGarageCurrency();
  const activated = JOB_STATUSES_ACTIVATED_FOR_WORK_ITEMS.includes(jobStatus);
  const inactiveJob = INACTIVE_JOB_STATUSES.has(jobStatus);
  /** Invoiced/closed jobs: tasks are read-only (the server answers 409 to any change). */
  const locked = JOB_STATUSES_LOCKED_FOR_WORK_ITEMS.includes(jobStatus);

  const [tasks, setTasks] = useState<RepairTaskDto[] | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [announcement, setAnnouncement] = useState('');
  const [busy, setBusy] = useState<string | null>(null);
  const [formOpen, setFormOpen] = useState(false);
  const [editing, setEditing] = useState<RepairTaskDto | null>(null);
  const [cancelTarget, setCancelTarget] = useState<RepairTaskDto | null>(null);
  const [cancelError, setCancelError] = useState<string | null>(null);
  const loadSeq = useRef(0);

  const load = useCallback(() => {
    const seq = ++loadSeq.current;
    setLoadError(null);
    repairTasksApi
      .listRepairTasksByJob(jobId)
      .then((list) => {
        if (seq === loadSeq.current) setTasks(sortTasks(list));
      })
      .catch((err) => {
        if (seq === loadSeq.current) setLoadError(errorMessage(err));
      });
  }, [jobId]);

  useEffect(() => {
    setTasks(null);
    setActionError(null);
    setNotice(null);
    load();
    return () => {
      loadSeq.current += 1;
    };
  }, [load]);

  function replaceTask(updated: RepairTaskDto) {
    if (updated.jobId !== jobId) return;
    setTasks((prev) => {
      const list = prev ?? [];
      const exists = list.some((t) => t.id === updated.id);
      return sortTasks(exists ? list.map((t) => (t.id === updated.id ? updated : t)) : [...list, updated]);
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
   * must stay open (so the typed input is kept and the error shown inside it);
   * otherwise failures are reported in the section's banner and null is returned.
   */
  async function transition(task: RepairTaskDto, targetStatus: string, inDialog = false): Promise<string | null> {
    if (busy) return null;
    setActionError(null);
    setNotice(null);
    setBusy(`${task.id}:${targetStatus}`);
    try {
      const updated = await repairTasksApi.transitionRepairTaskStatus(task.id, { targetStatus });
      replaceTask(updated);
      setAnnouncement(`${updated.name}: ${REPAIR_TASK_STATUS_LABELS[updated.status] ?? updated.status}`);
      if (targetStatus === 'in_progress') onTaskStarted?.();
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

  async function confirmCancel() {
    if (!cancelTarget) return;
    const failure = await transition(cancelTarget, 'cancelled', true);
    if (failure) {
      setCancelError(failure);
      return;
    }
    setCancelTarget(null);
  }

  function openCreate() {
    setEditing(null);
    setFormOpen(true);
  }

  function openEdit(task: RepairTaskDto) {
    setEditing(task);
    setFormOpen(true);
  }

  const nextSortOrder = (tasks ?? []).reduce((max, t) => Math.max(max, t.sortOrder + 1), 0);
  const doneCount = (tasks ?? []).filter((t) => t.status === 'completed').length;
  const liveCount = (tasks ?? []).filter((t) => t.status !== 'cancelled').length;
  const openCount = tasks === null ? null : tasks.filter((t) => OPEN_TASK_STATUSES.has(t.status)).length;

  useEffect(() => {
    onOpenTaskCountChange?.(openCount);
  }, [openCount, onOpenTaskCountChange]);

  return (
    <section id="job-tasks" className="job-panel job-work-section" data-testid="repair-tasks-section" aria-labelledby="job-tasks-title">
      <div className="job-estimate-heading">
        <div>
          <h2 id="job-tasks-title">Repair tasks</h2>
          <span className="job-eyebrow">
            {tasks && tasks.length > 0 ? `${doneCount} of ${liveCount} done` : 'Work on the floor'}
          </span>
        </div>
        {canManage && activated && !locked && tasks !== null ? (
          <button type="button" className="job-work-add" onClick={openCreate} data-testid="add-task-button">
            ＋ Task
          </button>
        ) : null}
      </div>

      <p className="sr-only" aria-live="polite" data-testid="repair-tasks-announcer">
        {announcement}
      </p>

      {notice ? (
        <div role="status" className="job-work-banner is-warning" data-testid="repair-tasks-notice">
          {notice}
        </div>
      ) : null}
      {actionError ? (
        <div role="alert" className="job-work-banner is-critical" data-testid="repair-tasks-action-error">
          {actionError}
        </div>
      ) : null}

      {locked ? (
        <p className="job-locked-note" data-testid="repair-tasks-invoiced-note">
          {INVOICED_LOCK_NOTE}
        </p>
      ) : null}

      {!activated ? (
        <div className="job-work-locked" data-testid="repair-tasks-locked">
          <span className="job-work-lock-icon" aria-hidden="true">⌁</span>
          <div>
            <strong>{inactiveJob ? 'This job is no longer active' : 'Tasks unlock once the job is approved'}</strong>
            <p>
              {inactiveJob
                ? 'Its tasks are kept for the record but can no longer be changed.'
                : 'Record the customer’s approval on the estimate and move the job to Approved to start adding work.'}
            </p>
          </div>
        </div>
      ) : null}

      {loadError ? (
        <div className="job-work-state" data-testid="repair-tasks-error">
          <p className="text-status-critical">Tasks could not be loaded: {loadError}</p>
          <Button variant="outline" size="sm" onClick={load}>
            Try again
          </Button>
        </div>
      ) : tasks === null ? (
        <div className="job-work-state" data-testid="repair-tasks-loading">
          <Spinner />
          <span>Loading tasks…</span>
        </div>
      ) : tasks.length === 0 ? (
        activated ? (
          <div className="job-estimate-empty" data-testid="repair-tasks-empty">
            <div className="job-empty-line-icon" aria-hidden="true">＋</div>
            <h3>No tasks yet</h3>
            <p>
              {canManage
                ? 'Break the approved work into tasks and assign each one to a technician.'
                : 'A manager or owner adds the tasks for this job.'}
            </p>
          </div>
        ) : null
      ) : (
        <ul className="job-work-list" aria-label="Repair tasks">
          {tasks.map((task) => {
            const tech = mechanicName(task.assignedMechanicId, mechanics, user, knownMechanicNames);
            const targets = activated && !locked ? REPAIR_TASK_STATUS_UX_TRANSITIONS[task.status] ?? [] : [];
            const allowed = targets.filter((target) => canTransitionRepairTask(role, task, user?.id, target));
            const ordinary = allowed.filter((target) => target !== 'cancelled');
            const canCancel = allowed.includes('cancelled');
            const isMine = Boolean(user?.id) && task.assignedMechanicId === user?.id;
            const rowBusy = busy?.startsWith(`${task.id}:`) ?? false;
            const timing = [
              task.startedAt ? `Started ${formatStamp(task.startedAt)}` : null,
              task.completedAt ? `Done ${formatStamp(task.completedAt)}` : null,
            ].filter(Boolean);
            return (
              <li key={task.id} className="job-work-row" data-testid={`task-${task.id}`}>
                <span className={`job-line-kind ${task.outsourced ? 'is-part' : ''}`}>{task.outsourced ? 'Outsrc' : 'Task'}</span>
                <div className="job-work-main">
                  <div className="job-work-name">{task.name}</div>
                  <div className="job-work-meta">
                    <span data-testid={`task-technician-${task.id}`} className={tech ? '' : 'is-muted'}>
                      {tech ?? 'Unassigned'}
                      {isMine ? ' (you)' : ''}
                    </span>
                    {timing.length > 0 ? <span>{timing.join(' · ')}</span> : null}
                  </div>
                  {task.description ? <p className="job-work-note">{task.description}</p> : null}
                  {task.outsourced ? (
                    <div className="job-work-meta" data-testid={`task-outsource-${task.id}`}>
                      <span>Outsourced{task.outsourceSupplier ? ` · ${task.outsourceSupplier}` : ''}</span>
                      {showCost && task.outsourceCost != null ? (
                        <span data-testid={`task-outsource-cost-${task.id}`}>Cost {formatMoney(task.outsourceCost, currency)}</span>
                      ) : null}
                    </div>
                  ) : null}
                </div>
                <Badge tone={repairTaskTone(task.status)} data-testid={`task-status-${task.id}`}>
                  {REPAIR_TASK_STATUS_LABELS[task.status] ?? task.status}
                </Badge>
                {ordinary.length > 0 || canCancel || (canManage && activated && !locked) ? (
                  <div className="job-work-actions">
                    {ordinary.map((target) => (
                      <Button
                        key={target}
                        size="sm"
                        variant={target === 'completed' || target === 'in_progress' ? 'primary' : 'outline'}
                        disabled={rowBusy || Boolean(busy)}
                        onClick={() => void transition(task, target)}
                        aria-label={`${repairTaskActionLabel(task.status, target)} ${task.name}`}
                        data-testid={`task-action-${task.id}-${target}`}
                      >
                        {busy === `${task.id}:${target}` ? <Spinner /> : repairTaskActionLabel(task.status, target)}
                      </Button>
                    ))}
                    {canManage && activated && !locked && task.status !== 'completed' && task.status !== 'cancelled' ? (
                      <Button
                        size="sm"
                        variant="ghost"
                        disabled={Boolean(busy)}
                        onClick={() => openEdit(task)}
                        aria-label={`Edit ${task.name}`}
                        data-testid={`edit-task-${task.id}`}
                      >
                        Edit
                      </Button>
                    ) : null}
                    {canCancel ? (
                      <Button
                        size="sm"
                        variant="ghost"
                        className="job-work-danger"
                        disabled={Boolean(busy)}
                        onClick={() => {
                          setCancelError(null);
                          setCancelTarget(task);
                        }}
                        aria-label={`Cancel ${task.name}`}
                        data-testid={`task-action-${task.id}-cancelled`}
                      >
                        Cancel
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
        <RepairTaskFormModal
          open={formOpen}
          onOpenChange={setFormOpen}
          jobId={jobId}
          task={editing}
          nextSortOrder={nextSortOrder}
          mechanics={mechanics}
          mechanicsError={mechanicsError}
          onSaved={(saved) => {
            setNotice(null);
            replaceTask(saved);
            setAnnouncement(editing ? `${saved.name} updated` : `${saved.name} added`);
          }}
          onConflict={() => handleConflict()}
          onRefresh={refreshQuietly}
        />
      ) : null}

      <Modal
        open={cancelTarget !== null}
        onOpenChange={(next) => {
          if (!next && !busy) setCancelTarget(null);
        }}
      >
        {cancelTarget ? (
          <ModalContent
            title="Cancel this task?"
            description={`“${cancelTarget.name}” will be marked cancelled. A cancelled task cannot be restarted.`}
          >
            {cancelError ? (
              <div role="alert" className="job-work-banner is-critical mb-3" data-testid="cancel-task-error">
                {cancelError}
              </div>
            ) : null}
            <div className="flex justify-end gap-2">
              <Button variant="outline" disabled={Boolean(busy)} onClick={() => setCancelTarget(null)}>
                Keep task
              </Button>
              <Button
                className="bg-status-critical text-white hover:bg-status-critical"
                disabled={Boolean(busy)}
                onClick={() => void confirmCancel()}
                data-testid="confirm-cancel-task"
              >
                {busy ? <Spinner /> : 'Cancel task'}
              </Button>
            </div>
          </ModalContent>
        ) : null}
      </Modal>
    </section>
  );
}
