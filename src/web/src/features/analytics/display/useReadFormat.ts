import { useMemo } from 'react';
import { useTranslation } from 'react-i18next';
import { useFormatters } from '@/shared/i18n/useFormatters';
import { useAnalyticsFormat } from './useAnalyticsFormat';

/** Segno meno tipografico (U+2212): non si confonde con un trattino. */
export const MINUS = '−';

export type Direction = 'up' | 'down' | 'flat';

export function directionOf(value: number): Direction {
  if (value > 0) return 'up';
  if (value < 0) return 'down';
  return 'flat';
}

/**
 * Formattazione dei risultati delle letture di analisi nella lingua corrente: distanze, durate, dislivelli e carichi dei riepiloghi,
 * valori con segno del confronto, kJ e kcal delle stime. Tutto è testo già pronto; un numero non valido dà «non disponibile».
 */
export function useReadFormat() {
  const { t } = useTranslation();
  const formatters = useFormatters();
  const analytics = useAnalyticsFormat();
  const { locale } = formatters;
  return useMemo(() => {
    const unavailable = t('common.unavailable');
    const fixed = (value: number, digits: number) =>
      new Intl.NumberFormat(locale, { minimumFractionDigits: digits, maximumFractionDigits: digits }).format(value);

    /** Valore con segno esplicito (`+`, `−`), anche per chi non distingue i colori; lo zero non ha segno. */
    const signed = (value: number, formatAbsolute: (absolute: number) => string): string => {
      const text = formatAbsolute(Math.abs(value));
      if (value > 0) return `+${text}`;
      if (value < 0) return `${MINUS}${text}`;
      return text;
    };

    /** Data breve per gli assi dei grafici (giorno e mese; con l'anno se l'intervallo ne attraversa più di uno). */
    const tickDate = (iso: string, withYear: boolean): string => {
      const date = new Date(`${iso}T00:00:00Z`);
      if (Number.isNaN(date.getTime())) return '';
      return new Intl.DateTimeFormat(locale, { day: 'numeric', month: 'short', year: withYear ? '2-digit' : undefined, timeZone: 'UTC' }).format(date);
    };

    return {
      locale,
      tickDate,
      number: analytics.number,
      date: analytics.date,
      fixed,
      distance: (meters: number) => formatters.distance(meters) ?? unavailable,
      duration: (seconds: number) => formatters.duration(seconds) ?? unavailable,
      elevation: (meters: number) => formatters.elevation(meters) ?? unavailable,
      /** Carico (TSS) o altra quantità adimensionale, intera. */
      load: (value: number) => analytics.number(value, 0),
      watts: (value: number) => analytics.number(value, 0),
      signed,
      /** Variazione percentuale con un decimale e segno (`+30,0%`); il segno segue il valore arrotondato. */
      percent: (value: number) => {
        const rounded = Number(value.toFixed(1));
        return `${signed(rounded, (absolute) => fixed(absolute, 1))}%`;
      },
    };
  }, [analytics, formatters, locale, t]);
}

export type ReadFormat = ReturnType<typeof useReadFormat>;
