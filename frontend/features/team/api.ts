import { USER_ENDPOINTS, apiClient } from '@/services/apiClient';
import type { MechanicDto } from '@/types/api';

/** Active mechanics of the caller's garage, sorted by name. Readable by every garage role. */
export function listMechanics(signal?: AbortSignal): Promise<MechanicDto[]> {
  return apiClient.get<MechanicDto[]>(USER_ENDPOINTS.mechanics, { auth: true, signal });
}
