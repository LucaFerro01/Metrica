import type { WorkoutDocument } from '../data/workoutDocument';

// Documenti sintetici di prova, scritti come il JSON del servizio (`WorkoutDocumentJson`). I primi quattro ripetono i `Samples` dei test
// del Core (`RunDocument`, `RideDocument`, `SwimDocument`, `Triathlon`) e le due stringhe esatte di `WorkoutDocumentJsonTests`: se la forma del
// servizio cambia, i tipi scritti a mano non reggono più e i test lo dicono. Nessun dato reale.

export const RUN_DOCUMENT: WorkoutDocument = {
  schemaVersion: 1,
  sport: 'run',
  nodes: [
    { type: 'step', kind: 'warmup', duration: { kind: 'time', value: 900 }, relative: { metric: 'hr', zone: 2 }, label: 'Facile' },
    {
      type: 'repeat',
      repetitions: 5,
      children: [
        {
          type: 'step',
          kind: 'work',
          duration: { kind: 'distance', value: 1000 },
          relative: { metric: 'run_pace', percentMin: 95, percentMax: 100 },
          absolute: { unit: 's/km', min: 240, max: 255 },
        },
        { type: 'step', kind: 'recovery', duration: { kind: 'time', value: 120 } },
      ],
    },
    { type: 'step', kind: 'cooldown', duration: { kind: 'open' } },
  ],
};

export const RIDE_DOCUMENT: WorkoutDocument = {
  schemaVersion: 1,
  sport: 'ride',
  nodes: [
    { type: 'step', kind: 'warmup', duration: { kind: 'time', value: 600 }, relative: { metric: 'power', zone: 2 } },
    {
      type: 'repeat',
      repetitions: 3,
      children: [
        {
          type: 'repeat',
          repetitions: 4,
          children: [
            {
              type: 'step',
              kind: 'work',
              duration: { kind: 'time', value: 30 },
              relative: { metric: 'power', percentMin: 120, percentMax: 120 },
              absolute: { unit: 'watt', min: 300, max: 330 },
            },
            { type: 'step', kind: 'recovery', duration: { kind: 'time', value: 30 } },
          ],
        },
        { type: 'step', kind: 'recovery', duration: { kind: 'time', value: 300 }, absolute: { unit: 'bpm', min: 100, max: 125 } },
      ],
    },
  ],
};

export const SWIM_DOCUMENT: WorkoutDocument = {
  schemaVersion: 1,
  sport: 'swim',
  nodes: [
    { type: 'step', kind: 'warmup', duration: { kind: 'distance', value: 400 }, relative: { metric: 'swim_pace', zone: 2 } },
    {
      type: 'repeat',
      repetitions: 8,
      children: [
        {
          type: 'step',
          kind: 'work',
          duration: { kind: 'distance', value: 100 },
          relative: { metric: 'swim_pace', percentMin: 100, percentMax: 100 },
          absolute: { unit: 's/100m', min: 85, max: 92 },
        },
        { type: 'step', kind: 'recovery', duration: { kind: 'time', value: 20 } },
      ],
    },
    { type: 'step', kind: 'cooldown', duration: { kind: 'distance', value: 200 } },
  ],
};

export const TRIATHLON_DOCUMENT: WorkoutDocument = {
  schemaVersion: 1,
  sport: 'multisport',
  segments: [
    { type: 'sport', sport: 'swim', nodes: [{ type: 'step', kind: 'work', duration: { kind: 'distance', value: 750 }, relative: { metric: 'swim_pace', zone: 3 } }] },
    { type: 'transition', durationSeconds: 120 },
    { type: 'sport', sport: 'ride', nodes: [{ type: 'step', kind: 'work', duration: { kind: 'time', value: 3600 }, relative: { metric: 'power', zone: 3 } }] },
    { type: 'transition', durationSeconds: 90 },
    { type: 'sport', sport: 'run', nodes: [{ type: 'step', kind: 'work', duration: { kind: 'distance', value: 5000 }, absolute: { unit: 's/km', min: 300, max: 330 } }] },
  ],
};

/** Stringa esatta di `WorkoutDocumentJsonTests.Serialization_HasAFixedShape`. */
export const FIXED_SHAPE_JSON =
  '{"schemaVersion":1,"sport":"run","nodes":[' +
  '{"type":"step","kind":"warmup","duration":{"kind":"time","value":600},"relative":{"metric":"run_pace","zone":2},"absolute":{"unit":"s/km","min":330,"max":345},"label":"Facile"},' +
  '{"type":"repeat","repetitions":3,"children":[' +
  '{"type":"step","kind":"work","duration":{"kind":"distance","value":400},"relative":{"metric":"run_pace","percentMin":95,"percentMax":100}},' +
  '{"type":"step","kind":"recovery","duration":{"kind":"open"}}]}]}';

/** Stringa esatta di `WorkoutDocumentJsonTests.Multisport_SerializesSegments`. */
export const MULTISPORT_JSON =
  '{"schemaVersion":1,"sport":"multisport","segments":[' +
  '{"type":"sport","sport":"swim","nodes":[{"type":"step","kind":"work","duration":{"kind":"time","value":60}}]},' +
  '{"type":"transition","durationSeconds":90},' +
  '{"type":"sport","sport":"ride","nodes":[{"type":"step","kind":"other","duration":{"kind":"time","value":60}}]}]}';
