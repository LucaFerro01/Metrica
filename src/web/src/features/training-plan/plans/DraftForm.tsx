import { ArrowLeft, Wand2 } from 'lucide-react';
import { type FormEvent, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, SelectField, TextField } from '@/shared/ui';
import type { FieldProblem } from '../data/problems';
import { draftPlan, type PlanDraft } from '../data/trainingPlanApi';
import { WORKOUT_SPORTS, type WorkoutSport } from '../data/workoutDocument';
import { DayField } from '../calendar/DayField';
import { ErrorBox } from '../display/ErrorBox';
import { failureText, fieldErrorText } from './messages';

// Dati della gara per la bozza (REQ-013, DEC-004): `POST /plans/draft` è senza stato, non salva nulla. Le ipotesi della bozza si
// mostrano nell'editor che segue; qui si raccolgono solo gara, sport, ore settimanali e giorni disponibili.

const DAYS = ['monday', 'tuesday', 'wednesday', 'thursday', 'friday', 'saturday', 'sunday'] as const;
const FIELD_ORDER = ['raceName', 'raceType', 'raceDate', 'sport', 'weeklyHours', 'availableDays', 'startDate'] as const;
type DraftField = (typeof FIELD_ORDER)[number];

interface DraftFormProps {
  onClose: () => void;
  onDraft: (draft: PlanDraft, raceName: string) => void;
}

