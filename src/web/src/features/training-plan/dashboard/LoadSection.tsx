import { useTranslation } from 'react-i18next';
import { useAdherenceText } from '../calendar/entryText';
import { ratioPercent } from '../calendar/entryStatus';
import { usePlannedText } from '../calendar/plannedText';
import type { Dashboard } from '../data/trainingPlanApi';
import { useLoadReasonText } from '../display/useLoadReasonText';
import { useFormatters } from '@/shared/i18n/useFormatters';
import { DashSection, Fact } from './DashSection';

// Carico della settimana (REQ-021, DEC-015): pianificato per l'intera settimana, svolto fino a oggi (da analytics) e il loro rapporto, che NON
// è un'aderenza: a inizio settimana è basso per costruzione e lo si dice subito accanto al numero. Se analytics non risponde il carico svolto
// manca e lo si dice in parole, con il solo pianificato.

export function LoadSection({ data }: { data: Dashboard }) {
  const { t, i18n } = useTranslation();
  const locale = i18n.resolvedLanguage ?? 'it';
  const format = useFormatters();
  const plannedText = usePlannedText();
  const adherenceText = useAdherenceText();
  const reasonText = useLoadReasonText();
  const tss = (value: number) => new Intl.NumberFormat(locale, { maximumFractionDigits: 1 }).format(value);
  const { performedLoad, adherence, plannedLoad } = data;
  const week = plannedLoad.week;

  const volume = adherenceText({ volume: adherence.volume });
  const ratio = adherence.load ? ratioPercent(adherence.load.ratio, locale) : null;

  return (
    <DashSection title={t('trainingPlan.dashboard.load.title')}>
      <dl className="m-0 grid min-w-0 gap-3 md:grid-cols-2">
        <Fact term={t('trainingPlan.dashboard.load.planned')}>
          <p>
            {t('trainingPlan.dashboard.load.plannedValue', {
              count: plannedLoad.entryCount,
              duration: plannedText.duration(week),
              distance: plannedText.distance(week),
              load: plannedText.load(week),
            })}
          </p>
        </Fact>
        <Fact term={t('trainingPlan.dashboard.load.performed')}>
          {performedLoad ? (
            <p>
              {t('trainingPlan.dashboard.load.performedValue', {
                count: performedLoad.activityCount,
                tss: tss(performedLoad.tss),
                duration: format.duration(performedLoad.movingSeconds) ?? t('common.unavailable'),
                distance: format.distance(performedLoad.distanceMeters) ?? t('common.unavailable'),
              })}
            </p>
          ) : (
            <p>{t('trainingPlan.dashboard.load.performedUnavailable', { reason: reasonText(data.performedLoadUnavailableReason) })}</p>
          )}
        </Fact>
        <Fact term={t('trainingPlan.dashboard.load.ratio')}>
          {adherence.load ? (
            ratio ? (
              <>
                <p>
                  {t('trainingPlan.dashboard.load.ratioValue', {
                    performed: tss(adherence.load.performedTss),
                    planned: tss(adherence.load.plannedTss),
                    ratio,
                  })}
                </p>
                <p className="text-sm text-muted">{t('trainingPlan.dashboard.load.ratioNote')}</p>
              </>
            ) : (
              <p>{t('trainingPlan.dashboard.load.ratioZeroPlanned')}</p>
            )
          ) : (
            <p>{t('trainingPlan.dashboard.load.ratioUnavailable', { reason: reasonText(adherence.loadUnavailableReason) })}</p>
          )}
        </Fact>
        <Fact term={t('trainingPlan.dashboard.load.volume')}>
          {adherence.matchedEntryCount > 0 && volume ? (
            <p>{t('trainingPlan.dashboard.load.volumeValue', { count: adherence.matchedEntryCount, value: volume })}</p>
          ) : (
            <p>{t('trainingPlan.dashboard.load.volumeNone')}</p>
          )}
        </Fact>
      </dl>
    </DashSection>
  );
}
