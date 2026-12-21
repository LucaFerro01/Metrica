import { useQueryClient } from '@tanstack/react-query';
import { type FormEvent, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';
import {
  type CalendarEntryItem,
  copyCalendarEntry,
  deleteCalendarEntry,
  type Failure,
  moveCalendarEntry,
  invalidateMatchQueries,
} from '../data/trainingPlanApi';
import { formatDayLong } from '../data/dates';
import { ErrorBox } from '../display/ErrorBox';
import { fieldErrorText } from '../library/messages';
import { DayField } from './DayField';
import { escapeCloses, panelClass } from './formSupport';
import { calendarFailureText, needsReload } from './messages';

// Moduli in linea di una voce: Sposta, Copia, Elimina (la Modifica è in `EditEntryForm`) (REQ-034, DEC-006). Ogni scrittura porta `If-Match` con la versione letta:
// un 409 vuol dire che la voce è cambiata altrove e si cura ricaricando il calendario (le modifiche non salvate si scartano, e il testo
// lo dice). Esc chiude e il focus torna al pulsante che ha aperto il modulo (lo fa `EntryCard`). Mai un testo del server.

export interface FormProps {
  entry: CalendarEntryItem;
  /** Annulla (pulsante o Esc): chiude il modulo. */
  onCancel: () => void;
  /** Esito positivo: il testo del messaggio e, se la voce ha cambiato giorno, il giorno di arrivo. */
  onSaved: (text: string, day?: string) => void;
  /** Ricarica il calendario (dopo un conflitto o una voce sparita) e chiude il modulo. */
  onReload: () => void;
}

/** Errore di una scrittura con, se serve, il pulsante «Ricarica il calendario». */
export function FailureBox({ failure, onReload }: { failure: Failure; onReload: () => void }) {
  const { t } = useTranslation();
  const reload = needsReload(failure);
  return (
    <ErrorBox actionLabel={reload ? t('trainingPlan.calendar.errors.reload') : undefined} onAction={reload ? onReload : undefined}>
      <p>{calendarFailureText(t, failure)}</p>
    </ErrorBox>
  );
}

export function FormButtons({ confirmLabel, busy, disabled, onCancel }: { confirmLabel: string; busy: boolean; disabled?: boolean; onCancel: () => void }) {
  const { t } = useTranslation();
  return (
    <div className="flex flex-wrap gap-2">
      <Button type="submit" disabled={busy || disabled} aria-busy={busy}>
        {confirmLabel}
      </Button>
      <Button variant="secondary" onClick={onCancel}>
        {t('trainingPlan.calendar.close')}
      </Button>
    </div>
  );
}

/** Sposta o copia: un solo campo, il giorno UTC. */
export function DayForm({ entry, mode, onCancel, onSaved, onReload }: FormProps & { mode: 'move' | 'copy' }) {
  const { t, i18n } = useTranslation();
  const queryClient = useQueryClient();
  const input = useRef<HTMLInputElement>(null);
  const [day, setDay] = useState(entry.day);
  const [error, setError] = useState<string | undefined>();
  const [failure, setFailure] = useState<Failure | undefined>();
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    input.current?.focus();
  }, []);

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setError(undefined);
    setFailure(undefined);
    if (day === '') {
      setError(fieldErrorText(t, 'required'));
      input.current?.focus();
      return;
    }
    setBusy(true);
    const result = await (mode === 'move' ? moveCalendarEntry : copyCalendarEntry)(entry.id, entry.version, day);
    setBusy(false);
    if (result.ok) {
      void invalidateMatchQueries(queryClient);
      const text = t(`trainingPlan.calendar.${mode}.done`, { title: entry.title, day: formatDayLong(day, i18n.resolvedLanguage ?? 'it') });
      onSaved(text, day);
      return;
    }
    const dayError = result.failure.kind === 'problem' ? result.failure.fields.find((field) => field.field === 'day') : undefined;
    if (dayError) {
      setError(fieldErrorText(t, dayError.code));
      input.current?.focus();
    } else setFailure(result.failure);
  };

  const label = t(`trainingPlan.calendar.actions.${mode}Named`, { title: entry.title });
  return (
    <form aria-label={label} noValidate onSubmit={(event) => void submit(event)} onKeyDown={escapeCloses(onCancel)} className={panelClass}>
      <DayField label={t(`trainingPlan.calendar.${mode}.day`)} value={day} onChange={setDay} hint={t(`trainingPlan.calendar.${mode}.hint`)} error={error} inputRef={input} />
      {failure ? <FailureBox failure={failure} onReload={onReload} /> : null}
      <FormButtons confirmLabel={t(`trainingPlan.calendar.${mode}.confirm`)} busy={busy} onCancel={onCancel} />
    </form>
  );
}

/** Conferma dell'eliminazione: il focus parte su «Annulla» (l'azione sicura). */
export function DeleteConfirm({ entry, onCancel, onSaved, onReload }: FormProps) {
  const { t, i18n } = useTranslation();
  const queryClient = useQueryClient();
  const cancel = useRef<HTMLButtonElement>(null);
  const [failure, setFailure] = useState<Failure | undefined>();
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    cancel.current?.focus();
  }, []);

  const confirm = async () => {
    setFailure(undefined);
    setBusy(true);
    const result = await deleteCalendarEntry(entry.id, entry.version);
    setBusy(false);
    if (result.ok) {
      void invalidateMatchQueries(queryClient);
      onSaved(t('trainingPlan.calendar.delete.done', { title: entry.title }));
      return;
    }
    setFailure(result.failure);
  };

  return (
    <div role="group" aria-label={t('trainingPlan.calendar.actions.deleteNamed', { title: entry.title })} onKeyDown={escapeCloses(onCancel)} className={panelClass}>
      <p>{t('trainingPlan.calendar.delete.question', { title: entry.title, day: formatDayLong(entry.day, i18n.resolvedLanguage ?? 'it') })}</p>
      {failure ? <FailureBox failure={failure} onReload={onReload} /> : null}
      <div className="flex flex-wrap gap-2">
        <Button variant="secondary" ref={cancel} onClick={onCancel}>
          {t('trainingPlan.calendar.close')}
        </Button>
        <Button onClick={() => void confirm()} disabled={busy} aria-busy={busy}>
          {t('trainingPlan.calendar.delete.confirm')}
        </Button>
      </div>
    </div>
  );
}
