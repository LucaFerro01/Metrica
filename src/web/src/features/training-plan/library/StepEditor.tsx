import { ArrowDown, ArrowUp, Plus, Repeat, Trash2 } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { Button, cn, SelectField, TextField } from '@/shared/ui';
import { useFormatters } from '@/shared/i18n/useFormatters';
import { appendNode, canNestRepeat, fieldPath, moveNode, type NodePath, removeNode, rootFieldPath, updateNode } from '../data/documentOps';
import {
  type AbsoluteTarget,
  LIMITS,
  metricsFor,
  newRepeat,
  newStep,
  type RelativeTarget,
  type RepeatBlock,
  type SingleSport,
  STEP_KINDS,
  type StepDuration,
  unitsFor,
  type WorkoutNode,
  type WorkoutStep,
  zoneCount,
  type ZoneMetric,
} from '../data/workoutDocument';
import { useEditor } from './editorContext';
import { NumberField } from './NumberField';

// Editor degli step (REQ-033, REQ-038): elenco di step e blocchi ripetuti (annidati fino a due livelli) con modifica dei campi, ordine con
// pulsanti «su/giù» espliciti (niente trascinamento), target relativo (zona o percentuale della soglia) e assoluto (intervallo con
// unità). Ogni controllo è nativo, quindi da tastiera. Gli errori per campo vengono dal servizio (percorsi `document.nodes[0]...`).

const nodeId = (segment: number | undefined, path: NodePath) => `node-${segment ?? 'x'}-${path.join('-')}`;
const rootId = (segment: number | undefined) => `list-${segment ?? 'x'}`;

interface ListProps {
  nodes: readonly WorkoutNode[];
  /** Percorso del blocco ripetuto che contiene la lista (vuoto per la lista radice). */
  parent: NodePath;
  segment: number | undefined;
  sport: SingleSport;
  /** Nome del contenitore per i pulsanti «Aggiungi» (vuoto per la radice del documento). */
  ownerName?: string;
}

/** Nome leggibile di un nodo («Step 2.1», «Ripetizione 3»; nel multisport con il segmento). */
function useNodeName() {
  const { t } = useTranslation();
  return (kind: 'step' | 'repeat', segment: number | undefined, path: NodePath) => {
    const base = t(kind === 'step' ? 'trainingPlan.library.step.name' : 'trainingPlan.library.repeat.name', { number: path.map((i) => i + 1).join('.') });
    return segment === undefined ? base : t('trainingPlan.library.segment.scoped', { segment: segment + 1, name: base.toLowerCase() });
  };
}

export function NodeListEditor({ nodes, parent, segment, sport, ownerName }: ListProps) {
  const { t } = useTranslation();
  const { edit, errors, focusLater, announce } = useEditor();
  const name = useNodeName();
  const listError = errors.get(parent.length === 0 ? rootFieldPath(segment) : `${fieldPath(segment, parent)}.children`);
  const addTo = ownerName ?? (segment === undefined ? undefined : t('trainingPlan.library.segment.name', { number: segment + 1 }));
  const addStepLabel = addTo ? t('trainingPlan.library.step.addTo', { owner: addTo }) : t('trainingPlan.library.step.add');
  const addRepeatLabel = addTo ? t('trainingPlan.library.repeat.addTo', { owner: addTo }) : t('trainingPlan.library.repeat.add');
  const nestable = canNestRepeat(parent);
  return (
    <div id={rootId(segment)} tabIndex={-1} className="flex min-w-0 flex-col gap-3 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent">
      {nodes.length === 0 ? <p className="text-sm text-muted">{t('trainingPlan.library.step.none')}</p> : null}
      {nodes.length > 0 ? (
        <ol className="m-0 flex min-w-0 list-none flex-col gap-3 p-0">
          {nodes.map((node, index) => {
            const path = [...parent, index];
            const common = {
              segment,
              sport,
              path,
              isFirst: index === 0,
              isLast: index === nodes.length - 1,
              onMove: (delta: -1 | 1) => {
                edit(segment, (list) => moveNode(list, path, delta));
                const newPath = [...parent, index + delta];
                focusLater(nodeId(segment, newPath));
                announce(t('trainingPlan.library.moved', { name: name(node.type, segment, newPath), position: index + delta + 1, total: nodes.length }));
              },
              onRemove: () => {
                edit(segment, (list) => removeNode(list, path));
                focusLater(rootId(segment));
                announce(t('trainingPlan.library.removed', { name: name(node.type, segment, path) }));
              },
              onChange: (change: (current: WorkoutNode) => WorkoutNode) => edit(segment, (list) => updateNode(list, path, change)),
            };
            return (
              <li key={index} className="min-w-0">
                {node.type === 'step' ? <StepItem {...common} step={node} /> : <RepeatItem {...common} block={node} />}
              </li>
            );
          })}
        </ol>
      ) : null}
      {listError ? (
        <p role="alert" className="text-sm text-danger">
          {listError}
        </p>
      ) : null}
      <div className="flex flex-wrap gap-2">
        <Button
          variant="secondary"
          aria-label={addStepLabel}
          onClick={() => {
            edit(segment, (list) => appendNode(list, parent, newStep()));
            announce(t('trainingPlan.library.step.added'));
          }}
        >
          <Plus aria-hidden="true" className="size-4" />
          {t('trainingPlan.library.step.addShort')}
        </Button>
        <Button
          variant="secondary"
          aria-label={addRepeatLabel}
          disabled={!nestable}
          title={nestable ? undefined : t('trainingPlan.library.repeat.tooDeep')}
          onClick={() => {
            edit(segment, (list) => appendNode(list, parent, newRepeat()));
            announce(t('trainingPlan.library.repeat.added'));
          }}
        >
          <Repeat aria-hidden="true" className="size-4" />
          {t('trainingPlan.library.repeat.addShort')}
        </Button>
      </div>
    </div>
  );
}

