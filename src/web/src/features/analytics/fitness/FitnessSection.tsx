import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { analyticsKeys, fetchLoad } from '../data/analyticsApi';
import { todayIso } from '../data/dates';
import { lastDays, type DateRangeValue } from '../data/ranges';
import { QueryBody } from '../display/QueryBody';
import { RangePicker } from '../display/RangePicker';
import { AnalysisSection } from '../page/AnalysisSection';
import { useReportRecomputing } from '../page/recomputingContext';
import { FitnessResult } from './FitnessResult';

const PRESET_DAYS = [30, 90, 180] as const;
const DEFAULT_DAYS = 90;

/**
 * Sezione Curva di forma (REQ-015, REQ-027; AC-014, AC-023): CTL, ATL e TSB giorno per giorno per l'intervallo scelto (preimpostati o
 * due date UTC), con grafico, tabella equivalente, sintesi dei valori finali, costanti usate e spiegazione. Lo stato e gli errori sono
 * di questa sezione: se la curva non si carica, le altre sezioni restano.
 */
export function FitnessSection() {
  const { t } = useTranslation();
  const [range, setRange] = useState<DateRangeValue>(() => lastDays(DEFAULT_DAYS, todayIso()));
  const query = useQuery({
    queryKey: analyticsKeys.load(range),
    queryFn: ({ signal }) => fetchLoad(range, signal),
    retry: false,
    placeholderData: keepPreviousData,
  });
  useReportRecomputing('fitness', query.data?.recomputing === true);

  return (
    <AnalysisSection id="fitness" title={t('analytics.sections.fitness')} description={t('analytics.fitness.description')}>
      <div className="flex min-w-0 flex-col gap-4">
        <RangePicker value={range} presets={PRESET_DAYS} onChange={setRange} />
        <QueryBody query={query} loadingLabel={t('analytics.fitness.loading')} scope="range">
          {(data) => <FitnessResult data={data} />}
        </QueryBody>
      </div>
    </AnalysisSection>
  );
}
