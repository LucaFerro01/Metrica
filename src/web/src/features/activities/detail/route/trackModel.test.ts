import { describe, expect, it } from 'vitest';
import { makeDetail, type Detail } from '@/test/fakeActivitiesApi';
import { buildTrack, nearestIndex, sampleEvery, thinMarkers, type Track, type TrackPoint } from './trackModel';

// Coordinate inventate: punti vicino a (10, 20), senza alcun legame con percorsi reali.

const START = '2026-11-19T07:30:00+00:00';
/** Metri di un grado di meridiano sulla sfera di raggio medio. */
const DEGREE_M = 111_195;

/** Istante ISO a `seconds` secondi dall'inizio dell'attività. */
function at(seconds: number): string {
  return new Date(Date.parse(START) + seconds * 1000).toISOString();
}

function lap(startSeconds: number, elapsedSeconds: number): Detail['laps'][number] {
  return { startTime: at(startSeconds), elapsedSeconds, distanceMeters: 100 };
}

interface Options {
  time?: number[];
  lat: (number | null)[];
  lon?: (number | null)[] | null;
  alt?: (number | null)[] | null;
  distance?: number;
  laps?: Detail['laps'];
}

function detail({ time, lat, lon, alt = null, distance = 0, laps = [] }: Options): Detail {
  const base = makeDetail(1, { startTime: START, distanceMeters: distance, laps });
  return {
    ...base,
    stream: {
      ...base.stream,
      timeOffsetSeconds: time ?? lat.map((_, i) => i),
      latitude: lat,
      longitude: lon === undefined ? lat.map(() => 20) : lon,
      altitudeMeters: alt,
    },
  };
}

function track(options: Options): Track {
  const result = buildTrack(detail(options));
  if (result === null) throw new Error('traccia attesa');
  return result;
}

/** `n` punti lungo un meridiano, a `step` gradi l'uno dall'altro. */
function line(n: number, step = 0.001): number[] {
  return Array.from({ length: n }, (_, i) => 10 + i * step);
}

