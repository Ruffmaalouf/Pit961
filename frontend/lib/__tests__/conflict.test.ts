import { describe, expect, it } from 'vitest';
import { conflictMessage, isConcurrencyConflict } from '@/lib/conflict';
import { ApiError } from '@/services/apiClient';

const err = (title: string) => new ApiError({ status: 409, title });
const GENERIC = 'This task was updated by someone else. Refreshing…';

describe('conflictMessage', () => {
  it('uses the generic wording for the server\'s concurrency message', () => {
    const e = err('This repair task was updated by someone else. Please refresh and try again.');
    expect(isConcurrencyConflict(e)).toBe(true);
    expect(conflictMessage(e, GENERIC)).toBe(GENERIC);
  });

  it('uses the generic wording when the 409 carries no explanation', () => {
    expect(conflictMessage(err('Conflict'), GENERIC)).toBe(GENERIC);
    expect(conflictMessage(err('Something went wrong. Please try again.'), GENERIC)).toBe(GENERIC);
  });

  it('shows any other server message verbatim', () => {
    const message = 'This job has been invoiced, so its tasks and parts can no longer be changed.';
    expect(isConcurrencyConflict(err(message))).toBe(false);
    expect(conflictMessage(err(message), GENERIC)).toBe(message);
  });
});
