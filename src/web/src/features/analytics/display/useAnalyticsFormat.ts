import { useMemo } from 'react';
import { useTranslation } from 'react-i18next';
import { useFormatters } from '@/shared/i18n/useFormatters';
import { formatIsoDate } from '../data/dates';
import type { ProfileValueEntry } from '../data/analyticsApi';
import { NUMERIC_RULES, isNumericKind, type ProfileKind } from '../data/profileRules';
import { formatPace, PACE_DISTANCE_METERS, speedToPaceSeconds } from '../data/units';

/** Spazio non separabile: il numero non va mai a capo staccato dalla sua unità. */
const NBSP = ' ';

/** Formattazione dei valori del profilo e delle zone nella lingua corrente. Tutto è testo già tradotto, mai testo del server. */
export function useAnalyticsFormat() {
  const { t } = useTranslation();
  const { locale } = useFormatters();
  return useMemo(() => {
    const number = (value: number, maxFractionDigits = 1) =>
      new Intl.NumberFormat(locale, { maximumFractionDigits: maxFractionDigits }).format(value);
    const withUnit = (value: number, unit: string, maxFractionDigits = 1) => `${number(value, maxFractionDigits)}${NBSP}${unit}`;
    const date = (iso: string | null | undefined) => formatIsoDate(iso, locale) ?? t('common.unavailable');

    /** «= 4:10 min/km» (o min/100 m) per una velocità in m/s; `null` se non si può calcolare. */
    const paceText = (metersPerSecond: number, pace: keyof typeof PACE_DISTANCE_METERS): string | null => {
      const formatted = formatPace(speedToPaceSeconds(metersPerSecond, PACE_DISTANCE_METERS[pace]));
      if (formatted === null) return null;
      return pace === 'run' ? t('analytics.profile.paceRun', { pace: formatted }) : t('analytics.profile.paceSwim', { pace: formatted });
    };

    /** Valore di un tipo del profilo come testo, più la conversione leggibile del ritmo (solo per ritmo di soglia e CSS). */
    const describeValue = (kind: ProfileKind, entry: ProfileValueEntry): { main: string; pace: string | null } => {
      if (isNumericKind(kind)) {
        const rule = NUMERIC_RULES[kind];
        if (typeof entry.valueNumber !== 'number' || !Number.isFinite(entry.valueNumber)) {
          return { main: t('common.unavailable'), pace: null };
        }
        return {
          main: withUnit(entry.valueNumber, rule.unit, rule.unit === 'm/s' ? 2 : 1),
          pace: rule.pace ? paceText(entry.valueNumber, rule.pace) : null,
        };
      }
      if (kind === 'sex') {
        const sex = entry.valueText;
        return { main: sex === 'male' || sex === 'female' ? t(`analytics.sex.${sex}`) : t('common.unavailable'), pace: null };
      }
      return { main: date(entry.valueText), pace: null };
    };

    return { locale, number, withUnit, date, paceText, describeValue };
  }, [locale, t]);
}
