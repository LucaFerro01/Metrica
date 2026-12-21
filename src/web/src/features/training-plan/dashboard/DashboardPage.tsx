import { useQuery } from '@tanstack/react-query';
import type { ComponentType } from 'react';
import { useTranslation } from 'react-i18next';
import { LoadingStatus, PageHeader } from '@/shared/ui';
import { addDays } from '../data/dates';
import { fetchDashboard, trainingPlanKeys } from '../data/trainingPlanApi';
import { ErrorBox } from '../display/ErrorBox';
import { DashSection } from './DashSection';
import { LimitsSection } from './LimitsSection';
import { LoadSection } from './LoadSection';
import { PlanSection } from './PlanSection';
import { UpcomingSection } from './UpcomingSection';
import { WeekSection } from './WeekSection';

/** Intervallo di giorni UTC (`yyyy-MM-dd`, estremi inclusi) della curva di forma. */
export interface FitnessInterval {
  from: string;
  to: string;
}

/** Giorni della curva di forma mostrata nella Dashboard, oggi compreso. */
export const FITNESS_DAYS = 90;

interface DashboardPageProps {
  /**
   * Curva CTL/ATL/TSB per un intervallo dato (REQ-036, DEC-022): la fornisce la composizione in `app` (viene da `analytics`, caricata a
   * richiesta). Questa feature non importa da un'altra: senza, la sezione non c'è.
   */
  fitnessCurve?: ComponentType<{ interval: FitnessInterval }>;
}

/**
 * Dashboard (REQ-036, AC-026): una sola lettura del servizio (`GET /dashboard`, DEC-021) con la settimana corrente, i prossimi allenamenti,
 * il carico, il piano attivo; la curva di forma è una sezione iniettata, che legge da `analytics` solo fino a oggi (DEC-015).
 * «Oggi» è quello del servizio (giorno UTC), non l'orologio del browser. I limiti sono dichiarati in fondo.
 */
export function DashboardPage({ fitnessCurve: FitnessCurve }: DashboardPageProps) {
  const { t, i18n } = useTranslation();
  const locale = i18n.resolvedLanguage ?? 'it';
  const query = useQuery({ queryKey: trainingPlanKeys.dashboard(), queryFn: ({ signal }) => fetchDashboard(signal), retry: false });

  return (
    <div className="min-w-0">
      <PageHeader title={t('trainingPlan.dashboard.title')} description={t('trainingPlan.dashboard.description')} />
      {query.data ? (
        <div className="flex min-w-0 flex-col gap-6">
          <WeekSection data={query.data} locale={locale} />
          <UpcomingSection data={query.data} locale={locale} />
          <LoadSection data={query.data} />
          {FitnessCurve ? (
            <DashSection title={t('trainingPlan.dashboard.curve.title')}>
              <p className="text-sm text-muted">{t('trainingPlan.dashboard.curve.scope', { days: FITNESS_DAYS })}</p>
              <FitnessCurve interval={{ from: addDays(query.data.today, -(FITNESS_DAYS - 1)), to: query.data.today }} />
            </DashSection>
          ) : null}
          <PlanSection plan={query.data.activePlan} locale={locale} />
          <LimitsSection />
        </div>
      ) : query.isError ? (
        <ErrorBox label={t('trainingPlan.dashboard.errorLabel')} actionLabel={t('trainingPlan.dashboard.retry')} onAction={() => void query.refetch()} actionDisabled={query.isFetching}>
          <p>{t('trainingPlan.dashboard.error')}</p>
        </ErrorBox>
      ) : (
        <LoadingStatus label={t('trainingPlan.dashboard.loading')} />
      )}
    </div>
  );
}
