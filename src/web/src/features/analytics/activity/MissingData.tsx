import { Link } from '@tanstack/react-router';
import { useTranslation } from 'react-i18next';
import { ANALYSIS_ROUTE } from '@/shared/lib/routes';
import { inviteFor, knownReason, type MissingItem, type MissingTarget } from './activityModel';

const linkClass = 'inline-flex min-h-11 items-center font-medium text-accent underline underline-offset-4';

/** Dati mancanti per le metriche di zona e carico: che cosa manca, perché (da codice) e che cosa può fare l'utente. */
export function MissingData({ items, sport }: { items: readonly MissingItem[]; sport: string }) {
  const { t } = useTranslation();
  const title = t('analytics.activity.missing.title');

  const label = (target: MissingTarget): string => {
    switch (target.kind) {
      case 'zones':
        return t('analytics.activity.zones.title', { metric: t(`analytics.zones.metrics.${target.metric}`) });
      case 'tss':
        return t('analytics.activity.missing.labels.tss');
      case 'tss-primary': {
        const key = sport === 'ride' || sport === 'run' || sport === 'swim' ? sport : 'other';
        return t(`analytics.activity.missing.labels.tssPrimary.${key}`);
      }
      case 'intensity-factor':
        return t('analytics.activity.missing.labels.intensityFactor');
      case 'normalized-power':
        return t('analytics.activity.missing.labels.normalizedPower');
      case 'pace':
        return t('analytics.activity.missing.labels.pace');
      case 'other':
        return t('analytics.activity.missing.labels.other');
    }
  };

  return (
    <div className="min-w-0">
      <h3 className="text-base font-semibold">{title}</h3>
      <p className="mb-2 text-sm text-muted">{t('analytics.activity.missing.description')}</p>
      <ul aria-label={title} className="flex min-w-0 flex-col gap-3">
        {items.map((item) => {
          const reason = knownReason(item.reason);
          const invite = inviteFor(item.reason);
          return (
            <li key={item.id} className="min-w-0 rounded-lg border border-border bg-surface p-3 break-words">
              <p>
                <span className="font-medium">{label(item.target)}</span>
                {': '}
                {t(`analytics.activity.missing.reasons.${reason ?? 'unknown'}`)}
              </p>
              {invite ? <p className="mt-1 text-sm text-muted">{t(`analytics.activity.missing.invites.${invite}`)}</p> : null}
              {invite === 'threshold' || invite === 'thresholdInvalid' || invite === 'limits' ? (
                <Link to={ANALYSIS_ROUTE} className={linkClass}>
                  {t(invite === 'limits' ? 'analytics.activity.missing.links.limits' : 'analytics.activity.missing.links.threshold')}
                </Link>
              ) : null}
            </li>
          );
        })}
      </ul>
    </div>
  );
}
