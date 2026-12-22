import { addDays } from './dates';
import {
  CURRENT_PLAN_SCHEMA_VERSION,
  type Microcycle,
  type Mesocycle,
  PHASE_WEEKS,
  type PhaseKind,
  PLAN_LIMITS,
  type PlanDocument,
  type PlannedDayWorkout,
  type PlanGoal,
} from './planDocument';
import type { WorkoutSport } from './workoutDocument';

// Operazioni immutabili sul documento del piano (REQ-013, REQ-014, REQ-015, REQ-019) e grandezze derivate per l'anteprima. Il servizio
// resta l'unico arbitro della coerenza: qui si tiene il documento ben formato (da 1 a 6 settimane per mesociclo, al massimo 104 in
// tutto, `startWeek` e `taperDays` allineati alla struttura) senza ripetere le regole di fase, che sono sue.

const emptyWeek = (): Microcycle => ({ isRecovery: false, workouts: [] });

/** Piano nuovo: una base di quattro settimane senza carichi (li scrive l'atleta), senza obiettivo né data di inizio. */
export function emptyPlanDocument(sport: WorkoutSport): PlanDocument {
  return {
    schemaVersion: CURRENT_PLAN_SCHEMA_VERSION,
    sport,
    mesocycles: [{ phase: 'base', microcycles: Array.from({ length: PHASE_WEEKS.base.default }, emptyWeek) }],
  };
}

export const totalWeeks = (document: PlanDocument): number => document.mesocycles.reduce((total, meso) => total + meso.microcycles.length, 0);

export interface PlanWeekRow {
  /** Indice da 0 nell'intero piano. */
  index: number;
  /** Numero da 1, come lo vede l'atleta. */
  number: number;
  mesoIndex: number;
  microIndex: number;
  phase: PhaseKind;
  targetTss: number | undefined;
  targetHours: number | undefined;
  isRecovery: boolean;
  workouts: PlannedDayWorkout[];
}

export function weekRows(document: PlanDocument): PlanWeekRow[] {
  const rows: PlanWeekRow[] = [];
  document.mesocycles.forEach((meso, mesoIndex) =>
    meso.microcycles.forEach((micro, microIndex) => {
      const index = rows.length;
      rows.push({
        index,
        number: index + 1,
        mesoIndex,
        microIndex,
        phase: meso.phase,
        targetTss: micro.targetTss,
        targetHours: micro.targetHours,
        isRecovery: micro.isRecovery,
        workouts: micro.workouts,
      });
    }),
  );
  return rows;
}

/**
 * Settimana (e mesociclo, da 1) a cui si riferisce un percorso del servizio (`mesocycles[1].microcycles[0]`, anche con il prefisso
 * `document.`). Un percorso fuori dal piano o senza mesociclo (`goal.date`) dà un oggetto vuoto.
 */
export function locationWeek(document: PlanDocument, location: string): { week?: number; mesocycle?: number } {
  const match = /(?:^|\.)mesocycles\[(\d+)\](?:\.microcycles\[(\d+)\])?/.exec(location);
  if (!match) return {};
  const mesoIndex = Number(match[1]);
  const meso = document.mesocycles[mesoIndex];
  if (!meso) return {};
  if (match[2] === undefined) return { mesocycle: mesoIndex + 1 };
  const microIndex = Number(match[2]);
  if (microIndex >= meso.microcycles.length) return { mesocycle: mesoIndex + 1 };
  const before = document.mesocycles.slice(0, mesoIndex).reduce((total, m) => total + m.microcycles.length, 0);
  return { week: before + microIndex + 1, mesocycle: mesoIndex + 1 };
}

// ---------------------------------------------------------------- Normalizzazione dopo una modifica della struttura

/** Allinea `startWeek` (dove c'è) alle settimane che precedono il mesociclo, e `taperDays` (dove c'è) alle settimane del taper. */
function normalize(document: PlanDocument): PlanDocument {
  let before = 0;
  const mesocycles = document.mesocycles.map((meso) => {
    const weeks = meso.microcycles.length;
    let next = meso;
    if (meso.startWeek !== undefined && meso.startWeek !== before + 1) next = { ...next, startWeek: before + 1 };
    if (meso.phase === 'taper' && meso.taperDays !== undefined) {
      const days = Math.min(PLAN_LIMITS.maxTaperDays, weeks * PLAN_LIMITS.daysPerWeek);
      // Il servizio vuole giorni e settimane coerenti: i giorni restano se già coerenti (es. 10 giorni = 2 settimane), altrimenti seguono le settimane.
      const consistent = Math.ceil(meso.taperDays / PLAN_LIMITS.daysPerWeek) === weeks;
      if (!consistent) next = { ...next, taperDays: days };
    }
    before += weeks;
    return next === meso ? meso : orderMeso(next);
  });
  return { ...document, mesocycles };
}

