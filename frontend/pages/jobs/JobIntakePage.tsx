import { useCallback, useEffect, useId, useRef, useState, type FormEvent } from 'react';
import { Link, useNavigate, useSearchParams } from 'react-router-dom';
import { Button } from '@/components/ui/button';
import { Checkbox } from '@/components/ui/checkbox';
import { FieldError } from '@/components/ui/field-error';
import { FormErrorBanner } from '@/components/ui/form-error-banner';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { Select } from '@/components/ui/select';
import { Spinner } from '@/components/ui/spinner';
import { Textarea } from '@/components/ui/textarea';
import { CustomerFormModal } from '@/features/customers/CustomerFormModal';
import * as customersApi from '@/features/customers/api';
import * as jobsApi from '@/features/jobs/api';
import { TechnicianSelect } from '@/features/team/TechnicianSelect';
import { useMechanics } from '@/features/team/useMechanics';
import { VehicleFormModal } from '@/features/vehicles/VehicleFormModal';
import { useCrumb } from '@/hooks/useCrumb';
import { canManageJobs } from '@/lib/permissions';
import { ApiError } from '@/services/apiClient';
import { useAuthStore } from '@/stores/authStore';
import type { CustomerListItemDto, VehicleSummaryDto } from '@/types/api';
import {
  emptyJobIntakeFormValues,
  hasErrors,
  validateJobIntakeForm,
  type JobIntakeFormErrors,
} from '@/validation/jobForm';
import './jobs.css';

const GENERIC_ERROR = 'Something went wrong. Please try again.';

/**
 * Real Create Job workflow: select-or-create Customer, select-or-create
 * Vehicle, enter intake fields, create. Composed entirely from the
 * already-built Customer/Vehicle patterns, per
 * DESIGN_IMPLEMENTATION_DIFFERENCES.md item 10 — a composition, not a new
 * visual pattern. GarageId/Status/JobNumber are never fields on this form;
 * the server generates all three.
 */
