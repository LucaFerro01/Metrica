import { useRouter } from '@tanstack/react-router';
import { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, PageHeader } from '@/shared/ui';
import { IdentityRequestError, isUnauthenticated } from '../problem';
import type { ProfileError } from '../profileSearch';
import { useUnauthenticated } from '../useUnauthenticated';
import { AccountSection } from './AccountSection';
import { ChangePasswordSection } from './ChangePasswordSection';
import { CredentialsSection } from './CredentialsSection';
import { StravaSection } from './StravaSection';
import { useAccount } from './useAccount';

/**
 * Pagina Profilo (T13; REQ-005, REQ-007, REQ-008, REQ-022). Chiama `identity` con il cookie `metrica.identity`: se è
 * scaduto mentre la sessione del gateway vale ancora (401 `unauthenticated`) porta a `/accedi?next=/profilo`.
 * `?error=` (codice fisso, già validato dalla rotta) è l'esito di un collegamento Strava non riuscito: si mostra tradotto
 * e l'indirizzo viene ripulito (nessun testo del server).
 */
export function ProfilePage({ error }: { error?: ProfileError }) {
  const { t } = useTranslation();
  const router = useRouter();
  // Il messaggio resta anche dopo che l'indirizzo è stato ripulito.
  const [linkError] = useState(error);

  useEffect(() => {
    // Qualunque parametro (anche non valido) esce dall'indirizzo: il Profilo non ne usa altri.
    if (router.state.location.searchStr) void router.navigate({ to: '/profilo', search: {}, replace: true });
  }, [router]);

  const handleUnauthenticated = useUnauthenticated();
  const query = useAccount();
  const failure = query.error instanceof IdentityRequestError ? query.error.failure : undefined;

  useEffect(() => {
    handleUnauthenticated(failure);
  }, [failure, handleUnauthenticated]);

  return (
    <div className="mx-auto w-full max-w-xl min-w-0">
      <PageHeader title={t('auth.profile.title')} />
      {linkError ? (
        <p role="alert" className="mb-4 rounded-lg border border-danger bg-surface p-3 text-sm text-danger">
          {t(`auth.profile.linkError.${linkError}`)}
        </p>
      ) : null}
      {query.data ? (
        <div className="flex flex-col gap-6">
          <AccountSection account={query.data} onUnauthenticated={handleUnauthenticated} />
          {query.data.hasPassword ? (
            <ChangePasswordSection onUnauthenticated={handleUnauthenticated} />
          ) : (
            <CredentialsSection onUnauthenticated={handleUnauthenticated} />
          )}
          <StravaSection account={query.data} onUnauthenticated={handleUnauthenticated} />
        </div>
      ) : query.isError ? (
        isUnauthenticated(failure) ? null : (
          <div className="flex flex-col items-start gap-4">
            <p role="alert" className="text-danger">
              {t('auth.profile.loadError')}
            </p>
            <Button onClick={() => void query.refetch()}>{t('auth.profile.retry')}</Button>
          </div>
        )
      ) : (
        <p role="status" className="text-muted">
          {t('auth.profile.loading')}
        </p>
      )}
    </div>
  );
}
