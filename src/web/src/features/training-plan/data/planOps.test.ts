import { describe, expect, it } from 'vitest';
import { APPLIED_DOCUMENT, bigDocument, RICH_DOCUMENT, SMALL_DOCUMENT } from '../testing/planSamples';
import {
  addMesocycle,
  addWeek,
  addWorkout,
  canAddMesocycle,
  canAddWeek,
  emptyPlanDocument,
  loadMetrics,
  loadPoints,
  locationWeek,
  moveMesocycle,
  planStart,
  removeMesocycle,
  removeWeek,
  removeWorkout,
  setGoal,
  setPhase,
  totalWeeks,
  updateMesocycle,
  updateWeek,
  updateWorkout,
  weekDates,
  weekRows,
} from './planOps';
import { type PlanDocument, readPlanDocument } from './planDocument';

// Operazioni immutabili sul documento del piano (REQ-013, REQ-014, REQ-015) e grandezze derivate per l'anteprima. Il servizio resta
// l'unico arbitro di coerenza: qui si tiene il documento ben formato (settimane 1-6 per mesociclo, `startWeek` e `taperDays` allineati).

describe('documento nuovo', () => {
  it('parte da una base di quattro settimane senza carichi (li scrive l\'atleta) e senza data né obiettivo', () => {
    const document = emptyPlanDocument('run');
    expect(document).toEqual({
      schemaVersion: 1,
      sport: 'run',
      mesocycles: [{ phase: 'base', microcycles: Array.from({ length: 4 }, () => ({ isRecovery: false, workouts: [] })) }],
    });
    expect(totalWeeks(document)).toBe(4);
  });
});

describe('settimane del piano', () => {
  it('weekRows numera le settimane da 1 attraverso i mesocicli', () => {
    const rows = weekRows(SMALL_DOCUMENT);
    expect(rows.map((row) => [row.number, row.phase, row.mesoIndex, row.microIndex])).toEqual([
      [1, 'base', 0, 0],
      [2, 'base', 0, 1],
      [3, 'base', 0, 2],
      [4, 'base', 0, 3],
      [5, 'taper', 1, 0],
    ]);
    expect(rows[3]).toMatchObject({ isRecovery: true, targetHours: 3, targetTss: undefined });
    expect(totalWeeks(SMALL_DOCUMENT)).toBe(5);
  });

  it('locationWeek traduce il percorso di un avviso nella settimana (e nel mesociclo)', () => {
    expect(locationWeek(SMALL_DOCUMENT, 'mesocycles[0].microcycles[1]')).toEqual({ week: 2, mesocycle: 1 });
    expect(locationWeek(SMALL_DOCUMENT, 'mesocycles[1].microcycles[0]')).toEqual({ week: 5, mesocycle: 2 });
    expect(locationWeek(SMALL_DOCUMENT, 'mesocycles[1]')).toEqual({ mesocycle: 2 });
    expect(locationWeek(SMALL_DOCUMENT, 'document.mesocycles[0].microcycles[3].targetHours')).toEqual({ week: 4, mesocycle: 1 });
    expect(locationWeek(SMALL_DOCUMENT, 'goal.date')).toEqual({});
    expect(locationWeek(SMALL_DOCUMENT, 'mesocycles[9].microcycles[0]')).toEqual({});
  });
});

