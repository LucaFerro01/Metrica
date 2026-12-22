import { useTranslation } from 'react-i18next';
import { ArrowDown, ArrowUp, Plus, Trash2 } from 'lucide-react';
import { addDays, formatUtcDay } from '../data/dates';
import { PHASE_WEEKS, type Mesocycle, type PhaseKind, PHASES, PLAN_LIMITS, type PlanDocument } from '../data/planDocument';
import {
  addWeek,
  addWorkout,
  canAddWeek,
  moveMesocycle,
  removeMesocycle,
  removeWeek,
  removeWorkout,
  setPhase,
  updateMesocycle,
  updateWeek,
  updateWorkout,
  weekDates,
} from '../data/planOps';
import type { TemplateSummary } from '../data/trainingPlanApi';
import { Button, SelectField, TextField } from '@/shared/ui';
import { NumberField } from '../library/NumberField';
import type { ErrorIndex } from './messages';

// Un mesociclo con le sue settimane (microcicli) e gli allenamenti nei giorni. Le modifiche sono operazioni immutabili sul documento
// (`planOps`); dopo una struttura che cambia il focus va a un elemento che esiste ancora (`focusLater`).

export interface StructureContext {
  document: PlanDocument;
  errors: ErrorIndex;
  edit: (change: (document: PlanDocument) => PlanDocument) => void;
  focusLater: (key: string) => void;
  templates: { state: 'loading' | 'error' | 'ready'; items: readonly TemplateSummary[]; showSport: boolean };
}

interface MesocycleEditorProps {
  ctx: StructureContext;
  meso: Mesocycle;
  index: number;
  count: number;
  /** Settimane che precedono questo mesociclo nel piano. */
  weeksBefore: number;
}

const WEEK_DAYS = [1, 2, 3, 4, 5, 6, 7] as const;

