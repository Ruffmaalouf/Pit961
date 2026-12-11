import { useEffect, useRef } from 'react';
import { useLocation } from 'react-router-dom';
import { loadGarageProfile, resetGarageProfile } from '@/features/garage/api';
import { useAuthStore } from '@/stores/authStore';
import { useGarageStore } from '@/stores/garageStore';

/**
 * Loads the garage profile (currency) once the user is signed in and clears it
 * on logout / user change. Mounted by the authenticated shell. If the profile is
 * still not loaded (the bounded retries failed), each navigation tries again.
 */
export function useGarageProfile(): void {
  const userId = useAuthStore((state) => (state.status === 'authenticated' ? state.user?.id ?? null : null));
  const { pathname } = useLocation();
  const lastPath = useRef(pathname);

  useEffect(() => {
    if (!userId) return;
    void loadGarageProfile();
    return () => resetGarageProfile();
  }, [userId]);

  useEffect(() => {
    if (lastPath.current === pathname) return;
    lastPath.current = pathname;
    if (userId && useGarageStore.getState().profile === null) void loadGarageProfile();
  }, [pathname, userId]);
}
