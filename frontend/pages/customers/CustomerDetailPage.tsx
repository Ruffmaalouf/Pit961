import { useCallback, useEffect, useState } from 'react';
import { Link, useNavigate, useParams } from 'react-router-dom';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Spinner } from '@/components/ui/spinner';
import { CustomerFormModal } from '@/features/customers/CustomerFormModal';
import * as customersApi from '@/features/customers/api';
import { VehicleFormModal } from '@/features/vehicles/VehicleFormModal';
import * as vehiclesApi from '@/features/vehicles/api';
import { useCrumb } from '@/hooks/useCrumb';
import { ApiError } from '@/services/apiClient';
import { useAuthStore } from '@/stores/authStore';
import { JOB_STATUS_LABELS, type CustomerDetailResponse, type VehicleDto } from '@/types/api';
import './customers.css';

/** Owner/manager only — mirrors CustomerManagementService.SoftDeleteAllowedRoles server-side. */
const SOFT_DELETE_ROLES = new Set(['owner', 'manager']);

export function CustomerDetailPage() {
  const { id } = useParams<{ id: string }>();
  const navigate = useNavigate();
  const role = useAuthStore((state) => state.user?.role);

  const [detail, setDetail] = useState<CustomerDetailResponse | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [notFound, setNotFound] = useState(false);
  const [isEditOpen, setIsEditOpen] = useState(false);
  const [isAddVehicleOpen, setIsAddVehicleOpen] = useState(false);
  const [editingVehicle, setEditingVehicle] = useState<VehicleDto | undefined>(undefined);
  const [isDeleting, setIsDeleting] = useState(false);
  const [loadingVehicleId, setLoadingVehicleId] = useState<string | null>(null);

  useCrumb(detail ? `${detail.customer.firstName} ${detail.customer.lastName ?? ''}`.trim().toUpperCase() : 'CUSTOMER');

  const load = useCallback(() => {
    if (!id) return;
    setError(null);
    setNotFound(false);
    customersApi
      .getCustomerDetail(id)
      .then(setDetail)
      .catch((err) => {
        if (err instanceof ApiError && err.status === 404) {
          setNotFound(true);
          return;
        }
        setError(err instanceof ApiError ? err.title : 'Something went wrong. Please try again.');
      });
  }, [id]);

  useEffect(() => {
    setDetail(null);
    load();
  }, [load]);

  async function handleSoftDelete() {
    if (!id) return;
    setIsDeleting(true);
    try {
      await customersApi.softDeleteCustomer(id);
      navigate('/customers');
    } catch (err) {
      setError(err instanceof ApiError ? err.title : 'Something went wrong. Please try again.');
      setIsDeleting(false);
    }
  }

  async function handleEditVehicle(vehicleId: string) {
    setLoadingVehicleId(vehicleId);
    try {
      setEditingVehicle(await vehiclesApi.getVehicle(vehicleId));
      setIsAddVehicleOpen(true);
    } catch (err) {
      setError(err instanceof ApiError ? err.title : 'Could not load this vehicle. Please try again.');
    } finally {
      setLoadingVehicleId(null);
    }
  }

  if (notFound) {
    return (
      <div className="p-10 text-center" data-testid="customer-not-found">
        <p className="font-sans text-[14px] text-text-muted-1">This customer could not be found.</p>
        <Link to="/customers" className="mt-3 inline-block font-sans text-[13px] text-accent-primary">
          Back to customers
        </Link>
      </div>
    );
  }

  if (error && !detail) {
    return (
      <div className="p-10 text-center" data-testid="customer-detail-error">
        <p className="font-sans text-[13.5px] text-status-critical">{error}</p>
        <Button variant="outline" size="sm" className="mt-3" onClick={load}>
          Try again
        </Button>
      </div>
    );
  }

  if (!detail) {
    return (
      <div className="flex items-center justify-center gap-2 p-10 text-text-muted-2" data-testid="customer-detail-loading">
        <Spinner />
        <span className="font-sans text-[13px]">Loading…</span>
      </div>
    );
  }

  const { customer, vehicles, jobsHistory, balanceSummary } = detail;
  const canDelete = role ? SOFT_DELETE_ROLES.has(role) : false;

  return (
    <div className="customer-page customer-detail-page">
      <Link to="/customers" className="customer-back">← CUSTOMERS &amp; VEHICLES</Link>
      {error ? (
        <div className="rounded-control border border-status-critical bg-[var(--status-critical-soft)] px-[14px] py-[10px] font-sans text-[12.5px] font-medium text-status-critical">
          {error}
        </div>
      ) : null}

      <div className="customer-detail-header">
          <div className="customer-detail-identity">
            <div className="customer-avatar customer-detail-avatar">
              {((customer.firstName[0] ?? '') + (customer.lastName?.[0] ?? '')).toUpperCase()}
            </div>
            <div>
              <div className="flex items-center gap-2">
                <h1>
                  {customer.firstName} {customer.lastName ?? ''}
                </h1>
                {customer.isFleet ? <Badge tone="accent">Fleet</Badge> : null}
              </div>
              <div className="customer-detail-contact">
                {customer.phone}
                {customer.email ? ` · ${customer.email}` : ''}
                {customer.whatsapp ? ` · WhatsApp ${customer.whatsapp}` : ''}
              </div>
            </div>
          </div>
          <div className="customer-detail-actions">
            <Button variant="outline" size="sm" onClick={() => setIsEditOpen(true)} data-testid="edit-customer-button">
              Edit
            </Button>
            {canDelete ? (
              <Button
                variant="outline"
                size="sm"
                disabled={isDeleting}
                onClick={handleSoftDelete}
                data-testid="delete-customer-button"
              >
                {isDeleting ? <Spinner /> : 'Delete'}
              </Button>
            ) : null}
          </div>
      </div>

      <div className="customer-kpis" aria-label="Customer account overview">
        <div className="customer-kpi">
          <span>VEHICLES</span><strong>{vehicles.length}</strong><small>{jobsHistory.totalJobCount} jobs on file</small>
        </div>
        <div className="customer-kpi">
          <span>TOTAL INVOICED</span>
          <strong>
            {balanceSummary.currency} {balanceSummary.totalInvoiced.toFixed(2)}
          </strong><small>recorded invoices</small>
        </div>
        <div className="customer-kpi customer-kpi-green">
          <span>TOTAL PAID</span>
          <strong>
            {balanceSummary.currency} {balanceSummary.totalPaid.toFixed(2)}
          </strong><small>recorded payments</small>
        </div>
        <div className="customer-kpi customer-kpi-amber">
          <span>OUTSTANDING</span>
          <strong>
            {balanceSummary.currency} {balanceSummary.outstandingBalance.toFixed(2)}
          </strong><small>recorded balance due</small>
        </div>
      </div>

      <div className="customer-detail-body">
      <div className="customer-panel">
        <div className="customer-panel-heading">
          <h2>Vehicles <small> / {vehicles.length} registered</small></h2>
          <Button
            size="sm"
            variant="outline"
            onClick={() => {
              setEditingVehicle(undefined);
              setIsAddVehicleOpen(true);
            }}
            data-testid="add-vehicle-button"
          >
            Add vehicle
          </Button>
        </div>
        {vehicles.length === 0 ? (
          <div className="p-8 text-center font-sans text-[13px] text-text-muted-1" data-testid="vehicles-empty">
            No vehicles on file yet.
          </div>
        ) : (
          <div>
            {vehicles.map((vehicle) => (
              <div
                key={vehicle.id}
                data-testid={`vehicle-card-${vehicle.id}`}
                className="customer-vehicle-row"
              >
                <div>
                  <div className="customer-vehicle-name">
                    {vehicle.make} {vehicle.model} {vehicle.year ? `· ${vehicle.year}` : ''}
                  </div>
                  <div className="customer-vehicle-meta">
                    <span className="customer-plate">{vehicle.plateNumber}</span> {vehicle.plateCountry}
                    {vehicle.currentMileage != null ? ` · ${vehicle.currentMileage.toLocaleString()} km` : ''}
                  </div>
                </div>
                <div className="customer-vehicle-actions">
                  <Button size="sm" variant="ghost" disabled={loadingVehicleId !== null}
                    onClick={() => void handleEditVehicle(vehicle.id)} data-testid={`edit-vehicle-${vehicle.id}`}>
                    {loadingVehicleId === vehicle.id ? <Spinner /> : 'Edit'}
                  </Button>
                  <Link
                    to={`/jobs/new?customerId=${customer.id}&vehicleId=${vehicle.id}`}
                    className="font-sans text-[12px] font-semibold text-accent-primary"
                    data-testid={`new-job-for-vehicle-${vehicle.id}`}
                  >
                    New job
                  </Link>
                </div>
              </div>
            ))}
          </div>
        )}
      </div>

      <div className="customer-panel">
        <div className="customer-panel-heading">
          <h2>Job history</h2><small>{jobsHistory.totalJobCount} jobs</small>
        </div>
        {jobsHistory.recentJobs.length === 0 ? (
          <div className="p-8 text-center font-sans text-[13px] text-text-muted-1" data-testid="jobs-history-empty">
            No jobs yet for this customer.
          </div>
        ) : (
          jobsHistory.recentJobs.map((job) => (
            <Link
              key={job.jobId}
              to={`/jobs/${job.jobId}`}
              className="customer-history-row"
            >
              <div className="customer-history-number">{job.jobNumber}</div>
              <div className="customer-history-vehicle">{job.vehiclePlate ?? '—'}<span className="customer-history-date">{new Date(job.openedAt).toLocaleDateString('en-US', { month: 'short', day: 'numeric', year: 'numeric' })}</span></div>
              <div className="customer-history-status">
                {JOB_STATUS_LABELS[job.status] ?? job.status}
              </div>
            </Link>
          ))
        )}
        {jobsHistory.moreAvailable ? <p className="px-4 py-3 text-[11px] text-text-muted-3">Showing the {jobsHistory.recentJobs.length} most recent jobs.</p> : null}
      </div>
      </div>
      {customer.notes ? <section className="customer-panel customer-detail-notes"><h2>CUSTOMER NOTES</h2><p>{customer.notes}</p></section> : null}

      <CustomerFormModal
        open={isEditOpen}
        onOpenChange={setIsEditOpen}
        customer={customer}
        onSaved={() => load()}
      />
      <VehicleFormModal
        open={isAddVehicleOpen}
        onOpenChange={setIsAddVehicleOpen}
        customerId={customer.id}
        vehicle={editingVehicle}
        onSaved={() => load()}
      />
    </div>
  );
}
