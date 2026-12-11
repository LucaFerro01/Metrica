import type { ActivityAnomaly, ActivityMetrics, ActivityOmission, ActivityZone } from '../data/analyticsApi';
import { PACE_DISTANCE_METERS } from '../data/units';
import { isZoneMetric, ZONE_METRICS, ZONE_RULES, type ZoneMetric } from '../data/zoneRules';
import { knownMethod } from '../display/explainCodes';

// Modello delle metriche di un'attività per il dettaglio: funzioni pure che trasformano i codici dell'API in ciò che la sezione mostra.
// Del server si usano SOLO codici (metodo, motivo, tipo di anomalia, stream): i testi stanno nelle traduzioni.

/** Motivi di omissione dei risultati (`OmissionReasons` della libreria delle formule). */
export const REASON_CODES = [
  'missing-stream',
  'missing-threshold',
  'unsupported-sport',
  'missing-distance',
  'insufficient-data',
  'invalid-threshold',
  'invalid-limits',
  'invalid-input',
  'range-too-large',
  'invalid-range',
  'invalid-constant',
  'unchanged-threshold',
] as const;
export type ReasonCode = (typeof REASON_CODES)[number];

export function knownReason(code: string): ReasonCode | undefined {
  return REASON_CODES.find((reason) => reason === code);
}

/** Che cosa manca: una metrica di zona o uno dei valori del carico; `other` per una chiave che l'app non conosce. */
export type MissingTarget =
  | { kind: 'zones'; metric: ZoneMetric }
  | { kind: 'tss' | 'tss-primary' | 'intensity-factor' | 'normalized-power' | 'pace' | 'other' };

export interface MissingItem {
  /** Chiave stabile per React e per l'ordine. */
  id: string;
  target: MissingTarget;
  reason: string;
}

/** Chiavi delle omissioni che il dettaglio non elenca: record, campioni di stima e energia non sono né zone né carico. */
function isHiddenKey(key: string): boolean {
  return key === 'vo2max' || key === 'energy' || key.startsWith('record.');
}

function targetOf(key: string): MissingTarget {
  switch (key) {
    case 'tss':
      return { kind: 'tss' };
    case 'tss.primary':
      return { kind: 'tss-primary' };
    case 'intensity_factor':
      return { kind: 'intensity-factor' };
    case 'normalized_power':
      return { kind: 'normalized-power' };
    case 'pace_per_100m':
      return { kind: 'pace' };
  }
  if (key.startsWith('zones.')) {
    const metric = key.slice('zones.'.length);
    if (isZoneMetric(metric)) return { kind: 'zones', metric };
  }
  return { kind: 'other' };
}

const ORDER: Record<string, number> = { tss: 0, 'tss-primary': 1, 'intensity-factor': 2, 'normalized-power': 3, pace: 4, other: 100 };

function orderOf(target: MissingTarget): number {
  return target.kind === 'zones' ? 10 + ZONE_METRICS.indexOf(target.metric) : (ORDER[target.kind] ?? 100);
}

/**
 * Le omissioni da mostrare: quelle di zone e carico (non di record, VO2max ed energia), in ordine fisso (carico, NP, ritmo, zone).
 * Il fattore di intensità omesso per lo stesso motivo del carico non si ripete: dice la stessa cosa.
 */
export function missingItems(omitted: readonly ActivityOmission[]): MissingItem[] {
  const visible = omitted.filter((entry) => !isHiddenKey(entry.key));
  const loadReasons = new Set(visible.filter((entry) => entry.key === 'tss' || entry.key === 'tss.primary').map((entry) => entry.reason));
  return visible
    .filter((entry) => !(entry.key === 'intensity_factor' && loadReasons.has(entry.reason)))
    .map((entry) => ({ id: entry.key, target: targetOf(entry.key), reason: entry.reason }))
    .sort((a, b) => orderOf(a.target) - orderOf(b.target) || a.id.localeCompare(b.id));
}

export type InviteKind = 'stream' | 'threshold' | 'thresholdInvalid' | 'limits';

/** L'invito per un motivo: che cosa può fare l'utente; `null` se non c'è nulla da fare. */
export function inviteFor(reason: string): InviteKind | null {
  switch (knownReason(reason)) {
    case 'missing-stream':
      return 'stream';
    case 'missing-threshold':
      return 'threshold';
    case 'invalid-threshold':
      return 'thresholdInvalid';
    case 'invalid-limits':
      return 'limits';
    default:
      return null;
  }
}

/** Il carico da FC senza suffisso di sesso: i testi di spiegazione sono unici per il TRIMP di Banister. */
export function loadMethodKey(method: string): string {
  return method === 'hr-banister-trimp-male' || method === 'hr-banister-trimp-female' ? 'hr-banister-trimp' : method;
}

export function knownLoadMethod(method: string): ReturnType<typeof knownMethod> {
  return knownMethod(loadMethodKey(method));
}

