import { activityId, makeDetail, type Detail } from './fakeActivitiesApi';

/**
 * Attività sintetica con percorso inventato: punti equidistanti lungo un meridiano, uno ogni 30 s. La distanza totale è
 * `100 m × (n − 1)`, quindi il punto `i` sta a `i × 100 m`, al secondo `i × 30`, alla quota `100 + i × 10` m.
 */
export function routeDetail(count = 11, overrides: Partial<Detail> = {}, { altitude = true } = {}): Detail {
  const indices = Array.from({ length: count }, (_, i) => i);
  return makeDetail(7, {
    id: activityId(7),
    sport: 'ride',
    distanceMeters: 100 * (count - 1),
    stream: {
      timeOffsetSeconds: indices.map((i) => i * 30),
      latitude: indices.map((i) => 10.123456 + i * 0.001),
      longitude: indices.map(() => 20.654321),
      altitudeMeters: altitude ? indices.map((i) => 100 + i * 10) : null,
      heartRate: null,
      powerWatts: null,
      cadence: null,
      speedMetersPerSecond: null,
    },
    ...overrides,
  });
}
