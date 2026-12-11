import { REPAIR_TASK_ENDPOINTS, apiClient } from '@/services/apiClient';
import type {
  CreateRepairTaskRequest,
  RepairTaskDto,
  TransitionRepairTaskStatusRequest,
  UpdateRepairTaskRequest,
} from '@/types/api';

/**
 * Thin transport layer for the P2-WP5 Repair Task endpoints. Status is NEVER a
 * field in a create/update payload — the only way it changes is
 * transitionRepairTaskStatus, which the server re-validates against its own
 * transition table, the caller's role and (for a mechanic) task ownership.
 * Expected failures: 409 (someone else wrote first, or the job is not
 * activated for work items), 400 (invalid transition/field), 403 (role).
 */

export function createRepairTask(request: CreateRepairTaskRequest): Promise<RepairTaskDto> {
  return apiClient.post<RepairTaskDto>(REPAIR_TASK_ENDPOINTS.create, request, { auth: true });
}

export function getRepairTask(id: string, signal?: AbortSignal): Promise<RepairTaskDto> {
  return apiClient.get<RepairTaskDto>(REPAIR_TASK_ENDPOINTS.byId(id), { auth: true, signal });
}

export function listRepairTasksByJob(jobId: string, signal?: AbortSignal): Promise<RepairTaskDto[]> {
  return apiClient.get<RepairTaskDto[]>(REPAIR_TASK_ENDPOINTS.byJob(jobId), { auth: true, signal });
}

export function updateRepairTask(id: string, request: UpdateRepairTaskRequest): Promise<RepairTaskDto> {
  return apiClient.put<RepairTaskDto>(REPAIR_TASK_ENDPOINTS.update(id), request, { auth: true });
}

export function transitionRepairTaskStatus(
  id: string,
  request: TransitionRepairTaskStatusRequest,
): Promise<RepairTaskDto> {
  return apiClient.post<RepairTaskDto>(REPAIR_TASK_ENDPOINTS.transitionStatus(id), request, { auth: true });
}
