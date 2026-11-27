import { QueryClientProvider, type QueryClient } from '@tanstack/react-query';
import { useState, type ReactNode } from 'react';
import { I18nextProvider } from 'react-i18next';
import { i18n } from '@/shared/i18n';
import { createQueryClient } from './query-client';

/**
 * Provider globali: dati dal server (TanStack Query) e traduzioni (i18next). `queryClient` si passa quando lo
 * condivide anche il router (la guardia della sessione); senza, ne crea uno.
 */
export function AppProviders({ children, queryClient: provided }: { children: ReactNode; queryClient?: QueryClient }) {
  const [created] = useState(createQueryClient);
  const queryClient = provided ?? created;
  return (
    <I18nextProvider i18n={i18n}>
      <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
    </I18nextProvider>
  );
}
