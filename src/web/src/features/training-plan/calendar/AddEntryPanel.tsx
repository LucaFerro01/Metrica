import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { CalendarPlus } from 'lucide-react';
import { type FormEvent, type KeyboardEvent, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { LIBRARY_ROUTE } from '@/shared/lib/routes';
import { Button, buttonClassName, LoadingStatus, SelectField } from '@/shared/ui';
import { formatDayLong } from '../data/dates';
import { createCalendarEntry, fetchTemplates, type Failure, trainingPlanKeys } from '../data/trainingPlanApi';
import { ErrorBox } from '../display/ErrorBox';
import { fieldErrorText } from '../library/messages';
import { DayField } from './DayField';
import { calendarFailureText } from './messages';

// «Pianifica un allenamento» dal calendario (REQ-033, REQ-034): sceglie un template e un giorno UTC e crea la voce come copia del
// documento (snapshot). Stessa chiamata di «Pianifica» della Libreria (`createCalendarEntry`), con il giorno già scelto dal calendario.

interface AddEntryPanelProps {
  initialDay: string;
  onCancel: () => void;
  onSaved: (text: string, day: string) => void;
}

export function AddEntryPanel({ initialDay, onCancel, onSaved }: AddEntryPanelProps) {
  const { t, i18n } = useTranslation();
  const queryClient = useQueryClient();
  const select = useRef<HTMLSelectElement>(null);
  const heading = useRef<HTMLHeadingElement>(null);
  const [templateId, setTemplateId] = useState('');
  const [day, setDay] = useState(initialDay);
  const [templateError, setTemplateError] = useState<string | undefined>();
  const [dayError, setDayError] = useState<string | undefined>();
  const [failure, setFailure] = useState<Failure | undefined>();
  const [busy, setBusy] = useState(false);
  const templates = useQuery({ queryKey: trainingPlanKeys.templates(), queryFn: ({ signal }) => fetchTemplates(undefined, signal), retry: false });

  // Il focus va alla scelta del template appena c'è; senza template (o con un errore) al titolo del modulo.
  const items = templates.data?.items;
  useEffect(() => {
    if (items && items.length > 0) select.current?.focus();
    else if (items || templates.isError) heading.current?.focus();
  }, [items, templates.isError]);

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setTemplateError(undefined);
    setDayError(undefined);
    setFailure(undefined);
    if (templateId === '') {
      setTemplateError(t('trainingPlan.calendar.add.chooseError'));
      select.current?.focus();
      return;
    }
    if (day === '') {
      setDayError(fieldErrorText(t, 'required'));
      return;
    }
    setBusy(true);
    const result = await createCalendarEntry({ day, templateId, title: null, sport: null, document: null });
    setBusy(false);
    if (result.ok) {
      void queryClient.invalidateQueries({ queryKey: [...trainingPlanKeys.all, 'calendar'] });
      onSaved(t('trainingPlan.calendar.add.done', { title: result.data.title, day: formatDayLong(day, i18n.resolvedLanguage ?? 'it') }), day);
      return;
    }
    const field = result.failure.kind === 'problem' ? result.failure.fields.find((item) => item.field === 'day') : undefined;
    if (field) setDayError(fieldErrorText(t, field.code));
    else setFailure(result.failure);
  };

  const onKeyDown = (event: KeyboardEvent) => {
    if (event.key === 'Escape') {
      event.stopPropagation();
      onCancel();
    }
  };

  const label = t('trainingPlan.calendar.add.open');
  return (
    <form aria-label={label} noValidate onSubmit={(event) => void submit(event)} onKeyDown={onKeyDown} className="flex min-w-0 flex-col gap-3 rounded-lg border border-border bg-surface p-4">
      <h2 ref={heading} tabIndex={-1} className="text-lg font-semibold focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent">
        {label}
      </h2>
      {templates.isPending ? <LoadingStatus label={t('trainingPlan.calendar.add.loadingTemplates')} /> : null}
      {templates.isError ? (
        <ErrorBox actionLabel={t('trainingPlan.calendar.errors.retry')} onAction={() => void templates.refetch()} actionDisabled={templates.isFetching}>
          <p>{t('trainingPlan.calendar.errors.unexpected')}</p>
        </ErrorBox>
      ) : null}
      {items && items.length === 0 ? (
        <div className="flex min-w-0 flex-col items-start gap-2">
          <p>{t('trainingPlan.calendar.add.none')}</p>
          <Link to={LIBRARY_ROUTE} className={buttonClassName('secondary')}>
            {t('trainingPlan.calendar.add.goToLibrary')}
          </Link>
        </div>
      ) : null}
      {items && items.length > 0 ? (
        <div className="grid min-w-0 gap-3 sm:grid-cols-2">
          <SelectField ref={select} label={t('trainingPlan.calendar.add.template')} value={templateId} error={templateError} onChange={(event) => setTemplateId(event.target.value)}>
            <option value="">{t('trainingPlan.calendar.add.choose')}</option>
            {items.map((template) => (
              <option key={template.id} value={template.id}>
                {template.name}
              </option>
            ))}
          </SelectField>
          <DayField label={t('trainingPlan.calendar.add.day')} value={day} onChange={setDay} hint={t('trainingPlan.calendar.add.utcHint')} error={dayError} />
        </div>
      ) : null}
      {failure ? (
        <ErrorBox>
          <p>{calendarFailureText(t, failure)}</p>
        </ErrorBox>
      ) : null}
      <div className="flex flex-wrap gap-2">
        {items && items.length > 0 ? (
          <Button type="submit" disabled={busy} aria-busy={busy}>
            <CalendarPlus aria-hidden="true" className="size-4" />
            {t('trainingPlan.calendar.add.submit')}
          </Button>
        ) : null}
        <Button variant="secondary" onClick={onCancel}>
          {t('trainingPlan.calendar.close')}
        </Button>
      </div>
    </form>
  );
}
