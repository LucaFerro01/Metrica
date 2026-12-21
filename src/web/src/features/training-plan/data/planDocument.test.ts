import { describe, expect, it } from 'vitest';
import { APPLIED_DOCUMENT, FIXED_SHAPE_JSON, RICH_DOCUMENT, SMALL_DOCUMENT } from '../testing/planSamples';
import { isPlanDocument, PHASE_WEEKS, PHASES, PLAN_LIMITS, readPlanDocument } from './planDocument';

// I tipi scritti a mano devono reggere il JSON vero del servizio (lo schema generato dichiara `PlanDocument` opaco). I documenti di
// `testing/planSamples` sono digitati come `PlanDocument` (se un campo non esiste nei tipi `tsc` fallisce); qui si prova la forma a runtime
// e l'andata e ritorno con la stringa esatta dei test del Core.

describe('documenti di esempio del servizio', () => {
  it.each([
    ['ricco (multisport, startWeek, taper con riduzione)', RICH_DOCUMENT],
    ['minimo (ore, senza obiettivo)', SMALL_DOCUMENT],
    ['applicato (con obiettivo e data di inizio)', APPLIED_DOCUMENT],
  ])('il documento %s ha la forma attesa e resiste all\'andata e ritorno JSON', (_name, document) => {
    expect(isPlanDocument(document)).toBe(true);
    expect(readPlanDocument(JSON.parse(JSON.stringify(document)))).toEqual(document);
  });

  it('la stringa esatta del test del Core si legge come documento tipizzato e si riscrive uguale (stesso ordine delle proprietà)', () => {
    const document = readPlanDocument(JSON.parse(FIXED_SHAPE_JSON));
    expect(document).toBeDefined();
    expect(JSON.stringify(document)).toBe(FIXED_SHAPE_JSON);
    expect(document?.mesocycles[0]?.microcycles[0]?.workouts[0]).toEqual({ dayIndex: 2, templateId: 't1', sport: 'ride' });
  });

  it('le proprietà assenti restano assenti (mai null o undefined scritti): il servizio le legge come «non impostate»', () => {
    const minimal = readPlanDocument({ schemaVersion: 1, sport: 'run', mesocycles: [{ phase: 'base', microcycles: [{ isRecovery: false, workouts: [] }] }] });
    expect(JSON.stringify(minimal)).toBe('{"schemaVersion":1,"sport":"run","mesocycles":[{"phase":"base","microcycles":[{"isRecovery":false,"workouts":[]}]}]}');
  });
});

describe('catalogo delle fasi e limiti', () => {
  it('le sei fasi del servizio, con i nomi del contratto', () => {
    expect([...PHASES]).toEqual(['base', 'build', 'peak', 'taper', 'race', 'recovery']);
  });

  it('durate delle fasi di DEC-023 (settimane min-max, predefinita): sono una convenzione di progetto', () => {
    expect(PHASE_WEEKS).toEqual({
      base: { min: 2, max: 6, default: 4 },
      build: { min: 2, max: 6, default: 4 },
      peak: { min: 1, max: 3, default: 2 },
      taper: { min: 1, max: 3, default: 2 },
      race: { min: 1, max: 1, default: 1 },
      recovery: { min: 1, max: 2, default: 1 },
    });
  });

  it('limiti del piano come `PlanLimits` e `TaperDefaults` del Core', () => {
    expect(PLAN_LIMITS).toMatchObject({
      maxWeeks: 104,
      maxWeeksPerMesocycle: 6,
      daysPerWeek: 7,
      maxNameLength: 120,
      maxRaceTypeLength: 60,
      maxWorkoutsPerWeek: 21,
      maxWeeklyTss: 3000,
      maxWeeklyHours: 100,
      maxTaperDays: 21,
      defaultTaperReduction: 50,
    });
  });
});

describe('lettura prudente', () => {
  const week = { isRecovery: false, workouts: [] };
  it.each([
    ['sport sconosciuto', { schemaVersion: 1, sport: 'bike', mesocycles: [] }],
    ['senza versione dello schema', { sport: 'run', mesocycles: [] }],
    ['fase sconosciuta', { schemaVersion: 1, sport: 'run', mesocycles: [{ phase: 'warmup', microcycles: [week] }] }],
    ['mesocicli non elenco', { schemaVersion: 1, sport: 'run', mesocycles: {} }],
    ['microcicli non elenco', { schemaVersion: 1, sport: 'run', mesocycles: [{ phase: 'base', microcycles: 3 }] }],
    ['isRecovery non booleano', { schemaVersion: 1, sport: 'run', mesocycles: [{ phase: 'base', microcycles: [{ isRecovery: 'si', workouts: [] }] }] }],
    ['carico come testo', { schemaVersion: 1, sport: 'run', mesocycles: [{ phase: 'base', microcycles: [{ targetTss: '9', isRecovery: false, workouts: [] }] }] }],
    ['allenamento senza giorno', { schemaVersion: 1, sport: 'run', mesocycles: [{ phase: 'base', microcycles: [{ isRecovery: false, workouts: [{ templateId: 'a' }] }] }] }],
    ['allenamento con sport sconosciuto', { schemaVersion: 1, sport: 'run', mesocycles: [{ phase: 'base', microcycles: [{ isRecovery: false, workouts: [{ dayIndex: 1, templateId: 'a', sport: 'x' }] }] }] }],
    ['data di inizio non valida', { schemaVersion: 1, sport: 'run', startDate: '2027-13-01', mesocycles: [] }],
    ['data della gara scritta all\'americana', { schemaVersion: 1, sport: 'run', goal: { date: '01/02/2027' }, mesocycles: [] }],
    ['obiettivo non oggetto', { schemaVersion: 1, sport: 'run', goal: 'x', mesocycles: [] }],
    ['non un oggetto', 'run'],
    ['nullo', null],
  ])('rifiuta %s', (_name, value) => {
    expect(readPlanDocument(value)).toBeUndefined();
  });

  it('accetta un documento senza mesocicli (lo segnala il servizio, non la forma)', () => {
    expect(readPlanDocument({ schemaVersion: 1, sport: 'run', mesocycles: [] })).toBeDefined();
  });
});
