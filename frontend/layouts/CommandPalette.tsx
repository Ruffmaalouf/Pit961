import { useEffect, useState } from 'react';
import { Link } from 'react-router-dom';
import { Modal, ModalContent } from '@/components/ui/modal';
import { searchCustomers } from '@/features/customers/api';
import { getFloorBoard } from '@/features/jobs/api';
import { canManageJobs, canViewCustomers } from '@/lib/permissions';
import { useAuthStore } from '@/stores/authStore';
import { JOB_STATUS_LABELS, type CustomerListItemDto, type FloorBoardCardDto } from '@/types/api';

type SearchJob = FloorBoardCardDto & { status: string };

/** Searches only the current garage, through the existing authenticated endpoints. */
export function CommandPalette({ open, onOpenChange }: { open: boolean; onOpenChange: (open: boolean) => void }) {
  const [query, setQuery] = useState('');
  const [customers, setCustomers] = useState<CustomerListItemDto[]>([]);
  const [jobs, setJobs] = useState<SearchJob[]>([]);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState(false);
  const role = useAuthStore((state) => state.user?.role);
  // Technicians never call customer endpoints (D4): they search the open jobs they can see.
  const showCustomers = canViewCustomers(role);
  const showCheckIn = canManageJobs(role);

  useEffect(() => {
    if (!open) { setQuery(''); return; }
    const controller = new AbortController();
    setLoading(true);
    setError(false);
    const timeout = window.setTimeout(() => {
      Promise.all([
        showCustomers
          ? searchCustomers({ search: query.trim(), pageSize: 8, signal: controller.signal })
          : Promise.resolve({ items: [] as CustomerListItemDto[] }),
        getFloorBoard(controller.signal),
      ]).then(([customerResult, floor]) => {
        if (controller.signal.aborted) return;
        setCustomers(customerResult.items);
        setJobs(floor.columns.flatMap(column => column.cards.map(card => ({ ...card, status: column.status }))));
      }).catch(() => {
        if (!controller.signal.aborted) { setError(true); setCustomers([]); setJobs([]); }
      }).finally(() => { if (!controller.signal.aborted) setLoading(false); });
    }, 180);
    return () => { controller.abort(); window.clearTimeout(timeout); };
  }, [open, query, showCustomers]);

  const needle = query.trim().toLowerCase();
  const matchingJobs = jobs.filter(job => `${job.jobNumber} ${job.vehicleDisplay} ${job.customerDisplayName}`.toLowerCase().includes(needle)).slice(0, 6);
  const close = () => onOpenChange(false);
  return (
    <Modal open={open} onOpenChange={onOpenChange}>
      <ModalContent title="Jump to…" description={showCustomers ? 'Search customers, or find an open job by number, vehicle or plate.' : 'Find an open job by number or vehicle.'} className="command-dialog">
        <input autoFocus aria-label="Search customers and open jobs" placeholder="Customer, plate, vehicle or job number…" value={query} onChange={e => setQuery(e.target.value)} className="command-input" />
        <div className="command-shortcuts">
          {showCheckIn && <Link to="/jobs/new" onClick={close}><span>+</span> Check in vehicle <kbd>↗</kbd></Link>}
          {showCustomers && <Link to="/customers" onClick={close}><span>↗</span> Customers & vehicles <kbd>↗</kbd></Link>}
          <Link to="/floor" onClick={close}><span>≡</span> Floor control <kbd>↗</kbd></Link>
        </div>
        <div aria-live="polite" className="command-results">
          {loading ? <p className="command-message">Searching your garage…</p> : error ? <p className="command-message">Search is unavailable. Close and try again.</p> : <>
            {matchingJobs.length > 0 && <div className="command-group-label">OPEN JOBS</div>}
            {matchingJobs.map(job => <Link key={job.jobId} to={`/jobs/${job.jobId}`} onClick={close} className="command-result"><span><strong>{job.vehicleDisplay}</strong><small>{job.jobNumber} · {job.customerDisplayName}</small></span><em>{JOB_STATUS_LABELS[job.status] ?? job.status}</em></Link>)}
            {customers.length > 0 && <div className="command-group-label">CUSTOMERS</div>}
            {customers.map(customer => <Link key={customer.id} to={`/customers/${customer.id}`} onClick={close} className="command-result"><span><strong>{customer.firstName} {customer.lastName}</strong><small>{customer.phone}</small></span><em>{customer.vehicleCount} vehicles</em></Link>)}
            {!matchingJobs.length && !customers.length && <p className="command-message">No matching customers or open jobs.</p>}
          </>}
        </div>
      </ModalContent>
    </Modal>
  );
}