describe('struttura: mesocicli', () => {
  it('addMesocycle aggiunge una fase con le settimane di default e parte dai carichi dell\'ultima settimana (il servizio ne vuole uno per settimana)', () => {
    const next = addMesocycle(SMALL_DOCUMENT, 'build');
    expect(next.mesocycles).toHaveLength(3);
    const added = next.mesocycles[2];
    expect(added?.phase).toBe('build');
    expect(added?.microcycles).toHaveLength(4);
    expect(added?.microcycles.every((week) => week.targetHours === 3 && week.workouts.length === 0 && !week.isRecovery)).toBe(true);
    expect(SMALL_DOCUMENT.mesocycles).toHaveLength(2); // immutabile
  });

  it('una fase taper nuova porta i giorni di taper (settimane x 7) e la riduzione di default del 50%', () => {
    const added = addMesocycle(emptyPlanDocument('ride'), 'taper').mesocycles[1];
    expect(added).toMatchObject({ phase: 'taper', taperDays: 14, taperReductionPercent: 50 });
    expect(added?.microcycles).toHaveLength(2);
  });

  it('removeMesocycle toglie il mesociclo (e riallinea startWeek)', () => {
    const next = removeMesocycle(RICH_DOCUMENT, 0);
    expect(next.mesocycles).toHaveLength(1);
    expect(next.mesocycles[0]?.phase).toBe('taper');
    expect(next.mesocycles[0]?.startWeek).toBe(1);
  });

  it('moveMesocycle scambia con il vicino; ai bordi non cambia nulla; startWeek resta coerente', () => {
    const swapped = moveMesocycle(RICH_DOCUMENT, 0, 1);
    expect(swapped.mesocycles.map((meso) => meso.phase)).toEqual(['taper', 'base']);
    expect(swapped.mesocycles.map((meso) => meso.startWeek)).toEqual([1, 2]);
    expect(moveMesocycle(RICH_DOCUMENT, 0, -1)).toEqual(RICH_DOCUMENT);
    expect(moveMesocycle(RICH_DOCUMENT, 1, 1)).toEqual(RICH_DOCUMENT);
  });

  it('setPhase: verso il taper imposta giorni e riduzione, dal taper li toglie; il resto non si tocca', () => {
    const toTaper = setPhase(SMALL_DOCUMENT, 0, 'taper');
    expect(toTaper.mesocycles[0]).toMatchObject({ phase: 'taper', taperDays: 21, taperReductionPercent: 50 }); // 4 settimane = 28 giorni, ma il tetto è 21
    const fromTaper = setPhase(SMALL_DOCUMENT, 1, 'peak');
    expect(fromTaper.mesocycles[1]?.phase).toBe('peak');
    expect(fromTaper.mesocycles[1]).not.toHaveProperty('taperDays');
    expect(fromTaper.mesocycles[1]).not.toHaveProperty('taperReductionPercent');
    expect(setPhase(SMALL_DOCUMENT, 0, 'base')).toBe(SMALL_DOCUMENT);
  });

  it('updateMesocycle cambia nome e parametri del taper; un nome vuoto lo toglie', () => {
    const named = updateMesocycle(SMALL_DOCUMENT, 0, { name: 'Base invernale' });
    expect(named.mesocycles[0]?.name).toBe('Base invernale');
    expect(updateMesocycle(named, 0, { name: '' }).mesocycles[0]).not.toHaveProperty('name');
    const taper = updateMesocycle(SMALL_DOCUMENT, 1, { taperDays: 10, taperReductionPercent: 60 });
    expect(taper.mesocycles[1]).toMatchObject({ taperDays: 10, taperReductionPercent: 60 });
  });

  it('canAddMesocycle si ferma a 104 settimane complessive', () => {
    expect(canAddMesocycle(SMALL_DOCUMENT)).toBe(true);
    expect(canAddMesocycle(bigDocument(104))).toBe(false);
    expect(canAddMesocycle(bigDocument(101))).toBe(true);
  });

  it('addMesocycle non supera le 104 settimane: accorcia le settimane aggiunte', () => {
    const next = addMesocycle(bigDocument(102), 'build');
    expect(totalWeeks(next)).toBe(104);
    expect(next.mesocycles.at(-1)?.microcycles).toHaveLength(2);
  });
});

