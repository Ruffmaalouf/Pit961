import { act, cleanup, render, screen } from '@testing-library/react';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { GuestRoute, ProtectedRoute, resolvePostLoginPath } from '@/features/auth/ProtectedRoute';
import { makeUser } from '@/lib/test-utils';
import { resetAuthStore, useAuthStore } from '@/stores/authStore';

function Where({ testId }: { testId: string }) {
  const location = useLocation();
  return <div data-testid={testId}>{`${location.pathname}${location.search}${location.hash}`}</div>;
}

function renderGuards(route: string | { pathname: string; state: unknown }) {
  return render(
    <MemoryRouter initialEntries={[route]}>
      <Routes>
        <Route element={<GuestRoute />}>
          <Route path="/login" element={<Where testId="login-page" />} />
        </Route>
        <Route element={<ProtectedRoute />}>
          <Route path="/floor" element={<Where testId="floor-page" />} />
          <Route path="/customers/:id" element={<Where testId="customer-page" />} />
        </Route>
      </Routes>
    </MemoryRouter>,
  );
}

function signIn() {
  act(() => {
    useAuthStore.setState({
      status: 'authenticated',
      accessToken: 'test-access-token',
      accessTokenExpiresAt: null,
      user: makeUser(),
    });
  });
}

beforeEach(() => resetAuthStore('unauthenticated'));
afterEach(() => {
  cleanup();
  resetAuthStore('unauthenticated');
});

describe('post-login redirect', () => {
  it('returns the user to the page they originally asked for, including search and hash', () => {
    renderGuards('/customers/c-9?tab=jobs#history');
    expect(screen.getByTestId('login-page')).toBeInTheDocument();

    signIn();

    expect(screen.getByTestId('customer-page')).toHaveTextContent('/customers/c-9?tab=jobs#history');
  });

  it('falls back to /floor when the user went straight to /login', () => {
    renderGuards('/login');
    signIn();
    expect(screen.getByTestId('floor-page')).toBeInTheDocument();
  });

  it('ignores an unsafe saved location instead of redirecting off-app', () => {
    renderGuards({ pathname: '/login', state: { from: '//evil.example/phish' } });
    signIn();
    expect(screen.getByTestId('floor-page')).toBeInTheDocument();
  });
});

describe('resolvePostLoginPath', () => {
  it('accepts same-app absolute paths', () => {
    expect(resolvePostLoginPath({ from: '/jobs/123' })).toBe('/jobs/123');
    expect(resolvePostLoginPath({ from: '/customers?search=a' })).toBe('/customers?search=a');
  });

  it.each([
    undefined,
    null,
    {},
    { from: 42 },
    { from: '' },
    { from: 'jobs/123' },
    { from: 'https://evil.example' },
    { from: '//evil.example' },
    { from: '/\\evil.example' },
    { from: 'javascript:alert(1)' },
    { from: '/login' },
    { from: '/login?x=1' },
  ])('falls back to /floor for %j', (state) => {
    expect(resolvePostLoginPath(state)).toBe('/floor');
  });
});
