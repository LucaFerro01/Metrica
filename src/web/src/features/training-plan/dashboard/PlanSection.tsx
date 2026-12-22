import { Link } from '@tanstack/react-router';
import { useTranslation } from 'react-i18next';
import { buttonClassName } from '@/shared/ui';
import { formatDayLong } from '../data/dates';
import type { Dashboard } from '../data/trainingPlanApi';
import { DashSection } from './DashSection';

// Stato del piano attivo (DEC-021): quello applicato la cui finestra contiene oggi; senza, lo dice e rimanda ai piani.

const PHASES = ['base', 'build', 'peak', 'taper', 'race', 'recovery'] as const;

export function PlanSection({ plan, locale }: { plan: Dashboard['activePlan']; locale: string }) {
  const { t } = useTranslation();
  const link = (label: string) => (
    <Link to="/piani" className={buttonClassName('secondary', 'self-start')}>
      {label}
    </Link>
  );

  if (!plan) {
    return (
      <DashSection title={t('trainingPlan.dashboard.plan.title')}>
        <p className="text-muted">{t('trainingPlan.dashboard.plan.none')}</p>
        {link(t('trainingPlan.dashboard.plan.goToPlans'))}
      </DashSection>
    );
  }

  const phase = PHASES.find((known) => known === plan.currentPhase);
  const goalDate = plan.goalDate ? formatDayLong(plan.goalDate, locale) : null;
  const goal =
    plan.goalName && goalDate
      ? t('trainingPlan.dashboard.plan.goalNameDate', { name: plan.goalName, date: goalDate })
      : plan.goalName
        ? t('trainingPlan.dashboard.plan.goalName', { name: plan.goalName })
        : goalDate
          ? t('trainingPlan.dashboard.plan.goalDate', { date: goalDate })
          : null;

  return (
    <DashSection title={t('trainingPlan.dashboard.plan.title')}>
      <div className="flex min-w-0 flex-col gap-1">
        <p className="font-medium break-words">{plan.name}</p>
        <p>
          {t('trainingPlan.dashboard.plan.progress', {
            week: plan.weekNumber,
            total: plan.totalWeeks,
            phase: phase ? t(`trainingPlan.plans.phases.${phase}`) : t('trainingPlan.dashboard.plan.phaseOther'),
          })}
        </p>
        {goal ? <p className="text-sm text-muted">{goal}</p> : null}
        <p className="text-sm text-muted">
          {t('trainingPlan.dashboard.plan.period', { from: formatDayLong(plan.startDate, locale), to: formatDayLong(plan.endDate, locale) })}
        </p>
      </div>
      {link(t('trainingPlan.dashboard.plan.open'))}
    </DashSection>
  );
}