/** Proprietà nell'ordine del servizio (`PlanDocumentJson`): il documento si riscrive uguale al byte, qualunque modifica si sia fatta. */
function orderMicro(micro: Microcycle): Microcycle {
  return withProps({}, { targetTss: micro.targetTss, targetHours: micro.targetHours, isRecovery: micro.isRecovery, workouts: micro.workouts }) as Microcycle;
}

function orderMeso(meso: Mesocycle): Mesocycle {
  return withProps(
    {},
    {
      phase: meso.phase,
      name: meso.name,
      startWeek: meso.startWeek,
      taperDays: meso.taperDays,
      taperReductionPercent: meso.taperReductionPercent,
      microcycles: meso.microcycles,
    },
  ) as Mesocycle;
}

const replaceMeso = (document: PlanDocument, index: number, change: (meso: Mesocycle) => Mesocycle): PlanDocument => ({
  ...document,
  mesocycles: document.mesocycles.map((meso, i) => (i === index ? orderMeso(change(meso)) : meso)),
});

const replaceWeek = (document: PlanDocument, mesoIndex: number, microIndex: number, change: (micro: Microcycle) => Microcycle): PlanDocument =>
  replaceMeso(document, mesoIndex, (meso) => ({ ...meso, microcycles: meso.microcycles.map((micro, i) => (i === microIndex ? orderMicro(change(micro)) : micro)) }));

/** Un valore assente (`undefined`) toglie la proprietà dall'oggetto: nel JSON non compare mai `null`. */
function withProps<T extends object>(target: T, patch: Partial<Record<keyof T, unknown>>): T {
  const next = { ...target } as Record<string, unknown>;
  for (const [key, value] of Object.entries(patch)) {
    if (value === undefined || value === '') delete next[key];
    else next[key] = value;
  }
  return next as T;
}

/** Il documento senza data di inizio: la scrive solo l'applicazione (che la rende anche `start_date` del piano e ne apre la finestra). */
export function withoutStartDate(document: PlanDocument): PlanDocument {
  return withProps(document, { startDate: undefined });
}

/** Quanti allenamenti (template nei giorni) ha il piano, in tutte le settimane. */
export const workoutCount = (document: PlanDocument): number =>
  document.mesocycles.reduce((total, meso) => total + meso.microcycles.reduce((sum, micro) => sum + micro.workouts.length, 0), 0);

// ---------------------------------------------------------------- Mesocicli

/** Ultima settimana del piano con almeno un carico: da lì partono le settimane nuove (il servizio ne esige uno per settimana). */
function lastLoad(document: PlanDocument): Pick<Microcycle, 'targetTss' | 'targetHours'> {
  const rows = weekRows(document);
  for (let i = rows.length - 1; i >= 0; i -= 1) {
    const row = rows[i];
    if (row && (row.targetTss !== undefined || row.targetHours !== undefined)) return withProps({}, { targetTss: row.targetTss, targetHours: row.targetHours }) as Pick<Microcycle, 'targetTss' | 'targetHours'>;
  }
  return {};
}

export function canAddMesocycle(document: PlanDocument): boolean {
  return totalWeeks(document) < PLAN_LIMITS.maxWeeks;
}

export function addMesocycle(document: PlanDocument, phase: PhaseKind = 'base'): PlanDocument {
  const room = PLAN_LIMITS.maxWeeks - totalWeeks(document);
  if (room <= 0) return document;
  const weeks = Math.min(PHASE_WEEKS[phase].default, PLAN_LIMITS.maxWeeksPerMesocycle, room);
  const load = lastLoad(document);
  const meso: Mesocycle = {
    phase,
    microcycles: Array.from({ length: weeks }, () => ({ ...load, isRecovery: false, workouts: [] })),
  };
  const mesocycle = phase === 'taper' ? { ...meso, taperDays: Math.min(PLAN_LIMITS.maxTaperDays, weeks * PLAN_LIMITS.daysPerWeek), taperReductionPercent: PLAN_LIMITS.defaultTaperReduction } : meso;
  return normalize({ ...document, mesocycles: [...document.mesocycles, orderMeso(mesocycle)] });
}

