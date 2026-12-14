import type { TFunction } from 'i18next';
import { isIsoDate } from '../data/dates';

// Spiegazione di una proposta di soglia, costruita dai CODICI e dai numeri dell'API (`explanation`: chiavi e valori): mai testo
// libero del server. Una chiave o un metodo che il web non conosce si ignora (o dà il testo generico), non si mostra grezzo.

const METHODS = ['ftp-95pct-20min', 'hr-max-observed', 'hr-max-activity'] as const;
type Method = (typeof METHODS)[number];

export const CONFIDENCE_LEVELS = ['low', 'medium', 'high'] as const;
export type ConfidenceLevel = (typeof CONFIDENCE_LEVELS)[number];

export function confidenceLevel(value: string): ConfidenceLevel | undefined {
  return CONFIDENCE_LEVELS.find((level) => level === value);
}

interface Formatter {
  number: (value: number, maxFractionDigits?: number) => string;
  date: (iso: string | null | undefined) => string;
}

function methodLine(method: unknown, t: TFunction): string {
  const known = METHODS.find((candidate): candidate is Method => candidate === method);
  switch (known) {
    case 'ftp-95pct-20min':
      return t('analytics.proposals.methods.ftp-95pct-20min');
    case 'hr-max-observed':
      return t('analytics.proposals.methods.hr-max-observed');
    case 'hr-max-activity':
      return t('analytics.proposals.methods.hr-max-activity');
    default:
      return t('analytics.proposals.methods.unknown');
  }
}

/** Le righe «metodo e dati usati» di una proposta, nell'ordine in cui si leggono. */
export function explanationLines(explanation: Readonly<Record<string, unknown>>, t: TFunction, format: Formatter): string[] {
  const num = (key: string): number | undefined => {
    const value = explanation[key];
    return typeof value === 'number' && Number.isFinite(value) ? value : undefined;
  };
  const day = (key: string): string | undefined => {
    const value = explanation[key];
    return typeof value === 'string' && isIsoDate(value) ? value : undefined;
  };

  const lines: string[] = [methodLine(explanation.method, t)];
  const best20min = num('best20min');
  if (best20min !== undefined) lines.push(t('analytics.proposals.facts.best20min', { value: format.number(best20min) }));
  const bestDate = day('best-date');
  if (bestDate) lines.push(t('analytics.proposals.facts.bestDate', { date: format.date(bestDate) }));
  const windowDays = num('window-days');
  if (windowDays !== undefined) lines.push(t('analytics.proposals.facts.windowDays', { value: format.number(windowDays, 0) }));
  const efforts = num('efforts');
  if (efforts !== undefined) lines.push(t('analytics.proposals.facts.efforts', { value: format.number(efforts, 0) }));
  const nearBest = num('near-best');
  if (nearBest !== undefined) lines.push(t('analytics.proposals.facts.nearBest', { value: format.number(nearBest, 0) }));
  const activities = num('activities');
  if (activities !== undefined) lines.push(t('analytics.proposals.facts.activities', { value: format.number(activities, 0) }));
  const confirming = num('confirming');
  if (confirming !== undefined) lines.push(t('analytics.proposals.facts.confirming', { value: format.number(confirming, 0) }));
  const tolerance = num('tolerance-bpm');
  if (tolerance !== undefined) lines.push(t('analytics.proposals.facts.tolerance', { value: format.number(tolerance) }));
  const sourceDate = day('source-date');
  if (sourceDate) lines.push(t('analytics.proposals.facts.sourceDate', { date: format.date(sourceDate) }));
  return lines;
}
