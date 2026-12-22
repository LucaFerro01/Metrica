import type { PlanDocument } from '../data/planDocument';

// Documenti di piano sintetici, scritti come il JSON del servizio (`PlanDocumentJson`). `FIXED_SHAPE_JSON` è la stringa ESATTA del test
// `Serialize_UsesCamelCase_ContractNames_AndFixedOrder` del Core; `RICH_DOCUMENT` ripete il piano `Rich()` di `PlanDocumentJsonTests`
// (virgolette nel nome, `startWeek`, `taperDays`, `taperReductionPercent`, sport per allenamento) senza la fase gara. Se la forma
// del servizio cambia, i tipi scritti a mano non reggono più e i test lo dicono. Nessun dato reale.

export const FIXED_SHAPE_JSON =
  '{"schemaVersion":1,"sport":"ride","goal":{"name":"Gara","date":"2027-09-05"},"startDate":"2027-08-30",' +
  '"mesocycles":[{"phase":"peak","microcycles":[{"targetTss":250,"isRecovery":false,"workouts":[{"dayIndex":2,"templateId":"t1","sport":"ride"}]}]}]}';

export const RICH_DOCUMENT: PlanDocument = {
  schemaVersion: 1,
  sport: 'multisport',
  goal: { name: 'Triathlon sprint', date: '2027-07-04', raceType: 'triathlon' },
  startDate: '2027-05-17',
  mesocycles: [
    {
      phase: 'base',
      name: 'Base "estate"',
      startWeek: 1,
      microcycles: [
        {
          targetTss: 300,
          isRecovery: false,
          workouts: [
            { dayIndex: 0, templateId: 'tpl-a', sport: 'run' },
            { dayIndex: 3, templateId: 'tpl-b' },
          ],
        },
        { targetHours: 7.5, isRecovery: true, workouts: [] },
      ],
    },
    {
      phase: 'taper',
      startWeek: 3,
      taperDays: 7,
      taperReductionPercent: 55.5,
      microcycles: [{ targetTss: 150, isRecovery: false, workouts: [] }],
    },
  ],
};

/** Documento minimo e coerente (una base di quattro settimane in ore, una settimana di taper), senza obiettivo né data. */
export const SMALL_DOCUMENT: PlanDocument = {
  schemaVersion: 1,
  sport: 'run',
  mesocycles: [
    {
      phase: 'base',
      microcycles: [
        { targetHours: 5, isRecovery: false, workouts: [] },
        { targetHours: 5.5, isRecovery: false, workouts: [] },
        { targetHours: 6, isRecovery: false, workouts: [] },
        { targetHours: 3, isRecovery: true, workouts: [] },
      ],
    },
    { phase: 'taper', taperDays: 7, taperReductionPercent: 50, microcycles: [{ targetHours: 3, isRecovery: false, workouts: [] }] },
  ],
};

/** Come `SMALL_DOCUMENT`, con obiettivo e data di inizio (lunedì 2026-12-21; la gara è domenica 2027-01-24, ultimo giorno della quinta settimana). */
export const APPLIED_DOCUMENT: PlanDocument = {
  ...SMALL_DOCUMENT,
  goal: { name: 'Mezza di prova', date: '2027-01-24', raceType: 'half-marathon' },
  startDate: '2026-12-21',
};

/** Un documento di `weeks` settimane tutte in ore, in un'unica fase di base per mesociclo da sei settimane (per provare i limiti). */
export function bigDocument(weeks: number): PlanDocument {
  const mesocycles: PlanDocument['mesocycles'] = [];
  for (let left = weeks; left > 0; left -= 6) {
    mesocycles.push({
      phase: 'base',
      microcycles: Array.from({ length: Math.min(6, left) }, () => ({ targetHours: 4, isRecovery: false, workouts: [] })),
    });
  }
  return { schemaVersion: 1, sport: 'run', mesocycles };
}
