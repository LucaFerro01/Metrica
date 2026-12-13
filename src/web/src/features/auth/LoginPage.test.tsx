import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { i18n } from '@/shared/i18n';
import { assignLocation } from '@/shared/lib/navigation';
import { json, noContent, problem, SERVER_DETAIL, SERVER_TITLE, stubIdentityApi, type Call } from '@/test/fakeIdentityApi';
import { installFakeMatchMedia } from '@/test/matchMedia';
import { storedText } from '@/test/storedText';
import { renderApp } from '@/test/renderApp';
import { resetPersistedPreferences } from '@/test/resetPreferences';

vi.mock('@/shared/lib/navigation', () => ({ assignLocation: vi.fn() }));

// Pagina Accedi (T13; REQ-022, AC-002, AC-009): form, errori generici, Strava solo se disponibile e redirect sicuro.

const AUTHORIZE = '/api/identity/connect/authorize?client_id=metrica-gateway&state=abc%26x';
let disposeTheme: (() => void) | undefined;

function api(options: { strava?: boolean; login?: (call: Call) => Response } = {}) {
  return stubIdentityApi((call) => {
    if (call.path === '/api/identity/external/providers') return json({ strava: options.strava ?? false });
    if (call.path === '/api/identity/account/login') return (options.login ?? noContent)(call);
    return new Response(null, { status: 404 });
  });
}

async function mount(search = '') {
  const result = await renderApp(`/accedi${search}`, { session: 'fetch' });
  disposeTheme = result.disposeTheme;
  await screen.findByRole('heading', { level: 1, name: 'Accedi' });
  return result;
}

async function fillAndSubmit(
  user: ReturnType<typeof userEvent.setup>,
  email = 'anna@example.com',
  password = 'una password lunga',
) {
  await user.type(screen.getByLabelText('Email'), email);
  await user.type(screen.getByLabelText('Password'), password);
  await user.click(screen.getByRole('button', { name: 'Accedi' }));
}