describe('struttura: settimane', () => {
  it('addWeek aggiunge in coda al mesociclo una settimana con i carichi dell\'ultima, senza allenamenti né scarico', () => {
    const next = addWeek(SMALL_DOCUMENT, 0);
    expect(next.mesocycles[0]?.microcycles).toHaveLength(5);
    expect(next.mesocycles[0]?.microcycles[4]).toEqual({ targetHours: 3, isRecovery: false, workouts: [] });
    expect(totalWeeks(next)).toBe(6);
  });

  it('canAddWeek: al massimo 6 settimane per mesociclo e 104 per piano; addWeek oltre non cambia nulla', () => {
    const six = addWeek(addWeek(SMALL_DOCUMENT, 0), 0);
    expect(six.mesocycles[0]?.microcycles).toHaveLength(6);
    expect(canAddWeek(six, 0)).toBe(false);
    expect(addWeek(six, 0)).toBe(six);
    const almostFull = bigDocument(103);
    expect(canAddWeek(almostFull, almostFull.mesocycles.length - 1)).toBe(true);
    const full = bigDocument(104);
    expect(totalWeeks(full)).toBe(104);
    const lastIndex = full.mesocycles.length - 1;
    expect(canAddWeek(full, lastIndex)).toBe(false);
  });

  it('removeWeek toglie la settimana; l\'ultima settimana del mesociclo non si toglie (si toglie il mesociclo)', () => {
    const next = removeWeek(SMALL_DOCUMENT, 0, 1);
    expect(next.mesocycles[0]?.microcycles.map((week) => week.targetHours)).toEqual([5, 6, 3]);
    expect(removeWeek(SMALL_DOCUMENT, 1, 0)).toBe(SMALL_DOCUMENT);
  });

  it('con startWeek presenti le operazioni li riallineano (altrimenti il servizio risponde gap o overlap)', () => {
    const grown = addWeek(RICH_DOCUMENT, 0);
    expect(grown.mesocycles.map((meso) => meso.startWeek)).toEqual([1, 4]);
    const shrunk = removeWeek(RICH_DOCUMENT, 0, 0);
    expect(shrunk.mesocycles.map((meso) => meso.startWeek)).toEqual([1, 2]);
  });

  it('i giorni del taper seguono le settimane (7 per settimana, al massimo 21) quando erano impostati', () => {
    const longer = addWeek(SMALL_DOCUMENT, 1);
    expect(longer.mesocycles[1]).toMatchObject({ taperDays: 14 });
    const longest = addWeek(addWeek(addWeek(SMALL_DOCUMENT, 1), 1), 1);
    expect(longest.mesocycles[1]?.taperDays).toBe(21);
    expect(removeWeek(longer, 1, 1).mesocycles[1]?.taperDays).toBe(7);
    const unset = { ...SMALL_DOCUMENT, mesocycles: [SMALL_DOCUMENT.mesocycles[0]!, { phase: 'taper' as const, microcycles: SMALL_DOCUMENT.mesocycles[1]!.microcycles }] };
    expect(addWeek(unset, 1).mesocycles[1]).not.toHaveProperty('taperDays');
  });

  it('updateWeek cambia carichi e scarico; un carico vuoto (undefined) si toglie dal documento', () => {
    const next = updateWeek(SMALL_DOCUMENT, 0, 0, { targetTss: 300, targetHours: undefined, isRecovery: true });
    expect(next.mesocycles[0]?.microcycles[0]).toEqual({ targetTss: 300, isRecovery: true, workouts: [] });
    expect(JSON.stringify(next.mesocycles[0]?.microcycles[0])).toBe('{"targetTss":300,"isRecovery":true,"workouts":[]}');
  });
});

describe('allenamenti nei giorni di una settimana', () => {
  const withWorkout = addWorkout(SMALL_DOCUMENT, 0, 1, { dayIndex: 2, templateId: 'tpl-1' });

  it('addWorkout, updateWorkout e removeWorkout lavorano sulla settimana indicata', () => {
    expect(withWorkout.mesocycles[0]?.microcycles[1]?.workouts).toEqual([{ dayIndex: 2, templateId: 'tpl-1' }]);
    expect(SMALL_DOCUMENT.mesocycles[0]?.microcycles[1]?.workouts).toEqual([]);
    const moved = updateWorkout(withWorkout, 0, 1, 0, { dayIndex: 5 });
    expect(moved.mesocycles[0]?.microcycles[1]?.workouts[0]).toEqual({ dayIndex: 5, templateId: 'tpl-1' });
    const swapped = updateWorkout(moved, 0, 1, 0, { templateId: 'tpl-2', sport: 'run' });
    expect(swapped.mesocycles[0]?.microcycles[1]?.workouts[0]).toEqual({ dayIndex: 5, templateId: 'tpl-2', sport: 'run' });
    expect(removeWorkout(swapped, 0, 1, 0).mesocycles[0]?.microcycles[1]?.workouts).toEqual([]);
  });

  it('addWorkout non supera i 21 allenamenti per settimana', () => {
    let document = SMALL_DOCUMENT;
    for (let i = 0; i < 25; i += 1) document = addWorkout(document, 0, 0, { dayIndex: i % 7, templateId: 't' });
    expect(document.mesocycles[0]?.microcycles[0]?.workouts).toHaveLength(21);
  });
});

