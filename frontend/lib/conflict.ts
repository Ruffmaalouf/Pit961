import { ApiError } from '@/services/apiClient';

/**
 * A 409 from the job, task, part and estimate endpoints is either a real
 * concurrency conflict (the server's message says the row "was updated by someone
 * else") or a business-state conflict with its own explanation ("This job has been
 * invoiced, so its tasks and parts can no longer be changed."). Only the former
 * gets the generic "updated by someone else, refreshing" wording; any other
 * server message is shown verbatim.
 */
export function isConcurrencyMessage(message: string): boolean {
  return /updated by someone else/i.test(message);
}

/** Bare status text / client fallback titles say nothing about the cause. */
const UNINFORMATIVE_TITLES = new Set(['conflict', 'something went wrong. please try again.']);

/** True when a 409 is an optimistic-concurrency clash (or carries no usable explanation). */
export function isConcurrencyConflict(err: ApiError): boolean {
  const message = err.title.trim();
  return !message || isConcurrencyMessage(message) || UNINFORMATIVE_TITLES.has(message.toLowerCase());
}

/** The notice to show for a 409: the server's own message, or `genericNotice` for a concurrency conflict. */
export function conflictMessage(err: ApiError, genericNotice: string): string {
  return isConcurrencyConflict(err) ? genericNotice : err.title.trim();
}
