import { renderHook, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { jobMechanicNames, mechanicName, useMechanics } from '@/features/team/useMechanics';
import { ApiError } from '@/services/apiClient';

vi.mock('@/features/team/api', () => ({ listMechanics: vi.fn() }));
import * as teamApi from '@/features/team/api';

const mockedList = vi.mocked(teamApi.listMechanics);

afterEach(() => vi.clearAllMocks());

describe('useMechanics', () => {
  it('loads the list', async () => {
    mockedList.mockResolvedValue([{ id: 'm-1', name: 'Ahmed Hassan' }]);
    const { result } = renderHook(() => useMechanics());
    await waitFor(() => expect(result.current.mechanics).toEqual([{ id: 'm-1', name: 'Ahmed Hassan' }]));
    expect(result.current.error).toBeNull();
  });

  it('reports a failure instead of throwing', async () => {
    mockedList.mockRejectedValue(new ApiError({ status: 500, title: 'Down.' }));
    const { result } = renderHook(() => useMechanics());
    await waitFor(() => expect(result.current.error).toBe('Down.'));
    expect(result.current.mechanics).toBeNull();
  });

  it('does not fetch when disabled', () => {
    renderHook(() => useMechanics(false));
    expect(mockedList).not.toHaveBeenCalled();
  });
});

describe('mechanicName', () => {
  const list = [{ id: 'm-1', name: 'Ahmed Hassan' }];
  it('resolves from the list, then the signed-in user, then a neutral fallback', () => {
    expect(mechanicName(null, list)).toBeNull();
    expect(mechanicName('m-1', list)).toBe('Ahmed Hassan');
    expect(mechanicName('me', list, { id: 'me', name: 'Me Myself' })).toBe('Me Myself');
    expect(mechanicName('ghost', null)).toBe('Assigned technician');
  });

  it('falls back to the server-resolved job names (R7) before the generic label, but never overrides the list', () => {
    const known = { ghost: 'Rami Haddad', 'm-1': 'Stale Name', blank: '  ' };
    expect(mechanicName('ghost', list, null, known)).toBe('Rami Haddad');
    expect(mechanicName('m-1', list, null, known)).toBe('Ahmed Hassan');
    expect(mechanicName('blank', list, null, known)).toBe('Assigned technician');
    expect(mechanicName('other', list, null, known)).toBe('Assigned technician');
  });

  it('jobMechanicNames maps the primary and secondary ids to the job DTO names', () => {
    expect(
      jobMechanicNames({
        primaryMechanicId: 'a', primaryMechanicName: 'Alice A',
        secondaryMechanicId: 'b', secondaryMechanicName: null,
      }),
    ).toEqual({ a: 'Alice A', b: null });
    expect(
      jobMechanicNames({ primaryMechanicId: null, secondaryMechanicId: null }),
    ).toEqual({});
  });
});
