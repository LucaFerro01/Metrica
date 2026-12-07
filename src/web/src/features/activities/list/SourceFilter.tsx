import { useTranslation } from 'react-i18next';
import { SegmentedControl } from '@/shared/ui';
import { SOURCES, type Source } from '../data/sources';

export type SourceFilterValue = 'all' | Source;

interface SourceFilterProps {
  value: SourceFilterValue;
  onChange: (value: SourceFilterValue) => void;
}

/** Filtro per fonte: Tutte, File, Strava. Stesso controllo del filtro per sport (pulsanti da 44 px, `aria-pressed`). */
export function SourceFilter({ value, onChange }: SourceFilterProps) {
  const { t } = useTranslation();
  const values: readonly SourceFilterValue[] = ['all', ...SOURCES];
  const options = values.map((option) => {
    const label = t(`activities.source.${option}`);
    return { value: option, label, content: label };
  });
  return <SegmentedControl label={t('activities.list.sourceFilterLabel')} value={value} options={options} onChange={onChange} />;
}