describe('buildTrack: punti validi', () => {
  it('costruisce punti, un solo segmento e nessun giro', () => {
    const result = track({ time: [0, 10, 20], lat: [10, 10.001, 10.002], alt: [100, null, 102] });
    expect(result.points.map((p) => [p.lat, p.lon, p.time, p.altitude])).toEqual([
      [10, 20, 0, 100],
      [10.001, 20, 10, null],
      [10.002, 20, 20, 102],
    ]);
    expect(result.segments).toEqual([[0, 2]]);
    expect(result.lapEnds).toEqual([]);
    expect(result.hasAltitude).toBe(true);
  });

  it('scarta coordinate nulle, non finite o fuori intervallo, senza spezzare per un punto isolato', () => {
    const result = track({
      lat: [10, null, 10.001, Number.NaN, 91, 10.002, 10.003, -90],
      lon: [20, 20, null, 20, 20, 181, Number.POSITIVE_INFINITY, -180],
    });
    expect(result.points.map((p) => p.time)).toEqual([0, 7]);
    expect(result.segments).toEqual([[0, 1]]);
  });

  it('scarta i punti senza un istante finito', () => {
    const result = track({ time: [0, Number.NaN, 2], lat: line(3) });
    expect(result.points.map((p) => p.time)).toEqual([0, 2]);
  });

  it('un punto mancante in mezzo alla traccia non la spezza', () => {
    const result = track({ time: [0, 1, 2, 3, 4], lat: [10, 10.001, null, 10.003, 10.004] });
    expect(result.points.map((p) => p.time)).toEqual([0, 1, 3, 4]);
    expect(result.segments).toEqual([[0, 3]]);
  });

  it('tollera colonne più corte di quella degli istanti', () => {
    const result = track({ time: [0, 1, 2, 3], lat: line(3), lon: [20, 20], alt: [100] });
    expect(result.points.map((p) => [p.time, p.altitude])).toEqual([
      [0, 100],
      [1, null],
    ]);
  });

  it('dà null con meno di 2 punti validi', () => {
    expect(buildTrack(detail({ lat: [10] }))).toBeNull();
    expect(buildTrack(detail({ lat: [null, 10, null] }))).toBeNull();
    expect(buildTrack(detail({ lat: [] }))).toBeNull();
  });

  it('dà null se le coordinate mancano del tutto', () => {
    expect(buildTrack(makeDetail(1))).toBeNull();
    expect(buildTrack(detail({ lat: [10, 10.001], lon: null }))).toBeNull();
  });

  it('è difensivo verso campi assenti', () => {
    const good = detail({ lat: line(2) });
    expect(buildTrack({ ...good, stream: undefined } as unknown as Detail)).toBeNull();
    expect(buildTrack({ id: good.id } as unknown as Detail)).toBeNull();
    expect(
      buildTrack({ ...good, stream: { ...good.stream, timeOffsetSeconds: undefined } } as unknown as Detail),
    ).toBeNull();

    const sparse = buildTrack({
      id: good.id,
      stream: { timeOffsetSeconds: [0, 1], latitude: line(2), longitude: [20, 20] },
    } as unknown as Detail);
    expect(sparse?.points).toHaveLength(2);
    expect(sparse?.lapEnds).toEqual([]);
    expect(sparse?.hasAltitude).toBe(false);
  });

  it('segnala la quota assente quando è tutta nulla o non finita', () => {
    const result = track({ lat: line(3), alt: [null, Number.NaN, null] });
    expect(result.hasAltitude).toBe(false);
    expect(result.points.map((p) => p.altitude)).toEqual([null, null, null]);
  });

  it('regge 5000 punti', () => {
    const result = track({ lat: line(5000, 0.00001), distance: 5000 });
    expect(result.points).toHaveLength(5000);
    expect(result.segments).toEqual([[0, 4999]]);
    expect(result.points.at(-1)?.distance).toBe(5000);
  });
});

describe('buildTrack: segmenti', () => {
  it('spezza oltre 60 s quando il passo mediano è breve', () => {
    const result = track({ time: [0, 1, 2, 62, 123, 124], lat: line(6) });
    expect(result.segments).toEqual([
      [0, 3],
      [4, 5],
    ]);
  });

  it('con un passo lungo la soglia è 5 volte l’intervallo mediano', () => {
    const result = track({ time: [0, 30, 60, 90, 240, 391, 421], lat: line(7) });
    expect(result.segments).toEqual([
      [0, 4],
      [5, 6],
    ]);
  });

  it('misura il vuoto tra punti validi, anche se i campioni in mezzo ci sono', () => {
    const time = Array.from({ length: 100 }, (_, i) => i);
    const lat = line(100).map((value, i) => (i >= 10 && i < 80 ? null : value));
    expect(track({ time, lat }).segments).toEqual([
      [0, 9],
      [10, 29],
    ]);
  });

  it('ammette segmenti di un solo punto', () => {
    const result = track({ time: [0, 1, 2, 500, 1000, 1001], lat: line(6) });
    expect(result.segments).toEqual([
      [0, 2],
      [3, 3],
      [4, 5],
    ]);
  });
});

