import { act, cleanup, render as rtlRender, screen, waitFor } from '@testing-library/react';
import { Link, MemoryRouter } from 'react-router-dom';
import type { ReactElement } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { loadGarageProfile, resetGarageProfile } from '@/features/garage/api';
import { useGarageProfile } from '@/hooks/useGarageProfile';
import { mockJsonResponse, signInAs } from '@/lib/test-utils';
import { resetAuthStore, useAuthStore } from '@/stores/authStore';
import { FALLBACK_CURRENCY, useGarageCurrency, useGarageStore } from '@/stores/garageStore';

const render = (ui: ReactElement) => rtlRender(<MemoryRouter>{ui}</MemoryRouter>);

function Probe() {
  useGarageProfile();
  return <><span data-testid="currency">{useGarageCurrency()}</span><Link to="/next">next</Link></>;
}

beforeEach(() => {
  signInAs('owner');
  useAuthStore.setState({ accessToken: 'token' });
  resetGarageProfile();
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  resetAuthStore('unauthenticated');
  resetGarageProfile();
});

describe('garage profile', () => {
  it('starts on the USD fallback and loads the garage currency from /api/v1/garage/profile', async () => {
    const fetchMock = vi.fn(async (_input: unknown, _init?: RequestInit) =>
      mockJsonResponse(200, { name: 'Northgate', currency: 'EUR', timezone: 'Europe/Paris' }),
    );
    vi.stubGlobal('fetch', fetchMock);
    render(<Probe />);
    expect(screen.getByTestId('currency')).toHaveTextContent(FALLBACK_CURRENCY);
    await waitFor(() => expect(screen.getByTestId('currency')).toHaveTextContent('EUR'));
    expect(String(fetchMock.mock.calls[0][0])).toContain('/api/v1/garage/profile');
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it('keeps the fallback and does not throw when the profile request fails', async () => {
    const fetchMock = vi.fn(async (_input: unknown, _init?: RequestInit) => mockJsonResponse(500, { title: 'Down.' }));
    vi.stubGlobal('fetch', fetchMock);
    render(<Probe />);
    await waitFor(() => expect(fetchMock).toHaveBeenCalled());
    await new Promise((r) => setTimeout(r, 20));
    expect(screen.getByTestId('currency')).toHaveTextContent('USD');
  });

  it('keeps the fallback for a malformed currency value in the profile', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => mockJsonResponse(200, { name: 'G', currency: '  ', timezone: 'UTC' })));
    await loadGarageProfile();
    expect(useGarageStore.getState().currency).toBe('USD');
  });

  it('resets to the fallback on logout and ignores a response that arrives afterwards', async () => {
    let release: (value: ReturnType<typeof mockJsonResponse>) => void = () => {};
    vi.stubGlobal('fetch', vi.fn(() => new Promise((resolve) => { release = resolve; })));
    const { unmount } = render(<Probe />);
    unmount();
    release(mockJsonResponse(200, { name: 'G', currency: 'EUR', timezone: 'UTC' }));
    await new Promise((r) => setTimeout(r, 20));
    expect(useGarageStore.getState().currency).toBe('USD');

    // A loaded profile is cleared when the shell unmounts (logout).
    vi.stubGlobal('fetch', vi.fn(async () => mockJsonResponse(200, { name: 'G', currency: 'GBP', timezone: 'UTC' })));
    const second = render(<Probe />);
    await waitFor(() => expect(screen.getByTestId('currency')).toHaveTextContent('GBP'));
    second.unmount();
    expect(useGarageStore.getState().currency).toBe('USD');
    expect(useGarageStore.getState().profile).toBeNull();
  });

  it('retries a failed load and adopts the garage currency when a later attempt succeeds', async () => {
    vi.useFakeTimers();
    try {
      const fetchMock = vi
        .fn()
        .mockResolvedValueOnce(mockJsonResponse(500, { title: 'Down.' }))
        .mockResolvedValue(mockJsonResponse(200, { name: 'G', currency: 'EUR', timezone: 'UTC' }));
      vi.stubGlobal('fetch', fetchMock);
      const pending = loadGarageProfile();
      await vi.advanceTimersByTimeAsync(5000);
      await pending;
      expect(fetchMock).toHaveBeenCalledTimes(2);
      expect(useGarageStore.getState().currency).toBe('EUR');
      expect(useGarageStore.getState().profile).not.toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  it('gives up after bounded attempts, stays unloaded, and retries on the next navigation', async () => {
    vi.useFakeTimers();
    try {
      const fetchMock = vi.fn().mockResolvedValue(mockJsonResponse(500, { title: 'Down.' }));
      vi.stubGlobal('fetch', fetchMock);
      render(<Probe />);
      await vi.advanceTimersByTimeAsync(10000);
      expect(fetchMock).toHaveBeenCalledTimes(4);
      expect(useGarageStore.getState().profile).toBeNull();

      fetchMock.mockResolvedValue(mockJsonResponse(200, { name: 'G', currency: 'GBP', timezone: 'UTC' }));
      await act(async () => {
        screen.getByText('next').click();
      });
      await vi.advanceTimersByTimeAsync(0);
      expect(useGarageStore.getState().currency).toBe('GBP');
    } finally {
      vi.useRealTimers();
    }
  });

  it('adopts the discount cap and approval threshold from the profile, with 15 / 500 fallbacks until then (D6)', async () => {
    expect(useGarageStore.getState().discountLimitPercent).toBe(15);
    expect(useGarageStore.getState().estimateApprovalThreshold).toBe(500);
    vi.stubGlobal(
      'fetch',
      vi.fn(async () =>
        mockJsonResponse(200, { name: 'G', currency: 'EUR', timezone: 'UTC', discountLimitPercent: 7.5, estimateApprovalThreshold: 1200 }),
      ),
    );
    await loadGarageProfile();
    expect(useGarageStore.getState().discountLimitPercent).toBe(7.5);
    expect(useGarageStore.getState().estimateApprovalThreshold).toBe(1200);
    resetGarageProfile();
    expect(useGarageStore.getState().discountLimitPercent).toBe(15);
    expect(useGarageStore.getState().estimateApprovalThreshold).toBe(500);
  });

  it('keeps the fallbacks (and records nothing as loaded) when the profile request fails, and for malformed values', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => mockJsonResponse(200, { name: 'G', currency: 'EUR', timezone: 'UTC', discountLimitPercent: 'lots', estimateApprovalThreshold: -3 })));
    await loadGarageProfile();
    expect(useGarageStore.getState().discountLimitPercent).toBe(15);
    expect(useGarageStore.getState().estimateApprovalThreshold).toBe(500);
    resetGarageProfile();
    vi.stubGlobal('fetch', vi.fn(async () => mockJsonResponse(500, { title: 'Down.' })));
    vi.useFakeTimers();
    try {
      const pending = loadGarageProfile();
      await vi.advanceTimersByTimeAsync(5000);
      await pending;
    } finally {
      vi.useRealTimers();
    }
    expect(useGarageStore.getState().profile).toBeNull();
    expect(useGarageStore.getState().estimateApprovalThreshold).toBe(500);
  });
});