describe('obiettivo', () => {
  it('setGoal scrive nome, data e tipo; i campi vuoti si tolgono e senza campi l\'obiettivo sparisce', () => {
    const goal = setGoal(SMALL_DOCUMENT, { name: 'Mezza', date: '2027-01-24', raceType: '' });
    expect(goal.goal).toEqual({ name: 'Mezza', date: '2027-01-24' });
    expect(JSON.stringify(goal.goal)).toBe('{"name":"Mezza","date":"2027-01-24"}');
    expect(setGoal(goal, { name: '', date: '', raceType: '' })).not.toHaveProperty('goal');
  });
});

describe('date del piano (DEC-019, DEC-023)', () => {
  it('la data di inizio del documento vince', () => {
    expect(planStart(APPLIED_DOCUMENT)).toEqual({ day: '2026-12-21', source: 'start' });
  });

  it('senza data di inizio ma con la gara, l\'ultimo giorno del piano è il giorno di gara: inizio = gara - 7 x settimane + 1', () => {
    const unanchored: PlanDocument = { ...APPLIED_DOCUMENT, startDate: undefined };
    expect(planStart(unanchored)).toEqual({ day: '2026-12-21', source: 'goal' });
  });

  it('senza nessuna delle due le date non sono note', () => {
    expect(planStart(SMALL_DOCUMENT)).toBeUndefined();
    expect(weekDates(SMALL_DOCUMENT, 0)).toBeUndefined();
  });

  it('weekDates: sette giorni UTC a partire dall\'inizio, senza dipendere dal fuso del browser', () => {
    expect(weekDates(APPLIED_DOCUMENT, 0)).toEqual({ from: '2026-12-21', to: '2026-12-27' });
    expect(weekDates(APPLIED_DOCUMENT, 1)).toEqual({ from: '2026-12-28', to: '2027-01-03' });
    expect(weekDates(APPLIED_DOCUMENT, 4)).toEqual({ from: '2027-01-18', to: '2027-01-24' });
  });
});

describe('anteprima del carico', () => {
  it('loadMetrics dice quali grandezze hanno almeno un valore', () => {
    expect(loadMetrics(SMALL_DOCUMENT)).toEqual({ tss: false, hours: true });
    expect(loadMetrics(RICH_DOCUMENT)).toEqual({ tss: true, hours: true });
    expect(loadMetrics(emptyPlanDocument('run'))).toEqual({ tss: false, hours: false });
  });

  it('loadPoints: un punto per settimana, valore assente = null (un vuoto, mai uno zero), scarico segnato', () => {
    expect(loadPoints(SMALL_DOCUMENT, 'hours').map((point) => [point.week, point.value, point.recovery])).toEqual([
      [1, 5, false],
      [2, 5.5, false],
      [3, 6, false],
      [4, 3, true],
      [5, 3, false],
    ]);
    expect(loadPoints(SMALL_DOCUMENT, 'tss').every((point) => point.value === null)).toBe(true);
    expect(loadPoints(RICH_DOCUMENT, 'tss').map((point) => point.value)).toEqual([300, null, 150]);
  });
});

describe('il documento operato resta leggibile come documento del servizio', () => {
  it('dopo una serie di modifiche il guardiano a runtime accetta ancora il risultato', () => {
    let document = addMesocycle(SMALL_DOCUMENT, 'peak');
    document = addWeek(document, 0);
    document = removeWeek(document, 0, 0);
    document = updateWeek(document, 2, 0, { targetTss: 200 });
    document = moveMesocycle(document, 2, -1);
    expect(readPlanDocument(JSON.parse(JSON.stringify(document)))).toEqual(document);
  });
});