export function removeMesocycle(document: PlanDocument, index: number): PlanDocument {
  return normalize({ ...document, mesocycles: document.mesocycles.filter((_, i) => i !== index) });
}

/** Sposta un mesociclo di una posizione (`-1` su, `+1` giù); ai bordi non cambia nulla. */
export function moveMesocycle(document: PlanDocument, index: number, delta: -1 | 1): PlanDocument {
  const target = index + delta;
  if (target < 0 || target >= document.mesocycles.length) return document;
  const mesocycles = [...document.mesocycles];
  const moved = mesocycles[index] as Mesocycle;
  mesocycles[index] = mesocycles[target] as Mesocycle;
  mesocycles[target] = moved;
  return normalize({ ...document, mesocycles });
}

/** Cambia la fase: verso il taper imposta giorni e riduzione di default, dal taper li toglie. */
export function setPhase(document: PlanDocument, index: number, phase: PhaseKind): PlanDocument {
  const current = document.mesocycles[index];
  if (!current || current.phase === phase) return document;
  return replaceMeso(document, index, (meso) => {
    const rest = withProps(meso, { taperDays: undefined, taperReductionPercent: undefined });
    if (phase !== 'taper') return { ...rest, phase };
    return { ...rest, phase, taperDays: Math.min(PLAN_LIMITS.maxTaperDays, meso.microcycles.length * PLAN_LIMITS.daysPerWeek), taperReductionPercent: PLAN_LIMITS.defaultTaperReduction };
  });
}

export interface MesocyclePatch {
  name?: string;
  taperDays?: number | undefined;
  taperReductionPercent?: number | undefined;
}

export function updateMesocycle(document: PlanDocument, index: number, patch: MesocyclePatch): PlanDocument {
  return replaceMeso(document, index, (meso) => withProps(meso, patch));
}

// ---------------------------------------------------------------- Settimane

export function canAddWeek(document: PlanDocument, mesoIndex: number): boolean {
  const meso = document.mesocycles[mesoIndex];
  return !!meso && meso.microcycles.length < PLAN_LIMITS.maxWeeksPerMesocycle && totalWeeks(document) < PLAN_LIMITS.maxWeeks;
}

/** Aggiunge in coda al mesociclo una settimana con i carichi dell'ultima, senza allenamenti né scarico. */
export function addWeek(document: PlanDocument, mesoIndex: number): PlanDocument {
  if (!canAddWeek(document, mesoIndex)) return document;
  const meso = document.mesocycles[mesoIndex] as Mesocycle;
  const last = meso.microcycles.at(-1);
  const load = last && (last.targetTss !== undefined || last.targetHours !== undefined) ? withProps({}, { targetTss: last.targetTss, targetHours: last.targetHours }) : lastLoad(document);
  return normalize(replaceMeso(document, mesoIndex, (m) => ({ ...m, microcycles: [...m.microcycles, orderMicro({ ...load, isRecovery: false, workouts: [] })] })));
}

/** Toglie una settimana; l'ultima di un mesociclo non si toglie (si toglie il mesociclo). */
export function removeWeek(document: PlanDocument, mesoIndex: number, microIndex: number): PlanDocument {
  const meso = document.mesocycles[mesoIndex];
  if (!meso || meso.microcycles.length <= PLAN_LIMITS.minWeeksPerMesocycle) return document;
  return normalize(replaceMeso(document, mesoIndex, (m) => ({ ...m, microcycles: m.microcycles.filter((_, i) => i !== microIndex) })));
}

export interface WeekPatch {
  targetTss?: number | undefined;
  targetHours?: number | undefined;
  isRecovery?: boolean;
}

export function updateWeek(document: PlanDocument, mesoIndex: number, microIndex: number, patch: WeekPatch): PlanDocument {
  return replaceWeek(document, mesoIndex, microIndex, (micro) => withProps(micro, patch));
}

