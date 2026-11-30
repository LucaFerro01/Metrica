import type { TFunction } from 'i18next';
import { DISPLAY_NAME_MAX, PASSWORD_MAX, PASSWORD_MIN } from './rules';

/** Errori di campo che le pagine sanno mostrare: due controlli locali e i codici del server per campo. */
export type FieldError =
  | 'emailRequired'
  | 'displayNameRequired'
  | 'passwordRequired'
  | 'currentPasswordRequired'
  | 'email-in-use'
  | 'invalid-email'
  | 'invalid-display-name'
  | 'weak-password'
  | 'current-password-wrong';

/** Testo tradotto di un errore di campo (con i limiti come parametri); `undefined` se non c'è errore. */
export function fieldMessage(t: TFunction, error: FieldError | undefined): string | undefined {
  if (error === undefined) return undefined;
  return t(`auth.fieldErrors.${error}`, { min: PASSWORD_MIN, max: PASSWORD_MAX, displayNameMax: DISPLAY_NAME_MAX });
}