interface ItemCommon {
  segment: number | undefined;
  sport: SingleSport;
  path: NodePath;
  isFirst: boolean;
  isLast: boolean;
  onMove: (delta: -1 | 1) => void;
  onRemove: () => void;
  onChange: (change: (current: WorkoutNode) => WorkoutNode) => void;
}

function ItemHeader({ title, label, common }: { title: string; label: string; common: ItemCommon }) {
  const { t } = useTranslation();
  const { isFirst, isLast, onMove, onRemove } = common;
  return (
    <div className="flex min-w-0 flex-wrap items-center justify-between gap-2">
      <h4 className="min-w-0 text-base font-semibold">{title}</h4>
      <div className="flex shrink-0 gap-1">
        <Button variant="ghost" disabled={isFirst} aria-label={t('trainingPlan.library.moveUp', { name: label })} title={t('trainingPlan.library.up')} onClick={() => onMove(-1)}>
          <ArrowUp aria-hidden="true" className="size-4" />
        </Button>
        <Button variant="ghost" disabled={isLast} aria-label={t('trainingPlan.library.moveDown', { name: label })} title={t('trainingPlan.library.down')} onClick={() => onMove(1)}>
          <ArrowDown aria-hidden="true" className="size-4" />
        </Button>
        <Button variant="ghost" aria-label={t('trainingPlan.library.remove', { name: label })} title={t('trainingPlan.library.removeShort')} onClick={onRemove}>
          <Trash2 aria-hidden="true" className="size-4" />
        </Button>
      </div>
    </div>
  );
}

const cardClass = 'min-w-0 rounded-lg border border-border bg-surface p-3 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent sm:p-4';

function RepeatItem({ block, ...common }: ItemCommon & { block: RepeatBlock }) {
  const { t } = useTranslation();
  const { errors } = useEditor();
  const name = useNodeName();
  const { segment, path, sport, onChange } = common;
  const label = name('repeat', segment, path);
  const base = fieldPath(segment, path);
  return (
    <section id={nodeId(segment, path)} tabIndex={-1} aria-label={label} className={cn(cardClass, 'flex flex-col gap-3')}>
      <ItemHeader title={t('trainingPlan.library.repeat.name', { number: path.map((i) => i + 1).join('.') })} label={label} common={common} />
      {errors.get(base) ? (
        <p role="alert" className="text-sm text-danger">
          {errors.get(base)}
        </p>
      ) : null}
      <div className="max-w-xs">
        <NumberField
          label={t('trainingPlan.library.repeat.repetitions')}
          hint={t('trainingPlan.library.repeat.hint', { min: LIMITS.minRepetitions, max: LIMITS.maxRepetitions })}
          value={block.repetitions}
          error={errors.get(`${base}.repetitions`)}
          onChange={(value) => onChange((node) => (node.type === 'repeat' ? { ...node, repetitions: value ?? 0 } : node))}
        />
      </div>
      <div className="min-w-0 border-l-2 border-border pl-3">
        <NodeListEditor nodes={block.children} parent={path} segment={segment} sport={sport} ownerName={label} />
      </div>
    </section>
  );
}

