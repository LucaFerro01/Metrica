import { screen } from '@testing-library/react';
import { renderApp } from './renderApp';
import { stubTrainingPlanApi, type StubOptions } from './fakeTrainingPlanApi';

/** Monta la Libreria allenamenti (italiano) con l'API di `training-plan` simulata e attende il titolo della pagina. */
export async function mountLibrary(options: StubOptions = {}) {
  const api = stubTrainingPlanApi(options);
  const view = await renderApp('/libreria');
  await screen.findByRole('heading', { level: 1, name: 'Libreria allenamenti' });
  return { api, ...view };
}
