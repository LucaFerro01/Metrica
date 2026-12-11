import { useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { useId } from 'react';
import { useTranslation } from 'react-i18next';
import { analyticsKeys, fetchRecords, type RecordEntry, type RecordsResponse } from '../data/analyticsApi';
import { Explanation } from '../display/Explanation';
import { QueryBody } from '../display/QueryBody';
import { ScrollRegion } from '../display/ScrollRegion';
import { useReadFormat, type ReadFormat } from '../display/useReadFormat';
import { AnalysisSection } from '../page/AnalysisSection';
import { useReportRecomputing } from '../page/recomputingContext';

/** Gli sport che hanno record, nell'ordine della risposta. */
const SPORTS = ['run', 'ride', 'swim'] as const;
type RecordSport = (typeof SPORTS)[number];

const WINDOWS = ['1km', '5km', '10km', 'half', 'marathon', '5s', '1min', '5min', '20min', '60min', '100m', '400m', '1500m'] as const;
type WindowKey = (typeof WINDOWS)[number];

function windowKey(value: string): WindowKey | undefined {
  return WINDOWS.find((known) => known === value);
}

/**
 * Sezione Record personali (REQ-014, REQ-027): le 13 voci raggruppate per sport, ciascuna con valore (watt o tempo), data e
 * collegamento all'attività da cui viene, oppure il motivo dell'assenza (da codice). Una spiegazione per ogni gruppo.
 */
export function RecordsSection() {
  const { t } = useTranslation();
  const query = useQuery({ queryKey: analyticsKeys.records(), queryFn: ({ signal }) => fetchRecords(signal), retry: false });
  useReportRecomputing('records', query.data?.recomputing === true);

  return (
    <AnalysisSection id="records" title={t('analytics.sections.records')} description={t('analytics.records.description')}>
      <QueryBody query={query} loadingLabel={t('analytics.records.loading')}>
        {(data) => <RecordsResult data={data} />}
      </QueryBody>
    </AnalysisSection>
  );
}

function RecordsResult({ data }: { data: RecordsResponse }) {
  const { t } = useTranslation();
  const hasAny = data.items.some((item) => typeof item.value === 'number');
  return (
    <div className="flex min-w-0 flex-col gap-4">
      {hasAny ? null : <p className="text-muted">{t('analytics.records.none')}</p>}
      <div className="grid min-w-0 gap-4 lg:grid-cols-2">
        {SPORTS.map((sport) => (
          <SportRecords key={sport} sport={sport} items={data.items.filter((item) => item.sport === sport && windowKey(item.windowKey))} algorithmVersion={data.algorithmVersion} />
        ))}
      </div>
    </div>
  );
}

function SportRecords({ sport, items, algorithmVersion }: { sport: RecordSport; items: RecordEntry[]; algorithmVersion: number }) {
  const { t } = useTranslation();
  const format = useReadFormat();
  const headingId = useId();
  const sportName = t(`activities.sport.${sport}`);
  if (items.length === 0) return null;
  const label = t('analytics.records.tableLabel', { sport: sportName });
  const method = items[0]?.kind === 'power' ? 'best-power-sliding-window' : 'best-time-sliding-window';
  return (
    <article aria-labelledby={headingId} className="flex min-w-0 flex-col gap-3 rounded-xl border border-border bg-surface p-4">
      <h3 id={headingId} className="text-base font-semibold">
        {sportName}
      </h3>
      <ScrollRegion label={label}>
        <table aria-label={label} className="w-full border-collapse text-sm">
          <thead>
            <tr className="text-left text-muted">
              <th scope="col" className="px-3 py-2 font-medium">
                {t('analytics.records.columns.window')}
              </th>
              <th scope="col" className="px-3 py-2 font-medium">
                {t('analytics.records.columns.value')}
              </th>
              <th scope="col" className="px-3 py-2 font-medium">
                {t('analytics.records.columns.date')}
              </th>
              <th scope="col" className="px-3 py-2 font-medium">
                {t('analytics.records.columns.activity')}
              </th>
            </tr>
          </thead>
          <tbody>
            {items.map((item) => (
              <RecordRow key={item.windowKey} item={item} sportName={sportName} format={format} />
            ))}
          </tbody>
        </table>
      </ScrollRegion>
      <Explanation subject={sportName} method={method} algorithmVersion={algorithmVersion} />
    </article>
  );
}

function RecordRow({ item, sportName, format }: { item: RecordEntry; sportName: string; format: ReadFormat }) {
  const { t } = useTranslation();
  const key = windowKey(item.windowKey);
  if (!key) return null;
  const window = t(`analytics.records.windows.${key}`);
  const value = item.value;
  if (typeof value !== 'number' || !Number.isFinite(value)) {
    const reason = item.omittedReason === 'insufficient-data' ? 'insufficient-data' : 'unknown';
    return (
      <tr className="border-t border-border align-top">
        <th scope="row" className="px-3 py-2 text-left font-normal">
          {window}
        </th>
        <td colSpan={3} className="px-3 py-2 text-muted">
          {t(`analytics.records.reasons.${reason}`)}
        </td>
      </tr>
    );
  }
  const valueText = item.kind === 'power' ? `${format.watts(value)}\u00a0W` : format.duration(value);
  return (
    <tr className="border-t border-border align-top">
      <th scope="row" className="px-3 py-2 text-left font-normal">
        {window}
      </th>
      <td className="px-3 py-2 font-medium whitespace-nowrap">{valueText}</td>
      <td className="px-3 py-2 whitespace-nowrap">{format.date(item.day)}</td>
      <td className="px-3 py-2">
        {item.activityId ? (
          <Link
            to="/activities/$activityId"
            params={{ activityId: item.activityId }}
            aria-label={t('analytics.records.viewLabel', { window, sport: sportName })}
            className="inline-flex min-h-11 items-center text-accent underline underline-offset-4 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent"
          >
            {t('analytics.records.view')}
          </Link>
        ) : (
          '—'
        )}
      </td>
    </tr>
  );
}
