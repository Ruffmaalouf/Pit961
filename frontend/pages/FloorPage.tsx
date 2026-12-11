import { useCallback, useEffect, useState, type CSSProperties } from 'react';
import { Link } from 'react-router-dom';
import { Spinner } from '@/components/ui/spinner';
import { KineticWheel } from '@/components/kinetic-wheel';
import * as jobsApi from '@/features/jobs/api';
import { useCrumb } from '@/hooks/useCrumb';
import { canManageJobs } from '@/lib/permissions';
import { ApiError } from '@/services/apiClient';
import { useAuthStore } from '@/stores/authStore';
import { useGarageCurrency } from '@/stores/garageStore';
import { JOB_STATUS_LABELS, type FloorBoardColumnDto } from '@/types/api';
import { FloorShopHall, floorJobColor, isPastPromise, type FloorJob } from './floor/FloorShopHall';
import './floor/floor.css';

const displayTime = (value: string) => new Date(value).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });

/** Prototype Floor control, backed by the real job board. Unknown business metrics stay unknown. */
export function FloorPage() {
  useCrumb('FLOOR CONTROL');
  const currency = useGarageCurrency();
  const canCheckIn = canManageJobs(useAuthStore((state) => state.user?.role));
  const [columns, setColumns] = useState<FloorBoardColumnDto[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [updatedAt, setUpdatedAt] = useState(() => new Date());
  const [showPromises, setShowPromises] = useState(false);
  const load = useCallback(() => {
    setError(null);
    jobsApi.getFloorBoard()
      .then((response) => { setColumns(response.columns); setUpdatedAt(new Date()); })
      .catch((err) => {
        setError(err instanceof ApiError ? err.title : 'Something went wrong. Please try again.');
        setColumns(null);
      });
  }, []);
  useEffect(() => { load(); }, [load]);

  const jobs: FloorJob[] = (columns ?? []).flatMap((column) => column.cards.map((card) => ({ ...card, status: column.status })));
  const lateJobs = jobs.filter((job) => isPastPromise(job, updatedAt));
  const awaitingApproval = jobs.filter((job) => job.status === 'awaiting_approval');
  const promisedToday = jobs.filter((job) => job.promisedAt && new Date(job.promisedAt).toDateString() === updatedAt.toDateString());
  const promises = [...jobs.filter((job) => job.promisedAt)].sort((a, b) => Date.parse(a.promisedAt!) - Date.parse(b.promisedAt!));
  const actionJobs = [...jobs].filter((job) => isPastPromise(job, updatedAt) || job.customerWaiting || job.status === 'awaiting_approval' || job.status === 'estimate_pending')
    .sort((a, b) => Number(isPastPromise(b, updatedAt)) - Number(isPastPromise(a, updatedAt)) || Number(b.customerWaiting) - Number(a.customerWaiting));
  const technicianIds = [...new Set(jobs.filter((job) => job.primaryMechanicId).map((job) => job.primaryMechanicId!))];
  const unassigned = jobs.filter((job) => !job.primaryMechanicId);
  const countValue = (value: number) => columns ? String(value) : '—';
  const meters = [
    { label: 'ON SITE', value: countValue(jobs.length), note: 'open jobs on the floor', color: '#58a6c8', ratio: null },
    { label: 'AT RISK', value: countValue(lateJobs.length), note: 'past promise time', color: '#d1564c', ratio: jobs.length ? lateJobs.length / jobs.length : 0 },
    { label: 'BLOCKED', value: countValue(awaitingApproval.length), note: 'awaiting approval', color: '#c98a2f', ratio: jobs.length ? awaitingApproval.length / jobs.length : 0 },
    { label: 'THROUGHPUT', value: '—', note: 'delivery history not available', color: '#59a97a', ratio: null },
    { label: 'BILLED', value: '—', note: 'daily billing totals not available yet', color: '#e6e9ea', ratio: null },
    { label: 'LABOR SOLD', value: '—', note: 'time tracking not available yet', color: '#8b7bd6', ratio: null },
  ];

  return (
    <div data-testid="floor-page" className="floor-control">
      <div className="floor-opening">
      <div className="floor-title-row"><div><h1>Floor control</h1><p className="floor-overline floor-date-line">{updatedAt.toLocaleDateString('en-GB', { weekday: 'short', day: '2-digit', month: 'short' }).toUpperCase()} · {columns ? `${jobs.length} OPEN JOBS · ${promisedToday.length} PROMISED TODAY · ${lateJobs.length} AT RISK` : error ? 'FLOOR UNAVAILABLE' : 'LOADING FLOOR'}</p></div><div className="floor-toolbar">{canCheckIn && <Link to="/jobs/new" className="floor-button floor-button-primary" data-testid="check-in-vehicle-button">Check in vehicle</Link>}<button className="floor-button" onClick={() => setShowPromises((value) => !value)} aria-expanded={showPromises} aria-controls="floor-promise-clock">Promise clock</button></div></div>
        <div className="floor-hero-art"><KineticWheel /></div>
      </div>
      <div className="floor-meters" aria-label="Floor metrics">{meters.map((meter) => <div className="floor-meter" key={meter.label} style={{ '--meter-color': meter.color } as CSSProperties}><div className="floor-overline">{meter.label}</div><div className="floor-meter-value">{meter.value}</div><div className={`floor-meter-track${meter.ratio === null ? ' floor-meter-unknown' : ''}`} aria-hidden="true"><span style={{ width: `${(meter.ratio ?? 0) * 100}%` }} /></div><div className="floor-meter-note">{meter.note}</div></div>)}</div>
      {columns === null && !error && <div className="floor-notice" data-testid="floor-loading"><Spinner /><span>Loading floor…</span></div>}
      {error && <div className="floor-notice floor-notice-error" data-testid="floor-error"><span role="alert">{error}</span><button className="floor-button" onClick={load}>Try again</button></div>}
      {/* No hall while the board failed to load: it would read as loading forever (or as an empty floor). */}
      {!error && <FloorShopHall jobs={jobs} now={updatedAt} loading={columns === null} />}
      {columns && jobs.length === 0 && <div className="floor-empty-strip" data-testid="floor-empty"><div><strong>The floor is ready.</strong><span>No open jobs on the floor yet.</span></div>{canCheckIn && <Link to="/jobs/new">Check in the first vehicle <span aria-hidden="true">↗</span></Link>}</div>}
      {showPromises && <section className="floor-panel floor-promises" id="floor-promise-clock" aria-label="Promise clock"><div className="floor-panel-heading"><h2>Promise clock</h2><span className="floor-overline">EARLIEST PROMISE FIRST</span></div>{promises.length ? promises.map((job) => <Link className="floor-promise-row" key={job.jobId} to={`/jobs/${job.jobId}`}><time dateTime={job.promisedAt!} className={isPastPromise(job, updatedAt) ? 'floor-late' : ''}>{new Date(job.promisedAt!).toLocaleDateString([], { day: 'numeric', month: 'short' })} · {displayTime(job.promisedAt!)}</time><span>{job.vehicleDisplay}</span><span>{job.jobNumber}</span><span>{JOB_STATUS_LABELS[job.status] ?? job.status}</span></Link>) : <p className="floor-muted-note">No promise times have been set. Add one from a job’s intake details.</p>}</section>}

      <div className="floor-operations-grid">
        <section className="floor-panel floor-actions"><div className="floor-panel-heading"><h2>Act now</h2><span className="floor-overline">PROMISES · WAITING · APPROVALS</span></div><div className="floor-action-list">{actionJobs.length ? actionJobs.slice(0, 5).map((job) => {
          const late = isPastPromise(job, updatedAt);
          return <Link className="floor-action" key={job.jobId} to={`/jobs/${job.jobId}`} style={{ '--job-color': floorJobColor(job, updatedAt) } as CSSProperties}><span className="floor-action-stripe" aria-hidden="true" /><div className="floor-action-copy"><strong>{job.vehicleDisplay}</strong><span>{job.customerDisplayName} · {late ? `Promised ${displayTime(job.promisedAt!)}` : job.customerWaiting ? 'Customer waiting' : JOB_STATUS_LABELS[job.status]}</span></div><div className="floor-action-reference"><strong>{job.jobNumber}</strong><span className="floor-overline">{late ? 'PAST PROMISE' : job.customerWaiting ? 'WAITING' : job.status === 'estimate_pending' ? 'ESTIMATE' : 'APPROVAL'}</span></div><span className="floor-action-link">{job.status === 'estimate_pending' ? 'Quote' : 'Review'} <span aria-hidden="true">↗</span></span></Link>;
        }) : <div className="floor-quiet-state"><span className="floor-quiet-icon" aria-hidden="true">✓</span><strong>{columns ? 'Nothing needs attention right now' : 'Your next actions will appear here'}</strong><p>Late promises, waiting customers and approvals stay together here.</p></div>}</div>{actionJobs.length > 5 && <a className="floor-more-link" href="#floor-status-board">View all {actionJobs.length} jobs needing attention <span aria-hidden="true">↓</span></a>}</section>
        <section className="floor-panel floor-cash"><div className="floor-panel-heading"><h2>Cash today</h2><span className="floor-overline">{currency}</span></div><div className="floor-cash-chart" aria-label="Daily cash chart not available yet">{Array.from({ length: 12 }, (_, index) => <span className="floor-cash-baseline" key={index} aria-hidden="true" />)}<span className="floor-cash-unavailable">Daily cash totals not available yet</span></div><div className="floor-cash-axis" aria-hidden="true"><span>08</span><span>12</span><span>NOW</span><span>19</span></div><dl className="floor-cash-totals"><div><dt>Billed</dt><dd>—</dd></div><div><dt>Collected</dt><dd className="floor-positive">—</dd></div><div><dt>Uncollected on floor</dt><dd className="floor-late">—</dd></div><div><dt>Gross profit</dt><dd>—</dd></div></dl><p className="floor-cash-footnote">Daily billing and collection totals are not available here yet.</p></section>
      </div>

      <section className="floor-panel floor-technicians"><div className="floor-panel-heading"><div className="floor-heading-pair"><h2>Technician lanes</h2><span className="floor-overline">CURRENT ASSIGNMENTS</span></div><span className="floor-overline">TIME TRACKING NOT AVAILABLE YET</span></div><div className="floor-technician-list">{technicianIds.map((mechanicId) => {
        const assigned = jobs.filter((job) => job.primaryMechanicId === mechanicId);
        const name = assigned[0].primaryMechanicName ?? 'Assigned technician';
        return <div className="floor-technician" key={mechanicId}><div className="floor-technician-name"><span className="floor-avatar">{name.split(' ').map((part) => part[0]).slice(0, 2).join('')}</span><div><strong>{name}</strong><span>{assigned.length} assigned job{assigned.length === 1 ? '' : 's'}</span></div></div><div className="floor-lane-track">{assigned.map((job) => <Link key={job.jobId} to={`/jobs/${job.jobId}`} className="floor-lane-job" style={{ '--job-color': floorJobColor(job, updatedAt) } as CSSProperties} title={`${job.vehicleDisplay} · ${JOB_STATUS_LABELS[job.status]}`}>{job.vehicleDisplay.split(' · ')[0]}</Link>)}</div><span className="floor-lane-total">{assigned.length}<small>JOBS</small></span></div>;
      })}{(unassigned.length > 0 || technicianIds.length === 0) && <div className="floor-technician"><div className="floor-technician-name"><span className="floor-avatar">—</span><div><strong>Unassigned</strong><span>{unassigned.length ? 'Choose a technician' : 'No assignments yet'}</span></div></div><div className="floor-lane-track floor-lane-unassigned">{unassigned.length ? unassigned.slice(0, 5).map((job) => <Link className="floor-lane-job" key={job.jobId} to={`/jobs/${job.jobId}`} style={{ '--job-color': '#7c858c' } as CSSProperties}>{job.vehicleDisplay.split(' · ')[0]}</Link>) : <span>Assign a technician from a job’s intake details</span>}</div><span className="floor-lane-total">{columns ? unassigned.length : '—'}<small>JOBS</small></span></div>}</div></section>

      {columns && jobs.length > 0 && <section className="floor-panel floor-stage-panel" id="floor-status-board" data-testid="floor-board"><div className="floor-panel-heading"><h2>Jobs by stage</h2><div className="floor-heading-pair"><span className="floor-overline">UPDATED {displayTime(updatedAt.toISOString())}</span><button className="floor-refresh" onClick={load}>Refresh <span aria-hidden="true">↻</span></button></div></div><div className="floor-stage-board">{columns.map((column) => <div className="floor-stage" key={column.status} data-testid={`floor-column-${column.status}`}><div className="floor-stage-title"><span>{JOB_STATUS_LABELS[column.status] ?? column.status}</span><span>{column.cards.length}</span></div>{column.cards.length ? column.cards.map((card) => <Link className="floor-stage-card" key={card.jobId} to={`/jobs/${card.jobId}`} data-testid={`floor-card-${card.jobId}`}><div><strong>{card.jobNumber}</strong>{card.customerWaiting && <span className="floor-waiting">Waiting</span>}</div><b>{card.vehicleDisplay}</b><span>{card.customerDisplayName}</span>{card.primaryMechanicName && <small>{card.primaryMechanicName}</small>}</Link>) : <p className="floor-stage-empty">Empty</p>}</div>)}</div></section>}
    </div>
  );
}
