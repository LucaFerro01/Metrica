import { act, screen, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { i18n } from '@/shared/i18n';
import { jsonResponse, listBody, stubActivitiesApi } from '@/test/fakeActivitiesApi';
import { installFakeMatchMedia } from '@/test/matchMedia';
import { renderApp } from '@/test/renderApp';
import { resetPersistedPreferences } from '@/test/resetPreferences';

// Barra in basso (telefono): a 375 px otto voci lasciano circa 43 px a ciascuna e le etichette non si vanno a capo.
// Il troncamento dipende dal carattere del sistema (sulla CI Linux «Analysis» non entrava), quindi la regola e' sul testo:
// le etichette larghe usano una versione corta e il nome accessibile contiene anche quella intera.

let disposeTheme: (() => void) | undefined;

beforeEach(() => {
  stubActivitiesApi(() => jsonResponse(listBody([])));
  resetPersistedPreferences();
  document.documentElement.classList.remove('dark');
  installFakeMatchMedia(false);
});

afterEach(async () => {
  disposeTheme?.();
  disposeTheme = undefined;
  vi.unstubAllGlobals();
  await i18n.changeLanguage('it');
});

async function bottomNav(language: 'it' | 'en') {
  const result = await renderApp('/activities');
  disposeTheme = result.disposeTheme;
  await act(() => i18n.changeLanguage(language));
  return screen.findByRole('navigation', { name: language === 'en' ? 'Bottom navigation' : /^Navigazione/ });
}

describe('barra in basso', () => {
  it('in inglese «Analysis» ha un\'etichetta corta e il nome accessibile contiene quella intera', async () => {
    const nav = await bottomNav('en');
    const link = within(nav).getByRole('link', { name: /Analysis/ });
    expect(link).toHaveAccessibleName('Stats, Analysis');
    expect(link.querySelector('span')).toHaveTextContent('Stats');
  });

  it('in italiano «Analisi» resta intera (entra nella barra)', async () => {
    const nav = await bottomNav('it');
    const link = within(nav).getByRole('link', { name: 'Analisi' });
    expect(link.querySelector('span')).toHaveTextContent('Analisi');
  });
});
