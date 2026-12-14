import { useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';
import { todayIso } from '../data/dates';
import { checkRange, lastDays, MAX_RANGE_DAYS, sameRange, type DateRangeValue, type RangeCheck } from '../data/ranges';
import { DateRangeFields } from './DateRangeFields';
import { ToggleButtons, type ToggleOption } from './ToggleButtons';
import { useFocusInvalid } from './useFocusInvalid';

interface RangePickerProps {
  /** Intervallo in uso (quello che la sezione sta mostrando). */
  value: DateRangeValue;
  /** Preimpostati in giorni (gli ultimi N, oggi UTC compreso). */
  presets: readonly number[];
  onChange: (range: DateRangeValue) => void;
}

const CUSTOM = 'custom';

/**
 * Scelta dell'intervallo di una sezione: preimpostati (ultimi N giorni, oggi UTC compreso) e intervallo personalizzato con due date.
 * Il personalizzato si controlla prima di chiamare, con le regole del servizio (date valide in UTC, `from` non dopo `to`, `to` non
 * nel futuro, al massimo 1830 giorni); l'errore del servizio, se arriva, si mostra comunque da codice.
 */
export function RangePicker({ value, presets, onChange }: RangePickerProps) {
  const { t } = useTranslation();
  const [selected, setSelected] = useState<string>(() => {
    const today = todayIso();
    const preset = presets.find((days) => sameRange(value, lastDays(days, today)));
    return preset === undefined ? CUSTOM : String(preset);
  });
  const [from, setFrom] = useState(value.from);
  const [to, setTo] = useState(value.to);
  const [check, setCheck] = useState<RangeCheck | null>(null);
  const { ref, focusFirstInvalid } = useFocusInvalid<HTMLFormElement>();

  const options: ToggleOption<string>[] = [
    ...presets.map((days) => ({
      value: String(days),
      label: t('analytics.range.last', { count: days }),
      content: t('analytics.range.short', { count: days }),
    })),
    { value: CUSTOM, label: t('analytics.range.custom'), content: t('analytics.range.customShort') },
  ];

  function choose(next: string) {
    setSelected(next);
    setCheck(null);
    if (next === CUSTOM) return;
    const range = lastDays(Number(next), todayIso());
    setFrom(range.from);
    setTo(range.to);
    onChange(range);
  }

  function apply(event: FormEvent) {
    event.preventDefault();
    const found = checkRange(from, to, todayIso());
    setCheck(found);
    if (found) {
      focusFirstInvalid();
      return;
    }
    onChange({ from, to });
  }

  return (
    <div className="flex min-w-0 flex-col gap-3">
      <ToggleButtons label={t('analytics.range.group')} value={selected} options={options} onChange={choose} />
      {selected === CUSTOM ? (
        <form ref={ref} noValidate onSubmit={apply} className="flex max-w-xl min-w-0 flex-col gap-3">
          <DateRangeFields
            legend={t('analytics.range.legend')}
            fromLabel={t('analytics.range.from')}
            toLabel={t('analytics.range.to')}
            from={from}
            to={to}
            onFromChange={setFrom}
            onToChange={setTo}
            check={check}
            today={todayIso()}
            hint={t('analytics.range.hint', { max: MAX_RANGE_DAYS })}
          />
          <Button type="submit" className="self-start">
            {t('analytics.range.apply')}
          </Button>
        </form>
      ) : null}
    </div>
  );
}
