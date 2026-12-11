import { useEffect, useId, useState, type FormEvent } from 'react';
import { Button } from '@/components/ui/button';
import { Checkbox } from '@/components/ui/checkbox';
import { FieldError } from '@/components/ui/field-error';
import { FormErrorBanner } from '@/components/ui/form-error-banner';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { Modal, ModalContent } from '@/components/ui/modal';
import { Spinner } from '@/components/ui/spinner';
import { Textarea } from '@/components/ui/textarea';
import * as jobsApi from '@/features/jobs/api';
import { TechnicianSelect } from '@/features/team/TechnicianSelect';
import { isConcurrencyConflict } from '@/lib/conflict';
import { ApiError } from '@/services/apiClient';
import type { JobDto, MechanicDto, UpdateJobIntakeRequest } from '@/types/api';
import { JOB_VALIDATION_MESSAGES } from '@/validation/jobForm';

const GENERIC_ERROR = 'Something went wrong. Please try again.';
const CONCURRENCY_FORM_MESSAGE =
  'This job was updated by someone else. The latest version is loading behind this form — check your changes, then save again.';

interface IntakeValues {
  primaryMechanicId: string;
  secondaryMechanicId: string;
  mileageAtIntake: string;
  promisedAt: string;
  customerComplaint: string;
  advisorNotes: string;
  customerWaiting: boolean;
  overnight: boolean;
  overnightNote: string;
}

function pad(n: number): string {
  return String(n).padStart(2, '0');
}

