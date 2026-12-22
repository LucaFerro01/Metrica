import { useTranslation } from 'react-i18next';
import { cn } from '@/shared/ui';
import { usePlannedText } from '../calendar/plannedText';
import { formatUtcDay } from '../data/dates';
import type { Dashboard } from '../data/trainingPlanApi';
import { DashSection } from './DashSection';

// Prossimi allenamenti (REQ-036): i primi cinque ancora da svolgere da oggi in poi, entro l'orizzonte del servizio (90 giorni).

export function UpcomingSection({ data, locale }: { data: Dashboard; locale: string }) {
  const { t } = useTranslation();
  const plannedText = usePlannedText();
  return (
    <DashSection title={t('trainingPlan.dashboard.upcoming.title')}>
      <p className="text-sm text-muted">{t('trainingPlan.dashboard.upcoming.scope')}</p>
      {data.upcoming.length === 0 ? (
        <p className="text-muted">{t('trainingPlan.dashboard.upcoming.empty')}</p>
      ) : (
        <ul aria-label={t('trainingPlan.dashboard.upcoming.listLabel')} className="m-0 flex min-w-0 list-none flex-col gap-2 p-0">
          {data.upcoming.map((item) => {
            const notMatchable = item.state === 'notMatchable';
            return (
              <li key={item.entryId} className="flex min-w-0 flex-col gap-1 rounded-lg border border-border bg-background p-3">
                <p className="text-sm font-semibold break-words">{item.title}</p>
                <p className="flex min-w-0 flex-wrap items-center gap-x-2 gap-y-1 text-sm">
                  <span className="text-muted">
                    {formatUtcDay(item.day, locale, { weekday: 'short', day: 'numeric', month: 'short' })}
                    {' · '}
                    {t(`trainingPlan.library.sports.${item.sport}`, { defaultValue: item.sport })}
                  </span>
                  <span className={cn('rounded-full border px-2 py-0.5 text-xs font-medium', notMatchable ? 'border-border text-muted' : 'border-border text-foreground')}>
                    {t(`trainingPlan.calendar.state.${notMatchable ? 'notMatchable' : 'planned'}`)}
                  </span>
                </p>
                <p className="text-sm text-muted">{plannedText.line(item.planned)}</p>
              </li>
            );
          })}
        </ul>
      )}
    </DashSection>
  );
}
