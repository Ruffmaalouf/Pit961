import { JOB_PART_ENDPOINTS, apiClient } from '@/services/apiClient';
import type {
  CreateJobPartRequest,
  JobPartDto,
  TransitionJobPartStatusRequest,
  UpdateJobPartRequest,
} from '@/types/api';

/**
 * Thin transport layer for the P2-WP5 Job Part endpoints. Status and the
 * lifecycle timestamps are NEVER fields in a create/update payload — the only
 * way status changes is transitionJobPartStatus. The server requires a
 * returnReason for "returned" (400 otherwise) and answers 409 when someone
 * else wrote first or the job is not activated for work items.
 */

export function createJobPart(request: CreateJobPartRequest): Promise<JobPartDto> {
  return apiClient.post<JobPartDto>(JOB_PART_ENDPOINTS.create, request, { auth: true });
}

export function getJobPart(id: string, signal?: AbortSignal): Promise<JobPartDto> {
  return apiClient.get<JobPartDto>(JOB_PART_ENDPOINTS.byId(id), { auth: true, signal });
}

export function listJobPartsByJob(jobId: string, signal?: AbortSignal): Promise<JobPartDto[]> {
  return apiClient.get<JobPartDto[]>(JOB_PART_ENDPOINTS.byJob(jobId), { auth: true, signal });
}

export function updateJobPart(id: string, request: UpdateJobPartRequest): Promise<JobPartDto> {
  return apiClient.put<JobPartDto>(JOB_PART_ENDPOINTS.update(id), request, { auth: true });
}

export function transitionJobPartStatus(id: string, request: TransitionJobPartStatusRequest): Promise<JobPartDto> {
  return apiClient.post<JobPartDto>(JOB_PART_ENDPOINTS.transitionStatus(id), request, { auth: true });
}
