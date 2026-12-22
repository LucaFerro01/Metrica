import { Activity, CalendarDays, ChartLine, LayoutDashboard, Library, ListChecks, Upload, User, type LucideIcon } from 'lucide-react';
import { ANALYSIS_ROUTE, CALENDAR_ROUTE, DASHBOARD_ROUTE, LIBRARY_ROUTE, PLANS_ROUTE } from '@/shared/lib/routes';

export interface NavItem {
  to:
    | typeof DASHBOARD_ROUTE
    | typeof LIBRARY_ROUTE
    | typeof CALENDAR_ROUTE
    | typeof PLANS_ROUTE
    | '/activities'
    | '/upload'
    | typeof ANALYSIS_ROUTE
    | '/profilo';
  /** Chiave di traduzione dell'etichetta. */
  labelKey:
    | 'nav.dashboard'
    | 'nav.library'
    | 'nav.calendar'
    | 'nav.plans'
    | 'nav.activities'
    | 'nav.upload'
    | 'nav.analysis'
    | 'nav.profile';
  icon: LucideIcon;
  /**
   * Etichetta più corta per la barra in basso, dove a 375 px otto voci lasciano circa 43 px a ciascuna: le etichette di più di otto
   * caratteri (o larghe, come «Calendar») verrebbero troncate. La barra laterale usa sempre quella intera.
   */
  shortLabelKey?: 'nav.short.dashboard' | 'nav.short.calendar' | 'nav.short.activities' | 'nav.short.analysis';
}

/** Voci della navigazione principale, condivise dalla barra in basso (telefono) e da quella laterale (desktop). */
export const navItems: readonly NavItem[] = [
  { to: DASHBOARD_ROUTE, labelKey: 'nav.dashboard', shortLabelKey: 'nav.short.dashboard', icon: LayoutDashboard },
  { to: LIBRARY_ROUTE, labelKey: 'nav.library', icon: Library },
  { to: CALENDAR_ROUTE, labelKey: 'nav.calendar', shortLabelKey: 'nav.short.calendar', icon: CalendarDays },
  { to: PLANS_ROUTE, labelKey: 'nav.plans', icon: ListChecks },
  { to: '/activities', labelKey: 'nav.activities', shortLabelKey: 'nav.short.activities', icon: Activity },
  { to: '/upload', labelKey: 'nav.upload', icon: Upload },
  { to: ANALYSIS_ROUTE, labelKey: 'nav.analysis', shortLabelKey: 'nav.short.analysis', icon: ChartLine },
  { to: '/profilo', labelKey: 'nav.profile', icon: User },
];
