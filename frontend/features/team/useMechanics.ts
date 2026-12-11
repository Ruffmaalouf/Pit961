import { useCallback, useEffect, useRef, useState } from 'react';
import * as teamApi from '@/features/team/api';
import { ApiError } from '@/services/apiClient';
import type { MechanicDto } from '@/types/api';

export interface MechanicsState {
  /** null while loading (or after a failure). */
  mechanics: MechanicDto[] | null;
  error: string | null;
  reload: () => void;
}

/**
 * Loads the garage's active mechanics once. A failure is reported, never
 * thrown: every consumer (technician selects, name lookups) must keep working
 * without the list.
 */
export function useMechanics(enabled = true): MechanicsState {
  const [mechanics, setMechanics] = useState<MechanicDto[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const seq = useRef(0);

  const reload = useCallback(() => {
    const current = ++seq.current;
    setError(null);
    teamApi
      .listMechanics()
      .then((list) => {
        if (current === seq.current) setMechanics(Array.isArray(list) ? list : []);
      })
      .catch((err) => {
        if (current === seq.current) setError(err instanceof ApiError ? err.title : 'Could not load technicians.');
      });
  }, []);

  useEffect(() => {
    if (!enabled) return undefined;
    reload();
    return () => {
      seq.current += 1;
    };
  }, [reload, enabled]);

  return { mechanics, error, reload };
}

/**
 * Display name for a mechanic id: the active list first, then the signed-in user,
 * then `knownNames` (the job's own `primaryMechanicName` / `secondaryMechanicName`,
 * resolved by the server even for a deactivated user), then a neutral fallback.
 */
export function mechanicName(
  id: string | null,
  mechanics: MechanicDto[] | null,
  currentUser?: { id: string; name: string } | null,
  knownNames?: Readonly<Record<string, string | null | undefined>>,
): string | null {
  if (!id) return null;
  const match = mechanics?.find((m) => m.id === id);
  if (match) return match.name;
  if (currentUser && currentUser.id === id) return currentUser.name;
  const known = knownNames?.[id]?.trim();
  if (known) return known;
  return 'Assigned technician';
}

/** id -> server-resolved name for the mechanics on a job (for `mechanicName`'s fallback). */
export function jobMechanicNames(job: {
  primaryMechanicId: string | null;
  primaryMechanicName?: string | null;
  secondaryMechanicId: string | null;
  secondaryMechanicName?: string | null;
}): Record<string, string | null> {
  const names: Record<string, string | null> = {};
  if (job.primaryMechanicId) names[job.primaryMechanicId] = job.primaryMechanicName ?? null;
  if (job.secondaryMechanicId) names[job.secondaryMechanicId] = job.secondaryMechanicName ?? null;
  return names;
}
