import { Select } from '@/components/ui/select';
import type { MechanicDto } from '@/types/api';

/**
 * Native technician picker fed by GET /api/v1/users/mechanics. "Unassigned"
 * maps to null. An already-saved assignment that is no longer in the list
 * (e.g. a deactivated mechanic) stays selectable, so saving a form never
 * silently unassigns it.
 */
export function TechnicianSelect({
  id,
  value,
  onChange,
  mechanics,
  savedId = null,
  disabled,
  'data-testid': testId,
}: {
  id: string;
  /** '' = unassigned. */
  value: string;
  onChange: (value: string) => void;
  mechanics: MechanicDto[] | null;
  /** The assignment currently stored on the server, if any. */
  savedId?: string | null;
  disabled?: boolean;
  'data-testid'?: string;
}) {
  const list = mechanics ?? [];
  const savedMissing = Boolean(savedId) && !list.some((m) => m.id === savedId);
  return (
    <Select id={id} value={value} disabled={disabled} onChange={(e) => onChange(e.target.value)} data-testid={testId}>
      <option value="">Unassigned</option>
      {savedMissing && savedId ? <option value={savedId}>Current technician (not in the active list)</option> : null}
      {list.map((m) => (
        <option key={m.id} value={m.id}>
          {m.name}
        </option>
      ))}
    </Select>
  );
}
