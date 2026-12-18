import { CalendarPlus } from 'lucide-react';
import { useQueryClient } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { useId, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { CALENDAR_ROUTE } from '@/shared/lib/routes';
import { Button, cn, buttonClassName } from '@/shared/ui';
import { createCalendarEntry, trainingPlanKeys } from '../data/trainingPlanApi';
import { Notice } from '../display/Notice';
import { useNotice } from '../display/useNotice';
import { failureText, fieldErrorText } from './messages';

// «Pianifica» (REQ-033): crea una voce di calendario da un template, nel giorno scelto (UTC, REQ-019: il documento è copiato nella voce).

const today = () => new Date().toISOString().slice(0, 10);

export function PlanPanel({ templateId }: { templateId: string }) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const notice = useNotice();
  const id = useId();
  const [day, setDay] = useState(today);
  const [error, setError] = useState<string | undefined>();
  const [busy, setBusy] = useState(false);
  const [planned, setPlanned] = useState(false);

  const submit = async () => {
    setError(undefined);
    setPlanned(false);
    if (day === '') {
      setError(t('trainingPlan.library.fieldErrors.required'));
      return;
    }
    setBusy(true);
    notice.clear();
    const result = await createCalendarEntry({ day, templateId, title: null, sport: null, document: null });
    setBusy(false);
    if (result.ok) {
      setPlanned(true);
      notice.show('success', t('trainingPlan.library.plan.done', { day }));
      void queryClient.invalidateQueries({ queryKey: [...trainingPlanKeys.all, 'calendar'] });
      return;
    }
    const dayError = result.failure.kind === 'problem' ? result.failure.fields.find((field) => field.field === 'day') : undefined;
    if (dayError) setError(fieldErrorText(t, dayError.code));
    else notice.show('error', failureText(t, result.failure, 'plan'));
  };

  const errorId = `${id}-error`;
  return (
    <section aria-labelledby="library-plan" className="flex min-w-0 flex-col gap-3">
      <h3 id="library-plan" className="text-lg font-semibold">
        {t('trainingPlan.library.plan.title')}
      </h3>
      <div className="flex min-w-0 flex-col gap-1.5 sm:max-w-xs">
        <label htmlFor={id} className="text-sm font-medium">
          {t('trainingPlan.library.plan.day')}
        </label>
        <input
          id={id}
          type="date"
          min="2000-01-01"
          max="2100-12-31"
          value={day}
          aria-invalid={error ? true : undefined}
          aria-describedby={error ? errorId : undefined}
          onChange={(event) => setDay(event.target.value)}
          className={cn(
            'min-h-11 w-full min-w-0 rounded-lg border bg-surface px-3 text-base text-foreground',
            'focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent',
            error ? 'border-danger' : 'border-border',
          )}
        />
        <p className="text-sm text-muted">{t('trainingPlan.library.plan.utcHint')}</p>
        {error ? (
          <p id={errorId} role="alert" className="text-sm text-danger">
            {error}
          </p>
        ) : null}
      </div>
      <div className="flex flex-wrap items-center gap-3">
        <Button onClick={() => void submit()} disabled={busy} aria-busy={busy}>
          <CalendarPlus aria-hidden="true" className="size-4" />
          {t('trainingPlan.library.plan.action')}
        </Button>
        {planned ? (
          <Link to={CALENDAR_ROUTE} className={buttonClassName('ghost')}>
            {t('trainingPlan.library.plan.goToCalendar')}
          </Link>
        ) : null}
      </div>
      <Notice controller={notice} />
    </section>
  );
}
