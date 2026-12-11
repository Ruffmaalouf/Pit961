import { useEffect, useState } from 'react';
import { Link, Outlet, useLocation } from 'react-router-dom';
import { BrandMark } from '@/components/brand-mark';
import { NavGlyph } from '@/components/nav-glyph';
import { Button } from '@/components/ui/button';
import { logoutSession } from '@/features/auth/session';
import { NAV_ITEMS } from '@/layouts/nav-items';
import { useGarageProfile } from '@/hooks/useGarageProfile';
import { canViewCustomers, canViewInvoices } from '@/lib/permissions';
import { useAuthStore } from '@/stores/authStore';
import { useBrandingStore } from '@/stores/brandingStore';
import { useCrumbStore } from '@/stores/crumbStore';
import { Modal, ModalContent } from '@/components/ui/modal';
import { CommandPalette } from '@/layouts/CommandPalette';
import { GarageAlerts } from '@/layouts/GarageAlerts';
import '@/layouts/app-shell.css';
import '@/app/styles/atelier.css';

/**
 * Authenticated GARAGE-TENANT shell with an expandable navigation rail.
 *
 * The prototype's chrome surrounds real garage data. Role chips report the
 * signed-in role; they cannot grant a different identity or permission.
 *
 * This is a tenant surface. Platform-admin capabilities are a separate role
 * and domain and must never be merged into this shell.
 */
const WIRED_PATHS = new Set(['/floor', '/jobs', '/customers', '/money']);