function assigned(): string[] {
  return vi.mocked(assignLocation).mock.calls.map(([url]) => url);
}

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
  it("ha un titolo, un solo <main>, nessuna navigazione dell'app e campi con etichetta e autocomplete corretti", async () => {
    api();
    await mount();
    expect(screen.getAllByRole('main')).toHaveLength(1);
    expect(screen.queryByRole('navigation')).not.toBeInTheDocument();
    const email = screen.getByLabelText('Email');
    const password = screen.getByLabelText('Password');
    expect(email).toHaveAttribute('type', 'email');
    expect(email).toHaveAttribute('autocomplete', 'username');
    expect(password).toHaveAttribute('type', 'password');
    expect(password).toHaveAttribute('autocomplete', 'current-password');
    expect(screen.getByRole('button', { name: 'Accedi' })).toHaveAttribute('type', 'submit');
    expect(screen.getByRole('link', { name: 'Registrati' })).toHaveAttribute('href', '/registrati');
  });

  it("offre tema e lingua anche senza la barra dell'app", async () => {
    api();
    await mount();
    await userEvent.setup().click(screen.getByRole('button', { name: 'Impostazioni' }));
    expect(screen.getByRole('group', { name: 'Tema' })).toBeInTheDocument();
    expect(screen.getByRole('group', { name: 'Lingua' })).toBeInTheDocument();
  });

  it('non chiama /api/bff/session (pagina pubblica)', async () => {
    const fake = api();
    await mount();
    expect(fake.calls.map((call) => call.path)).not.toContain('/api/bff/session');
  });

  it('in inglese mostra i testi tradotti', async () => {
    api();
    await mount();
    await act(async () => {
      await i18n.changeLanguage('en');
    });
    expect(await screen.findByRole('heading', { level: 1, name: 'Sign in' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Sign in' })).toBeInTheDocument();
  });
});

describe('accesso con email e password', () => {
  it("invia email e password con l'intestazione anti-CSRF e va al login del gateway (navigazione a pagina intera)", async () => {
    const fake = api();
    const user = userEvent.setup();
    await mount();
    await fillAndSubmit(user, '  anna@example.com ');
    await waitFor(() => expect(assignLocation).toHaveBeenCalledTimes(1));
    const [login] = fake.to('POST', '/api/identity/account/login');
    expect(login?.csrf).toBe('1');
    expect(login?.body).toEqual({ email: 'anna@example.com', password: 'una password lunga' });
    expect(new URL(assigned()[0]!, 'http://localhost').pathname).toBe('/api/bff/login');
    expect(assigned()[0]).not.toContain('next=');
  });

  it('con `next` valido lo passa al login del gateway', async () => {
    api();
    const user = userEvent.setup();
    await mount('?next=%2Factivities%3Fpage%3D2');
    await fillAndSubmit(user);
    await waitFor(() => expect(assignLocation).toHaveBeenCalledTimes(1));
    const target = new URL(assigned()[0]!, 'http://localhost');
    expect(target.pathname).toBe('/api/bff/login');
    expect(target.searchParams.get('next')).toBe('/activities?page=2');
  });

  it('con `next` ostile lo ignora (già scartato dalla rotta)', async () => {
    api();
    const user = userEvent.setup();
    await mount(`?next=${encodeURIComponent('//evil.example')}`);
    await fillAndSubmit(user);
    await waitFor(() => expect(assignLocation).toHaveBeenCalledTimes(1));
    expect(assigned()[0]).not.toContain('evil');
    expect(assigned()[0]).not.toContain('next=');
  });

  it('invalid-credentials: testo generico, nessun testo del server, password svuotata, niente navigazione', async () => {
    api({ login: () => problem('invalid-credentials', 400) });
    const user = userEvent.setup();
    await mount();
    await fillAndSubmit(user);
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Email o password non corretti.');
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
    expect(screen.getByLabelText('Password')).toHaveValue('');
    expect(screen.getByLabelText('Email')).toHaveValue('anna@example.com');
    // I campi sono collegati al messaggio.
    expect(screen.getByLabelText('Password')).toHaveAccessibleDescription('Email o password non corretti.');
    expect(assignLocation).not.toHaveBeenCalled();
  });

  it('rate-limited: messaggio di troppi tentativi', async () => {
    api({ login: () => problem('rate-limited', 429) });
    const user = userEvent.setup();
    await mount();
    await fillAndSubmit(user);
    expect(await screen.findByRole('alert')).toHaveTextContent('Troppi tentativi. Riprova tra qualche minuto.');
    expect(assignLocation).not.toHaveBeenCalled();
  });

  it.each([
    ['errore di rete', () => Promise.reject(new TypeError('Failed to fetch'))],
    ['500 senza corpo', () => new Response(null, { status: 500 })],
    ['problema sconosciuto', () => problem('qualcosa-di-nuovo', 400)],
  ])('%s: messaggio generico e si può riprovare', async (_name, respond) => {
    stubIdentityApi((call) =>
      call.path === '/api/identity/external/providers' ? json({ strava: false }) : (respond() as Response),
    );
    const user = userEvent.setup();
    await mount();
    await fillAndSubmit(user);
    expect(await screen.findByRole('alert')).toHaveTextContent('Non è stato possibile accedere. Riprova.');
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    expect(screen.getByRole('button', { name: 'Accedi' })).toBeEnabled();
  });

  it('campi vuoti: errori per campo e nessuna richiesta', async () => {
    const fake = api();
    const user = userEvent.setup();
    await mount();
    await user.click(screen.getByRole('button', { name: 'Accedi' }));
    expect(screen.getByLabelText('Email')).toHaveAccessibleDescription("Inserisci l'email.");
    expect(screen.getByLabelText('Email')).toHaveAttribute('aria-invalid', 'true');
    expect(screen.getByLabelText('Password')).toHaveAccessibleDescription('Inserisci la password.');
    expect(fake.to('POST', '/api/identity/account/login')).toHaveLength(0);
  });

  it("durante l'invio il pulsante è disabilitato (niente doppio invio)", async () => {
    let release!: () => void;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    const fake = stubIdentityApi(async (call) => {
      if (call.path === '/api/identity/external/providers') return json({ strava: false });
      await gate;
      return noContent();
    });
    const user = userEvent.setup();
    await mount();
    await fillAndSubmit(user);
    expect(screen.getByRole('button', { name: 'Accedi' })).toBeDisabled();
    await user.keyboard('{Enter}');
    release();
    await waitFor(() => expect(assignLocation).toHaveBeenCalled());
    expect(fake.to('POST', '/api/identity/account/login')).toHaveLength(1);
  });

  it("la password non finisce mai nell'indirizzo né nel web storage", async () => {
    api();
    const user = userEvent.setup();
    const { router } = await mount();
    await fillAndSubmit(user, 'anna@example.com', 'segreta-lunghissima');
    await waitFor(() => expect(assignLocation).toHaveBeenCalled());
    expect(router.state.location.href).not.toContain('segreta');
    expect(storedText()).not.toContain('segreta');
    expect(assigned()[0]).not.toContain('segreta');
  });
});

describe("avvisi e errori nell'indirizzo", () => {
  it.each([
    ['identity-logout-failed', /non è stato possibile chiudere anche l'accesso di Metrica/],
    ['password-changed', /Password cambiata\. Accedi di nuovo con la nuova password\./],
  ])("?notice=%s mostra l'avviso", async (notice, text) => {
    api();
    await mount(`?notice=${notice}`);
    expect(screen.getByText(text)).toBeInTheDocument();
  });

  it("un avviso sconosciuto non mostra nulla (mai testo dall'indirizzo)", async () => {
    api();
    await mount('?notice=%3Cb%3Eciao%3C%2Fb%3E');
    expect(screen.queryByText(/ciao/)).not.toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });

  it.each([
    ['strava-denied', "L'accesso con Strava non è stato completato."],
    ['strava-unavailable', 'Strava non è raggiungibile in questo momento. Riprova più tardi.'],
  ])('?error=%s mostra un messaggio fisso', async (error, text) => {
    api({ strava: true });
    await mount(`?error=${error}`);
    expect(screen.getByRole('alert')).toHaveTextContent(text);
  });

  it('?error con valore sconosciuto non mostra nulla', async () => {
    api();
    await mount('?error=%3Cscript%3E');
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });
});

describe('Accedi con Strava', () => {
  it('compare solo se GET /api/identity/external/providers dà strava: true, come collegamento a pagina intera', async () => {
    const fake = api({ strava: true });
    await mount();
    const link = await screen.findByRole('link', { name: 'Accedi con Strava' });
    expect(link).toHaveAttribute('href', '/api/identity/external/strava/start?returnUrl=%2Fapi%2Fbff%2Flogin');
    expect(fake.to('GET', '/api/identity/external/providers')).toHaveLength(1);
  });

  it('con `next` il ritorno è il login del gateway con lo stesso `next`', async () => {
    api({ strava: true });
    await mount('?next=%2Fupload');
    const link = await screen.findByRole('link', { name: 'Accedi con Strava' });
    const returnUrl = new URL(link.getAttribute('href')!, 'http://localhost').searchParams.get('returnUrl')!;
    expect(returnUrl).toBe('/api/bff/login?next=%2Fupload');
  });

  it('con strava: false non compare', async () => {
    const fake = api({ strava: false });
    await mount();
    await waitFor(() => expect(fake.to('GET', '/api/identity/external/providers')).toHaveLength(1));
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(screen.queryByRole('link', { name: /Strava/ })).not.toBeInTheDocument();
  });

  it.each([
    ['errore 500', () => new Response(null, { status: 500 })],
    ['rete', () => Promise.reject(new TypeError('Failed to fetch'))],
    ['corpo inatteso', () => json({ strava: 'sì' })],
  ])('con %s sui provider non compare e il form funziona', async (_name, respond) => {
    stubIdentityApi((call) =>
      call.path === '/api/identity/external/providers' ? (respond() as Response) : noContent(),
    );
    const user = userEvent.setup();
    await mount();
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(screen.queryByRole('link', { name: /Strava/ })).not.toBeInTheDocument();
    await fillAndSubmit(user);
    await waitFor(() => expect(assignLocation).toHaveBeenCalled());
  });
});

describe('returnUrl ricevuto da identity', () => {
  it("con un percorso di autorizzazione valido, dopo l'accesso si va lì (non al login del gateway)", async () => {
    api();
    const user = userEvent.setup();
    await mount(`?returnUrl=${encodeURIComponent(AUTHORIZE)}`);
    await fillAndSubmit(user);
    await waitFor(() => expect(assignLocation).toHaveBeenCalledTimes(1));
    expect(assignLocation).toHaveBeenCalledWith(AUTHORIZE);
  });

  it('il returnUrl ha la precedenza su `next`', async () => {
    api();
    const user = userEvent.setup();
    await mount(`?next=%2Fupload&returnUrl=${encodeURIComponent(AUTHORIZE)}`);
    await fillAndSubmit(user);
    await waitFor(() => expect(assignLocation).toHaveBeenCalledWith(AUTHORIZE));
  });

  it.each([
    ['//evil.example'],
    ['//evil.example/api/identity/connect/authorize'],
    ['/\\evil.example'],
    ['https://evil.example/api/identity/connect/authorize'],
    ['/api/identity/../x'],
    ['/api/identity/%2e%2e/x'],
    ['/%2f/evil.example'],
    ['javascript:alert(1)'],
    ['/activities'],
    ['/api/identity/connect/authorize/../../x'],
  ])('returnUrl ostile (%s): mai la navigazione lì, si passa dal login del gateway', async (hostile) => {
    api();
    const user = userEvent.setup();
    await mount(`?returnUrl=${encodeURIComponent(hostile)}`);
    await fillAndSubmit(user);
    await waitFor(() => expect(assignLocation).toHaveBeenCalledTimes(1));
    const target = new URL(assigned()[0]!, 'http://localhost');
    expect(target.pathname).toBe('/api/bff/login');
    expect(target.origin).toBe('http://localhost');
  });

  it('il link «Registrati» conserva `next` e returnUrl validi', async () => {
    api();
    await mount(`?next=%2Fupload&returnUrl=${encodeURIComponent(AUTHORIZE)}`);
    const href = screen.getByRole('link', { name: 'Registrati' }).getAttribute('href')!;
    const url = new URL(href, 'http://localhost');
    expect(url.pathname).toBe('/registrati');
    expect(url.searchParams.get('next')).toBe('/upload');
    expect(url.searchParams.get('returnUrl')).toBe(AUTHORIZE);
  });
});

describe('layout', () => {
  it('i campi e i pulsanti hanno bersagli di almeno 44 px', async () => {
    api({ strava: true });
    await mount();
    const main = screen.getByRole('main');
    expect(within(main).getByLabelText('Email')).toHaveClass('min-h-11');
    expect(within(main).getByLabelText('Password')).toHaveClass('min-h-11');
    expect(within(main).getByRole('button', { name: 'Accedi' })).toHaveClass('min-h-11');
    expect(await within(main).findByRole('link', { name: 'Accedi con Strava' })).toHaveClass('min-h-11');
  });
});