type RelativeMode = 'none' | 'zone' | 'percent';
const relativeMode = (relative: RelativeTarget | undefined): RelativeMode => (!relative ? 'none' : relative.zone !== undefined ? 'zone' : 'percent');

function StepItem({ step, ...common }: ItemCommon & { step: WorkoutStep }) {
  const { t } = useTranslation();
  const { errors } = useEditor();
  const name = useNodeName();
  const format = useFormatters();
  const { segment, path, sport, onChange } = common;
  const label = name('step', segment, path);
  const base = fieldPath(segment, path);
  const error = (suffix: string) => errors.get(`${base}${suffix}`);
  const change = (patch: (current: WorkoutStep) => WorkoutStep) => onChange((node) => (node.type === 'step' ? patch(node) : node));

  const duration = step.duration;
  const mode = relativeMode(step.relative);
  const metrics = metricsFor(sport);
  const units = unitsFor(sport);

  const setDuration = (next: StepDuration | undefined) => change((current) => ({ ...current, duration: next }));
  const setRelative = (next: RelativeTarget | undefined) => change((current) => ({ ...current, relative: next }));
  const setAbsolute = (next: AbsoluteTarget | undefined) => change((current) => ({ ...current, absolute: next }));

  const durationHint =
    duration?.kind === 'time' && duration.value !== undefined
      ? (format.duration(duration.value) ?? undefined)
      : duration?.kind === 'distance' && duration.value !== undefined
        ? (format.distance(duration.value) ?? undefined)
        : undefined;

  return (
    <section id={nodeId(segment, path)} tabIndex={-1} aria-label={label} className={cn(cardClass, 'flex flex-col gap-3')}>
      <ItemHeader title={t('trainingPlan.library.step.name', { number: path.map((i) => i + 1).join('.') })} label={label} common={common} />
      {errors.get(base) ? (
        <p role="alert" className="text-sm text-danger">
          {errors.get(base)}
        </p>
      ) : null}
      <div className="grid min-w-0 gap-3 sm:grid-cols-2">
        <SelectField
          label={t('trainingPlan.library.step.kind')}
          value={step.kind}
          error={error('.kind')}
          onChange={(event) => change((current) => ({ ...current, kind: event.target.value as WorkoutStep['kind'] }))}
        >
          {STEP_KINDS.map((kind) => (
            <option key={kind} value={kind}>
              {t(`trainingPlan.library.kinds.${kind}`)}
            </option>
          ))}
        </SelectField>
        <SelectField
          label={t('trainingPlan.library.duration.kind')}
          value={duration?.kind ?? 'open'}
          error={error('.duration.kind') ?? error('.duration')}
          onChange={(event) => {
            const kind = event.target.value as StepDuration['kind'];
            setDuration(kind === 'open' ? { kind } : { kind, value: kind === 'time' ? 600 : 1000 });
          }}
        >
          {(['time', 'distance', 'open'] as const).map((kind) => (
            <option key={kind} value={kind}>
              {t(`trainingPlan.library.duration.kinds.${kind}`)}
            </option>
          ))}
        </SelectField>
        {duration && duration.kind !== 'open' ? (
          <NumberField
            label={t(duration.kind === 'time' ? 'trainingPlan.library.duration.seconds' : 'trainingPlan.library.duration.meters')}
            hint={durationHint}
            value={duration.value}
            error={error('.duration.value')}
            onChange={(value) => setDuration({ kind: duration.kind, value })}
          />
        ) : null}
      </div>

      <fieldset className="m-0 grid min-w-0 gap-3 border-0 p-0 sm:grid-cols-2">
        <legend className="mb-1 p-0 text-sm font-medium">{t('trainingPlan.library.target.legend')}</legend>
        <SelectField
          label={t('trainingPlan.library.target.relative')}
          value={mode}
          error={error('.relative')}
          onChange={(event) => {
            const next = event.target.value as RelativeMode;
            const metric: ZoneMetric = step.relative?.metric && metrics.includes(step.relative.metric) ? step.relative.metric : (metrics[0] ?? 'hr');
            setRelative(next === 'none' ? undefined : next === 'zone' ? { metric, zone: 2 } : { metric, percentMin: 90, percentMax: 100 });
          }}
        >
          <option value="none">{t('trainingPlan.library.target.none')}</option>
          <option value="zone">{t('trainingPlan.library.target.zone')}</option>
          <option value="percent">{t('trainingPlan.library.target.percent')}</option>
        </SelectField>
        <SelectField
          label={t('trainingPlan.library.target.absolute')}
          value={step.absolute ? 'range' : 'none'}
          error={error('.absolute')}
          onChange={(event) => setAbsolute(event.target.value === 'range' ? { unit: units[0] ?? 'bpm', min: undefined, max: undefined } : undefined)}
        >
          <option value="none">{t('trainingPlan.library.target.none')}</option>
          <option value="range">{t('trainingPlan.library.target.range')}</option>
        </SelectField>

        {step.relative ? (
          <>
            <SelectField
              label={t('trainingPlan.library.target.metric')}
              value={step.relative.metric}
              error={error('.relative.metric')}
              onChange={(event) => {
                const metric = event.target.value as ZoneMetric;
                const current = step.relative;
                setRelative(current && current.zone !== undefined ? { metric, zone: Math.min(current.zone, zoneCount(metric)) } : { ...current, metric });
              }}
            >
              {metrics.map((metric) => (
                <option key={metric} value={metric}>
                  {t(`trainingPlan.library.metrics.${metric}`)}
                </option>
              ))}
              {/* Una grandezza non ammessa per lo sport (dopo un cambio di sport) resta visibile e scelta, come l'unità: il menu dice ciò che si salverebbe e il servizio la segnala. */}
              {metrics.includes(step.relative.metric) ? null : (
                <option value={step.relative.metric}>
                  {t('trainingPlan.library.target.notAllowed', { name: t(`trainingPlan.library.metrics.${step.relative.metric}`) })}
                </option>
              )}
            </SelectField>
            {mode === 'zone' ? (
              <SelectField
                label={t('trainingPlan.library.target.zoneNumber')}
                value={String(step.relative.zone ?? 1)}
                error={error('.relative.zone')}
                onChange={(event) => setRelative({ metric: step.relative?.metric ?? 'hr', zone: Number(event.target.value) })}
              >
                {Array.from({ length: zoneCount(step.relative.metric) }, (_, i) => i + 1).map((zone) => (
                  <option key={zone} value={zone}>
                    {t('trainingPlan.library.target.zoneOption', { zone })}
                  </option>
                ))}
              </SelectField>
            ) : (
              <>
                <NumberField
                  label={t('trainingPlan.library.target.percentMin')}
                  hint={t('trainingPlan.library.target.percentHint', { max: LIMITS.maxPercent })}
                  value={step.relative.percentMin}
                  error={error('.relative.percentMin')}
                  onChange={(value) => setRelative({ ...step.relative, metric: step.relative?.metric ?? 'hr', percentMin: value })}
                />
                <NumberField
                  label={t('trainingPlan.library.target.percentMax')}
                  value={step.relative.percentMax}
                  error={error('.relative.percentMax')}
                  onChange={(value) => setRelative({ ...step.relative, metric: step.relative?.metric ?? 'hr', percentMax: value })}
                />
              </>
            )}
          </>
        ) : null}

        {step.absolute ? (
          <>
            <SelectField
              label={t('trainingPlan.library.target.unit')}
              value={step.absolute.unit}
              error={error('.absolute.unit')}
              onChange={(event) => setAbsolute({ ...step.absolute, unit: event.target.value as AbsoluteTarget['unit'] })}
            >
              {units.map((unit) => (
                <option key={unit} value={unit}>
                  {t(`trainingPlan.library.units.${unit}`)}
                </option>
              ))}
              {/* Un'unità non ammessa per lo sport (dopo un cambio di sport) resta visibile, così il servizio può segnalarla. */}
              {units.includes(step.absolute.unit) ? null : <option value={step.absolute.unit}>{t(`trainingPlan.library.units.${step.absolute.unit}`)}</option>}
            </SelectField>
            <div className="hidden sm:block" aria-hidden="true" />
            <NumberField
              label={t('trainingPlan.library.target.min')}
              value={step.absolute.min}
              error={error('.absolute.min')}
              onChange={(value) => setAbsolute({ ...step.absolute, unit: step.absolute?.unit ?? 'bpm', min: value })}
            />
            <NumberField
              label={t('trainingPlan.library.target.max')}
              hint={t('trainingPlan.library.target.rangeHint')}
              value={step.absolute.max}
              error={error('.absolute.max')}
              onChange={(value) => setAbsolute({ ...step.absolute, unit: step.absolute?.unit ?? 'bpm', max: value })}
            />
          </>
        ) : null}
      </fieldset>

      <TextField
        label={t('trainingPlan.library.step.note')}
        maxLength={LIMITS.maxLabelLength}
        value={step.label ?? ''}
        error={error('.label')}
        onChange={(event) => change((current) => ({ ...current, label: event.target.value === '' ? undefined : event.target.value }))}
      />
    </section>
  );
}
