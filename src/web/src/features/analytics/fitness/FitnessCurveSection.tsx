import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { useTranslation } from 'react-i18next';
import { analyticsKeys, fetchLoad } from '../data/analyticsApi';
import type { DateRangeValue } from '../data/ranges';
import { QueryBody } from '../display/QueryBody';
import { useReportRecomputing } from '../page/recomputingContext';
import { FitnessResult } from './FitnessResult';

interface FitnessCurveSectionProps {
  /** Intervallo (giorni UTC `yyyy-MM-dd`, estremi inclusi) che la pagina ospitante ha già scelto e validato. */
  interval: DateRangeValue;
}

/**
 * Curva CTL/ATL/TSB (REQ-015, REQ-038; DEC-022) per un intervallo dato dal chiamante, con la stessa query, lo stesso grafico, la stessa
 * tabella equivalente e le stesse spiegazioni di «Curva di forma». Non possiede lo stato dell'intervallo e non ha titolo né selettore:
 * li dà la pagina che la ospita (la Dashboard, composta in `app`). Caricamento ed errori sono di questa sezione.
 */
export function FitnessCurveSection({ interval }: FitnessCurveSectionProps) {
  const { t } = useTranslation();
  const query = useQuery({
    queryKey: analyticsKeys.load(interval),
    queryFn: ({ signal }) => fetchLoad(interval, signal),
    retry: false,
    placeholderData: keepPreviousData,
  });
  useReportRecomputing('fitness-curve', query.data?.recomputing === true);
  return (
    <QueryBody query={query} loadingLabel={t('analytics.fitness.loading')} scope="range">
      {(data) => <FitnessResult data={data} />}
    </QueryBody>
  );
}
