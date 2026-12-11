import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { CommandPalette } from '@/layouts/CommandPalette';
import { signInAs } from '@/lib/test-utils';
import { resetAuthStore } from '@/stores/authStore';

vi.mock('@/features/customers/api', () => ({ searchCustomers: vi.fn() }));
vi.mock('@/features/jobs/api', () => ({ getFloorBoard: vi.fn() }));

import * as customersApi from '@/features/customers/api';
import * as jobsApi from '@/features/jobs/api';

const mockedSearch = vi.mocked(customersApi.searchCustomers);
const mockedFloor = vi.mocked(jobsApi.getFloorBoard);

const FLOOR = {
  columns: [
    {
      status: 'approved',
      cards: [
        {
          jobId: 'j-1', jobNumber: 'J-000001', customerDisplayName: 'Amir', vehicleDisplay: 'Toyota Corolla',
          primaryMechanicId: null, primaryMechanicName: null, checkedInAt: '2026-01-01T00:00:00.000Z',
          promisedAt: null, customerWaiting: false, overnight: false,
        },
      ],
    },
  ],
} as unknown as Awaited<ReturnType<typeof jobsApi.getFloorBoard>>;

function mount() {
  return render(
    <MemoryRouter>
      <CommandPalette open onOpenChange={() => {}} />
    </MemoryRouter>,
  );
}

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
  resetAuthStore('unauthenticated');
});

describe('CommandPalette', () => {
  it('searches customers and jobs for an office role', async () => {
    signInAs('advisor');
    mockedSearch.mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 8 });
    mockedFloor.mockResolvedValue(FLOOR);
    mount();
    expect(await screen.findByText('J-000001 · Amir')).toBeInTheDocument();
    expect(mockedSearch).toHaveBeenCalled();
    expect(screen.getByRole('link', { name: /Customers & vehicles/ })).toBeInTheDocument();
    expect(screen.getByRole('link', { name: /Check in vehicle/ })).toBeInTheDocument();
  });

  it('never calls the customer endpoint for a mechanic (D4) and offers no customer or check-in shortcut', async () => {
    signInAs('mechanic');
    mockedFloor.mockResolvedValue(FLOOR);
    mount();
    expect(await screen.findByText('J-000001 · Amir')).toBeInTheDocument();
    await waitFor(() => expect(mockedFloor).toHaveBeenCalled());
    expect(mockedSearch).not.toHaveBeenCalled();
    expect(screen.queryByRole('link', { name: /Customers & vehicles/ })).toBeNull();
    expect(screen.queryByRole('link', { name: /Check in vehicle/ })).toBeNull();
    expect(screen.queryByText('Search is unavailable. Close and try again.')).toBeNull();
  });
});
