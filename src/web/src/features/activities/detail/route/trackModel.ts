// Modello del percorso per mappa e profilo altimetrico: funzioni pure, senza React né librerie di mappe.
// I dati arrivano dalla rete e la validazione a runtime controlla solo l'id: ogni campo può mancare.
import type { ActivityDetail } from '../../data/activitiesApi';

export interface TrackPoint {
  lat: number;
  /** Srotolata: può uscire da ±180 quando la traccia attraversa l'antimeridiano. */
  lon: number;
  /** Metri dalla partenza. */
  distance: number;
  /** Secondi dall'inizio dell'attività. */
  time: number;
  altitude: number | null;
}

export interface Track {
  points: TrackPoint[];
  /** Intervalli di indici di `points`, estremi inclusi: tra un intervallo e l'altro non si disegna la linea. */
  segments: [number, number][];
  /** `lap` parte da 1; `index` è il punto in cui il giro finisce. */
  lapEnds: { lap: number; index: number }[];
  hasAltitude: boolean;
}

const EARTH_RADIUS_METERS = 6_371_008.8;
/** Vuoto minimo che spezza la linea, e suo rapporto con il passo mediano (registrazioni rade o ridotte). */
const MIN_GAP_SECONDS = 60;
const GAP_MEDIAN_FACTOR = 5;
/** Margine per gli arrotondamenti tra gli istanti dei giri e quelli dello stream. */
const LAP_TOLERANCE_SECONDS = 1;

function isFiniteNumber(value: unknown): value is number {
  return typeof value === 'number' && Number.isFinite(value);
}

function isWithin(value: unknown, limit: number): value is number {
  return isFiniteNumber(value) && Math.abs(value) <= limit;
}

function readPoints(stream: ActivityDetail['stream'] | undefined): TrackPoint[] {
  const { timeOffsetSeconds: times, latitude, longitude, altitudeMeters } = stream ?? {};
  if (!Array.isArray(times) || !Array.isArray(latitude) || !Array.isArray(longitude)) return [];

  const points: TrackPoint[] = [];
  let previousLon: number | null = null;
  let turns = 0;
  for (let i = 0; i < times.length; i += 1) {
    const time = times[i];
    const lat = latitude[i];
    const lon = longitude[i];
    if (!isFiniteNumber(time) || !isWithin(lat, 90) || !isWithin(lon, 180)) continue;

    if (previousLon !== null) {
      if (lon - previousLon > 180) turns -= 1;
      else if (lon - previousLon < -180) turns += 1;
    }
    previousLon = lon;

    const altitude = altitudeMeters?.[i];
    points.push({
      lat,
      lon: lon + turns * 360,
      distance: 0,
      time,
      altitude: isFiniteNumber(altitude) ? altitude : null,
    });
  }
  return points;
}

function median(values: number[]): number {
  const sorted = [...values].sort((a, b) => a - b);
  const middle = Math.floor(sorted.length / 2);
  const upper = sorted[middle] ?? 0;
  return sorted.length % 2 === 1 ? upper : ((sorted[middle - 1] ?? 0) + upper) / 2;
}

function splitSegments(points: TrackPoint[]): [number, number][] {
  const intervals = points.slice(1).map((point, i) => point.time - (points[i]?.time ?? point.time));
  const threshold = Math.max(MIN_GAP_SECONDS, GAP_MEDIAN_FACTOR * median(intervals));

  const segments: [number, number][] = [];
  let start = 0;
  intervals.forEach((interval, i) => {
    if (interval > threshold) {
      segments.push([start, i]);
      start = i + 1;
    }
  });
  segments.push([start, points.length - 1]);
  return segments;
}

function haversine(a: TrackPoint, b: TrackPoint): number {
  const toRadians = Math.PI / 180;
  const sinLat = Math.sin(((b.lat - a.lat) * toRadians) / 2);
  const sinLon = Math.sin(((b.lon - a.lon) * toRadians) / 2);
  const h = sinLat * sinLat + Math.cos(a.lat * toRadians) * Math.cos(b.lat * toRadians) * sinLon * sinLon;
  return 2 * EARTH_RADIUS_METERS * Math.asin(Math.min(1, Math.sqrt(h)));
}

/** Scrive in ogni punto la distanza cumulata (senza i salti tra segmenti), riscalata sul totale dell'attività. */
function setDistances(points: TrackPoint[], segments: [number, number][], totalMeters: unknown): void {
  let total = 0;
  for (const [start, end] of segments) {
    for (let i = start; i <= end; i += 1) {
      const point = points[i];
      if (!point) continue;
      const previous = i > start ? points[i - 1] : undefined;
      if (previous) total += haversine(previous, point);
      point.distance = total;
    }
  }
  if (!isFiniteNumber(totalMeters) || totalMeters <= 0 || total <= 0) return;
  // Divisione prima del prodotto: l'ultimo punto vale esattamente `totalMeters`.
  for (const point of points) point.distance = (point.distance / total) * totalMeters;
}

