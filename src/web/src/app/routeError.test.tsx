import { screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { i18n } from '@/shared/i18n';
import { installFakeMatchMedia } from '@/test/matchMedia';
import { renderApp } from '@/test/renderApp';
import { resetPersistedPreferences } from '@/test/resetPreferences';

// Residuo di T12 (T13): l'errore di una pagina figlia non deve dire che «non è stato possibile verificare l'accesso» né
// annidare un secondo <main> dentro il guscio.

vi.mock('@/features/activities', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/activities')>()),
  UploadPage: () => {
    throw new Error('errore di disegno della pagina');
  },
}));

let disposeTheme: (() => void) | undefined;

beforeEach(() => {
  resetPersistedPreferences();
  installFakeMatchMedia(false);
  vi.spyOn(console, 'error').mockImplementation(() => undefined);
  vi.stubGlobal('fetch', vi.fn(async () => new Response(null, { status: 500 })));
});

afterEach(async () => {
  disposeTheme?.();
  disposeTheme = undefined;
  await i18n.changeLanguage('it');
});

describe('errore di una rotta', () => {
  it('un errore di disegno di una pagina figlia resta dentro il guscio: un solo <main>, navigazione intatta, testo generico', async () => {
    const result = await renderApp('/upload');
    disposeTheme = result.disposeTheme;
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent("Non è stato possibile completare l'operazione");
    expect(alert).not.toHaveTextContent(/accesso|sessione|verificare/i);
    expect(screen.getAllByRole('main')).toHaveLength(1);
    expect(screen.getByRole('navigation', { name: 'Navigazione in basso', hidden: true })).toBeInTheDocument();
    expect(screen.getByRole('heading', { level: 1, name: 'Qualcosa è andato storto' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Riprova' })).toBeInTheDocument();
    // Mai il testo dell'eccezione.
    expect(document.body).not.toHaveTextContent('errore di disegno della pagina');
  });

  it('un errore della verifica della sessione (fuori dal guscio) ha un solo <main> e lo stesso testo generico', async () => {
    const result = await renderApp('/activities', { session: 'fetch' });
    disposeTheme = result.disposeTheme;
    const alert = await screen.findByRole('alert');
    expect(alert).not.toHaveTextContent(/accesso|sessione|verificare/i);
    expect(screen.getAllByRole('main')).toHaveLength(1);
    expect(screen.queryByRole('navigation', { hidden: true })).not.toBeInTheDocument();
  });
});