/** ISO instant -> the browser-local "YYYY-MM-DDTHH:mm" a datetime-local input expects. */
export function toDateTimeLocal(value: string | null): string {
  if (!value) return '';
  const d = new Date(value);
  if (Number.isNaN(d.getTime())) return '';
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T${pad(d.getHours())}:${pad(d.getMinutes())}`;
}

function toValues(job: JobDto): IntakeValues {
  return {
    primaryMechanicId: job.primaryMechanicId ?? '',
    secondaryMechanicId: job.secondaryMechanicId ?? '',
    mileageAtIntake: job.mileageAtIntake == null ? '' : String(job.mileageAtIntake),
    promisedAt: toDateTimeLocal(job.promisedAt),
    customerComplaint: job.customerComplaint ?? '',
    advisorNotes: job.advisorNotes ?? '',
    customerWaiting: job.customerWaiting,
    overnight: job.overnight,
    overnightNote: job.overnightNote ?? '',
  };
}

/**
 * Builds the PUT /api/v1/jobs/{id} body. The endpoint REPLACES every intake
 * field (JobMutationRepository.UpdateIntakeDetailsAsync assigns all nine), so
 * the complete set is always sent. An untouched promise time is re-sent as the
 * server's original value so minute-rounding never shifts it.
 */
export function buildIntakeRequest(job: JobDto, values: IntakeValues): UpdateJobIntakeRequest {
  const promisedUnchanged = values.promisedAt === toDateTimeLocal(job.promisedAt);
  return {
    primaryMechanicId: values.primaryMechanicId || null,
    secondaryMechanicId: values.secondaryMechanicId || null,
    mileageAtIntake: values.mileageAtIntake.trim() === '' ? null : Number(values.mileageAtIntake),
    customerComplaint: values.customerComplaint.trim() || null,
    advisorNotes: values.advisorNotes.trim() || null,
    promisedAt: promisedUnchanged
      ? job.promisedAt
      : values.promisedAt
        ? new Date(values.promisedAt).toISOString()
        : null,
    customerWaiting: values.customerWaiting,
    overnight: values.overnight,
    overnightNote: values.overnightNote.trim() || null,
  };
}

/**
 * Edit a job's intake details (owner/manager/advisor — the caller gates who
 * can open it): technicians, mileage, promise time, complaint, advisor notes
 * and the waiting/overnight flags. If the mechanics list fails to load, the
 * saved assignments are kept and re-sent unchanged.
 */
export function EditJobIntakeModal({
  open,
  onOpenChange,
  job,
  mechanics,
  mechanicsError,
  onSaved,
  onConflict,
  onRefresh,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  job: JobDto;
  mechanics: MechanicDto[] | null;
  mechanicsError?: string | null;
  onSaved: (job: JobDto) => void;
  /** A concurrency 409: the job changed underneath the form. The form stays open (input kept); the page re-reads behind it. */
  onConflict: () => void;
  /** Any other 409 (e.g. the job is now closed): the form stays open with the message; the page should re-read. */
  onRefresh?: () => void;
}) {
  const primaryId = useId();
  const secondaryId = useId();
  const mileageId = useId();
  const promisedId = useId();
  const complaintId = useId();
  const notesId = useId();
  const overnightNoteId = useId();

  const [values, setValues] = useState<IntakeValues>(() => toValues(job));
  const [mileageError, setMileageError] = useState<string | null>(null);
  const [formError, setFormError] = useState<string | null>(null);
  const [isSubmitting, setIsSubmitting] = useState(false);

  useEffect(() => {
    if (!open) return;
    setValues(toValues(job));
    setMileageError(null);
    setFormError(null);
    // Re-seed only when the dialog opens, not on every job refresh while it is open.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open]);

  async function handleSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (isSubmitting) return;
    setFormError(null);
    const mileage = values.mileageAtIntake.trim();
    if (mileage !== '' && (!Number.isInteger(Number(mileage)) || Number(mileage) < 0)) {
      setMileageError(JOB_VALIDATION_MESSAGES.mileageInvalid);
      return;
    }
    setMileageError(null);

    setIsSubmitting(true);
    try {
      const saved = await jobsApi.updateJobIntake(job.id, buildIntakeRequest(job, values));
      onSaved(saved);
      onOpenChange(false);
    } catch (err) {
      if (err instanceof ApiError && err.status === 409 && isConcurrencyConflict(err)) {
        // Keep the form open with the typed input; the page re-reads behind it.
        setFormError(CONCURRENCY_FORM_MESSAGE);
        onConflict();
      } else if (err instanceof ApiError && err.status === 409) {
        // A business-state conflict (e.g. the job was invoiced): keep the form and its input,
        // show the server's own message here, and have the page re-read its state.
        setFormError(err.title);
        onRefresh?.();
      } else {
        setFormError(err instanceof ApiError ? err.title : GENERIC_ERROR);
      }
    } finally {
      setIsSubmitting(false);
    }
  }

  return (
    <Modal open={open} onOpenChange={(next) => !isSubmitting && onOpenChange(next)}>
      <ModalContent title="Edit intake details" description={`${job.jobNumber} · technicians, promise time and counter notes.`}>
        <form onSubmit={handleSubmit} noValidate aria-busy={isSubmitting} data-testid="edit-intake-form">
          {formError ? <FormErrorBanner message={formError} className="mb-4" /> : null}

          <div className="grid grid-cols-2 gap-3">
            <div>
              <Label htmlFor={primaryId}>Primary technician</Label>
              <TechnicianSelect
                id={primaryId}
                value={values.primaryMechanicId}
                savedId={job.primaryMechanicId}
                mechanics={mechanics}
                disabled={isSubmitting}
                onChange={(value) => setValues((v) => ({ ...v, primaryMechanicId: value }))}
                data-testid="edit-intake-primary-mechanic-select"
              />
            </div>
            <div>
              <Label htmlFor={secondaryId}>Secondary technician</Label>
              <TechnicianSelect
                id={secondaryId}
                value={values.secondaryMechanicId}
                savedId={job.secondaryMechanicId}
                mechanics={mechanics}
                disabled={isSubmitting}
                onChange={(value) => setValues((v) => ({ ...v, secondaryMechanicId: value }))}
                data-testid="edit-intake-secondary-mechanic-select"
              />
            </div>
          </div>
          {mechanicsError ? (
            <p className="mt-1.5 font-sans text-[11.5px] text-status-warning" data-testid="edit-intake-mechanics-error">
              Technicians could not be loaded ({mechanicsError}). Current assignments are kept.
            </p>
          ) : null}

          <div className="mt-3 grid grid-cols-2 gap-3">
            <div>
              <Label htmlFor={mileageId}>Mileage at intake</Label>
              <Input
                id={mileageId}
                inputMode="numeric"
                value={values.mileageAtIntake}
                invalid={Boolean(mileageError)}
                disabled={isSubmitting}
                onChange={(e) => setValues((v) => ({ ...v, mileageAtIntake: e.target.value }))}
                data-testid="edit-intake-mileage-input"
              />
              {mileageError ? <FieldError message={mileageError} /> : null}
            </div>
            <div>
              <Label htmlFor={promisedId}>Promised by</Label>
              <Input
                id={promisedId}
                type="datetime-local"
                value={values.promisedAt}
                disabled={isSubmitting}
                onChange={(e) => setValues((v) => ({ ...v, promisedAt: e.target.value }))}
                data-testid="edit-intake-promised-input"
              />
            </div>
          </div>

          <div className="mt-3">
            <Label htmlFor={complaintId}>Customer complaint</Label>
            <Textarea
              id={complaintId}
              value={values.customerComplaint}
              disabled={isSubmitting}
              onChange={(e) => setValues((v) => ({ ...v, customerComplaint: e.target.value }))}
              data-testid="edit-intake-complaint-input"
            />
          </div>
          <div className="mt-3">
            <Label htmlFor={notesId}>Advisor notes</Label>
            <Textarea
              id={notesId}
              value={values.advisorNotes}
              disabled={isSubmitting}
              onChange={(e) => setValues((v) => ({ ...v, advisorNotes: e.target.value }))}
              data-testid="edit-intake-notes-input"
            />
          </div>

          <div className="mt-3 flex flex-wrap gap-4">
            <label className="flex items-center gap-2 font-sans text-[13px] text-text-primary">
              <Checkbox
                checked={values.customerWaiting}
                disabled={isSubmitting}
                onChange={(e) => setValues((v) => ({ ...v, customerWaiting: e.target.checked }))}
                data-testid="edit-intake-waiting-checkbox"
              />
              Customer waiting
            </label>
            <label className="flex items-center gap-2 font-sans text-[13px] text-text-primary">
              <Checkbox
                checked={values.overnight}
                disabled={isSubmitting}
                onChange={(e) => setValues((v) => ({ ...v, overnight: e.target.checked }))}
                data-testid="edit-intake-overnight-checkbox"
              />
              Overnight
            </label>
          </div>
          {values.overnight || values.overnightNote ? (
            <div className="mt-3">
              <Label htmlFor={overnightNoteId}>Overnight note</Label>
              <Input
                id={overnightNoteId}
                value={values.overnightNote}
                disabled={isSubmitting}
                onChange={(e) => setValues((v) => ({ ...v, overnightNote: e.target.value }))}
                data-testid="edit-intake-overnight-note-input"
              />
            </div>
          ) : null}

          <div className="mt-5 flex justify-end gap-2">
            <Button variant="outline" disabled={isSubmitting} onClick={() => onOpenChange(false)}>
              Cancel
            </Button>
            <Button type="submit" disabled={isSubmitting} data-testid="edit-intake-submit">
              {isSubmitting ? <Spinner /> : 'Save details'}
            </Button>
          </div>
        </form>
      </ModalContent>
    </Modal>
  );
}