export function JobIntakePage() {
  useCrumb('CHECK IN VEHICLE');
  const navigate = useNavigate();
  const [searchParams] = useSearchParams();
  const complaintId = useId();
  const notesId = useId();
  const mileageId = useId();
  const promisedId = useId();
  const overnightNoteId = useId();

  const role = useAuthStore((state) => state.user?.role);
  const canCreate = canManageJobs(role);

  const [customerSearch, setCustomerSearch] = useState('');
  const [customerResults, setCustomerResults] = useState<CustomerListItemDto[]>([]);
  // idle: nothing searched; loading/done/error describe the latest search so an
  // empty result and a failed search are never confused.
  const [searchState, setSearchState] = useState<'idle' | 'loading' | 'done' | 'error'>('idle');
  const [searchRetry, setSearchRetry] = useState(0);
  const [selectedCustomer, setSelectedCustomer] = useState<CustomerListItemDto | null>(null);
  const [isNewCustomerOpen, setIsNewCustomerOpen] = useState(false);
  const [prefillError, setPrefillError] = useState<string | null>(null);
  const [prefillLoading, setPrefillLoading] = useState(false);

  const [vehicles, setVehicles] = useState<VehicleSummaryDto[] | null>(null);
  const [vehiclesError, setVehiclesError] = useState<string | null>(null);
  const [selectedVehicleId, setSelectedVehicleId] = useState('');
  const [isNewVehicleOpen, setIsNewVehicleOpen] = useState(false);

  const [values, setValues] = useState(emptyJobIntakeFormValues());
  // Technicians are optional: if the list fails to load the job is still created, unassigned.
  const [primaryMechanicId, setPrimaryMechanicId] = useState('');
  const [secondaryMechanicId, setSecondaryMechanicId] = useState('');
  const { mechanics, error: mechanicsError } = useMechanics(canCreate);
  const primaryMechanicFieldId = useId();
  const secondaryMechanicFieldId = useId();
  const [fieldErrors, setFieldErrors] = useState<JobIntakeFormErrors>({});
  const [formError, setFormError] = useState<string | null>(null);
  const [isSubmitting, setIsSubmitting] = useState(false);

  // Bumped on every change of the selected customer: a vehicle/prefill response
  // that belongs to a previous selection is ignored when it finally arrives.
  const selectionSeq = useRef(0);

  const loadVehicles = useCallback((customerId: string) => {
    const seq = ++selectionSeq.current;
    setVehicles(null);
    setVehiclesError(null);
    customersApi
      .listVehiclesForCustomer(customerId)
      .then((list) => {
        if (seq === selectionSeq.current) setVehicles(list);
      })
      .catch((err) => {
        if (seq === selectionSeq.current) {
          setVehiclesError(err instanceof ApiError ? err.title : GENERIC_ERROR);
        }
      });
  }, []);

  const loadDeepLink = useCallback((customerId: string, vehicleId: string | null) => {
    const seq = ++selectionSeq.current;
    setPrefillError(null);
    setPrefillLoading(true);
    customersApi
      .getCustomerDetail(customerId)
      .then((detail) => {
        if (seq !== selectionSeq.current) return;
        setPrefillLoading(false);
        setSelectedCustomer({
          id: detail.customer.id,
          firstName: detail.customer.firstName,
          lastName: detail.customer.lastName,
          phone: detail.customer.phone,
          email: detail.customer.email,
          isFleet: detail.customer.isFleet,
          vehicleCount: detail.vehicles.length,
          createdAt: detail.customer.createdAt,
        });
        setVehicles(detail.vehicles);
        setVehiclesError(null);
        // Only pre-select a vehicle that really belongs to this customer.
        if (vehicleId && detail.vehicles.some((v) => v.id === vehicleId)) setSelectedVehicleId(vehicleId);
      })
      .catch((err) => {
        if (seq !== selectionSeq.current) return;
        setPrefillLoading(false);
        setPrefillError(err instanceof ApiError ? err.title : GENERIC_ERROR);
      });
  }, []);

  // Deep-link support: Customer Detail's "New job" link supplies both ids.
  // Deliberately runs once on mount only — this is an initial deep-link, not a live sync.
  useEffect(() => {
    const customerId = searchParams.get('customerId');
    if (canCreate && customerId) loadDeepLink(customerId, searchParams.get('vehicleId'));
    return () => {
      selectionSeq.current += 1;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  useEffect(() => {
    if (!customerSearch.trim() || selectedCustomer) {
      setCustomerResults([]);
      setSearchState('idle');
      return;
    }
    const controller = new AbortController();
    setSearchState('loading');
    const timer = window.setTimeout(() => {
      customersApi
        .searchCustomers({ search: customerSearch.trim(), pageSize: 8, signal: controller.signal })
        .then((res) => {
          if (controller.signal.aborted) return;
          setCustomerResults(res.items);
          setSearchState('done');
        })
        .catch(() => {
          if (controller.signal.aborted) return;
          setCustomerResults([]);
          setSearchState('error');
        });
    }, 200);
    return () => {
      window.clearTimeout(timer);
      controller.abort();
    };
  }, [customerSearch, selectedCustomer, searchRetry]);

  function chooseCustomer(customer: CustomerListItemDto) {
    setSelectedCustomer(customer);
    setCustomerResults([]);
    setSelectedVehicleId('');
    setPrefillError(null);
    loadVehicles(customer.id);
  }

  function clearCustomer() {
    selectionSeq.current += 1;
    setSelectedCustomer(null);
    setVehicles(null);
    setVehiclesError(null);
    setSelectedVehicleId('');
  }

  async function handleSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (isSubmitting) return;

    setFormError(null);
    const formValues = {
      ...values,
      customerId: selectedCustomer?.id ?? '',
      vehicleId: selectedVehicleId,
    };
    const errors = validateJobIntakeForm(formValues);
    setFieldErrors(errors);
    if (hasErrors(errors)) return;

    setIsSubmitting(true);
    try {
      const job = await jobsApi.createJob({
        customerId: formValues.customerId,
        vehicleId: formValues.vehicleId,
        primaryMechanicId: primaryMechanicId || null,
        secondaryMechanicId: secondaryMechanicId || null,
        mileageAtIntake: values.mileageAtIntake.trim() ? Number(values.mileageAtIntake) : null,
        customerComplaint: values.customerComplaint.trim() || null,
        advisorNotes: values.advisorNotes.trim() || null,
        promisedAt: values.promisedAt ? new Date(values.promisedAt).toISOString() : null,
        customerWaiting: values.customerWaiting,
        source: 'walk_in',
        overnight: values.overnight,
        overnightNote: values.overnight ? values.overnightNote.trim() || null : null,
        isWarrantyReturn: values.isWarrantyReturn,
        parentJobId: null,
      });
      // The server-generated JobNumber (e.g. J-000001) is shown on Job Detail —
      // never invented client-side before this response arrives.
      navigate(`/jobs/${job.id}`);
    } catch (error) {
      setFormError(error instanceof ApiError ? error.title : 'Something went wrong. Please try again.');
      setIsSubmitting(false);
    }
  }

  if (!canCreate) {
    return (
      <div className="job-intake-page">
        <header className="job-intake-title">
          <div><h1>Check in vehicle</h1><p>Customer → vehicle → work order</p></div>
          <Link to="/floor" className="text-[12px] text-text-muted-1 hover:text-accent-primary">← Back to floor</Link>
        </header>
        <div className="job-panel mt-[18px] p-6" role="status" data-testid="job-intake-forbidden">
          <p className="font-sans text-[14px] font-semibold text-text-primary">You don&apos;t have permission to check in vehicles.</p>
          <p className="mt-1.5 font-sans text-[12.5px] text-text-muted-1">
            Checking in a vehicle is done by an owner, manager or advisor. Ask one of them to open the job for you.
          </p>
        </div>
      </div>
    );
  }

  return (
    <div className="job-intake-page">
      <header className="job-intake-title">
        <div><h1>Check in vehicle</h1><p>Customer → vehicle → work order</p></div>
        <Link to="/floor" className="text-[12px] text-text-muted-1 hover:text-accent-primary">← Back to floor</Link>
      </header>

      <div className="job-intake-layout">
      <form onSubmit={handleSubmit} noValidate aria-busy={isSubmitting} className="job-intake-form" data-testid="job-intake-form">
        {formError ? <FormErrorBanner message={formError} /> : null}

        <div className="job-panel">
          <div className="job-eyebrow"><b>01</b> Customer details</div>
          <Label>Customer</Label>
          {selectedCustomer ? (
            <div className="flex items-center justify-between rounded-control border border-border bg-surface-input px-3 py-2.5" data-testid="selected-customer">
              <span className="font-sans text-[13.5px] text-text-primary">
                {selectedCustomer.firstName} {selectedCustomer.lastName ?? ''} · {selectedCustomer.phone}
              </span>
              <button type="button" onClick={clearCustomer} className="font-sans text-[12px] text-text-muted-2 hover:text-text-primary">
                Change
              </button>
            </div>
          ) : (
            <>
              <Input
                placeholder="Search by name or phone"
                value={customerSearch}
                onChange={(e) => setCustomerSearch(e.target.value)}
                data-testid="job-intake-customer-search"
              />
              {prefillLoading ? (
                <div className="mt-2 flex items-center gap-2 text-text-muted-2" data-testid="job-intake-prefill-loading">
                  <Spinner /> <span className="font-sans text-[12.5px]">Loading customer…</span>
                </div>
              ) : null}
              {prefillError ? (
                <div role="alert" data-testid="job-intake-prefill-error" className="mt-2 flex items-center justify-between gap-3 rounded-control border border-status-critical bg-[var(--status-critical-soft)] px-3 py-2 font-sans text-[12.5px] text-status-critical">
                  <span>Could not load the customer from the link: {prefillError}</span>
                  <Button
                    type="button"
                    variant="outline"
                    size="sm"
                    onClick={() => {
                      const customerId = searchParams.get('customerId');
                      if (customerId) loadDeepLink(customerId, searchParams.get('vehicleId'));
                    }}
                  >
                    Try again
                  </Button>
                </div>
              ) : null}
              {searchState === 'error' ? (
                <div role="alert" data-testid="job-intake-search-error" className="mt-2 flex items-center justify-between gap-3 rounded-control border border-status-critical bg-[var(--status-critical-soft)] px-3 py-2 font-sans text-[12.5px] text-status-critical">
                  <span>The customer search failed.</span>
                  <Button type="button" variant="outline" size="sm" onClick={() => setSearchRetry((n) => n + 1)}>
                    Try again
                  </Button>
                </div>
              ) : null}
              {searchState === 'done' && customerResults.length === 0 ? (
                <p className="mt-2 font-sans text-[12.5px] text-text-muted-1" data-testid="job-intake-no-customers">
                  No customers match &ldquo;{customerSearch.trim()}&rdquo;.
                </p>
              ) : null}
              {customerResults.length > 0 ? (
                <div className="mt-2 overflow-hidden rounded-control border border-border-subtle">
                  {customerResults.map((customer) => (
                    <button
                      type="button"
                      key={customer.id}
                      onClick={() => chooseCustomer(customer)}
                      className="block w-full border-b border-border-subtle bg-surface-input px-3 py-2 text-left font-sans text-[13px] text-text-primary last:border-b-0 hover:bg-surface-card-item"
                      data-testid={`job-intake-customer-option-${customer.id}`}
                    >
                      {customer.firstName} {customer.lastName ?? ''} · {customer.phone}
                    </button>
                  ))}
                </div>
              ) : null}
              <button
                type="button"
                onClick={() => setIsNewCustomerOpen(true)}
                className="mt-2 font-sans text-[12.5px] font-semibold text-accent-primary"
              >
                + New customer
              </button>
            </>
          )}
          {fieldErrors.customerId ? <FieldError message={fieldErrors.customerId} /> : null}
        </div>

        {selectedCustomer ? (
          <div className="job-panel">
            <div className="job-eyebrow"><b>02</b> Vehicle on arrival</div>
            <Label>Vehicle</Label>
            {vehiclesError ? (
              <div role="alert" data-testid="job-intake-vehicles-error" className="flex items-center justify-between gap-3 rounded-control border border-status-critical bg-[var(--status-critical-soft)] px-3 py-2 font-sans text-[12.5px] text-status-critical">
                <span>Could not load vehicles: {vehiclesError}</span>
                <Button type="button" variant="outline" size="sm" onClick={() => loadVehicles(selectedCustomer.id)}>
                  Try again
                </Button>
              </div>
            ) : vehicles === null ? (
              <div className="flex items-center gap-2 text-text-muted-2">
                <Spinner /> <span className="font-sans text-[12.5px]">Loading vehicles…</span>
              </div>
            ) : vehicles.length === 0 ? (
              <p className="font-sans text-[12.5px] text-text-muted-1">No vehicles on file for this customer yet.</p>
            ) : (
              <Select
                value={selectedVehicleId}
                onChange={(e) => setSelectedVehicleId(e.target.value)}
                invalid={Boolean(fieldErrors.vehicleId)}
                data-testid="job-intake-vehicle-select"
              >
                <option value="">Select a vehicle…</option>
                {vehicles.map((vehicle) => (
                  <option key={vehicle.id} value={vehicle.id}>
                    {vehicle.make} {vehicle.model} {vehicle.year ? `(${vehicle.year})` : ''} · {vehicle.plateNumber}
                  </option>
                ))}
              </Select>
            )}
            {fieldErrors.vehicleId ? <FieldError message={fieldErrors.vehicleId} /> : null}
            <button
              type="button"
              onClick={() => setIsNewVehicleOpen(true)}
              className="mt-2 font-sans text-[12.5px] font-semibold text-accent-primary"
            >
              + New vehicle
            </button>
          </div>
        ) : null}

        <div className="job-panel">
          <div className="job-eyebrow"><b>03</b> Work &amp; promise</div>
          <div className="grid grid-cols-2 gap-3">
            <div>
              <Label htmlFor={mileageId}>Mileage at intake</Label>
              <Input
                id={mileageId}
                inputMode="numeric"
                value={values.mileageAtIntake}
                invalid={Boolean(fieldErrors.mileageAtIntake)}
                onChange={(e) => setValues((v) => ({ ...v, mileageAtIntake: e.target.value }))}
              />
              {fieldErrors.mileageAtIntake ? <FieldError message={fieldErrors.mileageAtIntake} /> : null}
            </div>
            <div>
              <Label htmlFor={promisedId}>Promised by</Label>
              <Input
                id={promisedId}
                type="datetime-local"
                value={values.promisedAt}
                onChange={(e) => setValues((v) => ({ ...v, promisedAt: e.target.value }))}
              />
            </div>
          </div>

          <div className="mt-3 grid grid-cols-2 gap-3">
            <div>
              <Label htmlFor={primaryMechanicFieldId}>Primary technician</Label>
              <TechnicianSelect
                id={primaryMechanicFieldId}
                value={primaryMechanicId}
                mechanics={mechanics}
                disabled={isSubmitting}
                onChange={setPrimaryMechanicId}
                data-testid="job-intake-primary-mechanic-select"
              />
            </div>
            <div>
              <Label htmlFor={secondaryMechanicFieldId}>Secondary technician</Label>
              <TechnicianSelect
                id={secondaryMechanicFieldId}
                value={secondaryMechanicId}
                mechanics={mechanics}
                disabled={isSubmitting}
                onChange={setSecondaryMechanicId}
                data-testid="job-intake-secondary-mechanic-select"
              />
            </div>
          </div>
          {mechanicsError ? (
            <p className="mt-1.5 font-sans text-[11.5px] text-status-warning" data-testid="job-intake-mechanics-error">
              Technicians could not be loaded. You can still create the job and assign one later from its intake details.
            </p>
          ) : null}

          <div className="mt-3">
            <Label htmlFor={complaintId}>Customer complaint</Label>
            <Textarea
              id={complaintId}
              value={values.customerComplaint}
              onChange={(e) => setValues((v) => ({ ...v, customerComplaint: e.target.value }))}
            />
          </div>

          <div className="mt-3">
            <Label htmlFor={notesId}>Advisor notes</Label>
            <Textarea
              id={notesId}
              value={values.advisorNotes}
              onChange={(e) => setValues((v) => ({ ...v, advisorNotes: e.target.value }))}
            />
          </div>

          <div className="mt-3 flex flex-wrap gap-4">
            <label className="flex items-center gap-2 font-sans text-[13px] text-text-primary">
              <Checkbox
                checked={values.customerWaiting}
                onChange={(e) => setValues((v) => ({ ...v, customerWaiting: e.target.checked }))}
              />
              Customer waiting
            </label>
            <label className="flex items-center gap-2 font-sans text-[13px] text-text-primary">
              <Checkbox
                checked={values.overnight}
                onChange={(e) => setValues((v) => ({ ...v, overnight: e.target.checked }))}
              />
              Overnight
            </label>
            <label className="flex items-center gap-2 font-sans text-[13px] text-text-primary">
              <Checkbox
                checked={values.isWarrantyReturn}
                onChange={(e) => setValues((v) => ({ ...v, isWarrantyReturn: e.target.checked }))}
              />
              Warranty return
            </label>
          </div>

          {values.overnight ? (
            <div className="mt-3">
              <Label htmlFor={overnightNoteId}>Overnight note</Label>
              <Input
                id={overnightNoteId}
                value={values.overnightNote}
                onChange={(e) => setValues((v) => ({ ...v, overnightNote: e.target.value }))}
              />
            </div>
          ) : null}
        </div>

        <div className="flex justify-end gap-2">
          <Button type="button" variant="outline" onClick={() => navigate(-1)} disabled={isSubmitting}>
            Cancel
          </Button>
          <Button type="submit" disabled={isSubmitting} data-testid="create-job-submit">
            {isSubmitting ? <Spinner /> : 'Create job'}
          </Button>
        </div>
      </form>

      <aside className="job-panel job-intake-summary" aria-label="Intake summary">
        <h2>At the counter</h2>
        <dl>
          <div><dt>Customer</dt><dd>{selectedCustomer ? `${selectedCustomer.firstName} ${selectedCustomer.lastName ?? ''}` : 'Select a customer'}{selectedCustomer ? <div className="text-[11.5px] text-text-muted-2">{selectedCustomer.phone}</div> : null}</dd></div>
          <div><dt>Vehicle</dt><dd>{(() => { const vehicle = vehicles?.find((item) => item.id === selectedVehicleId); return vehicle ? `${vehicle.make} ${vehicle.model} · ${vehicle.plateNumber}` : 'Select a vehicle'; })()}</dd></div>
          <div><dt>Technician</dt><dd data-testid="job-intake-summary-technician">{[primaryMechanicId, secondaryMechanicId].filter(Boolean).map((mechanicId) => mechanics?.find((m) => m.id === mechanicId)?.name ?? 'Technician').join(' + ') || 'Unassigned'}</dd></div>
          <div><dt>Promised by</dt><dd>{values.promisedAt ? new Date(values.promisedAt).toLocaleString([], { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' }) : 'Not set'}</dd></div>
          <div><dt>Visit</dt><dd>{[values.customerWaiting ? 'Customer waiting' : 'Drop-off', values.overnight ? 'Overnight' : null, values.isWarrantyReturn ? 'Warranty return' : null].filter(Boolean).join(' · ')}</dd></div>
        </dl>
        <p className="job-intake-summary-footer">The new work order will appear on your floor as <span className="text-accent-primary">Checked In</span>.</p>
      </aside>
      </div>

      <CustomerFormModal
        open={isNewCustomerOpen}
        onOpenChange={setIsNewCustomerOpen}
        onSaved={(customer) => {
          setSelectedCustomer({
            id: customer.id,
            firstName: customer.firstName,
            lastName: customer.lastName,
            phone: customer.phone,
            email: customer.email,
            isFleet: customer.isFleet,
            vehicleCount: 0,
            createdAt: customer.createdAt,
          });
          selectionSeq.current += 1;
          setVehicles([]);
          setVehiclesError(null);
          setSelectedVehicleId('');
          setPrefillError(null);
        }}
      />
      {selectedCustomer ? (
        <VehicleFormModal
          open={isNewVehicleOpen}
          onOpenChange={setIsNewVehicleOpen}
          customerId={selectedCustomer.id}
          onSaved={(vehicle) => {
            setVehicles((prev) => [...(prev ?? []), vehicle]);
            setSelectedVehicleId(vehicle.id);
          }}
        />
      ) : null}
    </div>
  );
}
