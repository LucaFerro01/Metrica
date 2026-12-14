import { Activity, ChartLine, Upload, User, type LucideIcon } from 'lucide-react';
import { ANALYSIS_ROUTE } from '@/shared/lib/routes';

export interface NavItem {
  to: '/activities' | '/upload' | '/analisi' | '/profilo';
  /** Chiave di traduzione dell'etichetta. */
  labelKey: 'nav.activities' | 'nav.upload' | 'nav.analysis' | 'nav.profile';
  icon: LucideIcon;
}

/** Voci della navigazione principale, condivise dalla barra in basso (telefono) e da quella laterale (desktop). */
export const navItems: readonly NavItem[] = [
  { to: '/activities', labelKey: 'nav.activities', icon: Activity },
  { to: '/upload', labelKey: 'nav.upload', icon: Upload },
  { to: ANALYSIS_ROUTE, labelKey: 'nav.analysis', icon: ChartLine },
  { to: '/profilo', labelKey: 'nav.profile', icon: User },
];
