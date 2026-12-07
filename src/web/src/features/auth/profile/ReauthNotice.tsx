import { useTranslation } from 'react-i18next';
import { buttonClassName } from '@/shared/ui';
import { stravaLinkUrl } from '../returnUrl';

/** Collegamento da rifare (REQ-023): l'avviso con il rimedio, «Ricollega Strava». Lo usano la sezione Strava e lo stato di sincronizzazione. */
export function ReauthNotice() {
  const { t } = useTranslation();
  return (
    <div className="flex flex-col items-start gap-3">
      <p role="alert" className="text-sm text-danger">
        {t('auth.profile.strava.reauthRequired')}
      </p>
      <a href={stravaLinkUrl()} className={buttonClassName('primary', 'self-start')}>
        {t('auth.profile.strava.relink')}
      </a>
    </div>
  );
}
