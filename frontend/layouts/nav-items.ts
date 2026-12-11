/**
 * Nav rail items for the garage-tenant shell.
 *
 * Floor, Jobs, Customers and Money are wired (Money is hidden for roles
 * without invoice access); remaining sections are explicitly
 * marked unavailable in the shell. There is deliberately no Settings item.
 * Platform-admin navigation is a separate surface and is not represented here.
 */
export interface NavItem {
  key: NavGlyphKey;
  label: string;
  /** Top-level route represented by this navigation item. */
  path: string;
}

export type NavGlyphKey =
  | 'floor'
  | 'clock'
  | 'jobs'
  | 'customers'
  | 'money'
  | 'parts'
  | 'team'
  | 'reports';

export const NAV_ITEMS: NavItem[] = [
  { key: 'floor', label: 'Floor', path: '/floor' },
  { key: 'clock', label: 'Clock', path: '/clock' },
  { key: 'jobs', label: 'Jobs', path: '/jobs' },
  { key: 'customers', label: 'Customers', path: '/customers' },
  { key: 'money', label: 'Money', path: '/money' },
  { key: 'parts', label: 'Parts', path: '/parts' },
  { key: 'team', label: 'Team', path: '/team' },
  { key: 'reports', label: 'Reports', path: '/reports' },
];
