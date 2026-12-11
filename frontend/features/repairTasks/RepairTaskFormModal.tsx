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
import * as repairTasksApi from '@/features/repairTasks/api';
import { TechnicianSelect } from '@/features/team/TechnicianSelect';
import { isConcurrencyConflict } from '@/lib/conflict';
import { ApiError } from '@/services/apiClient';
import type { MechanicDto, RepairTaskDto, UpdateRepairTaskRequest } from '@/types/api';
import {
  hasFormErrors,
  validateRepairTaskForm,
  type RepairTaskFormErrors,
  type RepairTaskFormValues,
} from '@/validation/workItemForms';

const GENERIC_ERROR = 'Something went wrong. Please try again.';
const CONCURRENCY_FORM_MESSAGE =
  'This task was updated by someone else. The latest version is loading behind this form — check your changes, then save again.';

const EMPTY_VALUES: RepairTaskFormValues = {
  name: '',
  description: '',
  assignedMechanicId: '',
  outsourced: false,
  outsourceSupplier: '',
  outsourceCost: '',
};

function toValues(task: RepairTaskDto): RepairTaskFormValues {
  return {
    name: task.name,
    description: task.description ?? '',
    assignedMechanicId: task.assignedMechanicId ?? '',
    outsourced: task.outsourced,
    outsourceSupplier: task.outsourceSupplier ?? '',
    outsourceCost: task.outsourceCost == null ? '' : String(task.outsourceCost),
  };
}

/**
 * Add / edit a repair task (manager and owner only — the caller gates who can
 * open it). Fields are exactly CreateRepairTaskRequest/UpdateRepairTaskRequest;
 * status is never part of this form. Styled per the existing "Record payment"
 * modal pattern (DESIGN_IMPLEMENTATION_DIFFERENCES.md item 9).
 */
