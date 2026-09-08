import type { ReactNode } from 'react';
import type { NavGlyphKey } from '@/layouts/nav-items';

/** Consistent local vector icons for the Owner-requested navigation refinement. */
const shapes: Record<NavGlyphKey, ReactNode> = {
  floor: <><path d="M3 21V6l9-3 9 3v15M3 10h18M7 21V14h10v7M7 17h10M1 21h22" /><path d="M9 7h6" /></>,
  clock: <><circle cx="12" cy="12" r="9" /><path d="M12 7v5l3 2" /></>,
  jobs: <><rect x="5" y="4" width="14" height="17" rx="2" /><path d="M9 4V2h6M9 10h6M9 14h6M9 18h3" /></>,
  customers: <><circle cx="10" cy="8" r="3.5" /><path d="M3 21v-2a7 7 0 0 1 14 0v2M17 5a3 3 0 0 1 0 6M21 21v-2a7 7 0 0 0-3-5.7" /></>,
  money: <><rect x="3" y="6" width="18" height="14" rx="3" /><path d="M3 9V6a2 2 0 0 1 1.5-1.9L17 2v4M16 11h5v5h-5a2.5 2.5 0 0 1 0-5Z" /><path d="M16.5 13.5h.01" /></>,
  parts: <><path d="m12 2 9 5v10l-9 5-9-5V7l9-5Zm0 10 9-5M12 12 3 7m9 5v10M7.5 4.5l9 5v4" /></>,
  team: <><circle cx="12" cy="7" r="3" /><path d="M6 21v-3a6 6 0 0 1 12 0v3M5 7a3 3 0 0 0 0 6M2 21v-2a5 5 0 0 1 2-4M19 7a3 3 0 0 1 0 6M22 21v-2a5 5 0 0 0-2-4" /></>,
  reports: <><path d="M4 3v18h17M8 16v-4M13 16V8M18 16V5" /></>,
};

export function NavGlyph({ glyphKey, active }: { glyphKey: NavGlyphKey; active: boolean }) {
  return <svg className="nav-glyph" data-glyph={glyphKey} data-selected={active} viewBox="0 0 24 24" width="22" height="22" fill="none" stroke="currentColor" strokeWidth="1.65" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">{shapes[glyphKey]}</svg>;
}
