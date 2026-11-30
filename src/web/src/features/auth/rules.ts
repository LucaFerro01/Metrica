// Regole di forma che `identity` applica (REQ-002, REQ-003). Il server resta l'autorità: qui servono per i testi di
// aiuto e per non spedire richieste già note come non valide.

/** Password: da 12 a 128 caratteri, nessuna regola di composizione (`PasswordPolicy` di identity). */
export const PASSWORD_MIN = 12;
export const PASSWORD_MAX = 128;

/** Nome visualizzato: da 1 a 60 caratteri (`AppUser.DisplayNameMaxLength`). */
export const DISPLAY_NAME_MAX = 60;