export function RepairTaskFormModal({
  open,
  onOpenChange,
  jobId,
  task,
  nextSortOrder,
  mechanics,
  mechanicsError,
  onSaved,
  onConflict,
  onRefresh,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  jobId: string;
  /** Present -> edit; absent -> create. */
  task?: RepairTaskDto | null;
  nextSortOrder: number;
  mechanics: MechanicDto[] | null;
  mechanicsError?: string | null;
  onSaved: (task: RepairTaskDto) => void;
  /** A concurrency 409: someone else changed the task (or the job) first. The form stays open (input kept); the page re-reads behind it. */
  onConflict: () => void;
  /** Any other 409 (business rule): the form stays open with the message; the page should re-read. */
  onRefresh?: () => void;
}) {
  const isEdit = Boolean(task);
  const nameId = useId();
  const descriptionId = useId();
  const mechanicId = useId();
  const supplierId = useId();
  const costId = useId();

  const [values, setValues] = useState<RepairTaskFormValues>(EMPTY_VALUES);
  const [errors, setErrors] = useState<RepairTaskFormErrors>({});
  const [formError, setFormError] = useState<string | null>(null);
  const [isSubmitting, setIsSubmitting] = useState(false);

  useEffect(() => {
    if (!open) return;
    setErrors({});
    setFormError(null);
    setValues(task ? toValues(task) : EMPTY_VALUES);
  }, [open, task]);

  async function handleSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (isSubmitting) return;
    setFormError(null);
    const validation = validateRepairTaskForm(values);
    setErrors(validation);
    if (hasFormErrors(validation)) return;

    const body: UpdateRepairTaskRequest = {
      name: values.name.trim(),
      description: values.description.trim() || null,
      assignedMechanicId: values.assignedMechanicId || null,
      outsourced: values.outsourced,
      outsourceSupplier: values.outsourced ? values.outsourceSupplier.trim() || null : null,
      outsourceCost: values.outsourced && values.outsourceCost.trim() !== '' ? Number(values.outsourceCost) : null,
      sortOrder: task ? task.sortOrder : nextSortOrder,
    };

    setIsSubmitting(true);
    try {
      const saved = task
        ? await repairTasksApi.updateRepairTask(task.id, body)
        : await repairTasksApi.createRepairTask({ jobId, ...body });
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
      <ModalContent
        title={isEdit ? 'Edit task' : 'Add task'}
        description={isEdit ? undefined : 'A unit of work on this job. Assign a technician so it shows in their lane.'}
      >
        <form onSubmit={handleSubmit} noValidate aria-busy={isSubmitting} data-testid="task-form">
          {formError ? <FormErrorBanner message={formError} className="mb-4" /> : null}

          <Label htmlFor={nameId}>Task name</Label>
          <Input
            id={nameId}
            value={values.name}
            invalid={Boolean(errors.name)}
            disabled={isSubmitting}
            onChange={(e) => setValues((v) => ({ ...v, name: e.target.value }))}
            data-testid="task-name-input"
          />
          {errors.name ? <FieldError message={errors.name} /> : null}

          <div className="mt-3">
            <Label htmlFor={descriptionId}>Description</Label>
            <Textarea
              id={descriptionId}
              value={values.description}
              disabled={isSubmitting}
              onChange={(e) => setValues((v) => ({ ...v, description: e.target.value }))}
              data-testid="task-description-input"
            />
          </div>

          <div className="mt-3">
            <Label htmlFor={mechanicId}>Technician</Label>
            <TechnicianSelect
              id={mechanicId}
              value={values.assignedMechanicId}
              savedId={task?.assignedMechanicId ?? null}
              mechanics={mechanics}
              disabled={isSubmitting}
              onChange={(value) => setValues((v) => ({ ...v, assignedMechanicId: value }))}
              data-testid="task-mechanic-select"
            />
            {mechanicsError ? (
              <p className="mt-1.5 font-sans text-[11.5px] text-status-warning" data-testid="task-mechanics-error">
                Technicians could not be loaded ({mechanicsError}). You can still save the task unassigned.
              </p>
            ) : mechanics === null ? (
              <p className="mt-1.5 font-sans text-[11.5px] text-text-muted-2">Loading technicians…</p>
            ) : null}
          </div>

          <label className="mt-4 flex items-center gap-2 font-sans text-[13px] text-text-primary">
            <Checkbox
              checked={values.outsourced}
              disabled={isSubmitting}
              onChange={(e) => setValues((v) => ({ ...v, outsourced: e.target.checked }))}
              data-testid="task-outsourced-checkbox"
            />
            Outsourced to another shop
          </label>

          {values.outsourced ? (
            <div className="mt-3 grid grid-cols-2 gap-3">
              <div>
                <Label htmlFor={supplierId}>Outsource supplier</Label>
                <Input
                  id={supplierId}
                  value={values.outsourceSupplier}
                  disabled={isSubmitting}
                  onChange={(e) => setValues((v) => ({ ...v, outsourceSupplier: e.target.value }))}
                  data-testid="task-outsource-supplier-input"
                />
              </div>
              <div>
                <Label htmlFor={costId}>Outsource cost</Label>
                <Input
                  id={costId}
                  type="number"
                  inputMode="decimal"
                  min={0}
                  step="0.01"
                  value={values.outsourceCost}
                  invalid={Boolean(errors.outsourceCost)}
                  disabled={isSubmitting}
                  onChange={(e) => setValues((v) => ({ ...v, outsourceCost: e.target.value }))}
                  data-testid="task-outsource-cost-input"
                />
                {errors.outsourceCost ? <FieldError message={errors.outsourceCost} /> : null}
              </div>
            </div>
          ) : null}

          <div className="mt-5 flex justify-end gap-2">
            <Button variant="outline" disabled={isSubmitting} onClick={() => onOpenChange(false)}>
              Cancel
            </Button>
            <Button type="submit" disabled={isSubmitting} data-testid="task-form-submit">
              {isSubmitting ? <Spinner /> : isEdit ? 'Save task' : 'Add task'}
            </Button>
          </div>
        </form>
      </ModalContent>
    </Modal>
  );
}