export function AppShellLayout() {
  useGarageProfile();
  const [compact, setCompact] = useState(() => {
    try {
      const saved = localStorage.getItem('pit961.navigation.compact');
      return saved !== null ? saved === 'true' : window.innerWidth < 900;
    } catch { return window.innerWidth < 900; }
  });
  const toggleNavigation = () => setCompact(value => {
    try { localStorage.setItem('pit961.navigation.compact', String(!value)); } catch { /* Session-only preference if storage is unavailable. */ }
    return !value;
  });
  const [narrow, setNarrow] = useState(() => window.innerWidth <= 760);
  useEffect(() => {
    const updateWidth = () => setNarrow(window.innerWidth <= 760);
    window.addEventListener('resize', updateWidth);
    return () => window.removeEventListener('resize', updateWidth);
  }, []);
  const navigationCompact = compact || narrow;
  const [motion, setMotion] = useState(() => {
    try { return localStorage.getItem('pit961.motion') !== 'off'; } catch { return true; }
  });
  const [reduceMotion, setReduceMotion] = useState(() => window.matchMedia?.('(prefers-reduced-motion: reduce)').matches ?? false);
  useEffect(() => {
    const preference = window.matchMedia?.('(prefers-reduced-motion: reduce)');
    if (!preference) return;
    const update = () => setReduceMotion(preference.matches);
    preference.addEventListener('change', update);
    return () => preference.removeEventListener('change', update);
  }, []);
  const motionEnabled = motion && !reduceMotion;
  const toggleMotion = () => setMotion(value => {
    try { localStorage.setItem('pit961.motion', value ? 'off' : 'on'); } catch { /* Session-only preference. */ }
    return !value;
  });
  const [commandOpen, setCommandOpen] = useState(false);
  const [alertsOpen, setAlertsOpen] = useState(false);
  const [profileOpen, setProfileOpen] = useState(false);
  const [helpOpen, setHelpOpen] = useState(false);
  const [now, setNow] = useState(() => new Date());
  const [online, setOnline] = useState(() => navigator.onLine);
  useEffect(() => {
    const interval = window.setInterval(() => setNow(new Date()), 30000);
    const updateOnline = () => setOnline(navigator.onLine);
    const shortcut = (event: KeyboardEvent) => {
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
        event.preventDefault(); setCommandOpen(value => !value);
      }
    };
    window.addEventListener('keydown', shortcut);
    window.addEventListener('online', updateOnline);
    window.addEventListener('offline', updateOnline);
    return () => {
      window.clearInterval(interval);
      window.removeEventListener('keydown', shortcut);
      window.removeEventListener('online', updateOnline);
      window.removeEventListener('offline', updateOnline);
    };
  }, []);
  const location = useLocation();
  const productDisplayName = useBrandingStore(
    (state) => state.config?.productDisplayName ?? '',
  );
  const user = useAuthStore((state) => state.user);
  const pageCrumb = useCrumbStore((state) => state.crumb);
  // Permission matrix: invoices/payments are "None" for technicians, i.e. not visible —
  // the Money destination is left out of the rail entirely for them.
  // Customers are likewise not offered to technicians (D4): they name a job's customer from the job itself.
  const navItems = NAV_ITEMS.filter(
    (item) =>
      (item.key !== 'money' || canViewInvoices(user?.role)) &&
      (item.key !== 'customers' || canViewCustomers(user?.role)),
  );
  const groupStartKey = navItems.some((item) => item.key === 'money') ? 'money' : 'parts';
  const activeNavLabel = NAV_ITEMS.find((item) => location.pathname.startsWith(item.path))?.label;
  const crumb = pageCrumb ?? activeNavLabel?.toUpperCase() ?? 'GARAGEOS';
  const initials = user?.name.split(/\s+/).map(word => word[0]).slice(0, 2).join('') ?? '—';
  const roleName = user?.role === 'mechanic' ? 'Technician' : user?.role ? user.role[0].toUpperCase() + user.role.slice(1) : 'Member';

  return (
    <div className="garage-shell flex min-h-screen w-full bg-surface-app" data-motion={motionEnabled ? 'on' : 'off'}>
      <div className="garage-grid" aria-hidden="true" />
      <svg className="garage-blueprint" viewBox="0 0 400 160" aria-hidden="true" fill="none" stroke="currentColor" strokeWidth="1.6">
        <path d="M20,120 L20,100 Q20,80 40,75 L90,55 Q120,40 160,40 L240,40 Q270,40 290,60 L340,80 Q380,85 380,105 L380,120 Z" />
        <path d="M100,75 L130,45 L220,45 L248,72" /><path d="M20 120H380" />
        <circle cx="95" cy="122" r="24" /><circle cx="300" cy="122" r="24" /><circle cx="95" cy="122" r="9" /><circle cx="300" cy="122" r="9" />
      </svg>
      <nav
        aria-label="Primary"
        data-testid="app-sidebar"
        className="garage-navigation"
        data-compact={navigationCompact}
        data-narrow={narrow}
      >
        <div className="rail-brand">
          <BrandMark size={40} radius={12} fontSize={18} />
          {productDisplayName ? (
            <div className="rail-brand-copy"><span className="rail-brand-eyebrow">GARAGE WORKSPACE</span><span title={productDisplayName} data-testid="shell-product-display-name" className="rail-product-name">{productDisplayName}</span></div>
          ) : null}
        </div>

        <div className="rail-section-label">WORKSPACE</div>
        <ul className="rail-menu" id="garage-navigation-items">
          {navItems.map((item) => {
            const active = location.pathname.startsWith(item.path)
              || (item.key === 'money' && location.pathname.startsWith('/invoices'));
            const wired = WIRED_PATHS.has(item.path);
            const railClassName = `rail-item${active ? ' is-active' : ''}${wired ? '' : ' is-unavailable'}`;
            const railContent = (
              <>
                <span className="rail-icon"><NavGlyph glyphKey={item.key} active={active} /></span>
                <span className="rail-item-label">{item.label}</span>
                {active && <span className="rail-active-dot" aria-hidden="true" />}
                {!wired && <span className="rail-soon" aria-hidden="true">Soon</span>}
              </>
            );
            return (
              <li key={item.key} className={item.key === groupStartKey ? 'rail-group-start' : ''}>
                {wired ? (
                  <Link
                    to={item.path}
                    title={navigationCompact ? item.label : undefined}
                    data-testid={`nav-item-${item.key}`}
                    data-active={active ? 'true' : 'false'}
                    aria-current={active ? 'page' : undefined}
                    className={railClassName}
                  >
                    {railContent}
                  </Link>
                ) : (
                  <span
                    title={`${item.label} is not available yet`}
                    aria-disabled="true"
                    data-testid={`nav-item-${item.key}`}
                    data-active={active ? 'true' : 'false'}
                    aria-current={active ? 'page' : undefined}
                    className={railClassName}
                  >
                    {railContent}
                  </span>
                )}
              </li>
            );
          })}
        </ul>
        <div className="rail-footer">
          {!narrow && <button type="button" className="rail-collapse" onClick={toggleNavigation} aria-label={navigationCompact ? 'Expand navigation' : 'Collapse navigation'} aria-expanded={!navigationCompact} aria-controls="garage-navigation-items"><svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.6" aria-hidden="true"><rect x="3" y="4" width="18" height="16" rx="3" /><path d="M9 4v16m5-11 3 3-3 3" /></svg><span>{navigationCompact ? 'Expand menu' : 'Collapse menu'}</span></button>}
          <div className="rail-connection" title={online ? 'Your browser is online' : 'Your browser is offline'}><span>{online ? 'ONLINE' : 'OFFLINE'}</span><div className={online ? 'connection-bars' : 'connection-bars is-offline'} aria-hidden="true"><i /><i /><i /><i /><i /></div></div>
          <div className="rail-divider" />
          <div className="rail-account-row"><button type="button" className="rail-account" aria-label="Open account" title={user ? `${user.name} · ${user.garageName}` : 'Account'} onClick={() => setProfileOpen(true)}><span className="rail-profile">{initials}<i /></span><span className="rail-account-copy"><strong>{user?.name}</strong><small>{roleName} account</small></span></button><button type="button" className="rail-help" aria-label="Help" onClick={() => setHelpOpen(true)}>?</button></div>
        </div>
      </nav>

      <div className="relative z-10 flex min-w-0 flex-1 flex-col">
        <header
          data-testid="app-header"
          className="garage-header"
        >
          <div className="shell-location"><span className="shell-location-label">YOUR WORKSPACE</span><span className="shell-crumb">{crumb}</span></div>
          <button type="button" className="shell-command" onClick={() => setCommandOpen(true)} aria-label="Search garage"><svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" aria-hidden="true"><circle cx="10.5" cy="10.5" r="6.5" /><path d="m16 16 5 5" /></svg><span>Search your garage…</span><kbd>Ctrl K</kbd></button>
          <div className="shell-header-actions">
            <button type="button" className="motion-toggle" aria-label={motionEnabled ? 'Pause 3D motion' : 'Enable 3D motion'} aria-pressed={motionEnabled} disabled={reduceMotion} title={reduceMotion ? 'Motion is off to respect your device accessibility preference' : 'Turn decorative 3D motion on or off'} onClick={toggleMotion}><svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" aria-hidden="true"><path d={motionEnabled ? 'M8 6v12M16 6v12' : 'm8 5 11 7-11 7Z'} /></svg><span>3D</span></button>
            <span className="shell-live" title={online ? 'Browser online · local time' : 'Browser offline'}><i className={online ? '' : 'is-offline'} />{online ? 'ONLINE' : 'OFFLINE'} · {now.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', hour12: false })}</span>
            <div className="shell-roles" aria-label={`Signed in as ${roleName}`} title="Your permissions come from your signed-in account"><svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.7" aria-hidden="true"><path d="m12 3 8 3v6c0 5-8 9-8 9s-8-4-8-9V6l8-3Z" /><path d="m8 12 3 3 5-6" /></svg><span className="is-active">{roleName}</span></div>
            <button type="button" className="shell-alerts" aria-label="View alerts" onClick={() => setAlertsOpen(true)}><svg viewBox="0 0 24 24" width="21" height="21" fill="none" stroke="currentColor" strokeWidth="1.5" aria-hidden="true"><path d="M18 8a6 6 0 0 0-12 0v6l-2 3h16l-2-3V8Z" /><path d="M10 20h4M12 2V0" /></svg></button>
          </div>
        </header>

        <main className="garage-main flex-1">
          <Outlet />
        </main>
      </div>
      <CommandPalette open={commandOpen} onOpenChange={setCommandOpen} />
      <GarageAlerts open={alertsOpen} onOpenChange={setAlertsOpen} />
      <Modal open={profileOpen} onOpenChange={setProfileOpen}><ModalContent title={user?.name ?? 'Account'} description={user?.garageName ?? 'Your garage'}><p className="text-text-muted-1">{user?.email}</p><p className="my-4 font-mono text-[11px] uppercase tracking-widest text-accent-primary">{roleName}</p><Button variant="outline" onClick={() => void logoutSession()}>Log out</Button></ModalContent></Modal>
      <Modal open={helpOpen} onOpenChange={setHelpOpen}><ModalContent title="Your garage, at a glance" description="Start on the Floor to see current jobs and what needs attention."><div className="shell-help-copy"><p>Use <strong>Check in vehicle</strong> to open a job for a customer and vehicle. Open any job to see its workflow, quote, approvals and activity.</p><p><strong>Customers</strong> brings together contact details, vehicles and recorded job history. Press <kbd>Ctrl K</kbd> to jump to a customer or open job.</p><p>Dimmed navigation sections are not available yet. A dash means a value is not available.</p></div></ModalContent></Modal>
    </div>
  );
}
