import { useTranslation } from 'react-i18next';
import { TableDisclosure } from '@/shared/ui';
import { addDays, formatUtcDay, isoWeek, weekStarts } from '../data/dates';
import type { DayRange } from '../data/dates';
import type { CalendarList } from '../data/trainingPlanApi';
import { ScrollRegion } from '../display/ScrollRegion';
import type { CalendarIndex } from './calendarIndex';
import { useAdherenceText, useStatusText } from './entryText';
import { usePlannedText } from './plannedText';

// Tabelle equivalenti alla griglia (REQ-038, REQ-034): ogni voce con giorno, sport, stato, aderenza e carico pianificato, e i totali per
// giorno e per settimana (parziali «almeno … (parziale)»). Non sono nel DOM finché non si aprono («Mostra la tabella dei valori»).

const cell = 'border-b border-border px-3 py-2 text-left align-top text-sm';

export function EntriesTable({ range, entries, index, locale }: { range: DayRange; entries: CalendarList['entries']; index: CalendarIndex; locale: string }) {
  const { t } = useTranslation();
  const plannedText = usePlannedText();
  const adherenceText = useAdherenceText();
  const statusText = useStatusText();
  const entriesLabel = t('trainingPlan.calendar.table.entriesLabel');
  const weeksLabel = t('trainingPlan.calendar.totals.title');
  const daysLabel = t('trainingPlan.calendar.table.daysLabel');
  // Un giorno per riga, solo quelli con voci (il servizio non somma i giorni vuoti), nell'ordine del calendario.
  const days = [...index.dayTotals.values()].filter((day) => day.day >= range.from && day.day <= range.to && day.entryCount > 0).sort((a, b) => a.day.localeCompare(b.day));
  const headers = ['day', 'entry', 'sport', 'state', 'adherence', 'duration', 'distance', 'load'] as const;
  return (
    <section aria-labelledby="calendar-table" className="flex min-w-0 flex-col gap-3">
      <h2 id="calendar-table" className="text-lg font-semibold">
        {t('trainingPlan.calendar.table.title')}
      </h2>
      <TableDisclosure>
        <div className="flex min-w-0 flex-col gap-4">
          <ScrollRegion label={entriesLabel}>
            <table aria-label={entriesLabel} className="w-full min-w-max border-collapse">
              <thead>
                <tr>
                  {headers.map((header) => (
                    <th key={header} scope="col" className={cell}>
                      {t(`trainingPlan.calendar.table.${header}`)}
                    </th>
                  ))}
                </tr>
              </thead>
              <tbody>
                {entries.map((entry) => {
                  const status = statusText(entry);
                  return (
                    <tr key={entry.id}>
                      <td className={cell}>{entry.day}</td>
                      <th scope="row" className={`${cell} font-medium`}>
                        {entry.title}
                      </th>
                      <td className={cell}>{t(`trainingPlan.library.sports.${entry.sport}`, { defaultValue: entry.sport })}</td>
                      <td className={cell}>{[status.primaryText, status.dissolvedText].filter(Boolean).join('. ')}</td>
                      <td className={cell}>{adherenceText(entry.adherence) ?? '–'}</td>
                      <td className={cell}>{plannedText.duration(entry.planned)}</td>
                      <td className={cell}>{plannedText.distance(entry.planned)}</td>
                      <td className={cell}>{plannedText.load(entry.planned)}</td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </ScrollRegion>
          {days.length === 0 ? (
            <p className="text-sm text-muted">{t('trainingPlan.calendar.table.noDays')}</p>
          ) : (
            <ScrollRegion label={daysLabel}>
              <table aria-label={daysLabel} className="w-full min-w-max border-collapse">
                <thead>
                  <tr>
                    {(['day', 'entries', 'duration', 'distance', 'load'] as const).map((header) => (
                      <th key={header} scope="col" className={cell}>
                        {t(`trainingPlan.calendar.table.${header}`)}
                      </th>
                    ))}
                  </tr>
                </thead>
                <tbody>
                  {days.map((day) => (
                    <tr key={day.day}>
                      <th scope="row" className={`${cell} font-medium`}>
                        {day.day}
                      </th>
                      <td className={cell}>{t('trainingPlan.calendar.count', { count: day.entryCount })}</td>
                      <td className={cell}>{plannedText.duration(day.planned)}</td>
                      <td className={cell}>{plannedText.distance(day.planned)}</td>
                      <td className={cell}>{plannedText.load(day.planned)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </ScrollRegion>
          )}
          <ScrollRegion label={weeksLabel}>
            <table aria-label={weeksLabel} className="w-full min-w-max border-collapse">
              <thead>
                <tr>
                  {(['week', 'entries', 'duration', 'distance', 'load'] as const).map((header) => (
                    <th key={header} scope="col" className={cell}>
                      {t(`trainingPlan.calendar.table.${header}`)}
                    </th>
                  ))}
                </tr>
              </thead>
              <tbody>
                {weekStarts(range).map((start) => {
                  const totals = index.weekTotals.get(start);
                  const label = t('trainingPlan.calendar.totals.week', {
                    week: isoWeek(start).week,
                    from: formatUtcDay(start, locale, { day: 'numeric', month: 'short' }),
                    to: formatUtcDay(addDays(start, 6), locale, { day: 'numeric', month: 'short' }),
                  });
                  return (
                    <tr key={start}>
                      <th scope="row" className={`${cell} font-medium`}>
                        {label}
                      </th>
                      <td className={cell}>{t('trainingPlan.calendar.count', { count: totals?.entryCount ?? 0 })}</td>
                      <td className={cell}>{totals && totals.entryCount > 0 ? plannedText.duration(totals.planned) : '–'}</td>
                      <td className={cell}>{totals && totals.entryCount > 0 ? plannedText.distance(totals.planned) : '–'}</td>
                      <td className={cell}>{totals && totals.entryCount > 0 ? plannedText.load(totals.planned) : '–'}</td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </ScrollRegion>
        </div>
      </TableDisclosure>
    </section>
  );
}