/** Dati usati dal metodo di carico, come codici per la spiegazione (nomi dei dati, mai valori del profilo). */
const LOAD_DATA: Record<string, readonly string[]> = {
  'power-np-coggan': ['stream:power', 'profile:ftp'],
  'pace-run-rtss': ['stream:speed', 'profile:run-pace'],
  'pace-swim-stss': ['stream:speed', 'profile:css'],
  'hr-banister-trimp': ['stream:heart-rate', 'profile:max-hr', 'profile:resting-hr'],
};

export function loadDataUsed(method: string): readonly string[] {
  return LOAD_DATA[loadMethodKey(method)] ?? [];
}

/** Limiti del carico come codici: il ripiego sulla FC c'è quando il metodo primario è stato omesso (`tss.primary`). */
export function loadLimits(metrics: Pick<ActivityMetrics, 'omitted'>): readonly string[] {
  return metrics.omitted.some((entry) => entry.key === 'tss.primary') ? ['fallback-heart-rate'] : [];
}

export interface ZoneRowModel {
  number: number;
  seconds: number;
  /** Quota del tempo totale, 0-100. */
  percent: number;
  /** Limite inferiore e superiore nell'unità di visualizzazione (bpm, W, secondi per km o per 100 m); `null` = senza limite. */
  from: number | null;
  to: number | null;
}

export interface ZoneTableModel {
  metric: ZoneMetric;
  /** Codice del metodo delle zone (`hr-karvonen-5`, `custom`, ...), per il testo «Metodo». */
  method: string;
  totalSeconds: number;
  rows: ZoneRowModel[];
}

const isFiniteNumber = (value: number) => Number.isFinite(value);

/** Limite di una zona di ritmo: la velocità (m/s) diventa secondi per distanza; `undefined` se non è una velocità positiva. */
function paceSeconds(speed: number, metric: ZoneMetric): number | undefined {
  const distance = metric === 'run_pace' ? PACE_DISTANCE_METERS.run : PACE_DISTANCE_METERS.swim;
  return speed > 0 ? distance / speed : undefined;
}

/**
 * Tabella del tempo nelle zone di una metrica. `null` se la metrica non è nota o i numeri sono incoerenti (limiti e secondi non
 * corrispondono al numero di zone, valori non finiti o negativi): meglio non disegnare nulla che una tabella sbagliata.
 * I limiti dell'API sono i confini superiori in ordine crescente (bpm, W o m/s): la zona 1 è la più bassa, o la più lenta per i ritmi.
 */
export function zoneTable(zone: ActivityZone): ZoneTableModel | null {
  if (!isZoneMetric(zone.metric)) return null;
  const metric = zone.metric;
  const { limits, seconds } = zone;
  if (limits.length !== ZONE_RULES[metric].limits || seconds.length !== limits.length + 1) return null;
  if (!limits.every(isFiniteNumber) || !seconds.every((value) => isFiniteNumber(value) && value >= 0)) return null;

  const total = seconds.reduce((sum, value) => sum + value, 0);
  const pace = ZONE_RULES[metric].pace;
  const bound = (limit: number | undefined): number | null => {
    if (limit === undefined) return null;
    return pace ? (paceSeconds(limit, metric) ?? Number.NaN) : limit;
  };
  return {
    metric,
    method: zone.method,
    totalSeconds: total,
    rows: seconds.map((value, index) => ({
      number: index + 1,
      seconds: value,
      percent: total > 0 ? (value / total) * 100 : 0,
      from: bound(limits[index - 1]),
      to: bound(limits[index]),
    })),
  };
}

export type AnomalyStream = 'heart_rate' | 'power' | 'speed' | 'altitude' | 'position';
const STREAMS: readonly AnomalyStream[] = ['heart_rate', 'power', 'speed', 'altitude', 'position'];
export const ANOMALY_KINDS = [
  'out-of-range',
  'pause',
  'altitude-jump',
  'time-not-monotonic',
  'heart-rate-above-max',
  'position-jump',
] as const;
export type AnomalyKind = (typeof ANOMALY_KINDS)[number];

export const knownStream = (code: string): AnomalyStream | undefined => STREAMS.find((stream) => stream === code);
export const knownAnomaly = (code: string): AnomalyKind | undefined => ANOMALY_KINDS.find((kind) => kind === code);

export function anomalyKey(anomaly: ActivityAnomaly): string {
  return `${anomaly.stream}:${anomaly.kind}`;
}

/** Le zone presenti, nell'ordine fisso delle metriche (FC, potenza, ritmo di corsa, ritmo di nuoto), con la tabella già calcolata. */
export function zoneTables(zones: readonly ActivityZone[]): ZoneTableModel[] {
  return ZONE_METRICS.flatMap((metric) => {
    const zone = zones.find((candidate) => candidate.metric === metric);
    const table = zone ? zoneTable(zone) : null;
    return table ? [table] : [];
  });
}
