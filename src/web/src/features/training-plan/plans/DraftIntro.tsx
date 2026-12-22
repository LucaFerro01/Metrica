import { useTranslation } from 'react-i18next';
import type { DraftAssumption } from '../data/trainingPlanApi';

/**
 * Cosa sta davanti all'editor di una bozza: dichiara che NON è salvata e mostra le ipotesi usate dal servizio (REQ-013, DEC-004).
 * I testi delle ipotesi sono scritti dal servizio (in italiano): si mostrano così come sono, marcati con la loro lingua.
 */
export function DraftIntro({ assumptions }: { assumptions: readonly DraftAssumption[] }) {
  const { t } = useTranslation();
  return (
    <div className="flex min-w-0 flex-col gap-4">
      <p role="note" aria-label={t('trainingPlan.plans.editor.draftNoteLabel')} className="rounded-lg border border-border bg-surface p-3 text-sm">
        {t('trainingPlan.plans.editor.draftNote')}
      </p>
      <section aria-labelledby="plans-assumptions" className="flex min-w-0 flex-col gap-2">
        <h3 id="plans-assumptions" className="text-lg font-semibold">
          {t('trainingPlan.plans.draft.assumptionsTitle')}
        </h3>
        <p className="text-sm text-muted">{t('trainingPlan.plans.draft.assumptionsIntro')}</p>
        <ul aria-label={t('trainingPlan.plans.draft.assumptionsLabel')} className="m-0 flex list-disc flex-col gap-1 pl-5">
          {assumptions.map((assumption) => (
            <li key={assumption.id} lang="it" className="break-words">
              {assumption.text}
            </li>
          ))}
        </ul>
        <p className="text-sm text-muted">{t('trainingPlan.plans.draft.assumptionsLanguage')}</p>
      </section>
    </div>
  );
}
