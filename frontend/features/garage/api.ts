import { GARAGE_ENDPOINTS, apiClient } from '@/services/apiClient';
import { useGarageStore } from '@/stores/garageStore';
import type { GarageProfileDto } from '@/types/api';

export function getGarageProfile(signal?: AbortSignal): Promise<GarageProfileDto> {
  return apiClient.get<GarageProfileDto>(GARAGE_ENDPOINTS.profile, { auth: true, signal });
}

/** Bounded retry: one initial try plus these waits (ms) before giving up for now. */
export const PROFILE_RETRY_DELAYS_MS = [400, 1200, 3000];

let loadSeq = 0;
let inFlight = false;

const wait = (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms));

/**
 * Loads the garage profile into the store. Never rejects and never blocks
 * rendering. A failed load is retried a bounded number of times with backoff;
 * if it still fails the store stays UNLOADED (profile === null) so a later call
 * (the shell retries on navigation) tries again — the USD fallback is only a
 * display default, never recorded as a loaded profile. Only the newest call may
 * write, so a response that arrives after a logout (or a newer load) is ignored.
 * A call while another load is still in flight is a no-op.
 */
export async function loadGarageProfile(): Promise<void> {
  if (inFlight) return;
  const seq = ++loadSeq;
  inFlight = true;
  try {
    for (let attempt = 0; attempt <= PROFILE_RETRY_DELAYS_MS.length; attempt++) {
      if (seq !== loadSeq) return;
      try {
        const profile = await getGarageProfile();
        if (seq === loadSeq) useGarageStore.getState().setProfile(profile);
        return;
      } catch {
        if (attempt === PROFILE_RETRY_DELAYS_MS.length) return;
        await wait(PROFILE_RETRY_DELAYS_MS[attempt]);
      }
    }
  } finally {
    if (seq === loadSeq) inFlight = false;
  }
}

/** Invalidates any in-flight load and returns the store to its fallback state. */
export function resetGarageProfile(): void {
  loadSeq += 1;
  inFlight = false;
  useGarageStore.getState().reset();
}
