import type { WorkoutSport } from './workoutDocument';
import { WORKOUT_SPORTS } from './workoutDocument';

// Tipi scritti a mano del documento del piano (DEC-004, DEC-019, DEC-023), uguali al JSON del servizio (`PlanDocumentJson`): lo schema
// generato lo dichiara opaco (`Record<string, never>`). Proprietà camelCase in ordine fisso, proprietà assenti se nulle (mai `null`),
// date `yyyy-MM-dd` (giorni UTC). La validazione vera è del servizio: qui solo la forma e i limiti da mostrare.

export type PhaseKind = 'base' | 'build' | 'peak' | 'taper' | 'race' | 'recovery';

/** Le sei fasi del catalogo (REQ-014), con i nomi del contratto. */
export const PHASES: readonly PhaseKind[] = ['base', 'build', 'peak', 'taper', 'race', 'recovery'];

/** Un allenamento in un giorno del microciclo: `dayIndex` 0-6 dal primo giorno della settimana, `templateId` del template, `sport` come istantanea. */
export interface PlannedDayWorkout {
  dayIndex: number;
  templateId: string;
  sport?: WorkoutSport;
}

/** Una settimana di 7 giorni con il suo carico obiettivo (TSS e/o ore: almeno uno, lo esige il servizio). */
export interface Microcycle {
  targetTss?: number;
  targetHours?: number;
  isRecovery: boolean;
  workouts: PlannedDayWorkout[];
}

export interface Mesocycle {
  phase: PhaseKind;
  name?: string;
  /** 1-based, facoltativa: se c'è deve valere 1 più le settimane precedenti (altrimenti `gap` o `overlap`). */
  startWeek?: number;
  /** Solo nel taper: 1-21 giorni, coerente con le settimane. */
  taperDays?: number;
  /** Solo nel taper: 30-70. */
  taperReductionPercent?: number;
  microcycles: Microcycle[];
}

export interface PlanGoal {
  name?: string;
  date?: string;
  raceType?: string;
}

export interface PlanDocument {
  schemaVersion: number;
  sport: WorkoutSport;
  goal?: PlanGoal;
  startDate?: string;
  mesocycles: Mesocycle[];
}

export const CURRENT_PLAN_SCHEMA_VERSION = 1;

/** Limiti del servizio (`PlanLimits`, `TaperDefaults`), per i controlli dell'editor; il servizio resta l'unico arbitro. */
export const PLAN_LIMITS = {
  maxWeeks: 104,
  minWeeksPerMesocycle: 1,
  maxWeeksPerMesocycle: 6,
  daysPerWeek: 7,
  maxNameLength: 120,
  maxRaceTypeLength: 60,
  maxWorkoutsPerWeek: 21,
  maxWeeklyTss: 3000,
  maxWeeklyHours: 100,
  maxTaperDays: 21,
  minTaperReduction: 30,
  maxTaperReduction: 70,
  defaultTaperReduction: 50,
} as const;

/** Durate consentite per fase in settimane (DEC-023): una convenzione di progetto dichiarata nel servizio, non una soglia di sicurezza. */
export const PHASE_WEEKS: Record<PhaseKind, { min: number; max: number; default: number }> = {
  base: { min: 2, max: 6, default: 4 },
  build: { min: 2, max: 6, default: 4 },
  peak: { min: 1, max: 3, default: 2 },
  taper: { min: 1, max: 3, default: 2 },
  race: { min: 1, max: 1, default: 1 },
  recovery: { min: 1, max: 2, default: 1 },
};

// ---------------------------------------------------------------- Lettura prudente (il corpo del server si valida, non si fida)

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

const isOneOf = <T extends string>(list: readonly T[], value: unknown): value is T => typeof value === 'string' && (list as readonly string[]).includes(value);
const optionalNumber = (value: unknown): boolean => value === undefined || (typeof value === 'number' && Number.isFinite(value));
const optionalString = (value: unknown): boolean => value === undefined || typeof value === 'string';
const DAY_PATTERN = /^\d{4}-\d{2}-\d{2}$/;
const optionalDay = (value: unknown): boolean => value === undefined || (typeof value === 'string' && DAY_PATTERN.test(value) && !Number.isNaN(Date.parse(`${value}T00:00:00Z`)));

function isWorkout(value: unknown): value is PlannedDayWorkout {
  return isRecord(value) && typeof value.dayIndex === 'number' && typeof value.templateId === 'string' && (value.sport === undefined || isOneOf(WORKOUT_SPORTS, value.sport));
}

function isMicrocycle(value: unknown): value is Microcycle {
  return (
    isRecord(value) &&
    optionalNumber(value.targetTss) &&
    optionalNumber(value.targetHours) &&
    typeof value.isRecovery === 'boolean' &&
    Array.isArray(value.workouts) &&
    value.workouts.every(isWorkout)
  );
}

function isMesocycle(value: unknown): value is Mesocycle {
  return (
    isRecord(value) &&
    isOneOf(PHASES, value.phase) &&
    optionalString(value.name) &&
    optionalNumber(value.startWeek) &&
    optionalNumber(value.taperDays) &&
    optionalNumber(value.taperReductionPercent) &&
    Array.isArray(value.microcycles) &&
    value.microcycles.every(isMicrocycle)
  );
}

function isGoal(value: unknown): value is PlanGoal {
  return isRecord(value) && optionalString(value.name) && optionalDay(value.date) && optionalString(value.raceType);
}

/** `true` se il valore ha la forma del documento del piano. */
export function isPlanDocument(value: unknown): value is PlanDocument {
  return (
    isRecord(value) &&
    typeof value.schemaVersion === 'number' &&
    isOneOf(WORKOUT_SPORTS, value.sport) &&
    (value.goal === undefined || isGoal(value.goal)) &&
    optionalDay(value.startDate) &&
    Array.isArray(value.mesocycles) &&
    value.mesocycles.every(isMesocycle)
  );
}

/** Il documento di una risposta, se ha la forma attesa; `undefined` altrimenti (la pagina mostra un errore di risposta inattesa). */
export function readPlanDocument(value: unknown): PlanDocument | undefined {
  return isPlanDocument(value) ? value : undefined;
}
