import { useEffect, useId, useState, type FormEvent } from 'react';
import { Button } from '@/components/ui/button';
import { FieldError } from '@/components/ui/field-error';
import { FormErrorBanner } from '@/components/ui/form-error-banner';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { Modal, ModalContent } from '@/components/ui/modal';
import { Select } from '@/components/ui/select';
import { Spinner } from '@/components/ui/spinner';
import * as jobPartsApi from '@/features/jobParts/api';
import { canViewPartCost } from '@/lib/permissions';
import { isConcurrencyConflict } from '@/lib/conflict';
import { ApiError } from '@/services/apiClient';
import { useAuthStore } from '@/stores/authStore';
import { JOB_PART_SUPPLIED_BY, type JobPartDto } from '@/types/api';
import {
  hasFormErrors,
  validateJobPartForm,
  type JobPartFormErrors,
  type JobPartFormValues,
} from '@/validation/workItemForms';

const GENERIC_ERROR = 'Something went wrong. Please try again.';
const CONCURRENCY_FORM_MESSAGE =
  'This part was updated by someone else. The latest version is loading behind this form — check your changes, then save again.';

const EMPTY_VALUES: JobPartFormValues = {
  name: '',
  partNumber: '',
  quantity: '1',
  unitCost: '0',
  unitPrice: '0',
  supplierNameSnapshot: '',
  suppliedBy: 'garage',
};

function toValues(part: JobPartDto): JobPartFormValues {
  return {
    name: part.name,
    partNumber: part.partNumber ?? '',
    quantity: String(part.quantity),
    // Redacted (null) figures start empty rather than as a fake 0.
    unitCost: part.unitCost == null ? '' : String(part.unitCost),
    unitPrice: part.unitPrice == null ? '' : String(part.unitPrice),
    supplierNameSnapshot: part.supplierNameSnapshot ?? '',
    suppliedBy: part.suppliedBy,
  };
}

/**
 * Add / edit a job part (owner, manager, advisor — the caller gates who can
 * open it). Create sends CreateJobPartRequest; edit sends UpdateJobPartRequest,
 * which can only change name/number/quantity/prices (supplier and "supplied
 * by" are create-only on the server, so they are read-only here when editing).
 *
 * Cost price is structurally absent for roles that may not see it (advisor):
 * a new part is sent with cost 0 for a manager/owner to fill in, and an edit
 * re-sends the part's existing cost unchanged so it is never blanked.
 */
