import { describe, expect, it } from 'vitest';
import { FIXED_SHAPE_JSON, MULTISPORT_JSON, RIDE_DOCUMENT, RUN_DOCUMENT, SWIM_DOCUMENT, TRIATHLON_DOCUMENT } from '../testing/workoutSamples';
import {
  changeSport,
  countSteps,
  documentStepCount,
  emptyDocument,
  isWorkoutDocument,
  readDocument,
  type WorkoutDocument,
} from './workoutDocument';

// I tipi scritti a mano devono reggere il JSON vero del servizio (lo schema generato è opaco). I documenti di `test/workoutSamples` sono
// digitati come `WorkoutDocument` (se un campo non esiste nei tipi, `tsc` fallisce); qui si prova anche la forma a runtime.

describe('documenti di esempio del servizio', () => {
  it.each([
    ['corsa', RUN_DOCUMENT],
    ['bici (ripetizioni annidate)', RIDE_DOCUMENT],
    ['nuoto', SWIM_DOCUMENT],
    ['triathlon (multisport)', TRIATHLON_DOCUMENT],
  ])('il documento %s ha la forma attesa e resiste all\'andata e ritorno JSON', (_name, document) => {
    expect(isWorkoutDocument(document)).toBe(true);
    expect(readDocument(JSON.parse(JSON.stringify(document)))).toEqual(document);
  });

  it('le stringhe esatte dei test del Core si leggono come documenti tipizzati e si riscrivono uguali', () => {
    for (const json of [FIXED_SHAPE_JSON, MULTISPORT_JSON]) {
      const parsed: unknown = JSON.parse(json);
      const document = readDocument(parsed);
      expect(document).toBeDefined();
      expect(JSON.stringify(document)).toBe(json);
    }
  });

  it('lo sport singolo ha `nodes`, il multisport `segments`, mai entrambi', () => {
    expect(RUN_DOCUMENT.segments).toBeUndefined();
    expect(TRIATHLON_DOCUMENT.nodes).toBeUndefined();
    expect(isWorkoutDocument({ ...RUN_DOCUMENT, segments: [] })).toBe(false);
    expect(isWorkoutDocument({ ...TRIATHLON_DOCUMENT, nodes: [] })).toBe(false);
  });
});

describe('lettura prudente', () => {
  it.each([
    ['sport sconosciuto', { schemaVersion: 1, sport: 'bike', nodes: [] }],
    ['tipo di nodo sconosciuto', { schemaVersion: 1, sport: 'run', nodes: [{ type: 'pause' }] }],
    ['tipo di step sconosciuto', { schemaVersion: 1, sport: 'run', nodes: [{ type: 'step', kind: 'sprint' }] }],
    ['unità sconosciuta', { schemaVersion: 1, sport: 'run', nodes: [{ type: 'step', kind: 'work', absolute: { unit: 'mph' } }] }],
    ['ripetizioni non numeriche', { schemaVersion: 1, sport: 'run', nodes: [{ type: 'repeat', repetitions: '3', children: [] }] }],
    ['segmento multisport dentro un multisport', { schemaVersion: 1, sport: 'multisport', segments: [{ type: 'sport', sport: 'multisport', nodes: [] }] }],
    ['non un oggetto', 'run'],
    ['senza versione dello schema', { sport: 'run', nodes: [] }],
  ])('rifiuta %s', (_name, value) => {
    expect(readDocument(value)).toBeUndefined();
  });

  it('accetta un documento con elenchi vuoti (lo segnala il servizio, non la forma)', () => {
    expect(readDocument({ schemaVersion: 1, sport: 'run', nodes: [] })).toBeDefined();
  });
});

describe('conteggi e cambio di sport', () => {
  it('conta gli step senza espandere le ripetizioni', () => {
    expect(countSteps(RUN_DOCUMENT.nodes)).toBe(4);
    expect(countSteps(RIDE_DOCUMENT.nodes)).toBe(4);
    expect(documentStepCount(TRIATHLON_DOCUMENT)).toBe(3);
  });

  it('tra sport singoli i nodi restano; da e verso il multisport si riparte da un documento coerente', () => {
    const toRide = changeSport(RUN_DOCUMENT, 'ride');
    expect(toRide.sport).toBe('ride');
    expect(toRide.nodes).toBe(RUN_DOCUMENT.nodes);
    const multisport = changeSport(RUN_DOCUMENT, 'multisport');
    expect(multisport.sport).toBe('multisport');
    expect(multisport.nodes).toBeUndefined();
    expect(multisport.segments?.filter((segment) => segment.type === 'sport').length).toBeGreaterThanOrEqual(2);
    const back = changeSport(multisport, 'swim');
    expect(back.segments).toBeUndefined();
    expect(back.nodes?.length).toBeGreaterThan(0);
    expect(changeSport(RUN_DOCUMENT, 'run')).toBe(RUN_DOCUMENT);
  });

  it('i documenti nuovi sono validi per forma', () => {
    for (const sport of ['run', 'ride', 'swim', 'multisport'] as const) {
      const document: WorkoutDocument = emptyDocument(sport);
      expect(isWorkoutDocument(document)).toBe(true);
    }
  });
});
