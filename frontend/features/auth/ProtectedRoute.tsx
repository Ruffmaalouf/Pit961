import type { ReactNode } from 'react';
import { Navigate, Outlet, useLocation } from 'react-router-dom';
import { useAuthStore } from '@/stores/authStore';
import { BootSplash } from '@/components/boot-splash';

const DEFAULT_LANDING_PATH = '/floor';

/**
 * Where to send a user once they are signed in: the page they originally asked
 * for, but only if it is a same-app path. Anything else (an absolute or
 * protocol-relative URL, a non-string, the login page itself) falls back to the floor.
 */
export function resolvePostLoginPath(state: unknown): string {
  const from = (state as { from?: unknown } | null)?.from;
  if (
    typeof from === 'string' &&
    from.startsWith('/') &&
    !from.startsWith('//') &&
    !from.includes('\\') &&
    !/^\/login(?:[/?#]|$)/.test(from)
  ) {
    return from;
  }
  return DEFAULT_LANDING_PATH;
}

/**
 * Route guards.
 *
 * These are a navigation convenience, not a security boundary: every protected
 * resource is enforced server-side by the API. A user who forces their way to
 * a protected URL simply gets 401s from the backend.
 */

export function ProtectedRoute({ children }: { children?: ReactNode }) {
  const status = useAuthStore((state) => state.status);
  const location = useLocation();

  if (status === 'bootstrapping') return <BootSplash />;

  if (status !== 'authenticated') {
    return <Navigate to="/login" replace state={{ from: `${location.pathname}${location.search}${location.hash}` }} />;
  }

  return children ? <>{children}</> : <Outlet />;
}

/** Keeps an already-authenticated user off /login. */
export function GuestRoute({ children }: { children?: ReactNode }) {
  const status = useAuthStore((state) => state.status);
  const location = useLocation();

  if (status === 'bootstrapping') return <BootSplash />;

  if (status === 'authenticated') return <Navigate to={resolvePostLoginPath(location.state)} replace />;

  return children ? <>{children}</> : <Outlet />;
}