/** Secondi dall'inizio dell'attività, o `NaN` se uno dei due istanti non è leggibile. */
function secondsSince(origin: number, instant: unknown): number {
  return typeof instant === 'string' ? (Date.parse(instant) - origin) / 1000 : Number.NaN;
}

function nearestInTime(points: TrackPoint[], time: number): number {
  let best = 0;
  let bestGap = Number.POSITIVE_INFINITY;
  points.forEach((point, i) => {
    const gap = Math.abs(point.time - time);
    if (gap < bestGap) {
      best = i;
      bestGap = gap;
    }
  });
  return best;
}

function findLapEnds(points: TrackPoint[], detail: ActivityDetail): Track['lapEnds'] {
  const laps = detail.laps;
  if (!Array.isArray(laps)) return [];

  const origin = typeof detail.startTime === 'string' ? Date.parse(detail.startTime) : Number.NaN;
  const first = points.reduce((min, point) => Math.min(min, point.time), Number.POSITIVE_INFINITY);
  const last = points.reduce((max, point) => Math.max(max, point.time), Number.NEGATIVE_INFINITY);

  const ends: Track['lapEnds'] = [];
  laps.forEach((lap, i) => {
    let end: number;
    if (i < laps.length - 1) {
      end = secondsSince(origin, laps[i + 1]?.startTime);
    } else {
      const elapsed: unknown = lap?.elapsedSeconds;
      end = isFiniteNumber(elapsed) && elapsed >= 0 ? secondsSince(origin, lap?.startTime) + elapsed : Number.NaN;
    }
    // Un istante `NaN` non supera nessuno dei due confronti.
    if (end >= first - LAP_TOLERANCE_SECONDS && end <= last + LAP_TOLERANCE_SECONDS) {
      ends.push({ lap: i + 1, index: nearestInTime(points, end) });
    }
  });
  return ends;
}

/** `null` se ci sono meno di 2 punti con coordinate (e istante) validi: l'attività non ha un percorso. */
export function buildTrack(detail: ActivityDetail): Track | null {
  const points = readPoints(detail.stream);
  if (points.length < 2) return null;

  const segments = splitSegments(points);
  setDistances(points, segments, detail.distanceMeters);
  return {
    points,
    segments,
    lapEnds: findLapEnds(points, detail),
    hasAltitude: points.some((point) => point.altitude !== null),
  };
}

/**
 * I candidati da mostrare, nell'ordine dato: quelli distanti almeno `minPx` dai `fixed` (sempre visibili)
 * e dai candidati già tenuti.
 */
export function thinMarkers<T extends { x: number; y: number }>(fixed: T[], candidates: T[], minPx: number): T[] {
  const shown = [...fixed];
  return candidates.filter((candidate) => {
    const free = shown.every((other) => Math.hypot(candidate.x - other.x, candidate.y - other.y) >= minPx);
    if (free) shown.push(candidate);
    return free;
  });
}

/** Indice del punto più vicino ad `at`, o `null` se nessuno è entro `maxPx`. */
export function nearestIndex(
  points: { x: number; y: number }[],
  at: { x: number; y: number },
  maxPx: number,
): number | null {
  let best: number | null = null;
  let bestDistance = maxPx;
  points.forEach((point, i) => {
    const distance = Math.hypot(point.x - at.x, point.y - at.y);
    if (distance < bestDistance || (best === null && distance === bestDistance)) {
      best = i;
      bestDistance = distance;
    }
  });
  return best;
}

/**
 * Indici crescenti di un campione a passo regolare di distanza, primo e ultimo compresi, al più `maxRows`
 * (con `maxRows` 1 solo il primo). Se i punti ci stanno tutti, sono tutti.
 */
export function sampleEvery(points: TrackPoint[], maxRows: number): number[] {
  if (points.length === 0 || maxRows < 1) return [];
  if (points.length <= maxRows) return points.map((_, i) => i);

  const rows = Math.floor(maxRows);
  const indices = [0];
  if (rows === 1) return indices;

  const distanceAt = (i: number) => points[i]?.distance ?? 0;
  const last = points.length - 1;
  const origin = distanceAt(0);
  const step = (distanceAt(last) - origin) / (rows - 1);
  let next = 0;
  for (let row = 1; row < rows - 1; row += 1) {
    const target = origin + row * step;
    while (next < last && distanceAt(next) < target) next += 1;
    const nearest = next > 0 && target - distanceAt(next - 1) <= distanceAt(next) - target ? next - 1 : next;
    if (nearest > (indices.at(-1) ?? 0) && nearest < last) indices.push(nearest);
  }
  indices.push(last);
  return indices;
}
