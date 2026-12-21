import { useTranslation } from 'react-i18next';
import { DashSection } from './DashSection';

// I limiti dichiarati (REQ-038): giorni UTC, multisport pianificato e mai abbinato, mescolanza di passato e futuro nella settimana in corso e
// provenienza del carico svolto (analytics, fino a oggi).

const LIMITS = ['utc', 'multisport', 'mixed', 'analytics'] as const;

export function LimitsSection() {
  const { t } = useTranslation();
  return (
    <DashSection title={t('trainingPlan.dashboard.limits.title')}>
      <ul className="m-0 flex list-disc flex-col gap-1 pl-5 text-sm">
        {LIMITS.map((limit) => (
          <li key={limit}>{t(`trainingPlan.dashboard.limits.${limit}`)}</li>
        ))}
      </ul>
    </DashSection>
  );
}
