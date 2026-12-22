import { useQuery, useQueryClient } from '@tanstack/react-query';
import { type FormEvent, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { LoadingStatus, TextField } from '@/shared/ui';
import type { FieldProblem } from '../data/problems';
import { MANUAL_WINDOW_DAYS } from '../data/matchRules';
import { type CalendarEntryReplaceRequest, type Failure, fetchCalendarEntry, invalidateMatchQueries, replaceCalendarEntry, trainingPlanKeys } from '../data/trainingPlanApi';
import { LIMITS, readDocument, type WorkoutDocument } from '../data/workoutDocument';
import { ErrorBox } from '../display/ErrorBox';
import { DocumentEditing, SportField, StepsSection } from '../library/DocumentEditing';
import { indexFieldErrors, isShownField } from '../library/messages';
import { FailureBox, type FormProps, FormButtons } from './EntryForms';
import { escapeCloses, panelClass } from './formSupport';

// Modifica di una voce (REQ-010): titolo, sport e step, con gli stessi controlli dell'editor di un template (`library/DocumentEditing`).
// Il documento si legge dalla voce (il calendario non lo porta) e si rimanda con `PUT` e `If-Match` della versione letta: la voce è
// un'istantanea (DEC-005), quindi il template di origine non cambia mai. Il servizio la segna «modificata a mano» e rivaluta gli abbinamenti
// nella stessa transazione: un manuale resta solo se lo sport è invariato e l'attività è entro 3 giorni, gli automatici si ricalcolano. Un 409
// vuol dire che la voce è cambiata altrove: si ricarica il calendario e le modifiche non salvate si scartano (il testo lo dice).

export function EditEntryForm({ entry, onCancel, onSaved, onReload }: FormProps) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const formRef = useRef<HTMLFormElement>(null);
  const titleRef = useRef<HTMLInputElement>(null);
  const summaryRef = useRef<HTMLParagraphElement>(null);
  const [title, setTitle] = useState(entry.title);
  // Il documento modificato; finché non si tocca nulla vale quello letto.
  const [edited, setEdited] = useState<WorkoutDocument | undefined>();
  const [fieldErrors, setFieldErrors] = useState<FieldProblem[]>([]);
  const [errorRound, setErrorRound] = useState(0);
  const [failure, setFailure] = useState<Failure | undefined>();
  const [busy, setBusy] = useState(false);
  const detail = useQuery({
    queryKey: trainingPlanKeys.calendarEntry(entry.id),
    queryFn: ({ signal }) => fetchCalendarEntry(entry.id, signal),
    retry: false,
    gcTime: 0,
    refetchOnMount: 'always',
  });
  const saved = useMemo(() => (detail.data ? readDocument(detail.data.document) : undefined), [detail.data]);
  const unreadable = detail.data !== undefined && saved === undefined;
  const document_ = edited ?? saved;
  const errors = useMemo(() => indexFieldErrors(t, fieldErrors), [t, fieldErrors]);
  const dirty = title !== entry.title || (edited !== undefined && JSON.stringify(edited) !== JSON.stringify(saved));

  useEffect(() => {
    titleRef.current?.focus();
  }, []);
  useEffect(() => {
    if (errorRound === 0) return;
    const invalid = formRef.current?.querySelector<HTMLElement>('[aria-invalid="true"]');
    (invalid ?? summaryRef.current)?.focus();
  }, [errorRound]);

  const clearErrors = useCallback(() => setFieldErrors((current) => (current.length === 0 ? current : [])), []);
  const setDocument = useCallback(
    (update: (current: WorkoutDocument) => WorkoutDocument) =>
      setEdited((current) => {
        const base = current ?? saved;
        return base ? update(base) : current;
      }),
    [saved],
  );

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    if (busy || !detail.data || !document_) return;
    setFailure(undefined);
    setFieldErrors([]);
    const clean = title.trim();
    if (clean === '') {
      setFieldErrors([{ field: 'title', code: 'required' }]);
      setErrorRound((round) => round + 1);
      return;
    }
    // Il documento letto deve essere quello della versione che si sta modificando: altrimenti lo si rimanderebbe sopra uno più nuovo.
    if (detail.data.version !== entry.version) {
      setFailure({ kind: 'problem', status: 409, code: 'version-conflict', fields: [] });
      return;
    }
    setBusy(true);
    const result = await replaceCalendarEntry(entry.id, entry.version, { title: clean, sport: document_.sport, document: document_ as unknown as CalendarEntryReplaceRequest['document'] });
    setBusy(false);
    if (result.ok) {
      // Titolo, step e sport cambiano carico e abbinamenti (e quindi aderenza, Dashboard, confronto dei piani): si rilegge tutto ciò che ne dipende.
      void invalidateMatchQueries(queryClient);
      onSaved(t('trainingPlan.calendar.edit.done'));
      return;
    }
    if (result.failure.kind === 'problem' && result.failure.status === 400 && result.failure.code === 'validation-failed' && result.failure.fields.length > 0) {
      setFieldErrors(result.failure.fields);
      setErrorRound((round) => round + 1);
      return;
    }
    setFailure(result.failure);
  };

  const hasOrphans = fieldErrors.some((field) => field.field !== 'title' && !isShownField(field.field));
  return (
    <DocumentEditing setDocument={setDocument} errors={errors} onEdit={clearErrors}>
      <form
        ref={formRef}
        aria-label={t('trainingPlan.calendar.actions.editNamed', { title: entry.title })}
        aria-busy={detail.isPending}
        noValidate
        onSubmit={(event) => void submit(event)}
        onKeyDown={escapeCloses(onCancel)}
        className={panelClass}
      >
        <div className="grid min-w-0 gap-3 sm:grid-cols-2">
          <TextField
            ref={titleRef}
            label={t('trainingPlan.calendar.edit.title')}
            hint={t('trainingPlan.calendar.edit.hint')}
            maxLength={LIMITS.maxNameLength}
            value={title}
            error={errors.get('title')}
            onChange={(event) => {
              clearErrors();
              setTitle(event.target.value);
            }}
          />
          {document_ ? <SportField document={document_} setDocument={setDocument} onEdit={clearErrors} error={errors.get('sport')} /> : null}
        </div>
        {detail.isPending ? <LoadingStatus label={t('trainingPlan.calendar.edit.loading')} /> : null}
        {detail.isError || unreadable ? (
          <ErrorBox actionLabel={t('trainingPlan.calendar.errors.retry')} onAction={() => void detail.refetch()} actionDisabled={detail.isFetching}>
            <p>{t('trainingPlan.calendar.errors.unexpected')}</p>
          </ErrorBox>
        ) : null}
        {document_ ? <StepsSection document={document_} setDocument={setDocument} onEdit={clearErrors} headingLevel={5} /> : null}
        <p className="text-sm text-muted">{t('trainingPlan.calendar.edit.scope')}</p>
        {entry.match ? <p className="text-sm">{t('trainingPlan.calendar.edit.matchNote', { days: MANUAL_WINDOW_DAYS })}</p> : null}
        {fieldErrors.length > 0 ? (
          <p ref={summaryRef} role="alert" tabIndex={-1} className="rounded-lg text-sm text-danger focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent">
            {t('trainingPlan.calendar.edit.invalid', { count: fieldErrors.length })}
            {hasOrphans ? ` ${t('trainingPlan.library.editor.invalidOther')}` : ''}
          </p>
        ) : null}
        {failure ? <FailureBox failure={failure} onReload={onReload} /> : null}
        <div className="flex flex-wrap items-center gap-3">
          <FormButtons confirmLabel={t('trainingPlan.calendar.edit.save')} busy={busy} disabled={!document_ || unreadable} onCancel={onCancel} />
          {dirty ? <span className="text-sm text-muted">{t('trainingPlan.library.editor.unsaved')}</span> : null}
        </div>
      </form>
    </DocumentEditing>
  );
}