// ---------------------------------------------------------------- Allenamenti nei giorni

export function addWorkout(document: PlanDocument, mesoIndex: number, microIndex: number, workout: PlannedDayWorkout): PlanDocument {
  return replaceWeek(document, mesoIndex, microIndex, (micro) =>
    micro.workouts.length >= PLAN_LIMITS.maxWorkoutsPerWeek ? micro : { ...micro, workouts: [...micro.workouts, workout] },
  );
}

export function updateWorkout(document: PlanDocument, mesoIndex: number, microIndex: number, workoutIndex: number, patch: Partial<PlannedDayWorkout>): PlanDocument {
  return replaceWeek(document, mesoIndex, microIndex, (micro) => ({
    ...micro,
    workouts: micro.workouts.map((workout, i) => (i === workoutIndex ? { ...workout, ...patch } : workout)),
  }));
}

export function removeWorkout(document: PlanDocument, mesoIndex: number, microIndex: number, workoutIndex: number): PlanDocument {
  return replaceWeek(document, mesoIndex, microIndex, (micro) => ({ ...micro, workouts: micro.workouts.filter((_, i) => i !== workoutIndex) }));
}

// ---------------------------------------------------------------- Obiettivo

/** Proprietà del documento nell'ordine del servizio (le sconosciute restano in coda): `goal` non finisce mai dopo i mesocicli. */
function orderDocument(document: PlanDocument): PlanDocument {
  const { schemaVersion, sport, goal, startDate, mesocycles, ...others } = document;
  return withProps({}, { schemaVersion, sport, goal, startDate, mesocycles, ...others }) as PlanDocument;
}

/** Scrive nome, data e tipo di gara; i campi vuoti si tolgono e senza campi l'obiettivo sparisce. */
export function setGoal(document: PlanDocument, goal: { name: string; date: string; raceType: string }): PlanDocument {
  const next = withProps<PlanGoal>({}, { name: goal.name, date: goal.date, raceType: goal.raceType });
  const rest = withProps(document, { goal: undefined });
  return orderDocument(Object.keys(next).length === 0 ? rest : { ...rest, goal: next });
}

// ---------------------------------------------------------------- Date (DEC-019, DEC-023)

export interface PlanStart {
  day: string;
  /** `start`: data di inizio del documento (applicato); `goal`: dedotta dalla data della gara. */
  source: 'start' | 'goal';
}

/** Data del primo giorno del piano: quella del documento; altrimenti, con la gara, l'ultimo giorno del piano è il giorno di gara (inizio = gara − 7 × settimane + 1). */
export function planStart(document: PlanDocument): PlanStart | undefined {
  if (document.startDate) return { day: document.startDate, source: 'start' };
  const weeks = totalWeeks(document);
  const date = document.goal?.date;
  if (!date || weeks === 0) return undefined;
  return { day: addDays(date, -PLAN_LIMITS.daysPerWeek * weeks + 1), source: 'goal' };
}

/** I sette giorni UTC della settimana (indice da 0) quando le date del piano sono note. */
export function weekDates(document: PlanDocument, weekIndex: number): { from: string; to: string } | undefined {
  const start = planStart(document);
  if (!start) return undefined;
  const from = addDays(start.day, weekIndex * PLAN_LIMITS.daysPerWeek);
  return { from, to: addDays(from, PLAN_LIMITS.daysPerWeek - 1) };
}

// ---------------------------------------------------------------- Anteprima del carico

export type LoadMetric = 'tss' | 'hours';

export function loadMetrics(document: PlanDocument): Record<LoadMetric, boolean> {
  const rows = weekRows(document);
  return { tss: rows.some((row) => row.targetTss !== undefined), hours: rows.some((row) => row.targetHours !== undefined) };
}

export interface LoadPoint {
  /** Numero della settimana, da 1. */
  week: number;
  /** `null` se la settimana non ha questo valore: un vuoto nel grafico, mai uno zero. */
  value: number | null;
  recovery: boolean;
  phase: PhaseKind;
}

export function loadPoints(document: PlanDocument, metric: LoadMetric): LoadPoint[] {
  return weekRows(document).map((row) => ({
    week: row.number,
    value: (metric === 'tss' ? row.targetTss : row.targetHours) ?? null,
    recovery: row.isRecovery,
    phase: row.phase,
  }));
}
