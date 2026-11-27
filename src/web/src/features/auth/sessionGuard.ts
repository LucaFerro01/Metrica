import type { QueryClient } from '@tanstack/react-query';
import { redirect } from '@tanstack/react-router';
import { sanitizeNext } from './next';
import { sessionQueryOptions } from './session';

/**
 * `beforeLoad` della rotta di layout che avvolge tutte le pagine dell'app (REQ-023): senza sessione porta a
 * `/accedi?next=<percorso richiesto>`. La sessione si chiede a `GET /api/bff/session` (una volta al minuto al più);
 * un errore diverso da 401 si propaga alla pagina di errore (non si apre né si espelle senza saperlo).
 */
export async function sessionGuard({
  context,
  location,
}: {
  context: { queryClient: QueryClient };
  location: { href: string };
}): Promise<void> {
  const session = await context.queryClient.fetchQuery(sessionQueryOptions);
  if (session) return;
  throw redirect({ to: '/accedi', search: { next: sanitizeNext(location.href) }, replace: true });
}
