// Tipi scritti a mano del documento degli step (DEC-004), uguali al JSON del servizio (`WorkoutDocumentJson`): lo schema generato lo
// dichiara opaco (`Record<string, never>`). Proprietà camelCase, nodi con discriminatore `type` (`step`, `repeat`; per i segmenti
// `sport`, `transition`), proprietà assenti se nulle. La validazione vera è del servizio: qui solo la forma e i limiti da mostrare.

export type SingleSport = 'run' | 'ride' | 'swim';
export type WorkoutSport = SingleSport | 'multisport';

export const SINGLE_SPORTS: readonly SingleSport[] = ['run', 'ride', 'swim'];
export const WORKOUT_SPORTS: readonly WorkoutSport[] = ['run', 'ride', 'swim', 'multisport'];

export type StepKind = 'warmup' | 'work' | 'recovery' | 'cooldown' | 'other';
export const STEP_KINDS: readonly StepKind[] = ['warmup', 'work', 'recovery', 'cooldown', 'other'];

export type DurationKind = 'time' | 'distance' | 'open';
export const DURATION_KINDS: readonly DurationKind[] = ['time', 'distance', 'open'];

/** Tempo in secondi, distanza in metri; `value` manca se la durata è aperta. */
export interface StepDuration {
  kind: DurationKind;
  value?: number;
}

export type ZoneMetric = 'hr' | 'power' | 'run_pace' | 'swim_pace';

/** Target relativo: una zona (`zone`) oppure una percentuale della soglia (`percentMin`–`percentMax`); zona e percentuale si escludono. */
export interface RelativeTarget {
  metric: ZoneMetric;
  zone?: number;
  percentMin?: number;
  percentMax?: number;
}

export type TargetUnit = 'watt' | 'bpm' | 's/km' | 's/100m' | 'm/s';

/** Target assoluto: intervallo con unità esplicita (per i ritmi minimo e massimo sono solo limiti numerici). */
export interface AbsoluteTarget {
  unit: TargetUnit;
  min?: number;
  max?: number;
}

export interface WorkoutStep {
  type: 'step';
  kind: StepKind;
  duration?: StepDuration;
  relative?: RelativeTarget;
  absolute?: AbsoluteTarget;
  label?: string;
}

export interface RepeatBlock {
  type: 'repeat';
  repetitions: number;
  children: WorkoutNode[];
}

export type WorkoutNode = WorkoutStep | RepeatBlock;

export interface SportSegment {
  type: 'sport';
  sport: SingleSport;
  nodes: WorkoutNode[];
}

export interface TransitionSegment {
  type: 'transition';
  durationSeconds: number;
}

export type WorkoutSegment = SportSegment | TransitionSegment;

/** Sport singolo: `nodes`; multisport: `segments` (mai entrambi). */
export interface WorkoutDocument {
  schemaVersion: number;
  sport: WorkoutSport;
  nodes?: WorkoutNode[];
  segments?: WorkoutSegment[];
}

export const CURRENT_SCHEMA_VERSION = 1;

/** Limiti del servizio (`WorkoutLimits`), per i controlli dell'editor; il servizio resta l'unico arbitro. */
export const LIMITS = {
  maxNameLength: 120,
  maxDescriptionLength: 2000,
  maxLabelLength: 200,
  maxSteps: 200,
  minRepetitions: 2,
  maxRepetitions: 99,
  maxRepeatLevels: 2,
  maxTimeSeconds: 86_400 * 2,
  maxDistanceMeters: 1_000_000,
  maxPercent: 300,
} as const;

const ZONE_COUNT: Record<ZoneMetric, number> = { hr: 5, power: 7, run_pace: 5, swim_pace: 5 };

export const zoneCount = (metric: ZoneMetric): number => ZONE_COUNT[metric];

/** Grandezze relative ammesse per sport: FC per tutti, potenza per la bici, ritmo di corsa per la corsa, ritmo di nuoto per il nuoto. */
export function metricsFor(sport: SingleSport): readonly ZoneMetric[] {
  return sport === 'ride' ? ['hr', 'power'] : sport === 'run' ? ['hr', 'run_pace'] : ['hr', 'swim_pace'];
}

/** Unità ammesse per sport: corsa bpm, s/km, m/s; bici watt, bpm, m/s; nuoto s/100m, bpm, m/s. */
export function unitsFor(sport: SingleSport): readonly TargetUnit[] {
  return sport === 'ride' ? ['watt', 'bpm', 'm/s'] : sport === 'run' ? ['bpm', 's/km', 'm/s'] : ['s/100m', 'bpm', 'm/s'];
}

// ---------------------------------------------------------------- Lettura prudente (il corpo del server si valida, non si fida)

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

const isOneOf = <T extends string>(list: readonly T[], value: unknown): value is T => typeof value === 'string' && (list as readonly string[]).includes(value);
const optionalNumber = (value: unknown): boolean => value === undefined || typeof value === 'number';

