import { useTranslation } from 'react-i18next';

// Perché un carico (svolto o rapporto) non c'è: i codici del servizio sono quelli di analytics (timeout, network, …) e dell'aderenza
// (thresholds-missing, planned-load-unavailable, not-computed). Mai il codice in chiaro: un codice nuovo ha il testo generico.

const KNOWN_REASONS = [
  'timeout',
  'network',
  'unauthorized',
  'server-error',
  'no-token',
  'bad-request',
  'not-found',
  'invalid-response',
  'thresholds-missing',
  'planned-load-unavailable',
  'not-computed',
] as const;

/** Frase breve (senza punto finale) del motivo per cui il carico non è disponibile. */
export function useLoadReasonText() {
  const { t } = useTranslation();
  return (code: string | null | undefined): string => {
    const known = KNOWN_REASONS.find((candidate) => candidate === code);
    return t(known ? `trainingPlan.loadReasons.${known}` : 'trainingPlan.loadReasons.other');
  };
}
