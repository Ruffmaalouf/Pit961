import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { AppShellLayout } from '@/layouts/AppShellLayout';
import { makeBranding, makeUser } from '@/lib/test-utils';
import { resetAuthStore, useAuthStore } from '@/stores/authStore';
import { resetBrandingStore, useBrandingStore } from '@/stores/brandingStore';
import { getFloorBoard } from '@/features/jobs/api';
import { searchCustomers } from '@/features/customers/api';
import { loadGarageProfile, resetGarageProfile } from '@/features/garage/api';

vi.mock('@/features/jobs/api', () => ({ getFloorBoard: vi.fn() }));
vi.mock('@/features/customers/api', () => ({ searchCustomers: vi.fn() }));
vi.mock('@/features/garage/api', () => ({ loadGarageProfile: vi.fn().mockResolvedValue(undefined), resetGarageProfile: vi.fn() }));

beforeEach(() => {
  vi.clearAllMocks();
  localStorage.removeItem('pit961.navigation.compact');
  localStorage.removeItem('pit961.motion');
  Object.defineProperty(window, 'innerWidth', { configurable: true, writable: true, value: 1280 });
  useAuthStore.setState({ status: 'authenticated', user: makeUser({ role: 'owner' }), accessToken: 'test' });
  useBrandingStore.getState().setConfig(makeBranding());
  vi.mocked(searchCustomers).mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 8 });
  vi.mocked(getFloorBoard).mockResolvedValue({ columns: [] });
});
afterEach(() => { cleanup(); resetAuthStore('unauthenticated'); resetBrandingStore(); vi.unstubAllGlobals(); });

function mountShell() {
  return render(<MemoryRouter initialEntries={['/floor']}><Routes><Route element={<AppShellLayout />}><Route path="/floor" element={<p>Floor content</p>} /><Route path="/jobs/:id" element={<p>Selected job</p>} /></Route></Routes></MemoryRouter>);
}

