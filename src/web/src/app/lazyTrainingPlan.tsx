import { useTranslation } from 'react-i18next';
import { LoadingStatus } from '@/shared/ui';

// Il codice della feature `training-plan` resta fuori dal grafo iniziale: si scarica alla prima visita di una delle sue pagine. Il
// barrel `@/features/training-plan` si importa SOLO in `trainingPlanLoader.ts` e in modo dinamico (vedi anche `router.tsx`).

/** Stato di caricamento delle pagine della feature, annunciato agli screen reader e dentro il guscio (la navigazione resta usabile). */
export function TrainingPlanPageFallback() {
  const { t } = useTranslation();
  return <LoadingStatus label={t('trainingPlan.pageLoading')} />;
}
