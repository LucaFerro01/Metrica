import { Outlet } from '@tanstack/react-router';
import { LogOut } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { useSession, useSessionWatcher, useSignOut } from '@/features/auth';
import { Button } from '@/shared/ui';
import { BottomNav } from './BottomNav';
import { SettingsMenu } from './SettingsMenu';
import { SideNav } from './SideNav';

/**
 * Guscio dell'applicazione con due modalità di layout (DEC-015, REQ-037):
 * - sotto 768 px: intestazione a riga unica in alto (titolo, utente, «Esci», impostazioni), contenuto a colonna e navigazione in basso;
 * - da 768 px: intestazione a riga unica, barra laterale a sinistra e contenuto.
 * Altezza con `dvh` (la barra degli indirizzi dei telefoni cambia l'altezza visibile), margini sicuri
 * con `env(safe-area-inset-*)` (richiedono `viewport-fit=cover` in index.html) e `min-w-0` sul contenuto
 * perché nulla allarghi la pagina oltre la viewport.
 */
export function AppShell() {
  const { t } = useTranslation();
  const session = useSession();
  const { signOut, pending, failed } = useSignOut();
  useSessionWatcher();
  return (
    <div className="flex min-h-dvh flex-col bg-background pr-[env(safe-area-inset-right)] pl-[env(safe-area-inset-left)] text-foreground">
      <header className="sticky top-0 z-20 border-b border-border bg-surface pt-[env(safe-area-inset-top)]">
        {/* Una sola riga: titolo a sinistra; utente, «Esci» e ingranaggio delle impostazioni (tema e lingua) a destra. */}
        <div className="flex min-h-14 items-center justify-between gap-2 px-4 md:px-6">
          <span className="min-w-0 truncate text-lg font-semibold tracking-tight">{t('app.name')}</span>
          <div className="flex min-w-0 items-center gap-2">
            {session.data ? (
              <span className="min-w-0 truncate text-sm text-muted" title={session.data.displayName}>
                <span className="sr-only">{t('auth.user')}</span>
                {session.data.displayName}
              </span>
            ) : null}
            <Button variant="secondary" className="shrink-0" onClick={signOut} disabled={pending}>
              <LogOut aria-hidden="true" className="size-4" />
              {t('auth.signOut')}
            </Button>
            <SettingsMenu />
          </div>
        </div>
        {failed ? (
          <p role="alert" className="border-t border-border px-4 py-2 text-sm text-danger md:px-6">
            {t('auth.signOutFailed')}
          </p>
        ) : null}
      </header>
      <div className="flex min-h-0 flex-1">
        <SideNav />
        <main className="min-w-0 flex-1 px-4 pt-6 pb-[calc(5rem+env(safe-area-inset-bottom))] md:px-8 md:pt-8 md:pb-8">
          <Outlet />
        </main>
      </div>
      <BottomNav />
    </div>
  );
}