describe('prototype shell interactions', () => {
  it('loads the garage profile once when the shell mounts and resets it when the shell unmounts (logout)', () => {
    const { unmount } = mountShell();
    expect(loadGarageProfile).toHaveBeenCalledTimes(1);
    expect(resetGarageProfile).not.toHaveBeenCalled();
    unmount();
    expect(resetGarageProfile).toHaveBeenCalledTimes(1);
  });

  it('opens search with Ctrl K and navigates to a returned garage job', async () => {
    const user = userEvent.setup();
    vi.mocked(getFloorBoard).mockResolvedValue({ columns: [{ status: 'in_progress', cards: [{ jobId: 'job-1', jobNumber: 'J-000001', vehicleDisplay: 'BMW 328i · A12345', customerDisplayName: 'John Smith', primaryMechanicId: null, primaryMechanicName: null, checkedInAt: new Date().toISOString(), promisedAt: null, customerWaiting: false, overnight: false, isWarrantyReturn: false, statusUpdatedAt: new Date().toISOString() }] }] });
    mountShell();
    fireEvent.keyDown(window, { key: 'k', ctrlKey: true });
    expect(screen.getByRole('dialog', { name: 'Jump to…' })).toBeInTheDocument();
    await user.click(await screen.findByRole('link', { name: /BMW 328i/ }));
    expect(screen.getByText('Selected job')).toBeInTheDocument();
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('treats the role strip as account information, not a privilege switch', async () => {
    mountShell();
    expect(screen.getByLabelText('Signed in as Owner')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Technician' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Owner' })).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: 'Open account' }));
    expect(screen.getByRole('button', { name: 'Log out' })).toBeInTheDocument();
  });

  it('reports alert loading failure instead of claiming there are no alerts', async () => {
    vi.mocked(getFloorBoard).mockRejectedValue(new Error('Offline'));
    mountShell();
    await userEvent.click(screen.getByRole('button', { name: 'View alerts' }));
    expect(await screen.findByText('Could not load alerts. Close and try again.')).toBeInTheDocument();
    expect(screen.queryByText('No jobs need attention right now.')).toBeNull();
  });

  it('collapses navigation without losing links and remembers the preference', async () => {
    mountShell();
    await userEvent.click(screen.getByRole('button', { name: 'Collapse navigation' }));
    expect(screen.getByTestId('app-sidebar')).toHaveAttribute('data-compact', 'true');
    expect(screen.getByRole('link', { name: 'Customers' })).toHaveAttribute('href', '/customers');
    expect(localStorage.getItem('pit961.navigation.compact')).toBe('true');
    cleanup();
    mountShell();
    expect(screen.getByRole('button', { name: 'Expand navigation' })).toHaveAttribute('aria-expanded', 'false');
  });

  it('forces a compact rail on narrow windows without erasing the desktop preference', async () => {
    localStorage.setItem('pit961.navigation.compact', 'false');
    mountShell();
    Object.defineProperty(window, 'innerWidth', { value: 375 });
    fireEvent(window, new Event('resize'));
    expect(screen.getByTestId('app-sidebar')).toHaveAttribute('data-compact', 'true');
    expect(screen.queryByRole('button', { name: 'Expand navigation' })).toBeNull();
    expect(localStorage.getItem('pit961.navigation.compact')).toBe('false');
    Object.defineProperty(window, 'innerWidth', { value: 1280 });
    fireEvent(window, new Event('resize'));
    expect(screen.getByTestId('app-sidebar')).toHaveAttribute('data-compact', 'false');
  });

  it('keeps unfinished navigation visibly unavailable instead of linking to missing screens', () => {
    mountShell();
    expect(screen.getByTestId('nav-item-parts')).toHaveAttribute('aria-disabled', 'true');
    expect(screen.queryByRole('link', { name: 'Parts' })).toBeNull();
  });

  // P2-WP6: Money is a real screen now (previously asserted aria-disabled above).
  it.each(['owner', 'manager', 'advisor', 'accountant'])('links Money to /money for a %s', (role) => {
    useAuthStore.setState({ user: makeUser({ role }) });
    mountShell();
    expect(screen.getByTestId('nav-item-money')).not.toHaveAttribute('aria-disabled');
    expect(screen.getByRole('link', { name: 'Money' })).toHaveAttribute('href', '/money');
  });

  it('does not offer Money to a technician, whose invoice access is "None"', () => {
    useAuthStore.setState({ user: makeUser({ role: 'mechanic' }) });
    mountShell();
    expect(screen.queryByTestId('nav-item-money')).toBeNull();
    expect(screen.queryByRole('link', { name: 'Money' })).toBeNull();
    // D4: technicians do not get the Customers destination either.
    expect(screen.queryByTestId('nav-item-customers')).toBeNull();
    expect(screen.queryByRole('link', { name: 'Customers' })).toBeNull();
    expect(screen.getByRole('link', { name: 'Floor' })).toBeInTheDocument();
  });

  it('keeps Customers in the rail for the office roles', () => {
    for (const role of ['owner', 'manager', 'advisor', 'accountant']) {
      useAuthStore.setState({ user: makeUser({ role }) });
      mountShell();
      expect(screen.getByRole('link', { name: 'Customers' })).toBeInTheDocument();
      cleanup();
    }
  });

  it('pauses decorative motion and remembers the choice after remounting', async () => {
    mountShell();
    await userEvent.click(screen.getByRole('button', { name: 'Pause 3D motion' }));
    expect(document.querySelector('.garage-shell')).toHaveAttribute('data-motion', 'off');
    expect(localStorage.getItem('pit961.motion')).toBe('off');
    cleanup();
    mountShell();
    expect(screen.getByRole('button', { name: 'Enable 3D motion' })).toHaveAttribute('aria-pressed', 'false');
    await userEvent.click(screen.getByRole('button', { name: 'Enable 3D motion' }));
    expect(document.querySelector('.garage-shell')).toHaveAttribute('data-motion', 'on');
  });

  it('respects system reduced motion even when animation was previously enabled', () => {
    vi.stubGlobal('matchMedia', vi.fn(() => ({ matches: true, addEventListener: vi.fn(), removeEventListener: vi.fn() })));
    localStorage.setItem('pit961.motion', 'on');
    mountShell();
    expect(document.querySelector('.garage-shell')).toHaveAttribute('data-motion', 'off');
    expect(screen.getByRole('button', { name: 'Enable 3D motion' })).toBeDisabled();
  });
});
