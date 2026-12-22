import { useTranslation } from 'react-i18next';
import { cn } from '@/shared/ui';
import { useAdherenceText, useStatusText } from '../calendar/entryText';
import type { PrimaryStatus } from '../calendar/entryStatus';
import { usePlannedText } from '../calendar/plannedText';
import { formatUtcDay } from '../data/dates';
import type { Dashboard } from '../data/trainingPlanApi';
import { DashSection } from './DashSection';

// Settimana corrente (REQ-036, AC-026): le voci del lunedì-domenica UTC con sport, stato e aderenza di volume. Un abbinamento sciolto lascia la
// voce «non svolta» o «pianificata» ma lo dice con il motivo; il multisport è pianificato e mai abbinato.

const STATUS_STYLE: Record<PrimaryStatus, string> = {
  planned: 'border-border text-foreground',
  missed: 'border-danger text-danger',
  notMatchable: 'border-border text-muted',
  matchedAutomatic: 'border-accent text-foreground',
  matchedManual: 'border-accent text-foreground',
};

export function WeekSection({ data, locale }: { data: Dashboard; locale: string }) {
  const { t } = useTranslation();
  const plannedText = usePlannedText();
  const adherenceText = useAdherenceText();
  const statusText = useStatusText();
  const longDay = (day: string) => formatUtcDay(day, locale, { weekday: 'long', day: 'numeric', month: 'long' });
  const shortDay = (day: string) => formatUtcDay(day, locale, { weekday: 'short', day: 'numeric', month: 'short' });

  return (
    <DashSection title={t('trainingPlan.dashboard.week.title')}>
      <p className="text-sm text-muted">
        {t('trainingPlan.dashboard.week.range', {
          from: longDay(data.week.from),
          to: formatUtcDay(data.week.to, locale, { weekday: 'long', day: 'numeric', month: 'long', year: 'numeric' }),
          today: longDay(data.today),
        })}
      </p>
      {data.entries.length === 0 ? (
        <p className="text-muted">{t('trainingPlan.dashboard.week.empty')}</p>
      ) : (
        <ul aria-label={t('trainingPlan.dashboard.week.listLabel')} className="m-0 flex min-w-0 list-none flex-col gap-2 p-0">
          {data.entries.map((entry) => {
            const status = statusText(entry);
            const matched = status.primary === 'matchedAutomatic' || status.primary === 'matchedManual';
            const adherence = adherenceText(entry.adherence);
            return (
              <li key={entry.id} className="flex min-w-0 flex-col gap-1 rounded-lg border border-border bg-background p-3">
                <p className="text-sm font-semibold break-words">{entry.title}</p>
                <p className="flex min-w-0 flex-wrap items-center gap-x-2 gap-y-1 text-sm">
                  <span className="text-muted">
                    {shortDay(entry.day)}
                    {' · '}
                    {t(`trainingPlan.library.sports.${entry.sport}`, { defaultValue: entry.sport })}
                  </span>
                  <span className={cn('rounded-full border px-2 py-0.5 text-xs font-medium', STATUS_STYLE[status.primary])}>{status.primaryText}</span>
                </p>
                {status.dissolvedText ? <p className="text-sm text-muted">{status.dissolvedText}</p> : null}
                {matched ? (
                  <p className="text-sm">
                    {adherence ? t('trainingPlan.calendar.adherence.line', { value: adherence }) : t('trainingPlan.calendar.adherence.unavailable')}
                  </p>
                ) : null}
                <p className="text-sm text-muted">{plannedText.line(entry.planned)}</p>
              </li>
            );
          })}
        </ul>
      )}
    </DashSection>
  );
}
