// Validazione del parametro `next` (dove tornare dopo l'accesso, REQ-023). Un `next` è accettato solo se è un percorso
// LOCALE dell'app: inizia con `/`, non con `//` (protocol-relative) né con `/\` (alcuni browser lo trattano come `//`),
// non contiene caratteri di controllo e non è la pagina di accesso stessa (niente giri). Stessa regola del gateway
// (`GET /api/bff/login?next=`, che altrimenti risponde 400).

const LOGIN_PATH = '/accedi';

// eslint-disable-next-line no-control-regex -- i caratteri di controllo sono proprio ciò che si vuole escludere
const CONTROL_CHARACTERS = /[\u0000-\u001f\u007f]/;

export function sanitizeNext(value: unknown): string | undefined {
  if (typeof value !== 'string' || value === '') return undefined;
  if (!value.startsWith('/') || value.startsWith('//') || value.startsWith('/\\')) return undefined;
  if (CONTROL_CHARACTERS.test(value)) return undefined;
  const path = value.split(/[?#]/, 1)[0] ?? value;
  if (path === LOGIN_PATH || path.startsWith(`${LOGIN_PATH}/`)) return undefined;
  return value;
}
