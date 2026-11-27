import { useTranslation } from 'react-i18next';
import { PageHeader } from '@/shared/ui';
import type { LoginNotice } from './loginSearch';

/**
 * Segnaposto della pagina di accesso (T12): solo il titolo e gli avvisi di uscita. La sostituisce T13 con il
 * form (email e password, Strava).
 */
export function LoginPage({ notice }: { notice?: LoginNotice }) {
  const { t } = useTranslation();
  return (
    <main className="mx-auto w-full max-w-md min-w-0 px-4 py-10 md:py-16">
      <PageHeader title={t('auth.login.title')} />
      {notice ? (
        <p role="alert" className="rounded-lg border border-border bg-surface p-3 text-sm">
          {t(`auth.login.notice.${notice}`)}
        </p>
      ) : null}
    </main>
  );
}
