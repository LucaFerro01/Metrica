import { useQuery } from '@tanstack/react-query';
import { sessionQueryOptions } from './session';

/** Sessione corrente: `data` è `Session`, `null` se non autenticato (401) o `undefined` finché non è nota. */
export function useSession() {
  return useQuery(sessionQueryOptions);
}
