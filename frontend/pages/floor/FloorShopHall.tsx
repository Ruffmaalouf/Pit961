import { useState, type CSSProperties } from 'react';
import { Link } from 'react-router-dom';
import './cinematic-hall.css';
import { JOB_STATUS_LABELS, type FloorBoardCardDto } from '@/types/api';

export type FloorJob = FloorBoardCardDto & { status: string };
export function isPastPromise(job: FloorJob, now: Date) {
  return Boolean(job.promisedAt && Date.parse(job.promisedAt) < now.getTime() && !['completed', 'invoiced', 'closed'].includes(job.status));
}
export function floorJobColor(job: FloorJob, now: Date) {
  if (isPastPromise(job, now)) return '#d1564c';
  if (job.status === 'awaiting_approval' || job.status === 'estimate_pending') return '#c98a2f';
  if (job.status === 'completed' || job.status === 'invoiced') return '#8b7bd6';
  if (job.status === 'in_progress') return '#58a6c8';
  return '#7c858c';
}

/** Rendered environment is illustrative; positions are a paginated job view, never persisted bays. */
export function FloorShopHall({ jobs, now, loading }: { jobs: FloorJob[]; now: Date; loading: boolean }) {
  const [page, setPage] = useState(0);
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [previewLifts, setPreviewLifts] = useState(false);
  const isPreview = previewLifts && !loading && jobs.length === 0;
  const pageCount = Math.max(1, Math.ceil(jobs.length / 3));
  const currentPage = Math.min(page, pageCount - 1);
  const visibleJobs = jobs.slice(currentPage * 3, currentPage * 3 + 3);
  const selected = visibleJobs.find(job => job.jobId === selectedId) ?? visibleJobs[0];
  return <section className="floor-shop-hall cinematic-hall" aria-label="Shop hall">
    <div className="floor-hall-heading"><div><h2>Shop hall</h2><span className="floor-overline">JOB POSITIONS · PHYSICAL BAYS NOT ASSIGNED</span></div>{!loading && jobs.length === 0 ? <button className="floor-button hall-preview-button" aria-pressed={isPreview} onClick={() => setPreviewLifts(value => !value)}>{isPreview ? 'Return to live floor' : 'Preview occupied lifts'}</button> : <span className="hall-view-label">FIXED VIEW / 01</span>}</div>
    <div className="hall-workspace">
      <div className="hall-render">
        <div className="hall-scene">
          <img src="/images/shop-hall-v1.png" alt="" className="hall-backdrop" />
          {Array.from({length:3}, (_, index) => <div key={index} className={`hall-lift-layer hall-lift-layer-${index}`} data-testid={`hall-lift-${index}`} data-state={visibleJobs[index] || isPreview ? 'raised' : 'lowered'} aria-hidden="true">
            {(visibleJobs[index] || isPreview) && <img src="/images/shop-hall-occupied-v1.png" alt="" className="hall-occupied-art" />}
          </div>)}
          {visibleJobs.map((job, index) => <button key={job.jobId} className={`hall-car-hitbox hall-car-hitbox-${index}`} onClick={() => setSelectedId(job.jobId)} aria-label={`Inspect vehicle for ${job.jobNumber}`} aria-pressed={selected?.jobId === job.jobId} aria-controls="hall-job-detail" />)}
          <span className={`hall-scene-note${isPreview ? ' hall-preview-note' : ''}`}>{isPreview ? 'VISUAL PREVIEW · NOT LIVE OCCUPANCY' : 'ILLUSTRATIVE VEHICLES & LIFT HEIGHT · LIVE JOB DATA'}</span>
        </div>
        <div className="hall-hotspots">
          {Array.from({ length: 3 }, (_, index) => {
            const job = visibleJobs[index];
            return <div className={`hall-anchor hall-anchor-${index}`} key={job?.jobId ?? index}>
              {job ? <button className="hall-job-marker" aria-pressed={selected?.jobId === job.jobId}
                onClick={() => setSelectedId(job.jobId)} aria-controls="hall-job-detail"
                style={{ '--job-color': floorJobColor(job, now) } as CSSProperties}
                aria-label={`${job.jobNumber}: ${job.vehicleDisplay}, ${JOB_STATUS_LABELS[job.status] ?? job.status}`}>
                <span className="hall-marker-number">{String(currentPage * 3 + index + 1).padStart(2, '0')}</span>
                <span><strong>{job.vehicleDisplay.replace(/^\d{4}\s+/, '')}</strong><small>{job.jobNumber} · {JOB_STATUS_LABELS[job.status] ?? job.status}</small></span>
                <span aria-hidden="true">↗</span>
              </button> : <div className="hall-vacant">{loading ? 'LOADING…' : isPreview ? 'PREVIEW · LIFT RAISED' : 'NO JOB ASSIGNED'}</div>}
            </div>;
          })}
        </div>
      </div>
      <aside className="hall-inspector" id="hall-job-detail" aria-label="Selected job" aria-live="polite">
        {selected ? <>
          <span className="floor-overline">SELECTED JOB / {selected.jobNumber}</span>
          <h3>{selected.vehicleDisplay}</h3>
          <span className="hall-status" style={{ '--job-color': floorJobColor(selected, now) } as CSSProperties}>{isPastPromise(selected, now) ? 'PAST PROMISE · ' : ''}{JOB_STATUS_LABELS[selected.status] ?? selected.status}</span>
          <dl><div><dt>Customer</dt><dd>{selected.customerDisplayName}</dd></div>
          <div><dt>Technician</dt><dd>{selected.primaryMechanicName ?? 'Not assigned'}</dd></div>
          <div><dt>Promised</dt><dd>{selected.promisedAt ? new Date(selected.promisedAt).toLocaleString([], {dateStyle:'medium', timeStyle:'short'}) : 'Not set'}</dd></div></dl>
          {selected.customerWaiting && <p className="hall-waiting">Customer is waiting</p>}
          <Link className="floor-button floor-button-primary" to={`/jobs/${selected.jobId}`}>View job <span aria-hidden="true">↗</span></Link>
        </> : <><span className="floor-overline">{isPreview ? 'VISUAL PREVIEW ONLY' : 'WORKSPACE READY'}</span><h3>{loading ? 'Loading jobs…' : isPreview ? 'Cars up. Lifts raised.' : 'Room for what’s next.'}</h3><p>{isPreview ? 'This previews the occupied artwork only. No jobs or bay assignments have been created.' : 'Open jobs appear here after check-in. Select a vehicle or marker to inspect the job.'}</p></>}
        <p className="hall-disclaimer">Illustrative vehicle models, not exact customer cars. Occupied positions show raised lifts; empty positions show lowered lifts. Physical bay assignment and lift telemetry are not recorded.</p>
      </aside>
    </div>
    <div className="floor-hall-pagination"><span>{jobs.length ? `Jobs ${currentPage * 3 + 1}–${Math.min((currentPage + 1) * 3, jobs.length)} of ${jobs.length}` : 'No open jobs'} · Select a job to inspect</span><div><button onClick={() => setPage(currentPage - 1)} disabled={currentPage === 0} aria-label="Previous job positions">←</button><button onClick={() => setPage(currentPage + 1)} disabled={currentPage === pageCount - 1} aria-label="Next job positions">→</button></div></div>
  </section>;
}