export function MesocycleEditor({ ctx, meso, index, count, weeksBefore }: MesocycleEditorProps) {
  const { t, i18n } = useTranslation();
  const { document, errors, edit, focusLater } = ctx;
  const base = `document.mesocycles[${index}]`;
  const number = index + 1;
  const range = PHASE_WEEKS[meso.phase];
  const locale = i18n.resolvedLanguage ?? 'it';

  return (
    <li className="flex min-w-0 flex-col gap-4 rounded-lg border border-border bg-surface p-4">
      <div className="flex min-w-0 flex-col gap-3 sm:flex-row sm:items-start sm:justify-between">
        <h4
          data-focus={`m${index}`}
          tabIndex={-1}
          className="text-base font-semibold focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent"
        >
          {t('trainingPlan.plans.structure.mesocycle', { number, phase: t(`trainingPlan.plans.phases.${meso.phase}`) })}
        </h4>
        <div className="flex flex-wrap gap-2">
          <Button
            variant="secondary"
            disabled={index === 0}
            aria-label={t('trainingPlan.plans.structure.moveUp', { number })}
            onClick={() => {
              focusLater(`m${index - 1}`);
              edit((current) => moveMesocycle(current, index, -1));
            }}
          >
            <ArrowUp aria-hidden="true" className="size-4" />
          </Button>
          <Button
            variant="secondary"
            disabled={index === count - 1}
            aria-label={t('trainingPlan.plans.structure.moveDown', { number })}
            onClick={() => {
              focusLater(`m${index + 1}`);
              edit((current) => moveMesocycle(current, index, 1));
            }}
          >
            <ArrowDown aria-hidden="true" className="size-4" />
          </Button>
          <Button
            variant="secondary"
            disabled={count <= 1}
            aria-label={t('trainingPlan.plans.structure.removeMeso', { number })}
            onClick={() => {
              focusLater('add-meso');
              edit((current) => removeMesocycle(current, index));
            }}
          >
            <Trash2 aria-hidden="true" className="size-4" />
          </Button>
        </div>
      </div>

      <div className="grid min-w-0 gap-4 sm:grid-cols-2">
        <SelectField
          label={t('trainingPlan.plans.structure.phase', { number })}
          hint={t('trainingPlan.plans.structure.phaseWeeks', { min: range.min, max: range.max })}
          value={meso.phase}
          error={errors.get(`${base}.phase`)}
          onChange={(event) => edit((current) => setPhase(current, index, event.target.value as PhaseKind))}
        >
          {PHASES.map((phase) => (
            <option key={phase} value={phase}>
              {t(`trainingPlan.plans.phases.${phase}`)}
            </option>
          ))}
        </SelectField>
        <TextField
          label={t('trainingPlan.plans.structure.mesoName', { number })}
          maxLength={PLAN_LIMITS.maxNameLength}
          value={meso.name ?? ''}
          error={errors.get(`${base}.name`)}
          onChange={(event) => edit((current) => updateMesocycle(current, index, { name: event.target.value }))}
        />
        {meso.phase === 'taper' ? (
          <>
            <NumberField
              label={t('trainingPlan.plans.structure.taperDays', { number })}
              value={meso.taperDays}
              error={errors.get(`${base}.taperDays`)}
              onChange={(value) => edit((current) => updateMesocycle(current, index, { taperDays: value }))}
            />
            <NumberField
              label={t('trainingPlan.plans.structure.taperReduction', { number })}
              value={meso.taperReductionPercent}
              error={errors.get(`${base}.taperReductionPercent`)}
              onChange={(value) => edit((current) => updateMesocycle(current, index, { taperReductionPercent: value }))}
            />
          </>
        ) : null}
      </div>
      {errors.get(`${base}.startWeek`) ? (
        <p role="alert" className="text-sm text-danger">
          {errors.get(`${base}.startWeek`)}
        </p>
      ) : null}

      <ul className="m-0 flex min-w-0 list-none flex-col gap-4 p-0">
        {meso.microcycles.map((micro, microIndex) => {
          const week = weeksBefore + microIndex + 1;
          const path = `${base}.microcycles[${microIndex}]`;
          const dates = weekDates(document, week - 1);
          const weekError = errors.get(path);
          const invalid = weekError !== undefined;
          return (
            <li key={microIndex} className="flex min-w-0 flex-col gap-3 rounded-lg border border-border bg-background p-3">
              <div className="flex min-w-0 flex-wrap items-center justify-between gap-2">
                <div className="min-w-0">
                  <h5 className="text-sm font-semibold">{t('trainingPlan.plans.structure.week', { number: week })}</h5>
                  {dates ? <p className="text-xs text-muted">{`${dates.from} – ${dates.to}`}</p> : null}
                </div>
                <Button
                  variant="secondary"
                  disabled={meso.microcycles.length <= PLAN_LIMITS.minWeeksPerMesocycle}
                  aria-label={t('trainingPlan.plans.structure.removeWeek', { number: week })}
                  onClick={() => {
                    focusLater(`add-week-${index}`);
                    edit((current) => removeWeek(current, index, microIndex));
                  }}
                >
                  <Trash2 aria-hidden="true" className="size-4" />
                </Button>
              </div>
              <div className="grid min-w-0 gap-3 sm:grid-cols-2">
                <NumberField
                  label={t('trainingPlan.plans.structure.tss', { number: week })}
                  value={micro.targetTss}
                  error={errors.get(`${path}.targetTss`)}
                  invalid={invalid}
                  focusKey={`w${week}-tss`}
                  onChange={(value) => edit((current) => updateWeek(current, index, microIndex, { targetTss: value }))}
                />
                <NumberField
                  label={t('trainingPlan.plans.structure.hours', { number: week })}
                  value={micro.targetHours}
                  error={errors.get(`${path}.targetHours`)}
                  invalid={invalid}
                  focusKey={`w${week}-hours`}
                  onChange={(value) => edit((current) => updateWeek(current, index, microIndex, { targetHours: value }))}
                />
              </div>
              {weekError ? (
                <p role="alert" className="text-sm text-danger">
                  {weekError}
                </p>
              ) : null}
              <label className="flex min-h-11 items-center gap-2 text-sm">
                <input
                  type="checkbox"
                  checked={micro.isRecovery}
                  aria-label={t('trainingPlan.plans.structure.recovery', { number: week })}
                  aria-invalid={errors.has(`${path}.isRecovery`) ? true : undefined}
                  onChange={(event) => edit((current) => updateWeek(current, index, microIndex, { isRecovery: event.target.checked }))}
                  className="size-5 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent"
                />
                <span aria-hidden="true">{t('trainingPlan.plans.structure.recoveryShort')}</span>
              </label>

              <div role="group" aria-label={t('trainingPlan.plans.workouts.group', { week })} className="flex min-w-0 flex-col gap-3">
                {micro.workouts.length === 0 ? <p className="text-sm text-muted">{t('trainingPlan.plans.workouts.none')}</p> : null}
                {micro.workouts.map((workout, workoutIndex) => {
                  const slot = workoutIndex + 1;
                  const wpath = `${path}.workouts[${workoutIndex}]`;
                  const known = ctx.templates.items.some((item) => item.id === workout.templateId);
                  return (
                    <div key={workoutIndex} className="flex min-w-0 flex-col gap-3 sm:flex-row sm:items-end">
                      <div className="sm:w-48">
                        <SelectField
                          label={t('trainingPlan.plans.workouts.day', { number: slot, week })}
                          value={String(workout.dayIndex)}
                          error={errors.get(`${wpath}.dayIndex`)}
                          onChange={(event) => edit((current) => updateWorkout(current, index, microIndex, workoutIndex, { dayIndex: Number(event.target.value) }))}
                        >
                          {WEEK_DAYS.map((day) => (
                            <option key={day} value={String(day - 1)}>
                              {dates
                                ? t('trainingPlan.plans.workouts.dayOptionDate', { day, date: formatUtcDay(addDays(dates.from, day - 1), locale, { day: 'numeric', month: 'long' }) })
                                : t('trainingPlan.plans.workouts.dayOption', { day })}
                            </option>
                          ))}
                        </SelectField>
                      </div>
                      <div className="min-w-0 flex-1">
                        <SelectField
                          label={t('trainingPlan.plans.workouts.template', { number: slot, week })}
                          data-focus={`w${week}-wk${workoutIndex}-template`}
                          value={workout.templateId}
                          error={errors.get(`${wpath}.templateId`) ?? errors.get(`${wpath}.sport`)}
                          onChange={(event) => edit((current) => updateWorkout(current, index, microIndex, workoutIndex, { templateId: event.target.value }))}
                        >
                          <option value="">{t('trainingPlan.plans.workouts.choose')}</option>
                          {ctx.templates.items.map((item) => (
                            <option key={item.id} value={item.id}>
                              {ctx.templates.showSport ? t('trainingPlan.plans.workouts.templateWithSport', { name: item.name, sport: t(`trainingPlan.library.sports.${item.sport}`, { defaultValue: item.sport }) }) : item.name}
                            </option>
                          ))}
                          {workout.templateId !== '' && !known ? (
                            <option value={workout.templateId}>
                              {t(
                                ctx.templates.state === 'ready'
                                  ? 'trainingPlan.plans.workouts.missing'
                                  : ctx.templates.state === 'loading'
                                    ? 'trainingPlan.plans.workouts.loading'
                                    : 'trainingPlan.plans.workouts.unknown',
                              )}
                            </option>
                          ) : null}
                        </SelectField>
                      </div>
                      <Button
                        variant="secondary"
                        aria-label={t('trainingPlan.plans.workouts.remove', { number: slot, week })}
                        onClick={() => {
                          focusLater(`w${week}-add-workout`);
                          edit((current) => removeWorkout(current, index, microIndex, workoutIndex));
                        }}
                      >
                        <Trash2 aria-hidden="true" className="size-4" />
                      </Button>
                    </div>
                  );
                })}
                {ctx.templates.state === 'error' ? <p className="text-sm text-muted">{t('trainingPlan.plans.workouts.error')}</p> : null}
                {ctx.templates.state === 'ready' && ctx.templates.items.length === 0 ? <p className="text-sm text-muted">{t('trainingPlan.plans.workouts.noTemplates')}</p> : null}
                <div>
                  <Button
                    variant="secondary"
                    data-focus={`w${week}-add-workout`}
                    disabled={micro.workouts.length >= PLAN_LIMITS.maxWorkoutsPerWeek}
                    aria-label={t('trainingPlan.plans.workouts.add', { week })}
                    onClick={() => {
                      focusLater(`w${week}-wk${micro.workouts.length}-template`);
                      edit((current) => addWorkout(current, index, microIndex, { dayIndex: 0, templateId: '' }));
                    }}
                  >
                    <Plus aria-hidden="true" className="size-4" />
                    {t('trainingPlan.plans.workouts.addShort')}
                  </Button>
                </div>
              </div>
            </li>
          );
        })}
      </ul>

      <div className="flex min-w-0 flex-col gap-1">
        <div>
          <Button
            variant="secondary"
            data-focus={`add-week-${index}`}
            disabled={!canAddWeek(document, index)}
            aria-label={t('trainingPlan.plans.structure.addWeek', { number })}
            onClick={() => {
              focusLater(`w${weeksBefore + meso.microcycles.length + 1}-hours`);
              edit((current) => addWeek(current, index));
            }}
          >
            <Plus aria-hidden="true" className="size-4" />
            {t('trainingPlan.plans.structure.addWeekShort')}
          </Button>
        </div>
        <p className="text-sm text-muted">{t('trainingPlan.plans.structure.perMesocycle')}</p>
      </div>
    </li>
  );
}