describe('buildTrack: distanza e longitudine', () => {
  it('cumula la distanza haversine senza i salti tra segmenti', () => {
    const result = track({ time: [0, 1, 500, 501], lat: [10, 10.001, 11, 11.001] });
    const distances = result.points.map((p) => p.distance);
    expect(distances[0]).toBe(0);
    expect(distances[1]).toBeCloseTo(DEGREE_M / 1000, 0);
    expect(distances[2]).toBe(distances[1]);
    expect(distances[3]).toBeCloseTo((2 * DEGREE_M) / 1000, 0);
  });

  it('riscala perché l’ultimo punto valga distanceMeters', () => {
    const result = track({ lat: line(3), distance: 1000 });
    expect(result.points.map((p) => p.distance)).toEqual([0, expect.closeTo(500, 1), 1000]);
  });

  it.each([0, -5, Number.NaN, undefined])('non riscala con distanceMeters %s', (distance) => {
    const input = detail({ lat: line(2) });
    const result = buildTrack({ ...input, distanceMeters: distance } as unknown as Detail);
    expect(result?.points[1]?.distance).toBeCloseTo(DEGREE_M / 1000, 0);
  });

  it('resta a zero, senza NaN, se il punto non si muove', () => {
    const result = track({ lat: [10, 10, 10], distance: 1000 });
    expect(result.points.map((p) => p.distance)).toEqual([0, 0, 0]);
  });

  it('tratta un anello: partenza e arrivo coincidono, la distanza è quella percorsa', () => {
    const result = track({ lat: [10, 10.001, 10.001, 10, 10], lon: [20, 20, 20.001, 20.001, 20] });
    const first = result.points[0];
    const last = result.points.at(-1);
    expect([last?.lat, last?.lon]).toEqual([first?.lat, first?.lon]);
    expect(last?.distance).toBeGreaterThan(400);
  });

  it('srotola la longitudine oltre l’antimeridiano verso est', () => {
    const result = track({ lat: [0, 0, 0, 0], lon: [179.999, -179.999, -179.998, 179.999] });
    const lons = result.points.map((p) => p.lon);
    expect(lons[1]).toBeCloseTo(180.001, 9);
    expect(lons[2]).toBeCloseTo(180.002, 9);
    expect(lons[3]).toBeCloseTo(179.999, 9);
    expect(result.points[1]?.distance).toBeCloseTo((0.002 * DEGREE_M), 0);
  });

  it('srotola la longitudine verso ovest, anche attraverso un vuoto', () => {
    const result = track({ time: [0, 1, 2, 500], lat: [0, 0, 0, 0], lon: [-179.997, -179.998, -179.999, 179.999] });
    expect(result.segments).toEqual([
      [0, 2],
      [3, 3],
    ]);
    expect(result.points[3]?.lon).toBeCloseTo(-180.001, 9);
  });
});

describe('buildTrack: fine dei giri', () => {
  const time = [0, 10, 20, 30, 40, 50];
  const lat = line(6);

  it('usa l’inizio del giro successivo e, per l’ultimo, inizio più durata', () => {
    const result = track({ time, lat, laps: [lap(0, 15), lap(19, 14), lap(34, 16)] });
    expect(result.lapEnds).toEqual([
      { lap: 1, index: 2 },
      { lap: 2, index: 3 },
      { lap: 3, index: 5 },
    ]);
  });

  it('con un solo giro segna la fine a inizio più durata', () => {
    expect(track({ time, lat, laps: [lap(0, 31)] }).lapEnds).toEqual([{ lap: 1, index: 3 }]);
  });

  it('ignora i giri che finiscono fuori traccia, tollerando l’arrotondamento', () => {
    expect(track({ time, lat, laps: [lap(-100, 5), lap(-20, 10), lap(-5, 56)] }).lapEnds).toEqual([
      { lap: 3, index: 5 },
    ]);
    expect(track({ time, lat, laps: [lap(0, 52)] }).lapEnds).toEqual([]);
  });

  it('ignora i giri con istanti non validi senza rinumerare gli altri', () => {
    const laps = [
      lap(0, 10),
      { ...lap(10, 10), startTime: 'non-una-data' },
      lap(20, 10),
      null,
      { ...lap(30, 10), elapsedSeconds: null },
    ] as unknown as Detail['laps'];
    // Giro 1: finisce all'inizio (non valido) del 2; giro 3: all'inizio del 4 (assente); giro 5: durata assente.
    expect(track({ time, lat, laps }).lapEnds).toEqual([
      { lap: 2, index: 2 },
      { lap: 4, index: 3 },
    ]);
  });

  it('senza un inizio attività valido non colloca giri', () => {
    const input = detail({ time, lat, laps: [lap(0, 20)] });
    expect(buildTrack({ ...input, startTime: 'x' })?.lapEnds).toEqual([]);
  });

  it('sceglie il punto più vicino nel tempo anche dentro un vuoto', () => {
    const result = track({ time: [0, 10, 500, 510], lat: line(4), laps: [lap(0, 400), lap(400, 110)] });
    expect(result.lapEnds).toEqual([
      { lap: 1, index: 2 },
      { lap: 2, index: 3 },
    ]);
  });
});

