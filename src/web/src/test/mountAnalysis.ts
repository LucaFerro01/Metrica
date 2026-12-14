import { screen } from '@testing-library/react';
import { renderApp } from './renderApp';
import { stubAnalyticsApi, type StubOptions } from './fakeAnalyticsApi';

/** Monta la pagina Analisi (italiano) con l'API di `analytics` simulata e attende che il profilo sia caricato. */
export async function mountAnalysis(options: StubOptions = {}) {
  const api = stubAnalyticsApi(options);
  const view = await renderApp('/analisi');
  await screen.findByRole('heading', { level: 1, name: 'Analisi' });
  await screen.findByRole('article', { name: 'FTP (soglia di potenza)' });
  return { api, ...view };
}

/** La data di oggi (UTC) come la usa la pagina per i valori predefiniti. */
export const TODAY = new Date().toISOString().slice(0, 10);
