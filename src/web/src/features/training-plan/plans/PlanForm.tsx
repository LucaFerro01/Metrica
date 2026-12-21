import { useQuery } from '@tanstack/react-query';
import { Plus, Save } from 'lucide-react';
import { type FormEvent, type RefObject, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, SelectField, TextField } from '@/shared/ui';
import { DayField } from '../calendar/DayField';
import type { FieldProblem } from '../data/problems';
import { PHASE_WEEKS, PHASES, PLAN_LIMITS, type PhaseKind, type PlanDocument } from '../data/planDocument';
import { addMesocycle, canAddMesocycle, emptyPlanDocument, locationWeek, setGoal, totalWeeks, workoutCount } from '../data/planOps';
import {
  createPlan,
  fetchTemplates,
  type PlanDetail,
  type PlanRequest,
  type PlanWarning,
  replacePlan,
  trainingPlanKeys,
} from '../data/trainingPlanApi';
import { WORKOUT_SPORTS, type WorkoutSport } from '../data/workoutDocument';
import { MesocycleEditor, type StructureContext } from './MesocycleEditor';
import { LoadPreview } from './LoadPreview';
import { failureText, indexFieldErrors, isCoherenceCode, isShownField, isVersionConflict } from './messages';
import { WarningsPanel } from './WarningsPanel';

// Modulo del piano (REQ-013, REQ-014, REQ-015, REQ-019): nome, sport, obiettivo e struttura (mesocicli, settimane, allenamenti nei
// giorni), con anteprima del carico e avvisi. Il piano si salva INTERO (PUT con `If-Match`); la data di inizio del documento, che solo
// l'applicazione scrive, si conserva (un PUT senza la toglierebbe e il confronto sparirebbe).

interface PlanFormProps {
  detail: PlanDetail | undefined;
  savedDocument: PlanDocument | undefined;
  draftDocument: PlanDocument | undefined;
  draftName: string | undefined;
  draftWarnings: PlanWarning[] | undefined;
  /** Data di inizio scelta per la bozza (non è nel documento: la proporrà l'applicazione). */
  draftStart?: string;
  isDraft: boolean;
  focusTitleRef: RefObject<boolean>;
  onDirtyChange: (dirty: boolean) => void;
  onConflict: () => void;
  onSaved: (saved: PlanDetail, created: boolean) => void;
  onFailure: (text: string) => void;
}

/** Il documento come lo vuole il servizio: un allenamento senza template non porta `templateId` (così il servizio dice «obbligatorio»). */
function serialize(document: PlanDocument): unknown {
  return {
    ...document,
    mesocycles: document.mesocycles.map((meso) => ({
      ...meso,
      microcycles: meso.microcycles.map((micro) => ({
        ...micro,
        workouts: micro.workouts.map((workout) => {
          if (workout.templateId !== '') return workout;
          return workout.sport === undefined ? { dayIndex: workout.dayIndex } : { dayIndex: workout.dayIndex, sport: workout.sport };
        }),
      })),
    })),
  };
}

