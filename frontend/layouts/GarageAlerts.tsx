import { useEffect, useState } from 'react';
import { Link } from 'react-router-dom';
import { Modal, ModalContent } from '@/components/ui/modal';
import { getFloorBoard } from '@/features/jobs/api';
import type { FloorBoardCardDto } from '@/types/api';

export function GarageAlerts({ open, onOpenChange }: { open: boolean; onOpenChange: (open: boolean) => void }) {
  const [items, setItems] = useState<(FloorBoardCardDto & { reason: string })[] | null>(null);
  const [error, setError] = useState(false);
  useEffect(() => {
    if (!open) return;
    const controller = new AbortController();
    setItems(null); setError(false);
    getFloorBoard(controller.signal).then(board => {
      if (controller.signal.aborted) return;
      const now = Date.now();
      setItems(board.columns.flatMap(column => column.cards.flatMap(card => {
        const overdue = card.promisedAt && new Date(card.promisedAt).getTime() < now
          && !['completed', 'invoiced', 'closed'].includes(column.status);
        const reason = overdue ? 'Past promise time' : column.status === 'awaiting_approval' ? 'Awaiting approval' : card.customerWaiting ? 'Customer waiting' : null;
        return reason ? [{ ...card, reason }] : [];
      })));
    }).catch(() => { if (!controller.signal.aborted) setError(true); });
    return () => controller.abort();
  }, [open]);
  return <Modal open={open} onOpenChange={onOpenChange}>
    <ModalContent title="Needs attention" description="Current open jobs with a missed promise, pending approval or waiting customer.">
      {error ? <p className="command-message">Could not load alerts. Close and try again.</p> : !items ? <p className="command-message">Checking the floor…</p> : !items.length ? <p className="command-message">No jobs need attention right now.</p> : items.map(job => <Link className="command-result" key={job.jobId} to={`/jobs/${job.jobId}`} onClick={() => onOpenChange(false)}><span><strong>{job.vehicleDisplay}</strong><small>{job.jobNumber} · {job.customerDisplayName}</small></span><em>{job.reason}</em></Link>)}
    </ModalContent>
  </Modal>;
}
