import { useEffect } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, PageHeader } from '@/shared/ui';
import { IdentityRequestError, isUnauthenticated } from '../problem';
import { useUnauthenticated } from '../useUnauthenticated';
import { AccountSection } from './AccountSection';
import { ChangePasswordSection } from './ChangePasswordSection';
import { CredentialsSection } from './CredentialsSection';
import { StravaSection } from './StravaSection';
import { useAccount } from './useAccount';

/**
 * Pagina Profilo (T13; REQ-005, REQ-007, REQ-008, REQ-022). Chiama `identity` con il cookie `metrica.identity`: se è
 * scaduto mentre la sessione del gateway vale ancora (401 `unauthenticated`) porta a `/accedi?next=/profilo`.
 */
export function ProfilePage() {
  const { t } = useTranslation();
  const handleUnauthenticated = useUnauthenticated();
  const query = useAccount();
  const failure = query.error instanceof IdentityRequestError ? query.error.failure : undefined;

  useEffect(() => {
    handleUnauthenticated(failure);
  }, [failure, handleUnauthenticated]);

  return (
    <div className="mx-auto w-full max-w-xl min-w-0">
      <PageHeader title={t('auth.profile.title')} />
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
