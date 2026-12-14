import type { TFunction } from 'i18next';
import type { ZoneMetric } from '../data/zoneRules';

/** Nome tradotto di una zona (per metrica e numero): mai dal server. Vuoto se il numero non esiste per quella metrica. */
export function zoneName(metric: ZoneMetric, number: number, t: TFunction): string {
  const names: Record<ZoneMetric, Record<number, string>> = {
    hr: {
      1: t('analytics.zones.names.hr.1'),
      2: t('analytics.zones.names.hr.2'),
      3: t('analytics.zones.names.hr.3'),
      4: t('analytics.zones.names.hr.4'),
      5: t('analytics.zones.names.hr.5'),
    },
    power: {
      1: t('analytics.zones.names.power.1'),
      2: t('analytics.zones.names.power.2'),
      3: t('analytics.zones.names.power.3'),
      4: t('analytics.zones.names.power.4'),
      5: t('analytics.zones.names.power.5'),
      6: t('analytics.zones.names.power.6'),
      7: t('analytics.zones.names.power.7'),
    },
    run_pace: {
      1: t('analytics.zones.names.run_pace.1'),
      2: t('analytics.zones.names.run_pace.2'),
      3: t('analytics.zones.names.run_pace.3'),
      4: t('analytics.zones.names.run_pace.4'),
      5: t('analytics.zones.names.run_pace.5'),
    },
    swim_pace: {
      1: t('analytics.zones.names.swim_pace.1'),
      2: t('analytics.zones.names.swim_pace.2'),
      3: t('analytics.zones.names.swim_pace.3'),
      4: t('analytics.zones.names.swim_pace.4'),
      5: t('analytics.zones.names.swim_pace.5'),
    },
  };
  return names[metric][number] ?? '';
}

const KNOWN_ZONE_METHODS = ['hr-karvonen-5', 'power-coggan-7', 'run-pace-friel-5', 'swim-pace-css-5', 'custom'] as const;

/** Metodo di zone noto (chiave di `analytics.zones.methods.*`); `undefined` per un codice nuovo. */
export function knownZoneMethod(code: string | null | undefined): (typeof KNOWN_ZONE_METHODS)[number] | undefined {
  return KNOWN_ZONE_METHODS.find((known) => known === code);
}
