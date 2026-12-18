import { useQuery, useQueryClient } from '@tanstack/react-query';
import { type FormEvent, type KeyboardEvent, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, cn, LoadingStatus } from '@/shared/ui';
import {
  type CalendarEntryItem,
  copyCalendarEntry,
  deleteCalendarEntry,
  type Failure,
  fetchCalendarEntry,
  moveCalendarEntry,
  replaceCalendarEntry,
  trainingPlanKeys,
} from '../data/trainingPlanApi';
import { formatDayLong } from '../data/dates';
import { ErrorBox } from '../display/ErrorBox';
import { fieldErrorText } from '../library/messages';
import { DayField } from './DayField';
import { calendarFailureText, needsReload } from './messages';

// Moduli in linea di una voce: Sposta, Copia, Modifica, Elimina (REQ-034, DEC-006). Ogni scrittura porta `If-Match` con la versione letta:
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

const panelClass = 'flex min-w-0 flex-col gap-3 rounded-lg border border-border bg-surface p-3';

function escapeCloses(onCancel: () => void) {
  return (event: KeyboardEvent) => {
    if (event.key === 'Escape') {
      event.stopPropagation();
      onCancel();
    }
  };
}

/** Errore di una scrittura con, se serve, il pulsante «Ricarica il calendario». */
function FailureBox({ failure, onReload }: { failure: Failure; onReload: () => void }) {
  const { t } = useTranslation();
  const reload = needsReload(failure);
  return (
    <ErrorBox actionLabel={reload ? t('trainingPlan.calendar.errors.reload') : undefined} onAction={reload ? onReload : undefined}>
      <p>{calendarFailureText(t, failure)}</p>
    </ErrorBox>
  );
}

function FormButtons({ confirmLabel, busy, disabled, onCancel }: { confirmLabel: string; busy: boolean; disabled?: boolean; onCancel: () => void }) {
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
      void queryClient.invalidateQueries({ queryKey: [...trainingPlanKeys.all, 'calendar'] });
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

/** Modifica del titolo: titolo, sport e documento si rimandano con `PUT`; il documento si legge dalla voce (il calendario non lo porta). */
export function EditForm({ entry, onCancel, onSaved, onReload }: FormProps) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const input = useRef<HTMLInputElement>(null);
  const [title, setTitle] = useState(entry.title);
  const [error, setError] = useState<string | undefined>();
  const [failure, setFailure] = useState<Failure | undefined>();
  const [busy, setBusy] = useState(false);
  const detail = useQuery({
    queryKey: trainingPlanKeys.calendarEntry(entry.id),
    queryFn: ({ signal }) => fetchCalendarEntry(entry.id, signal),
    retry: false,
    gcTime: 0,
    refetchOnMount: 'always',
  });
  const titleId = `${entry.id}-edit-title`;

  useEffect(() => {
    input.current?.focus();
  }, []);

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setError(undefined);
    setFailure(undefined);
    const clean = title.trim();
    if (clean === '') {
      setError(fieldErrorText(t, 'required'));
      input.current?.focus();
      return;
    }
    if (!detail.data) return;
    // Il documento letto deve essere quello della versione che si sta modificando: altrimenti lo si rimanderebbe sopra uno più nuovo.
    if (detail.data.version !== entry.version) {
      setFailure({ kind: 'problem', status: 409, code: 'version-conflict', fields: [] });
      return;
    }
    setBusy(true);
    const result = await replaceCalendarEntry(entry.id, entry.version, { title: clean, sport: entry.sport, document: detail.data.document });
    setBusy(false);
    if (result.ok) {
      void queryClient.invalidateQueries({ queryKey: [...trainingPlanKeys.all, 'calendar'] });
      void queryClient.invalidateQueries({ queryKey: trainingPlanKeys.calendarEntry(entry.id) });
      onSaved(t('trainingPlan.calendar.edit.done'));
      return;
    }
    const titleError = result.failure.kind === 'problem' ? result.failure.fields.find((field) => field.field === 'title') : undefined;
    if (titleError) {
      setError(fieldErrorText(t, titleError.code));
      input.current?.focus();
    } else setFailure(result.failure);
  };

  return (
    <form
      aria-label={t('trainingPlan.calendar.actions.editNamed', { title: entry.title })}
      aria-busy={detail.isPending}
      noValidate
      onSubmit={(event) => void submit(event)}
      onKeyDown={escapeCloses(onCancel)}
      className={panelClass}
    >
      <div className="flex min-w-0 flex-col gap-1.5">
        <label htmlFor={titleId} className="text-sm font-medium">
          {t('trainingPlan.calendar.edit.title')}
        </label>
        <input
          id={titleId}
          ref={input}
          type="text"
          maxLength={120}
          value={title}
          aria-invalid={error ? true : undefined}
          aria-describedby={error ? `${titleId}-error` : `${titleId}-hint`}
          onChange={(event) => setTitle(event.target.value)}
          className={cn(
            'min-h-11 w-full min-w-0 rounded-lg border bg-surface px-3 text-base text-foreground',
            'focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent',
            error ? 'border-danger' : 'border-border',
          )}
        />
        <p id={`${titleId}-hint`} className="text-sm text-muted">
          {t('trainingPlan.calendar.edit.hint')}
        </p>
        {error ? (
          <p id={`${titleId}-error`} role="alert" className="text-sm text-danger">
            {error}
          </p>
        ) : null}
      </div>
      {detail.isPending ? <LoadingStatus label={t('trainingPlan.calendar.edit.loading')} /> : null}
      {detail.isError ? (
        <ErrorBox actionLabel={t('trainingPlan.calendar.errors.retry')} onAction={() => void detail.refetch()} actionDisabled={detail.isFetching}>
          <p>{t('trainingPlan.calendar.errors.unexpected')}</p>
        </ErrorBox>
      ) : null}
      {failure ? <FailureBox failure={failure} onReload={onReload} /> : null}
      <FormButtons confirmLabel={t('trainingPlan.calendar.edit.save')} busy={busy} disabled={!detail.data} onCancel={onCancel} />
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
      void queryClient.invalidateQueries({ queryKey: [...trainingPlanKeys.all, 'calendar'] });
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
