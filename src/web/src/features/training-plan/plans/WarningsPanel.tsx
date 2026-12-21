import { useTranslation } from 'react-i18next';
import type { PlanDocument } from '../data/planDocument';
import { locationWeek } from '../data/planOps';
import type { PlanWarning } from '../data/trainingPlanApi';

// Avvisi di convenzione (REQ-015, REQ-035, AC-009): sono suggerimenti di allenamento, mai errori né soglie di sicurezza; non bloccano
// il salvataggio. Si mostrano nei NOSTRI testi (tradotti, con la settimana o il mesociclo), e il messaggio del servizio resta come testo
// secondario nella sua lingua. Non sono mai `role="alert"`.

const KNOWN = ['load-increase-over-10-percent', 'no-recovery-week-over-4', 'taper-shorter-than-7-days', 'goal-date-past'] as const;

interface WarningsPanelProps {
  warnings: readonly PlanWarning[];
  /** Documento a cui si riferiscono gli avvisi (l'ultima versione salvata o la bozza), per trovare la settimana. */
  document: PlanDocument | undefined;
  /** Il documento in modifica è diverso da quello a cui si riferiscono gli avvisi. */
  dirty: boolean;
}

export function WarningsPanel({ warnings, document, dirty }: WarningsPanelProps) {
  const { t } = useTranslation();
  const whereText = (location: string): string => {
    const found = document ? locationWeek(document, location) : {};
    if (found.week !== undefined) return t('trainingPlan.plans.where.week', { number: found.week });
    if (found.mesocycle !== undefined) return t('trainingPlan.plans.where.mesocycle', { number: found.mesocycle });
    return '';
  };
  return (
    <section aria-labelledby="plans-warnings" className="flex min-w-0 flex-col gap-3 border-t border-border pt-6">
      <h3 id="plans-warnings" className="text-lg font-semibold">
        {t('trainingPlan.plans.warnings.title')}
      </h3>
      <p className="text-sm text-muted">{t('trainingPlan.plans.warnings.intro')}</p>
      {warnings.length === 0 ? (
        <p className="text-sm">{t('trainingPlan.plans.warnings.none')}</p>
      ) : (
        <ul className="m-0 flex list-none flex-col gap-3 p-0">
          {warnings.map((warning, index) => {
            const known = KNOWN.find((code) => code === warning.code);
            return (
              <li key={`${warning.code}:${warning.location}:${index}`} className="min-w-0 rounded-lg border border-border bg-surface p-3 text-sm">
                <p className="font-medium break-words">{t(`trainingPlan.plans.warnings.codes.${known ?? 'other'}`, { where: whereText(warning.location) })}</p>
                <p className="text-muted">{t('trainingPlan.plans.warnings.convention')}</p>
                {warning.message ? (
                  <p className="text-muted break-words">
                    {t('trainingPlan.plans.warnings.fromService')} <span lang="it">{warning.message}</span>
                  </p>
                ) : null}
              </li>
            );
          })}
        </ul>
      )}
      {dirty ? <p className="text-sm text-muted">{t('trainingPlan.plans.warnings.dirty')}</p> : null}
    </section>
  );
}
