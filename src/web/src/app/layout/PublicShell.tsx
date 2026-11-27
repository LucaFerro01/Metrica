import { Outlet } from '@tanstack/react-router';
import { useTranslation } from 'react-i18next';
import { LanguageSwitch } from './LanguageSwitch';
import { ThemeToggle } from './ThemeToggle';

/**
 * Guscio delle pagine pubbliche (Accedi, Registrati; DEC-012): intestazione con il nome dell'app, tema e lingua, e il
 * contenuto in una colonna stretta. NON ha la navigazione dell'app né il comando «Esci»: chi arriva qui non ha una
 * sessione. Stessi accorgimenti dell'`AppShell` (dvh, margini sicuri, `min-w-0`).
 */
export function PublicShell() {
  const { t } = useTranslation();
  return (
    <div className="flex min-h-dvh flex-col bg-background pr-[env(safe-area-inset-right)] pb-[env(safe-area-inset-bottom)] pl-[env(safe-area-inset-left)] text-foreground">
      <header className="border-b border-border bg-surface pt-[env(safe-area-inset-top)]">
        <div className="flex min-h-14 items-center justify-between gap-2 px-4 md:px-6">
          <span className="min-w-0 truncate text-lg font-semibold tracking-tight">{t('app.name')}</span>
          <div className="flex shrink-0 items-center gap-2">
            <ThemeToggle />
            <LanguageSwitch />
          </div>
        </div>
      </header>
      <main className="mx-auto w-full max-w-md min-w-0 flex-1 px-4 py-10 md:py-16">
        <Outlet />
      </main>
    </div>
  );
}