function isDuration(value: unknown): boolean {
  return isRecord(value) && isOneOf(DURATION_KINDS, value.kind) && optionalNumber(value.value);
}

function isRelative(value: unknown): boolean {
  return (
    isRecord(value) &&
    isOneOf(['hr', 'power', 'run_pace', 'swim_pace'] as const, value.metric) &&
    optionalNumber(value.zone) &&
    optionalNumber(value.percentMin) &&
    optionalNumber(value.percentMax)
  );
}

function isAbsolute(value: unknown): boolean {
  return isRecord(value) && isOneOf(['watt', 'bpm', 's/km', 's/100m', 'm/s'] as const, value.unit) && optionalNumber(value.min) && optionalNumber(value.max);
}

function isNode(value: unknown): value is WorkoutNode {
  if (!isRecord(value)) return false;
  if (value.type === 'repeat') return typeof value.repetitions === 'number' && isNodeList(value.children);
  return (
    value.type === 'step' &&
    isOneOf(STEP_KINDS, value.kind) &&
    (value.duration === undefined || isDuration(value.duration)) &&
    (value.relative === undefined || isRelative(value.relative)) &&
    (value.absolute === undefined || isAbsolute(value.absolute)) &&
    (value.label === undefined || typeof value.label === 'string')
  );
}

const isNodeList = (value: unknown): value is WorkoutNode[] => Array.isArray(value) && value.every(isNode);

function isSegment(value: unknown): value is WorkoutSegment {
  if (!isRecord(value)) return false;
  if (value.type === 'transition') return typeof value.durationSeconds === 'number';
  return value.type === 'sport' && isOneOf(SINGLE_SPORTS, value.sport) && isNodeList(value.nodes);
}

/** `true` se il valore ha la forma del documento (sport singolo con `nodes`, multisport con `segments`). */
export function isWorkoutDocument(value: unknown): value is WorkoutDocument {
  if (!isRecord(value) || typeof value.schemaVersion !== 'number' || !isOneOf(WORKOUT_SPORTS, value.sport)) return false;
  if (value.sport === 'multisport') return value.nodes === undefined && Array.isArray(value.segments) && value.segments.every(isSegment);
  return value.segments === undefined && isNodeList(value.nodes);
}

/** Il documento di una risposta, se ha la forma attesa; `undefined` altrimenti (la pagina mostra un errore di risposta inattesa). */
export function readDocument(value: unknown): WorkoutDocument | undefined {
  return isWorkoutDocument(value) ? value : undefined;
}

// ---------------------------------------------------------------- Documenti nuovi e conteggi

export function newStep(kind: StepKind = 'work'): WorkoutStep {
  return { type: 'step', kind, duration: { kind: 'time', value: 600 } };
}

export function newRepeat(): RepeatBlock {
  return { type: 'repeat', repetitions: 2, children: [newStep()] };
}

export function emptyDocument(sport: WorkoutSport): WorkoutDocument {
  if (sport === 'multisport') {
    return {
      schemaVersion: CURRENT_SCHEMA_VERSION,
      sport,
      segments: [
        { type: 'sport', sport: 'swim', nodes: [newStep()] },
        { type: 'transition', durationSeconds: 120 },
        { type: 'sport', sport: 'ride', nodes: [newStep()] },
      ],
    };
  }
  return { schemaVersion: CURRENT_SCHEMA_VERSION, sport, nodes: [newStep()] };
}

/** Cambia lo sport del documento: tra sport singoli i nodi restano (il servizio segnala i target incompatibili); da e verso il multisport si riparte da un documento coerente. */
export function changeSport(document: WorkoutDocument, sport: WorkoutSport): WorkoutDocument {
  if (sport === document.sport) return document;
  if (sport === 'multisport') return emptyDocument('multisport');
  if (document.sport === 'multisport') return emptyDocument(sport);
  return { ...document, sport };
}

/** Vero se passare a `sport` rimpiazza gli step (da e verso il multisport); tra sport singoli restano. */
export const changeResetsSteps = (document: WorkoutDocument, sport: WorkoutSport): boolean => (document.sport === 'multisport') !== (sport === 'multisport') && sport !== document.sport;

/** Vero se il documento è ancora quello di partenza del suo sport (nessuno step modificato): il cambio di sport non perde nulla. */
export const isStarterDocument = (document: WorkoutDocument): boolean => JSON.stringify(document) === JSON.stringify(emptyDocument(document.sport));

/** Step del documento senza espandere le ripetizioni (come li conta il servizio per il limite). */
export function countSteps(nodes: readonly WorkoutNode[] | undefined): number {
  return (nodes ?? []).reduce((total, node) => total + (node.type === 'step' ? 1 : countSteps(node.children)), 0);
}

export function documentStepCount(document: WorkoutDocument): number {
  return document.sport === 'multisport'
    ? (document.segments ?? []).reduce((total, segment) => total + (segment.type === 'sport' ? countSteps(segment.nodes) : 0), 0)
    : countSteps(document.nodes);
}