export function PlanForm({
  detail,
  savedDocument,
  draftDocument,
  draftName,
  draftWarnings,
  draftStart,
  isDraft,
  focusTitleRef,
  onDirtyChange,
  onConflict,
  onSaved,
  onFailure,
}: PlanFormProps) {
  const { t } = useTranslation();
  const baseline = savedDocument ?? draftDocument;
  const initialName = detail?.name ?? (isDraft ? draftName || draftDocument?.goal?.name || t('trainingPlan.plans.draft.defaultName') : '');
  const [name, setName] = useState(initialName);
  const [document_, setDocument] = useState<PlanDocument>(() => baseline ?? emptyPlanDocument('run'));
  const [newPhase, setNewPhase] = useState<PhaseKind>('base');
  const [fieldErrors, setFieldErrors] = useState<FieldProblem[]>([]);
  const [errorRound, setErrorRound] = useState(0);
  const [saving, setSaving] = useState(false);
  const formRef = useRef<HTMLFormElement>(null);
  const summaryRef = useRef<HTMLParagraphElement>(null);
  const titleRef = useRef<HTMLHeadingElement>(null);
  const pendingFocus = useRef<string | null>(null);

  const initialJson = useMemo(() => JSON.stringify({ name: initialName, document: baseline ?? emptyPlanDocument('run') }), [initialName, baseline]);
  const dirty = JSON.stringify({ name, document: document_ }) !== initialJson;
  useEffect(() => onDirtyChange(dirty), [dirty, onDirtyChange]);
  const errors = useMemo(() => indexFieldErrors(t, fieldErrors), [t, fieldErrors]);

  const multisport = document_.sport === 'multisport';
  const sportChanged = baseline !== undefined && document_.sport !== baseline.sport;
  const workouts = workoutCount(document_);
  const templatesQuery = useQuery({
    // Un piano multisport accetta template di qualsiasi sport (DEC-019): senza filtro.
    queryKey: trainingPlanKeys.templates(multisport ? undefined : document_.sport),
    queryFn: ({ signal }) => fetchTemplates(multisport ? undefined : document_.sport, signal),
    retry: false,
  });
  const templates = useMemo<StructureContext['templates']>(
    () => ({ state: templatesQuery.data ? 'ready' : templatesQuery.isError ? 'error' : 'loading', items: templatesQuery.data?.items ?? [], showSport: multisport }),
    [templatesQuery.data, templatesQuery.isError, multisport],
  );

  // Dopo una modifica della struttura il focus va a un elemento che esiste ancora; dopo un salvataggio fallito, al primo campo non valido.
  useEffect(() => {
    if (pendingFocus.current) {
      formRef.current?.querySelector<HTMLElement>(`[data-focus="${pendingFocus.current}"]`)?.focus();
      pendingFocus.current = null;
    }
  });
  useEffect(() => {
    if (focusTitleRef.current) {
      focusTitleRef.current = false;
      titleRef.current?.focus();
    }
  }, [focusTitleRef]);
  useEffect(() => {
    if (errorRound === 0) return;
    const invalid = formRef.current?.querySelector<HTMLElement>('[aria-invalid="true"]');
    (invalid ?? summaryRef.current)?.focus();
  }, [errorRound]);

  const clearErrors = useCallback(() => setFieldErrors((current) => (current.length === 0 ? current : [])), []);
  const edit = useCallback(
    (change: (document: PlanDocument) => PlanDocument) => {
      clearErrors();
      setDocument(change);
    },
    [clearErrors],
  );
  const focusLater = useCallback((key: string) => {
    pendingFocus.current = key;
  }, []);
  const context = useMemo<StructureContext>(() => ({ document: document_, errors, edit, focusLater, templates }), [document_, errors, edit, focusLater, templates]);

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    if (saving) return;
    setSaving(true);
    setFieldErrors([]);
    const body: PlanRequest = { name, sport: document_.sport, document: serialize(document_) as PlanRequest['document'] };
    const result = detail ? await replacePlan(detail.id, detail.version, body) : await createPlan(body);
    setSaving(false);
    if (result.ok) {
      onSaved(result.data, !detail);
      return;
    }
    const { failure } = result;
    if (isVersionConflict(failure)) {
      onConflict();
      return;
    }
    if (failure.kind === 'problem' && failure.status === 400 && failure.code === 'validation-failed' && failure.fields.length > 0) {
      setFieldErrors(failure.fields);
      setErrorRound((round) => round + 1);
      return;
    }
    onFailure(failureText(t, failure, 'save'));
  };

  const weeks = totalWeeks(document_);
  const hasOrphans = fieldErrors.some((field) => !isShownField(field.field) && !isCoherenceCode(field.code));
  const uniqueFields = new Set(fieldErrors.map((field) => field.field)).size;
  const coherence = useMemo(() => {
    const seen = new Set<string>();
    const lines: string[] = [];
    for (const { field, code } of fieldErrors) {
      if (!isCoherenceCode(code)) continue;
      const found = locationWeek(document_, field);
      const where = found.week !== undefined ? t('trainingPlan.plans.where.week', { number: found.week }) : found.mesocycle !== undefined ? t('trainingPlan.plans.where.mesocycle', { number: found.mesocycle }) : '';
      const line = t(`trainingPlan.plans.coherence.${code}`, { where });
      if (!seen.has(line)) {
        seen.add(line);
        lines.push(line);
      }
    }
    return lines;
  }, [fieldErrors, document_, t]);

  return (
    <div className="flex min-w-0 flex-col gap-6">
      <form ref={formRef} onSubmit={(event) => void submit(event)} noValidate aria-labelledby="plans-editor-title" className="flex min-w-0 flex-col gap-4">
        <h2
          ref={titleRef}
          id="plans-editor-title"
          tabIndex={-1}
          className="text-xl font-semibold focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent"
        >
          {t(detail ? 'trainingPlan.plans.editor.titleEdit' : isDraft ? 'trainingPlan.plans.editor.titleDraft' : 'trainingPlan.plans.editor.titleNew')}
        </h2>

        <div className="grid min-w-0 gap-4 sm:grid-cols-2">
          <TextField
            label={t('trainingPlan.plans.editor.name')}
            maxLength={PLAN_LIMITS.maxNameLength}
            value={name}
            error={errors.get('name')}
            onChange={(event) => {
              clearErrors();
              setName(event.target.value);
            }}
          />
          <SelectField
            label={t('trainingPlan.plans.editor.sport')}
            value={document_.sport}
            error={errors.get('sport') ?? errors.get('document.sport')}
            onChange={(event) => edit((current) => ({ ...current, sport: event.target.value as WorkoutSport }))}
          >
            {WORKOUT_SPORTS.map((sport) => (
              <option key={sport} value={sport}>
                {t(`trainingPlan.library.sports.${sport}`)}
              </option>
            ))}
          </SelectField>
          <TextField
            label={t('trainingPlan.plans.editor.goalName')}
            maxLength={PLAN_LIMITS.maxNameLength}
            value={document_.goal?.name ?? ''}
            error={errors.get('document.goal.name')}
            onChange={(event) => edit((current) => setGoal(current, { name: event.target.value, date: current.goal?.date ?? '', raceType: current.goal?.raceType ?? '' }))}
          />
          <DayField
            label={t('trainingPlan.plans.editor.goalDate')}
            hint={t('trainingPlan.plans.editor.goalDateHint')}
            value={document_.goal?.date ?? ''}
            error={errors.get('document.goal.date')}
            onChange={(value) => edit((current) => setGoal(current, { name: current.goal?.name ?? '', date: value, raceType: current.goal?.raceType ?? '' }))}
          />
          <TextField
            label={t('trainingPlan.plans.editor.goalType')}
            maxLength={PLAN_LIMITS.maxRaceTypeLength}
            value={document_.goal?.raceType ?? ''}
            error={errors.get('document.goal.raceType')}
            onChange={(event) => edit((current) => setGoal(current, { name: current.goal?.name ?? '', date: current.goal?.date ?? '', raceType: event.target.value }))}
          />
        </div>
        {sportChanged && workouts > 0 ? (
          <p role="note" aria-label={t('trainingPlan.plans.editor.sportChange.title')} className="rounded-lg border border-border bg-surface p-3 text-sm">
            {t('trainingPlan.plans.editor.sportChange.message', { count: workouts })}
          </p>
        ) : null}
        <p className="text-sm text-muted">
          {document_.startDate
            ? t('trainingPlan.plans.editor.startKnown', { date: document_.startDate })
            : isDraft && draftStart
              ? t('trainingPlan.plans.editor.startDraft', { date: draftStart })
              : t('trainingPlan.plans.editor.startUnknown')}
        </p>

        <h3 className="text-lg font-semibold">{t('trainingPlan.plans.structure.title')}</h3>
        <p className="text-sm text-muted">{t('trainingPlan.plans.structure.total', { count: weeks, max: PLAN_LIMITS.maxWeeks })}</p>
        {weeks >= PLAN_LIMITS.maxWeeks ? <p className="text-sm text-muted">{t('trainingPlan.plans.structure.maxReached', { max: PLAN_LIMITS.maxWeeks })}</p> : null}
        <p className="text-sm text-muted">{t('trainingPlan.plans.structure.loadHint')}</p>
        <ul className="m-0 flex min-w-0 list-none flex-col gap-4 p-0">
          {document_.mesocycles.map((meso, index) => (
            <MesocycleEditor
              key={index}
              ctx={context}
              meso={meso}
              index={index}
              count={document_.mesocycles.length}
              weeksBefore={document_.mesocycles.slice(0, index).reduce((total, previous) => total + previous.microcycles.length, 0)}
            />
          ))}
        </ul>
        <div className="flex min-w-0 flex-col gap-3 sm:flex-row sm:items-end">
          <div className="sm:w-60">
            <SelectField label={t('trainingPlan.plans.structure.newPhase')} value={newPhase} onChange={(event) => setNewPhase(event.target.value as PhaseKind)}>
              {PHASES.map((phase) => (
                <option key={phase} value={phase}>
                  {t(`trainingPlan.plans.phases.${phase}`)}
                </option>
              ))}
            </SelectField>
          </div>
          <Button
            variant="secondary"
            data-focus="add-meso"
            disabled={!canAddMesocycle(document_)}
            onClick={() => {
              focusLater(`m${document_.mesocycles.length}`);
              edit((current) => addMesocycle(current, newPhase));
            }}
          >
            <Plus aria-hidden="true" className="size-4" />
            {t('trainingPlan.plans.structure.addMeso')}
          </Button>
        </div>
        <p className="text-sm text-muted">{t('trainingPlan.plans.structure.phaseWeeks', { min: PHASE_WEEKS[newPhase].min, max: PHASE_WEEKS[newPhase].max })}</p>

        {coherence.length > 0 ? (
          <div role="alert" aria-label={t('trainingPlan.plans.coherence.title')} className="flex min-w-0 flex-col gap-1 rounded-lg border border-danger bg-surface p-3 text-sm">
            <p className="font-medium">{t('trainingPlan.plans.coherence.title')}</p>
            <ul className="m-0 list-disc pl-5">
              {coherence.map((line) => (
                <li key={line}>{line}</li>
              ))}
            </ul>
          </div>
        ) : null}
        {fieldErrors.length > 0 ? (
          <p ref={summaryRef} role="alert" tabIndex={-1} className="rounded-lg text-sm text-danger focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent">
            {t('trainingPlan.plans.editor.invalid', { count: uniqueFields })}
            {hasOrphans ? ` ${t('trainingPlan.plans.editor.invalidOther')}` : ''}
          </p>
        ) : null}
        <div className="flex flex-wrap items-center gap-3">
          <Button type="submit" disabled={saving} aria-busy={saving}>
            <Save aria-hidden="true" className="size-4" />
            {t(isDraft ? 'trainingPlan.plans.editor.saveDraft' : 'trainingPlan.plans.editor.save')}
          </Button>
          {dirty ? <span className="text-sm text-muted">{t('trainingPlan.plans.editor.unsaved')}</span> : null}
        </div>
      </form>

      {detail || isDraft ? <WarningsPanel warnings={detail?.warnings ?? draftWarnings ?? []} document={baseline} dirty={dirty} /> : null}
      <LoadPreview document={document_} />
    </div>
  );
}
