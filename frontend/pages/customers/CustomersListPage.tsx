import { useEffect, useState } from 'react';
import { Link, useNavigate } from 'react-router-dom';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Spinner } from '@/components/ui/spinner';
import { KineticWheel } from '@/components/kinetic-wheel';
import { CustomerFormModal } from '@/features/customers/CustomerFormModal';
import * as customersApi from '@/features/customers/api';
import { useCrumb } from '@/hooks/useCrumb';
import { ApiError } from '@/services/apiClient';
import type { CustomerDetailResponse, CustomerListItemDto } from '@/types/api';
import './customers.css';

const PAGE_SIZE = 25;

function initials(item: CustomerListItemDto): string {
  return ((item.firstName.trim()[0] ?? '') + ((item.lastName ?? '').trim()[0] ?? '')).toUpperCase() || '?';
}

function money(value: number, currency: string): string {
  return new Intl.NumberFormat('en-US', { style: 'currency', currency, maximumFractionDigits: 2 }).format(value);
}

export function CustomersListPage() {
  useCrumb('CUSTOMERS & VEHICLES');
  const navigate = useNavigate();
  const [items, setItems] = useState<CustomerListItemDto[] | null>(null);
  const [details, setDetails] = useState<Record<string, CustomerDetailResponse>>({});
  const [totalCount, setTotalCount] = useState(0);
  const [search, setSearch] = useState('');
  const [page, setPage] = useState(1);
  const [retry, setRetry] = useState(0);
  const [error, setError] = useState<string | null>(null);
  const [isFormOpen, setIsFormOpen] = useState(false);

  useEffect(() => {
    const controller = new AbortController();
    setError(null);
    setItems(null);
    setDetails({});
    const timer = window.setTimeout(async () => {
      try {
        const response = await customersApi.searchCustomers({
          search: search.trim() || undefined, page, pageSize: PAGE_SIZE, signal: controller.signal,
        });
        if (controller.signal.aborted) return;
        setItems(response.items);
        setTotalCount(response.totalCount);
        // Enrich this page with bounded concurrency. An unavailable account
        // must never appear to have a zero balance or an empty history.
        let next = 0;
        await Promise.all(Array.from({ length: Math.min(4, response.items.length) }, async () => {
          while (!controller.signal.aborted && next < response.items.length) {
            const item = response.items[next++];
            try {
              const detail = await customersApi.getCustomerDetail(item.id, controller.signal);
              if (!controller.signal.aborted && detail) setDetails((current) => ({ ...current, [item.id]: detail }));
            } catch {
              // The directory remains usable if optional account details fail.
            }
          }
        }));
      } catch (err) {
        if (controller.signal.aborted) return;
        setError(err instanceof ApiError ? err.title : 'Something went wrong. Please try again.');
        setItems([]);
      }
    }, search ? 250 : 0);
    return () => { window.clearTimeout(timer); controller.abort(); };
  }, [search, page, retry]);

  const vehicleCount = items?.reduce((total, item) => total + item.vehicleCount, 0) ?? 0;
  const allOnFile = !search.trim() && items !== null && items.length === totalCount;
  const allDetails = !!items?.length && items.every((item) => details[item.id]);
  const currencies = new Set(Object.values(details).map((detail) => detail.balanceSummary.currency));
  const balanceAvailable = allDetails && currencies.size === 1;
  const balance = Object.values(details).reduce((total, detail) => total + detail.balanceSummary.outstandingBalance, 0);
  const balanceCurrency = Object.values(details)[0]?.balanceSummary.currency ?? 'USD';
  const pageCount = Math.max(1, Math.ceil(totalCount / PAGE_SIZE));

  return (
    <div className="customer-page">
      <div className="customer-hero">
      <div className="customer-page-heading">
        <div>
          <div className="customer-chapter"><span aria-hidden="true">///</span> THE GARAGE DIRECTORY</div>
          <h1>Customers <span>&amp; vehicles</span></h1>
          <p className="customer-page-subtitle">
            {items === null ? 'LOADING CUSTOMER FILES…' : error ? 'CUSTOMER FILES UNAVAILABLE' :
              allOnFile ? `${totalCount} CUSTOMERS · ${vehicleCount} VEHICLES ON FILE` :
                `${totalCount} ${search.trim() ? 'MATCHING CUSTOMERS' : 'CUSTOMERS ON FILE'} · ${items.length} SHOWN`}
          </p>
        </div>
        <Button className="h-9 rounded-lg" onClick={() => setIsFormOpen(true)} data-testid="new-customer-button"><svg width="14" height="14" viewBox="0 0 20 20" fill="none" stroke="currentColor" strokeWidth="1.8" aria-hidden="true"><path d="M10 4v12M4 10h12" /></svg>New customer</Button>
      </div>
      <div className="customer-hero-sculpture"><KineticWheel /><span className="customer-sculpture-caption" aria-hidden="true">BUILT AROUND THE DRIVE.</span></div>
      </div>

      <div className="customer-kpis" aria-label="Customer overview">
        <div className="customer-kpi"><span>{search.trim() ? 'MATCHING CUSTOMERS' : 'CUSTOMERS'}</span><strong>{items === null || error ? '—' : totalCount}</strong><small>{search.trim() ? 'matching your search' : 'on file'}</small></div>
        <div className="customer-kpi"><span>VEHICLES</span><strong>{items === null || error ? '—' : vehicleCount}</strong><small>{allOnFile ? 'registered' : 'for customers shown'}</small></div>
        <div className="customer-kpi customer-kpi-amber"><span>BALANCE DUE</span><strong>{balanceAvailable ? money(balance, balanceCurrency) : '—'}</strong><small>{balanceAvailable ? (allOnFile ? 'across customer accounts' : 'for customers shown') : 'awaiting account balances'}</small></div>
        <div className="customer-kpi customer-kpi-green"><span>REPEAT RATE</span><strong>—</strong><small>repeat-visit reporting unavailable</small></div>
      </div>

      <div className="customer-list-toolbar">
        <div className="customer-search-wrap">
          <svg viewBox="0 0 20 20" aria-hidden="true"><circle cx="8.5" cy="8.5" r="5.5" /><path d="m13 13 4 4" /></svg>
          <Input aria-label="Search customers" placeholder="Search name, phone or email" value={search}
            onChange={(event) => { setSearch(event.target.value); setPage(1); }} data-testid="customer-search-input" />
        </div>
        <span className="customer-results-note">CUSTOMER DIRECTORY</span>
      </div>

      <div className="customer-directory">
        {items === null ? (
          <div className="customer-state" data-testid="customers-loading"><Spinner /><span>Loading customers…</span></div>
        ) : error ? (
          <div className="customer-state customer-state-error" data-testid="customers-error"><p>{error}</p><Button variant="outline" size="sm" onClick={() => setRetry((value) => value + 1)}>Try again</Button></div>
        ) : items.length === 0 ? (
          <div className="customer-state" data-testid="customers-empty"><p>{search ? 'No customers match your search.' : 'No customers yet. Create the first one to get started.'}</p></div>
        ) : (
          <>
            <div className="customer-directory-labels" aria-hidden="true"><span>CUSTOMER / VEHICLES</span><span>LAST JOB</span><span>HISTORY</span><span>BALANCE</span><span>ACCOUNT</span></div>
            {items.map((item, index) => {
              const detail = details[item.id];
              const vehicle = detail?.vehicles[0];
              const latestJob = detail?.jobsHistory.recentJobs[0];
              const outstanding = detail?.balanceSummary.outstandingBalance;
              const tag = outstanding !== undefined && outstanding > 0 ? 'BALANCE DUE' : item.isFleet ? 'FLEET' : '';
              return (
                <Link key={item.id} to={`/customers/${item.id}`} data-testid={`customer-row-${item.id}`} className="customer-directory-row">
                  <div className="customer-directory-identity">
                    <span className="customer-row-index" aria-hidden="true">{String((page - 1) * PAGE_SIZE + index + 1).padStart(2, '0')}</span>
                    <div className="customer-avatar">{initials(item)}</div>
                    <div className="customer-directory-name"><strong>{item.firstName} {item.lastName ?? ''}</strong>
                      <span><span>{vehicle ? `${vehicle.make} ${vehicle.model} · ${vehicle.plateNumber}` : `${item.vehicleCount} vehicle${item.vehicleCount === 1 ? '' : 's'}`}</span> · {item.phone}</span>
                      {vehicle && item.vehicleCount > 1 ? <small>+{item.vehicleCount - 1} more vehicle{item.vehicleCount > 2 ? 's' : ''}</small> : null}
                    </div>
                  </div>
                  <span className="customer-last-job" title={latestJob ? new Date(latestJob.openedAt).toLocaleString() : 'No job date available'}>{latestJob ? new Date(latestJob.openedAt).toLocaleDateString('en-US', { month: 'short', day: 'numeric' }) : '—'}</span>
                  <span className="customer-job-count">{detail ? `${detail.jobsHistory.totalJobCount} job${detail.jobsHistory.totalJobCount === 1 ? '' : 's'}` : '—'}</span>
                  <span className="customer-row-balance"><span className="sr-only">Balance: </span>{detail ? money(detail.balanceSummary.outstandingBalance, detail.balanceSummary.currency) : '—'}</span>
                  <span className="customer-tag-cell">{tag ? <span className={`customer-account-tag ${tag === 'FLEET' ? 'customer-account-tag-fleet' : ''}`}>{tag}</span> : <span className="customer-muted">—</span>}</span>
                </Link>
              );
            })}
          </>
        )}
      </div>
      {items && !error && totalCount > PAGE_SIZE ? (
        <div className="customer-pagination"><span>Page {page} of {pageCount} · {totalCount} customers</span><div><Button variant="outline" size="sm" disabled={page <= 1} onClick={() => setPage((value) => value - 1)}>Previous</Button><Button variant="outline" size="sm" disabled={page >= pageCount} onClick={() => setPage((value) => value + 1)}>Next</Button></div></div>
      ) : null}
      <CustomerFormModal open={isFormOpen} onOpenChange={setIsFormOpen} onSaved={(customer) => navigate(`/customers/${customer.id}`)} />
    </div>
  );
}
