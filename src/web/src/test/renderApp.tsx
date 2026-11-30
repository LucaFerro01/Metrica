import { createMemoryHistory, RouterProvider } from '@tanstack/react-router';
import { render } from '@testing-library/react';
import { AppProviders } from '@/app/providers';
import { createQueryClient } from '@/app/query-client';
import { sessionQueryKey, type Session } from '@/features/auth';
import { createAppRouter } from '@/app/router';
import { i18n, initI18n } from '@/shared/i18n';
import { initTheme } from '@/shared/lib/theme';

/** Sessione finta dei test: i render partono con questo utente già «in sessione» (nessuna chiamata a `/api/bff/session`). */
export const fakeSession: Session = { userId: '11111111-1111-4111-8111-111111111111', displayName: 'Anna Rossi' };

export interface RenderAppOptions {
  /**
   * `Session` (predefinita: `fakeSession`): messa nella cache come se `GET /api/bff/session` avesse risposto 200.
   * `'fetch'`: nessuna sessione in cache, la chiamata a `/api/bff/session` passa dal `fetch` (finto) del test.
   */
  session?: Session | 'fetch';
}

/**
 * Monta l'applicazione intera con un router in memoria, in italiano e con il tema inizializzato
 * (come in `main.tsx`). Restituisce anche la funzione di chiusura del tema, da chiamare a fine test, e il
 * `queryClient` usato (per verificare la cache).
 */
export async function renderApp(path = '/', { session = fakeSession }: RenderAppOptions = {}) {
  await initI18n();
  await i18n.changeLanguage('it');
  const disposeTheme = initTheme();

  const queryClient = createQueryClient();
  if (session !== 'fetch') queryClient.setQueryData(sessionQueryKey, session);
  const router = createAppRouter(createMemoryHistory({ initialEntries: [path] }), queryClient);
  await router.load();
  const view = render(
    <AppProviders queryClient={queryClient}>
      <RouterProvider router={router} />
    </AppProviders>,
  );
  return { ...view, router, queryClient, disposeTheme };
}
