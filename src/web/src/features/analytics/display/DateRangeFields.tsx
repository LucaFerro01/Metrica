import { useId } from 'react';
import { useTranslation } from 'react-i18next';
import { TextField } from '@/shared/ui';
import type { RangeCheck } from '../data/ranges';
import { rangeMessage } from './rangeMessages';

interface DateRangeFieldsProps {
  /** Nome del gruppo (già tradotto): visibile come legenda. */
  legend: string;
  fromLabel: string;
  toLabel: string;
  from: string;
  to: string;
  onFromChange: (value: string) => void;
  onToChange: (value: string) => void;
  /** Esito del controllo dell'ultima conferma (`null` = nessun problema). */
  check: RangeCheck | null;
  /** Oggi (UTC): le date non vanno oltre. */
  today: string;
  /** Periodo del confronto (A o B): i messaggi lo nominano. */
  period?: 'A' | 'B';
  /** Aiuto sempre visibile sotto i campi (es. date in UTC e ampiezza massima). */
  hint?: string;
}

/**
 * Due campi data (`input type="date"`, valore `yyyy-MM-dd`) con etichette, errori per campo e, per un intervallo invertito o troppo
 * ampio, un errore del gruppo collegato a entrambi i campi. Non decide quando si valida: lo fa chi lo usa, alla conferma.
 */
export function DateRangeFields({ legend, fromLabel, toLabel, from, to, onFromChange, onToChange, check, today, period, hint }: DateRangeFieldsProps) {
  const { t } = useTranslation();
  const groupErrorId = useId();
  const message = (problem: NonNullable<RangeCheck['from']>, field: 'from' | 'to') => rangeMessage(t, problem, field, period);
  const groupProblem = check?.range;
  const describedBy = groupProblem ? [groupErrorId] : [];
  return (
    <fieldset className="flex min-w-0 flex-col gap-3 border-0 p-0">
      <legend className="mb-2 text-sm font-medium">{legend}</legend>
      <div className="grid min-w-0 gap-3 sm:grid-cols-2">
        <TextField
          type="date"
          label={fromLabel}
          value={from}
          max={today}
          onChange={(event) => onFromChange(event.target.value)}
          error={check?.from ? message(check.from, 'from') : undefined}
          invalid={Boolean(groupProblem)}
          describedByIds={describedBy}
        />
        <TextField
          type="date"
          label={toLabel}
          value={to}
          max={today}
          onChange={(event) => onToChange(event.target.value)}
          error={check?.to ? message(check.to, 'to') : undefined}
          invalid={Boolean(groupProblem)}
          describedByIds={describedBy}
        />
      </div>
      {groupProblem ? (
        <p id={groupErrorId} role="alert" className="text-sm text-danger">
          {rangeMessage(t, groupProblem, 'range', period)}
        </p>
      ) : null}
      {hint ? <p className="text-sm text-muted">{hint}</p> : null}
    </fieldset>
  );
}