export function JobPartFormModal({
  open,
  onOpenChange,
  jobId,
  part,
  onSaved,
  onConflict,
  onRefresh,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  jobId: string;
  /** Present -> edit; absent -> create. */
  part?: JobPartDto | null;
  onSaved: (part: JobPartDto) => void;
  /** A concurrency 409: someone else changed the part first. The form stays open (input kept); the page re-reads behind it. */
  onConflict: () => void;
  /** Any other 409 (business rule): the form stays open with the message; the page should re-read. */
  onRefresh?: () => void;
}) {
  const role = useAuthStore((s) => s.user?.role);
  const showCost = canViewPartCost(role);
  const isEdit = Boolean(part);
  const nameId = useId();
  const numberId = useId();
  const quantityId = useId();
  const costId = useId();
  const priceId = useId();
  const supplierId = useId();
  const suppliedById = useId();

  const [values, setValues] = useState<JobPartFormValues>(EMPTY_VALUES);
  const [errors, setErrors] = useState<JobPartFormErrors>({});
  const [formError, setFormError] = useState<string | null>(null);
  const [isSubmitting, setIsSubmitting] = useState(false);

  useEffect(() => {
    if (!open) return;
    setErrors({});
    setFormError(null);
    setValues(part ? toValues(part) : EMPTY_VALUES);
  }, [open, part]);

  async function handleSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (isSubmitting) return;
    setFormError(null);
    const validation = validateJobPartForm(values, { costHidden: !showCost });
    setErrors(validation);
    if (hasFormErrors(validation)) return;

    // The request type requires a unitCost. Roles that cannot see the cost (advisor)
    // send 0 as a placeholder only: the server ignores a supplied cost on create
    // (stores 0) and preserves the stored cost on update, so no real cost is overwritten.
    const unitCost = showCost ? Number(values.unitCost) : 0;
    const common = {
      name: values.name.trim(),
      partNumber: values.partNumber.trim() || null,
      quantity: Number(values.quantity),
      unitCost,
      unitPrice: Number(values.unitPrice),
    };

    setIsSubmitting(true);
    try {
      const saved = part
        ? await jobPartsApi.updateJobPart(part.id, common)
        : await jobPartsApi.createJobPart({
            jobId,
            ...common,
            supplierId: null,
            supplierNameSnapshot: values.supplierNameSnapshot.trim() || null,
            suppliedBy: values.suppliedBy,
          });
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
        title={isEdit ? 'Edit part' : 'Add part'}
        description={isEdit ? undefined : 'The part starts as Needed and moves through sourcing from the parts list.'}
      >
        <form onSubmit={handleSubmit} noValidate aria-busy={isSubmitting} data-testid="part-form">
          {formError ? <FormErrorBanner message={formError} className="mb-4" /> : null}

          <Label htmlFor={nameId}>Part name</Label>
          <Input
            id={nameId}
            value={values.name}
            invalid={Boolean(errors.name)}
            disabled={isSubmitting}
            onChange={(e) => setValues((v) => ({ ...v, name: e.target.value }))}
            data-testid="part-name-input"
          />
          {errors.name ? <FieldError message={errors.name} /> : null}

          <div className="mt-3 grid grid-cols-2 gap-3">
            <div>
              <Label htmlFor={numberId}>Part number</Label>
              <Input
                id={numberId}
                value={values.partNumber}
                disabled={isSubmitting}
                onChange={(e) => setValues((v) => ({ ...v, partNumber: e.target.value }))}
                data-testid="part-number-input"
              />
            </div>
            <div>
              <Label htmlFor={quantityId}>Quantity</Label>
              <Input
                id={quantityId}
                type="number"
                inputMode="decimal"
                min={0}
                step="any"
                value={values.quantity}
                invalid={Boolean(errors.quantity)}
                disabled={isSubmitting}
                onChange={(e) => setValues((v) => ({ ...v, quantity: e.target.value }))}
                data-testid="part-quantity-input"
              />
              {errors.quantity ? <FieldError message={errors.quantity} /> : null}
            </div>
          </div>

          <div className="mt-3 grid grid-cols-2 gap-3">
            {showCost ? (
              <div>
                <Label htmlFor={costId}>Cost price (each)</Label>
                <Input
                  id={costId}
                  type="number"
                  inputMode="decimal"
                  min={0}
                  step="0.01"
                  value={values.unitCost}
                  invalid={Boolean(errors.unitCost)}
                  disabled={isSubmitting}
                  onChange={(e) => setValues((v) => ({ ...v, unitCost: e.target.value }))}
                  data-testid="part-unit-cost-input"
                />
                {errors.unitCost ? <FieldError message={errors.unitCost} /> : null}
              </div>
            ) : null}
            <div className={showCost ? '' : 'col-span-2'}>
              <Label htmlFor={priceId}>Selling price (each)</Label>
              <Input
                id={priceId}
                type="number"
                inputMode="decimal"
                min={0}
                step="0.01"
                value={values.unitPrice}
                invalid={Boolean(errors.unitPrice)}
                disabled={isSubmitting}
                onChange={(e) => setValues((v) => ({ ...v, unitPrice: e.target.value }))}
                data-testid="part-unit-price-input"
              />
              {errors.unitPrice ? <FieldError message={errors.unitPrice} /> : null}
            </div>
          </div>
          {!showCost ? (
            <p className="mt-1.5 font-sans text-[11.5px] text-text-muted-2" data-testid="part-cost-hidden-note">
              {isEdit ? 'The cost price is kept as it is.' : 'A manager or owner records the cost price.'}
            </p>
          ) : null}

          <div className="mt-3 grid grid-cols-2 gap-3">
            <div>
              <Label htmlFor={supplierId}>Supplier</Label>
              <Input
                id={supplierId}
                value={values.supplierNameSnapshot}
                disabled={isSubmitting || isEdit}
                readOnly={isEdit}
                onChange={(e) => setValues((v) => ({ ...v, supplierNameSnapshot: e.target.value }))}
                data-testid="part-supplier-input"
              />
            </div>
            <div>
              <Label htmlFor={suppliedById}>Supplied by</Label>
              <Select
                id={suppliedById}
                value={values.suppliedBy}
                disabled={isSubmitting || isEdit}
                onChange={(e) => setValues((v) => ({ ...v, suppliedBy: e.target.value }))}
                data-testid="part-supplied-by-select"
              >
                {JOB_PART_SUPPLIED_BY.some((o) => o.value === values.suppliedBy) ? null : (
                  <option value={values.suppliedBy}>{values.suppliedBy}</option>
                )}
                {JOB_PART_SUPPLIED_BY.map((o) => (
                  <option key={o.value} value={o.value}>
                    {o.label}
                  </option>
                ))}
              </Select>
            </div>
          </div>
          {isEdit ? (
            <p className="mt-1.5 font-sans text-[11.5px] text-text-muted-2">
              Supplier and “supplied by” are fixed once a part is added.
            </p>
          ) : null}

          <div className="mt-5 flex justify-end gap-2">
            <Button variant="outline" disabled={isSubmitting} onClick={() => onOpenChange(false)}>
              Cancel
            </Button>
            <Button type="submit" disabled={isSubmitting} data-testid="part-form-submit">
              {isSubmitting ? <Spinner /> : isEdit ? 'Save part' : 'Add part'}
            </Button>
          </div>
        </form>
      </ModalContent>
    </Modal>
  );
}
