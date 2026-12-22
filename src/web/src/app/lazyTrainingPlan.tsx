import { lazy, Suspense } from 'react';
import { useTranslation } from 'react-i18next';
import { LoadingStatus } from '@/shared/ui';
import { SectionBoundary, SectionLoadError } from './lazyAnalytics';
import { loadTrainingPlan } from './trainingPlanLoader';

// Il codice della feature `training-plan` resta fuori dal grafo iniziale: si scarica alla prima visita di una delle sue pagine. Il
// barrel `@/features/training-plan` si importa SOLO in `trainingPlanLoader.ts` e in modo dinamico (vedi anche `router.tsx`).

/** Stato di caricamento delle pagine della feature, annunciato agli screen reader e dentro il guscio (la navigazione resta usabile). */
export function TrainingPlanPageFallback() {
  const { t } = useTranslation();
  return <LoadingStatus label={t('trainingPlan.pageLoading')} />;
}

const LazyActivityMatchSection = lazy(() => loadTrainingPlan().then((m) => ({ default: m.ActivityMatchSection })));

function MatchLoading() {
  const { t } = useTranslation();
  return <LoadingStatus label={t('trainingPlan.match.loading')} />;
}

/**
 * «Allenamento abbinato» caricata a richiesta: stessa firma di `ActivityMatchSection`, da passare come `matchSection` al dettaglio attività
 * (DEC-018). Se il chunk non si carica la sezione mostra un avviso e il resto del dettaglio resta intatto.
 */
export function ActivityMatchSectionLazy({ activityId }: { activityId: string }) {
  return (
    <SectionBoundary resetKey={activityId} fallback={<SectionLoadError />}>
      <Suspense fallback={<MatchLoading />}>
        <LazyActivityMatchSection activityId={activityId} />
      </Suspense>
    </SectionBoundary>
  );
}