export function DraftForm({ onClose, onDraft }: DraftFormProps) {
  const { t } = useTranslation();
  const [raceName, setRaceName] = useState('');
  const [raceType, setRaceType] = useState('');
  const [raceDate, setRaceDate] = useState('');
  const [sport, setSport] = useState<WorkoutSport>('run');
  const [weeklyHours, setWeeklyHours] = useState('');
  const [days, setDays] = useState<string[]>([]);
  const [startDate, setStartDate] = useState('');
  const [errors, setErrors] = useState<ReadonlyMap<DraftField, string>>(new Map());
  const [errorRound, setErrorRound] = useState(0);
  const [failure, setFailure] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const titleRef = useRef<HTMLHeadingElement>(null);
  const formRef = useRef<HTMLFormElement>(null);

  useEffect(() => titleRef.current?.focus(), []);
  useEffect(() => {
    if (errorRound === 0) return;
    const first = FIELD_ORDER.find((field) => errors.has(field));
    formRef.current?.querySelector<HTMLElement>(`[data-focus="draft-${first ?? ''}"]`)?.focus();
    // Si riporta il focus solo quando arriva un nuovo esito, non a ogni modifica.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [errorRound]);

  const clear = () => {
    setErrors((current) => (current.size === 0 ? current : new Map()));
    setFailure(null);
  };

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    if (busy) return;
    clear();
    const hours = Number(weeklyHours.trim().replace(',', '.'));
    if (weeklyHours.trim() === '' || !Number.isFinite(hours)) {
      setErrors(new Map([['weeklyHours', fieldErrorText(t, 'required')]]));
      setErrorRound((round) => round + 1);
      return;
    }
    setBusy(true);
    const result = await draftPlan({
      raceName: raceName.trim() === '' ? null : raceName.trim(),
      raceType: raceType.trim() === '' ? null : raceType.trim(),
      raceDate,
      sport,
      weeklyHours: hours,
      availableDays: DAYS.filter((day) => days.includes(day)),
      startDate: startDate === '' ? null : startDate,
    });
    setBusy(false);
    if (result.ok) {
      onDraft(result.data, raceName.trim());
      return;
    }
    const { failure: problem } = result;
    if (problem.kind === 'problem' && problem.status === 400 && problem.code === 'validation-failed' && problem.fields.length > 0) {
      const index = new Map<DraftField, string>();
      for (const field of problem.fields as FieldProblem[]) {
        const name = FIELD_ORDER.find((known) => known === field.field);
        if (name && !index.has(name)) index.set(name, fieldErrorText(t, field.code));
      }
      if (index.size > 0) {
        setErrors(index);
        setErrorRound((round) => round + 1);
        return;
      }
    }
    setFailure(failureText(t, problem, 'draft'));
  };

  const toggle = (day: string, checked: boolean) => {
    clear();
    setDays((current) => (checked ? [...current, day] : current.filter((known) => known !== day)));
  };

  return (
    <div className="flex min-w-0 flex-col gap-4">
      <Button variant="ghost" onClick={onClose} className="self-start">
        <ArrowLeft aria-hidden="true" className="size-4" />
        {t('trainingPlan.plans.back')}
      </Button>
      <form ref={formRef} onSubmit={(event) => void submit(event)} noValidate aria-labelledby="plans-draft-title" className="flex min-w-0 flex-col gap-4">
        <h2
          ref={titleRef}
          id="plans-draft-title"
          tabIndex={-1}
          className="text-xl font-semibold focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent"
        >
          {t('trainingPlan.plans.draft.title')}
        </h2>
        <p className="text-sm text-muted">{t('trainingPlan.plans.draft.intro')}</p>
        <div className="grid min-w-0 gap-4 sm:grid-cols-2">
          <TextField label={t('trainingPlan.plans.draft.raceName')} data-focus="draft-raceName" maxLength={120} value={raceName} error={errors.get('raceName')} onChange={(event) => { clear(); setRaceName(event.target.value); }} />
          <TextField label={t('trainingPlan.plans.draft.raceType')} data-focus="draft-raceType" maxLength={60} value={raceType} error={errors.get('raceType')} onChange={(event) => { clear(); setRaceType(event.target.value); }} />
          <DayField label={t('trainingPlan.plans.draft.raceDate')} hint={t('trainingPlan.plans.draft.raceDateHint')} value={raceDate} error={errors.get('raceDate')} onChange={(value) => { clear(); setRaceDate(value); }} focusKey="draft-raceDate" />
          <SelectField label={t('trainingPlan.plans.draft.sport')} data-focus="draft-sport" value={sport} error={errors.get('sport')} onChange={(event) => { clear(); setSport(event.target.value as WorkoutSport); }}>
            {WORKOUT_SPORTS.map((value) => (
              <option key={value} value={value}>
                {t(`trainingPlan.library.sports.${value}`)}
              </option>
            ))}
          </SelectField>
          <TextField
            label={t('trainingPlan.plans.draft.weeklyHours')}
            hint={t('trainingPlan.plans.draft.weeklyHoursHint')}
            data-focus="draft-weeklyHours"
            inputMode="decimal"
            autoComplete="off"
            value={weeklyHours}
            error={errors.get('weeklyHours')}
            onChange={(event) => { clear(); setWeeklyHours(event.target.value); }}
          />
          <DayField label={t('trainingPlan.plans.draft.startDate')} hint={t('trainingPlan.plans.draft.startDateHint')} value={startDate} error={errors.get('startDate')} onChange={(value) => { clear(); setStartDate(value); }} focusKey="draft-startDate" />
        </div>
        <fieldset className="flex min-w-0 flex-col gap-2 border-0 p-0">
          <legend className="mb-1 text-sm font-medium">{t('trainingPlan.plans.draft.days')}</legend>
          <div className="flex flex-wrap gap-x-5 gap-y-1">
            {DAYS.map((day, index) => (
              <label key={day} className="flex min-h-11 items-center gap-2 text-base">
                <input
                  type="checkbox"
                  data-focus={index === 0 ? 'draft-availableDays' : undefined}
                  aria-invalid={errors.has('availableDays') ? true : undefined}
                  checked={days.includes(day)}
                  onChange={(event) => toggle(day, event.target.checked)}
                  className="size-5 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent"
                />
                {t(`trainingPlan.plans.draft.dayNames.${day}`)}
              </label>
            ))}
          </div>
          {errors.has('availableDays') ? (
            <p role="alert" className="text-sm text-danger">
              {errors.get('availableDays')}
            </p>
          ) : null}
        </fieldset>
        {failure ? (
          <ErrorBox>
            <p>{failure}</p>
          </ErrorBox>
        ) : null}
        <div>
          <Button type="submit" disabled={busy} aria-busy={busy}>
            <Wand2 aria-hidden="true" className="size-4" />
            {t('trainingPlan.plans.draft.submit')}
          </Button>
        </div>
      </form>
    </div>
  );
}
