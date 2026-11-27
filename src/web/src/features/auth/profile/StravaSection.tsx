import { useQueryClient } from '@tanstack/react-query';
import { useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, buttonClassName } from '@/shared/ui';
import { unlinkStrava, type Account } from '../accountApi';
import { failureCode, type IdentityFailure } from '../problem';
import { stravaLinkUrl } from '../returnUrl';
import { useStravaAvailable } from '../useStravaAvailable';
import { ProfileSection } from './ProfileSection';
import { accountQueryKey } from './useAccount';

/**
 * Strava (REQ-009, REQ-010, AC-009): stato, «Collega» (navigazione a pagina intera verso `link`, con ritorno al
 * profilo) e «Scollega» (con l'errore chiaro `strava-last-login` se è l'unico modo di accesso).
 */
export function StravaSection({
  account,
  onUnauthenticated,
}: {
  account: Account;
  onUnauthenticated: (failure: IdentityFailure) => boolean;
}) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const providers = useStravaAvailable();
  const submitting = useRef(false);
  const [error, setError] = useState<'last-login' | 'generic'>();
  const [pending, setPending] = useState(false);

  async function onUnlink() {
    if (submitting.current) return;
    submitting.current = true;
    setPending(true);
    setError(undefined);
    const result = await unlinkStrava();
    submitting.current = false;
    setPending(false);
    if (result.ok) {
      queryClient.setQueryData(accountQueryKey, { ...account, stravaLinked: false });
    } else if (!onUnauthenticated(result.failure)) {
      setError(failureCode(result.failure) === 'strava-last-login' ? 'last-login' : 'generic');
    }
  }

  return (
    <ProfileSection title={t('auth.profile.strava.title')}>
      <p className="text-sm">
        {account.stravaLinked ? t('auth.profile.strava.linked') : t('auth.profile.strava.notLinked')}
      </p>
      {error ? (
        <p role="alert" className="text-sm text-danger">
          {error === 'last-login' ? t('auth.profile.strava.lastLogin') : t('auth.profile.strava.failed')}
        </p>
      ) : null}
      {account.stravaLinked ? (
        <Button variant="secondary" onClick={() => void onUnlink()} disabled={pending} className="self-start">
          {t('auth.profile.strava.unlink')}
        </Button>
      ) : providers.data === true ? (
        // Navigazione a pagina intera: identity manda a Strava e, al ritorno, riporta al profilo.
        <a href={stravaLinkUrl()} className={buttonClassName('secondary', 'self-start')}>
          {t('auth.profile.strava.link')}
        </a>
      ) : providers.data === false ? (
        <p className="text-sm text-muted">{t('auth.profile.strava.unavailable')}</p>
      ) : null}
    </ProfileSection>
  );
}
