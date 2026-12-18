import { useTranslation } from 'react-i18next';

const KNOWN_REASONS = [
  'missing-threshold',
  'invalid-threshold',
  'missing-zone',
  'invalid-zone',
  'no-target',
  'invalid-target',
  'open-step',
  'invalid-duration',
  'duration-unknown',
  'distance-unknown',
  'open-ended-target',
  'no-power-target',
  'no-speed-target',
  'unsupported-sport',
] as const;

/** Testo di un codice di motivo (`StepReasons` del servizio); un codice nuovo ha il testo generico. */
export function useReasonText() {
  const { t } = useTranslation();
  return (code: string | null | undefined): string => {
    const known = KNOWN_REASONS.find((candidate) => candidate === code);
    return t(known ? `trainingPlan.library.reasons.${known}` : 'trainingPlan.library.reasons.other');
  };
}