describe('thinMarkers', () => {
  const p = (x: number, y = 0) => ({ x, y });

  it('tiene i candidati distanti almeno minPx dai fissi e da quelli già tenuti, in ordine', () => {
    const candidates = [p(5), p(10), p(15), p(20), p(95), p(0, 10)];
    expect(thinMarkers([p(0), p(100)], candidates, 10)).toEqual([p(10), p(20), p(0, 10)]);
  });

  it('senza fissi tiene il primo candidato; restituisce gli stessi oggetti', () => {
    const first = { x: 0, y: 0, lap: 1 };
    const kept = thinMarkers([], [first, { x: 1, y: 1, lap: 2 }], 10);
    expect(kept).toHaveLength(1);
    expect(kept[0]).toBe(first);
  });

  it('senza candidati non restituisce nulla', () => {
    expect(thinMarkers([p(0)], [], 10)).toEqual([]);
  });
});

describe('nearestIndex', () => {
  const points = [
    { x: 0, y: 0 },
    { x: 10, y: 0 },
    { x: 10, y: 10 },
  ];

  it('dà l’indice del punto più vicino entro maxPx, estremo compreso', () => {
    expect(nearestIndex(points, { x: 9, y: 8 }, 24)).toBe(2);
    expect(nearestIndex(points, { x: -5, y: 0 }, 5)).toBe(0);
  });

  it('dà null se nessun punto è entro maxPx o non ci sono punti', () => {
    expect(nearestIndex(points, { x: 100, y: 100 }, 24)).toBeNull();
    expect(nearestIndex([], { x: 0, y: 0 }, 24)).toBeNull();
  });
});

describe('sampleEvery', () => {
  const points = (distances: number[]): TrackPoint[] =>
    distances.map((distance, time) => ({ lat: 10, lon: 20, distance, time, altitude: null }));

  it('campiona a passo regolare di distanza, non di indice', () => {
    const distances = [0, 1, 2, 3, 4, 5, 25, 50, 75, 100];
    expect(sampleEvery(points(distances), 5)).toEqual([0, 6, 7, 8, 9]);
  });

  it('restituisce tutti gli indici se i punti stanno in maxRows', () => {
    expect(sampleEvery(points([0, 1, 100]), 100)).toEqual([0, 1, 2]);
  });

  it('non ripete indici quando la distanza ha salti o è ferma', () => {
    expect(sampleEvery(points([0, 0, 0, 100, 100, 100]), 5)).toEqual([0, 2, 3, 5]);
    expect(sampleEvery(points([0, 0, 0, 0]), 3)).toEqual([0, 3]);
  });

  it('con 5000 punti dà al più 100 righe, primo e ultimo compresi', () => {
    const rows = sampleEvery(points(Array.from({ length: 5000 }, (_, i) => i)), 100);
    expect(rows).toHaveLength(100);
    expect(rows[0]).toBe(0);
    expect(rows.at(-1)).toBe(4999);
    expect(new Set(rows).size).toBe(100);
  });

  it('gestisce gli estremi', () => {
    expect(sampleEvery([], 10)).toEqual([]);
    expect(sampleEvery(points([0, 1]), 0)).toEqual([]);
    expect(sampleEvery(points([0, 1, 2]), 1)).toEqual([0]);
    expect(sampleEvery(points([0, 1, 2]), 2)).toEqual([0, 2]);
  });
});
