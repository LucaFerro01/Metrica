import { useQueryClient } from '@tanstack/react-query';
import { useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, buttonClassName } from '@/shared/ui';
import { unlinkStrava, type Account } from '../accountApi';
import { failureCode, type IdentityFailure } from '../problem';
import { stravaLinkUrl } from '../returnUrl';
import { useStravaAvailable } from '../useStravaAvailable';
import { ProfileSection } from './ProfileSection';
import { ReauthNotice } from './ReauthNotice';
import { StravaSyncPanel } from './StravaSyncPanel';
import { accountQueryKey } from './useAccount';
import { syncQueryKey } from './useStravaSync';

/** Stato del collegamento (`stravaStatus` di `/account/me`): `reauth_required` va ricollegato, altro = attivo. */
function linkState(account: Account): 'none' | 'active' | 'reauth' {
  if (!account.stravaLinked) return 'none';
  return account.stravaStatus === 'reauth_required' ? 'reauth' : 'active';
}

/**
 * Strava (REQ-009, REQ-010, AC-009; REQ-023, AC-013): stato del collegamento, «Collega» / «Ricollega» (navigazione a
 * pagina intera verso `link`, con ritorno al profilo), «Scollega» (con l'errore chiaro `strava-last-login` se è l'unico
 * modo di accesso) e, a collegamento attivo, lo stato della sincronizzazione con «Sincronizza ora».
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
  const state = linkState(account);

  async function onUnlink() {
    if (submitting.current) return;
    submitting.current = true;
    setPending(true);
    setError(undefined);
    const result = await unlinkStrava();
    submitting.current = false;
    setPending(false);
    if (result.ok) {
      queryClient.setQueryData(accountQueryKey, { ...account, stravaLinked: false, stravaStatus: 'none' });
      // Lo stato di sincronizzazione di un collegamento che non c'è più non va riproposto a un nuovo collegamento.
      queryClient.removeQueries({ queryKey: syncQueryKey });
    } else if (!onUnauthenticated(result.failure)) {
      setError(failureCode(result.failure) === 'strava-last-login' ? 'last-login' : 'generic');
    }
  }

  return (
    <ProfileSection title={t('auth.profile.strava.title')}>
      <p className="text-sm">{state === 'none' ? t('auth.profile.strava.notLinked') : t('auth.profile.strava.linked')}</p>
      {error ? (
        <p role="alert" className="text-sm text-danger">
          {error === 'last-login' ? t('auth.profile.strava.lastLogin') : t('auth.profile.strava.failed')}
        </p>
      ) : null}
      {state === 'reauth' ? <ReauthNotice /> : null}
      {state === 'active' ? <StravaSyncPanel /> : null}
      {state !== 'none' ? (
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
