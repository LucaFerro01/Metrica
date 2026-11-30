import { screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { i18n } from '@/shared/i18n';
import { assignLocation } from '@/shared/lib/navigation';
import { account, json, problem, SERVER_DETAIL, SERVER_TITLE, stubIdentityApi, type Call } from '@/test/fakeIdentityApi';
import { installFakeMatchMedia } from '@/test/matchMedia';
import { storedText } from '@/test/storedText';
import { renderApp } from '@/test/renderApp';
import { resetPersistedPreferences } from '@/test/resetPreferences';

vi.mock('@/shared/lib/navigation', () => ({ assignLocation: vi.fn() }));

// Pagina Registrati (T13; REQ-022, AC-001): errori per campo associati con aria-describedby, nessun testo del server.

const AUTHORIZE = '/api/identity/connect/authorize?client_id=metrica-gateway';
const PASSWORD = 'una password lunga';
let disposeTheme: (() => void) | undefined;

function api(register: (call: Call) => Response = () => json(account(), 201)) {
  return stubIdentityApi((call) =>
    call.path === '/api/identity/account/register' ? register(call) : new Response(null, { status: 404 }),
  );
}

async function mount(search = '') {
  const result = await renderApp(`/registrati${search}`, { session: 'fetch' });
  disposeTheme = result.disposeTheme;
  await screen.findByRole('heading', { level: 1, name: 'Registrati' });
  return result;
}

async function fill(
  user: ReturnType<typeof userEvent.setup>,
  { email = 'anna@example.com', name = 'Anna Rossi', password = PASSWORD } = {},
) {
  if (email) await user.type(screen.getByLabelText('Email'), email);
  if (name) await user.type(screen.getByLabelText('Nome'), name);
  if (password) await user.type(screen.getByLabelText('Password'), password);
}

const submit = (user: ReturnType<typeof userEvent.setup>) => user.click(screen.getByRole('button', { name: 'Crea account' }));

beforeEach(() => {
  resetPersistedPreferences();
  document.documentElement.classList.remove('dark');
  installFakeMatchMedia(false);
  vi.mocked(assignLocation).mockClear();
});

afterEach(async () => {
  disposeTheme?.();
  disposeTheme = undefined;
  await i18n.changeLanguage('it');
});

describe('struttura e accessibilità', () => {
  it('è pubblica, senza barra di navigazione, con campi etichettati e autocomplete corretti', async () => {
    const fake = api();
    await mount();
    expect(screen.getAllByRole('main')).toHaveLength(1);
    expect(screen.queryByRole('navigation')).not.toBeInTheDocument();
    expect(fake.calls).toEqual([]);
    expect(screen.getByLabelText('Email')).toHaveAttribute('autocomplete', 'email');
    expect(screen.getByLabelText('Email')).toHaveAttribute('type', 'email');
    expect(screen.getByLabelText('Nome')).toHaveAttribute('autocomplete', 'name');
    expect(screen.getByLabelText('Password')).toHaveAttribute('autocomplete', 'new-password');
    expect(screen.getByLabelText('Password')).toHaveAttribute('type', 'password');
    expect(screen.getByRole('link', { name: 'Accedi' })).toHaveAttribute('href', '/accedi');
  });

  it('indica la lunghezza minima della password e la collega al campo', async () => {
    api();
    await mount();
    expect(screen.getByLabelText('Password')).toHaveAccessibleDescription('Almeno 12 caratteri.');
  });
});

describe('registrazione', () => {
  it('invia i dati con l’intestazione anti-CSRF e porta al login del gateway (sessione già aperta da identity)', async () => {
    const fake = api();
    const user = userEvent.setup();
    await mount();
    await fill(user, { email: ' Anna@Example.com ', name: '  Anna Rossi ' });
    await submit(user);
    await waitFor(() => expect(assignLocation).toHaveBeenCalledTimes(1));
    const [call] = fake.to('POST', '/api/identity/account/register');
    expect(call?.csrf).toBe('1');
    expect(call?.body).toEqual({ email: 'Anna@Example.com', displayName: 'Anna Rossi', password: PASSWORD });
    expect(new URL(vi.mocked(assignLocation).mock.calls[0]![0], 'http://localhost').pathname).toBe('/api/bff/login');
  });

  it('con `next` valido torna lì', async () => {
    api();
    const user = userEvent.setup();
    await mount('?next=%2Fupload');
    await fill(user);
    await submit(user);
    await waitFor(() => expect(assignLocation).toHaveBeenCalledTimes(1));
    const target = new URL(vi.mocked(assignLocation).mock.calls[0]![0], 'http://localhost');
    expect(target.searchParams.get('next')).toBe('/upload');
  });

  it('con un returnUrl di autorizzazione valido va lì; con uno ostile passa dal gateway', async () => {
    api();
    const user = userEvent.setup();
    await mount(`?returnUrl=${encodeURIComponent(AUTHORIZE)}`);
    await fill(user);
    await submit(user);
    await waitFor(() => expect(assignLocation).toHaveBeenCalledWith(AUTHORIZE));
  });

  it('un returnUrl ostile non porta mai fuori dal sito', async () => {
    api();
    const user = userEvent.setup();
    await mount(`?returnUrl=${encodeURIComponent('//evil.example')}`);
    await fill(user);
    await submit(user);
    await waitFor(() => expect(assignLocation).toHaveBeenCalledTimes(1));
    expect(vi.mocked(assignLocation).mock.calls[0]![0]).not.toContain('evil');
  });

  it.each([
    ['email-in-use', 'Email', 'Esiste già un account con questa email.'],
    ['invalid-email', 'Email', 'Inserisci un indirizzo email valido.'],
    ['invalid-display-name', 'Nome', 'Il nome deve avere da 1 a 60 caratteri.'],
    ['weak-password', 'Password', 'La password deve avere da 12 a 128 caratteri.'],
  ])('%s: errore sul campo %s, associato con aria-describedby, senza testo del server', async (code, label, text) => {
    api(() => problem(code, code === 'email-in-use' ? 409 : 400));
    const user = userEvent.setup();
    await mount();
    await fill(user);
    await submit(user);
    const field = await screen.findByLabelText(label);
    await waitFor(() => expect(field).toHaveAttribute('aria-invalid', 'true'));
    expect(field).toHaveAccessibleDescription(expect.stringContaining(text));
    const describedBy = field.getAttribute('aria-describedby')!;
    expect(describedBy.split(' ').some((id) => document.getElementById(id)?.textContent === text)).toBe(true);
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
    expect(assignLocation).not.toHaveBeenCalled();
    // Gli altri campi non sono segnati come errati.
    for (const other of ['Email', 'Nome', 'Password'].filter((name) => name !== label)) {
      expect(screen.getByLabelText(other)).not.toHaveAttribute('aria-invalid', 'true');
    }
  });

  it('rate-limited e errori imprevisti: messaggio generico di modulo', async () => {
    api(() => problem('rate-limited', 429));
    const user = userEvent.setup();
    await mount();
    await fill(user);
    await submit(user);
    expect(await screen.findByRole('alert')).toHaveTextContent('Troppe richieste. Riprova tra qualche minuto.');
  });

  it('errore di rete: messaggio generico e si può riprovare', async () => {
    stubIdentityApi(() => Promise.reject(new TypeError('Failed to fetch')));
    const user = userEvent.setup();
    await mount();
    await fill(user);
    await submit(user);
    expect(await screen.findByRole('alert')).toHaveTextContent("Non è stato possibile creare l'account. Riprova.");
    expect(screen.getByRole('button', { name: 'Crea account' })).toBeEnabled();
  });

  it('prima di inviare controlla i campi vuoti e la lunghezza minima della password', async () => {
    const fake = api();
    const user = userEvent.setup();
    await mount();
    await submit(user);
    expect(screen.getByLabelText('Email')).toHaveAccessibleDescription("Inserisci l'email.");
    expect(screen.getByLabelText('Nome')).toHaveAccessibleDescription('Inserisci il nome.');
    expect(screen.getByLabelText('Password')).toHaveAccessibleDescription(
      expect.stringContaining('La password deve avere da 12 a 128 caratteri.'),
    );
    await user.type(screen.getByLabelText('Password'), 'corta');
    await submit(user);
    expect(screen.getByLabelText('Password')).toHaveAttribute('aria-invalid', 'true');
    expect(fake.calls).toEqual([]);
  });

  it('la password non finisce mai nell’indirizzo né nel web storage', async () => {
    api();
    const user = userEvent.setup();
    const { router } = await mount();
    await fill(user, { password: 'segreta-lunghissima' });
    await submit(user);
    await waitFor(() => expect(assignLocation).toHaveBeenCalled());
    expect(router.state.location.href).not.toContain('segreta');
    expect(storedText()).not.toContain('segreta');
  });
});
