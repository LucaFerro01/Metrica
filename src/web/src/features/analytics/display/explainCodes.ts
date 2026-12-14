import type { TFunction } from 'i18next';

// Codici che l'API usa per descrivere un risultato (metodo, dati usati, limiti) e le loro traduzioni. Il web non mostra MAI il testo
// del server né il codice grezzo: un codice che non conosce dà un testo generico («altro dato usato, non descritto»).

export const KNOWN_METHODS = [
  'ctl-atl-ema-1-over-n',
  'calendar-summaries-utc',
  'period-comparison',
  'best-power-sliding-window',
  'best-time-sliding-window',
  'ftp-95pct-20min',
  'vo2max-trend-sma-28d',
  'tdee-mifflin-plus-activities',
  // Metodi del carico di un'attività (TSS): le varianti per sesso del TRIMP si riportano a `hr-banister-trimp` prima di arrivare qui.
  'power-np-coggan',
  'pace-run-rtss',
  'pace-swim-stss',
  'hr-banister-trimp',
] as const;
export type KnownMethod = (typeof KNOWN_METHODS)[number];

export function knownMethod(code: string): KnownMethod | undefined {
  return KNOWN_METHODS.find((method) => method === code);
}

const LIMIT_CODES = [
  'indicative',
  'no-lab-test',
  'no-grade',
  'hr-reserve-scaling',
  'maximal-effort-assumed',
  'beyond-acsm-power-range',
  '20min-may-not-be-maximal',
  'efficiency-assumed',
  'run-cost-flat',
  'keytel-wide-error',
  'mifflin-population-average',
  'net-energy-approximation',
  'methods-not-comparable',
  'fallback-heart-rate',
] as const;

const STREAMS = ['power', 'speed', 'heart-rate'] as const;
const PROFILE_FIELDS = ['weight', 'height', 'age', 'sex', 'resting-hr', 'max-hr', 'ftp', 'run-pace', 'css'] as const;
const NUMERIC_KEYS = [
  'window-days',
  'efforts',
  'near-best',
  'best-age-days',
  'samples',
  'latest-window-samples',
  'steady-blocks',
  'block-seconds',
  'efficiency',
  'activities',
] as const;
const TOKEN_KEYS = ['window', 'best-effort', 'bmr', 'distance-method'] as const;
const TOKENS = ['20min', '5min', 'mifflin-st-jeor', 'haversine', 'speed-integration'] as const;

/** Parametri che la sezione conosce da altri campi della risposta (non sono codici del server). */
export const PARAMETER_CODES = ['ctl-days', 'atl-days', 'series-start', 'period'] as const;
export type ParameterCode = (typeof PARAMETER_CODES)[number];

export interface ExplanationParameter {
  code: ParameterCode;
  /** Numero, data `yyyy-MM-dd` o `week`/`month`, secondo il codice. */
  value: number | string;
}

interface Formatters {
  number: (value: number, maxFractionDigits?: number) => string;
  date: (iso: string | null | undefined) => string;
}

const NUMBER_TEXT = /^\d+(?:\.\d+)?$/;

/** Una voce di `dataUsed` (`chiave=valore` o `gruppo:nome`) come testo tradotto; testo generico se non la conosce. */
export function describeData(code: string, t: TFunction, format: Formatters): string {
  const generic = t('analytics.explain.genericData');
  const colon = code.indexOf(':');
  if (colon > 0) {
    const group = code.slice(0, colon);
    const name = code.slice(colon + 1);
    if (group === 'stream') {
      const stream = STREAMS.find((known) => known === name);
      return stream ? t(`analytics.explain.dataCodes.stream.${stream}`) : generic;
    }
    if (group === 'profile') {
      const field = PROFILE_FIELDS.find((known) => known === name);
      return field ? t(`analytics.explain.dataCodes.profile.${field}`) : generic;
    }
    return generic;
  }
  const equals = code.indexOf('=');
  if (equals <= 0) return generic;
  const key = code.slice(0, equals);
  const value = code.slice(equals + 1);
  const numericKey = NUMERIC_KEYS.find((known) => known === key);
  if (numericKey) {
    return NUMBER_TEXT.test(value) ? t(`analytics.explain.dataCodes.keys.${numericKey}`, { value: format.number(Number(value), 2) }) : generic;
  }
  const tokenKey = TOKEN_KEYS.find((known) => known === key);
  if (tokenKey) {
    const token = TOKENS.find((known) => known === value);
    return token ? t(`analytics.explain.dataCodes.keys.${tokenKey}`, { value: t(`analytics.explain.dataCodes.tokens.${token}`) }) : generic;
  }
  return generic;
}

/** Una voce di `limits` come testo tradotto; testo generico se il codice è nuovo. */
export function describeLimit(code: string, t: TFunction): string {
  const known = LIMIT_CODES.find((limit) => limit === code);
  return known ? t(`analytics.explain.limitTexts.${known}`) : t('analytics.explain.genericLimit');
}

/** Un parametro noto (costante, data di partenza, periodo) come testo; `null` se il valore non è utilizzabile. */
export function describeParameter(parameter: ExplanationParameter, t: TFunction, format: Formatters): string | null {
  const { code, value } = parameter;
  switch (code) {
    case 'ctl-days':
    case 'atl-days':
      return typeof value === 'number' && Number.isFinite(value) ? t(`analytics.explain.params.${code}`, { value: format.number(value, 0) }) : null;
    case 'series-start': {
      if (typeof value !== 'string') return null;
      const date = format.date(value);
      return t('analytics.explain.params.series-start', { date });
    }
    case 'period':
      return value === 'week' || value === 'month'
        ? t('analytics.explain.params.period', { value: t(`analytics.explain.periodTokens.${value}`) })
        : null;
  }
}
