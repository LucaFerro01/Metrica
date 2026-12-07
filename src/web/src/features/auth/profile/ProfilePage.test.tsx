import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { i18n } from '@/shared/i18n';
import { assignLocation } from '@/shared/lib/navigation';
import {
  account,
  json,
  noContent,
  problem,
  SERVER_DETAIL,
  SERVER_TITLE,
  stubIdentityApi,
  type Account,
  type Call,
} from '@/test/fakeIdentityApi';
import { installFakeMatchMedia } from '@/test/matchMedia';
import { storedText } from '@/test/storedText';
import { renderApp } from '@/test/renderApp';
import { resetPersistedPreferences } from '@/test/resetPreferences';

vi.mock('@/shared/lib/navigation', () => ({ assignLocation: vi.fn() }));

// Pagina Profilo (T13; REQ-005, REQ-007, REQ-008, REQ-022; AC-009, AC-010; DEC-018).

let disposeTheme: (() => void) | undefined;

interface Handlers {
  me?: (call: Call) => Response | Promise<Response>;
  providers?: boolean | ((call: Call) => Response);
  profile?: (call: Call) => Response;
  password?: (call: Call) => Response;
  credentials?: (call: Call) => Response;
  unlink?: (call: Call) => Response;
  bffLogout?: (call: Call) => Response;
  identityLogout?: (call: Call) => Response;
}

function api(initial: Account, handlers: Handlers = {}) {
  return stubIdentityApi((call) => {
    switch (`${call.method} ${call.path}`) {
      case 'GET /api/identity/account/me':
        return (handlers.me ?? (() => json(initial)))(call);
      case 'GET /api/identity/external/providers': {
        const { providers = true } = handlers;
        return typeof providers === 'function' ? providers(call) : json({ strava: providers });
      }
      case 'PUT /api/identity/account/profile':
        return (handlers.profile ?? ((c) => json({ ...initial, displayName: (c.body as { displayName: string }).displayName })))(call);
      case 'POST /api/identity/account/password':
        return (handlers.password ?? noContent)(call);
      case 'POST /api/identity/account/credentials':
        return (handlers.credentials ?? (() => json({ ...initial, hasPassword: true, email: 'nuova@example.com' })))(call);
      case 'DELETE /api/identity/external/strava':
        return (handlers.unlink ?? noContent)(call);
      case 'GET /api/ingestion/strava/sync':
        // Lo stato di sincronizzazione è provato in `StravaSync.test.tsx`: qui basta una risposta valida.
        return json({ status: 'not_started', foundCount: 0, importedCount: 0, failedCount: 0, errorCode: null, lastSyncedAt: null, pausedUntil: null });
      case 'POST /api/bff/logout':
        return (handlers.bffLogout ?? noContent)(call);
      case 'POST /api/identity/account/logout':
        return (handlers.identityLogout ?? noContent)(call);
      default:
        return new Response(null, { status: 404 });
    }
  });
}

async function mount() {
  const result = await renderApp('/profilo');
  disposeTheme = result.disposeTheme;
  return result;
}

async function mountLoaded() {
  const result = await mount();
  await screen.findByRole('heading', { level: 1, name: 'Profilo' });
  await screen.findByLabelText('Nome visualizzato');
  return result;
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

describe('rotta e navigazione', () => {
  it('è protetta dalla guardia: senza sessione porta a /accedi?next=/profilo', async () => {
    stubIdentityApi((call) => (call.path === '/api/bff/session' ? new Response(null, { status: 401 }) : noContent()));
    const { router } = await renderApp('/profilo', { session: 'fetch' }).then((result) => {
      disposeTheme = result.disposeTheme;
      return result;
    });
    expect(router.state.location.pathname).toBe('/accedi');
    expect(router.state.location.search).toEqual({ next: '/profilo' });
  });

  it('la voce «Profilo» è nella navigazione in basso e in quella laterale, ed è attiva', async () => {
    api(account());
    await mountLoaded();
    for (const name of ['Navigazione in basso', 'Barra laterale']) {
      const link = within(screen.getByRole('navigation', { name, hidden: true })).getByRole('link', {
        name: 'Profilo',
        hidden: true,
      });
      expect(link).toHaveAttribute('href', '/profilo');
      expect(link).toHaveAttribute('aria-current', 'page');
      expect(link).toHaveClass('min-h-11');
    }
  });

  it('un solo <main> (quello del guscio) e un solo h1', async () => {
    api(account());
    await mountLoaded();
    expect(screen.getAllByRole('main')).toHaveLength(1);
    expect(screen.getAllByRole('heading', { level: 1 })).toHaveLength(1);
  });
});

describe('caricamento', () => {
  it('mostra lo stato di caricamento e poi nome ed email (come testo)', async () => {
    let release!: () => void;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    api(account({ displayName: '<img src=x onerror=alert(1)>' }), {
      me: async () => {
        await gate;
        return json(account({ displayName: '<img src=x onerror=alert(1)>' }));
      },
    });
    await mount();
    expect(await screen.findByRole('status')).toHaveTextContent('Caricamento del profilo…');
    release();
    const name = await screen.findByLabelText('Nome visualizzato');
    expect(name).toHaveValue('<img src=x onerror=alert(1)>');
    expect(screen.getByText('anna@example.com')).toBeInTheDocument();
    expect(document.querySelector('main img')).toBeNull();
  });

  it('un account senza email lo dice', async () => {
    api(account({ email: null, hasPassword: false, stravaLinked: true }));
    await mountLoaded();
    expect(screen.getByText('Nessuna email')).toBeInTheDocument();
  });

  it.each([
    ['500', () => new Response(null, { status: 500 })],
    ['rete', () => Promise.reject(new TypeError('Failed to fetch'))],
    ['corpo inatteso', () => json({ displayName: 5 })],
  ])('errore %s: messaggio tradotto con «Riprova» e nessun testo del server', async (_name, respond) => {
    let ok = false;
    api(account(), { me: () => (ok ? json(account()) : (respond() as Response)) });
    const user = userEvent.setup();
    await mount();
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Non è stato possibile caricare il profilo.');
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    ok = true;
    await user.click(screen.getByRole('button', { name: 'Riprova' }));
    expect(await screen.findByLabelText('Nome visualizzato')).toBeInTheDocument();
  });

  it('401 unauthenticated (cookie di identity scaduto): porta a /accedi?next=/profilo e svuota la cache', async () => {
    api(account(), { me: () => problem('unauthenticated', 401) });
    const { router, queryClient } = await mount();
    await waitFor(() => expect(router.state.location.pathname).toBe('/accedi'));
    expect(router.state.location.search).toEqual({ next: '/profilo' });
    expect(await screen.findByRole('heading', { level: 1, name: 'Accedi' })).toBeInTheDocument();
    await waitFor(() => expect(queryClient.getQueryData(['session'])).toBeUndefined());
    expect(screen.queryByText('Anna Rossi')).not.toBeInTheDocument();
  });
});

describe('nome visualizzato', () => {
  it('salva il nuovo nome con PUT e lo conferma', async () => {
    const fake = api(account());
    const user = userEvent.setup();
    await mountLoaded();
    const input = screen.getByLabelText('Nome visualizzato');
    await user.clear(input);
    await user.type(input, '  Anna B. ');
    await user.click(screen.getByRole('button', { name: 'Salva nome' }));
    expect(await screen.findByText(/Nome aggiornato/)).toBeInTheDocument();
    const [put] = fake.to('PUT', '/api/identity/account/profile');
    expect(put?.csrf).toBe('1');
    expect(put?.body).toEqual({ displayName: 'Anna B.' });
  });

  it('invalid-display-name: errore sul campo', async () => {
    api(account(), { profile: () => problem('invalid-display-name', 400) });
    const user = userEvent.setup();
    await mountLoaded();
    await user.type(screen.getByLabelText('Nome visualizzato'), 'x');
    await user.click(screen.getByRole('button', { name: 'Salva nome' }));
    await waitFor(() =>
      expect(screen.getByLabelText('Nome visualizzato')).toHaveAccessibleDescription(
        'Il nome deve avere da 1 a 60 caratteri.',
      ),
    );
    expect(screen.getByLabelText('Nome visualizzato')).toHaveAttribute('aria-invalid', 'true');
  });

  it('401 unauthenticated: porta all’accesso', async () => {
    api(account(), { profile: () => problem('unauthenticated', 401) });
    const user = userEvent.setup();
    const { router } = await mountLoaded();
    await user.type(screen.getByLabelText('Nome visualizzato'), 'x');
    await user.click(screen.getByRole('button', { name: 'Salva nome' }));
    await waitFor(() => expect(router.state.location.pathname).toBe('/accedi'));
    expect(router.state.location.search).toEqual({ next: '/profilo' });
  });
});

describe('cambio password (DEC-018)', () => {
  async function submitChange(user: ReturnType<typeof userEvent.setup>) {
    await user.type(screen.getByLabelText('Password attuale'), 'vecchia password lunga');
    await user.type(screen.getByLabelText('Nuova password'), 'nuova password lunga');
    await user.click(screen.getByRole('button', { name: 'Cambia password' }));
  }

  it('i campi hanno gli autocomplete corretti e la lunghezza minima indicata', async () => {
    api(account());
    await mountLoaded();
    const current = screen.getByLabelText('Password attuale');
    const next = screen.getByLabelText('Nuova password');
    expect(current).toHaveAttribute('autocomplete', 'current-password');
    expect(current).toHaveAttribute('type', 'password');
    expect(next).toHaveAttribute('autocomplete', 'new-password');
    expect(next).toHaveAttribute('type', 'password');
    expect(next).toHaveAccessibleDescription('Almeno 12 caratteri.');
  });

  it('a successo esce (gateway, poi identity) e riporta a /accedi con il messaggio', async () => {
    const fake = api(account());
    const user = userEvent.setup();
    const { router, queryClient } = await mountLoaded();
    await submitChange(user);
    await waitFor(() => expect(router.state.location.pathname).toBe('/accedi'));
    expect(router.state.location.search).toEqual({ notice: 'password-changed' });
    expect(await screen.findByText(/Password cambiata\. Accedi di nuovo/)).toBeInTheDocument();
    const [change] = fake.to('POST', '/api/identity/account/password');
    expect(change?.csrf).toBe('1');
    expect(change?.body).toEqual({ currentPassword: 'vecchia password lunga', newPassword: 'nuova password lunga' });
    expect(fake.calls.filter((call) => call.method === 'POST').map((call) => call.path)).toEqual([
      '/api/identity/account/password',
      '/api/bff/logout',
      '/api/identity/account/logout',
    ]);
    await waitFor(() => expect(queryClient.getQueryData(['identity', 'account'])).toBeUndefined());
    expect(router.state.location.href).not.toContain('password lunga');
    expect(storedText()).not.toContain('password lunga');
  });

  it('esce anche se l’uscita di identity fallisce (il cambio password ha già reso invalido il cookie)', async () => {
    api(account(), { identityLogout: () => new Response(null, { status: 500 }) });
    const user = userEvent.setup();
    const { router } = await mountLoaded();
    await submitChange(user);
    await waitFor(() => expect(router.state.location.pathname).toBe('/accedi'));
    expect(router.state.location.search).toEqual({ notice: 'password-changed' });
  });

  it('se l’uscita del gateway fallisce resta nel profilo con un avviso chiaro', async () => {
    api(account(), { bffLogout: () => new Response(null, { status: 500 }) });
    const user = userEvent.setup();
    const { router } = await mountLoaded();
    await submitChange(user);
    const alert = await screen.findByText(/Password cambiata, ma non è stato possibile uscire/);
    expect(alert).toBeInTheDocument();
    expect(router.state.location.pathname).toBe('/profilo');
  });

  it('current-password-wrong: errore sul campo della password attuale, che si svuota', async () => {
    api(account(), { password: () => problem('current-password-wrong', 400) });
    const user = userEvent.setup();
    await mountLoaded();
    await submitChange(user);
    const current = await screen.findByLabelText('Password attuale');
    await waitFor(() => expect(current).toHaveAccessibleDescription('La password attuale non è corretta.'));
    expect(current).toHaveAttribute('aria-invalid', 'true');
    expect(current).toHaveValue('');
    expect(screen.getByLabelText('Nuova password')).not.toHaveAttribute('aria-invalid', 'true');
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
  });

  it('weak-password: errore sul campo della nuova password', async () => {
    api(account(), { password: () => problem('weak-password', 400) });
    const user = userEvent.setup();
    await mountLoaded();
    await submitChange(user);
    const next = await screen.findByLabelText('Nuova password');
    await waitFor(() => expect(next).toHaveAttribute('aria-invalid', 'true'));
    expect(next).toHaveAccessibleDescription(expect.stringContaining('La password deve avere da 12 a 128 caratteri.'));
  });

  it('rate-limited: messaggio generico', async () => {
    api(account(), { password: () => problem('rate-limited', 429) });
    const user = userEvent.setup();
    await mountLoaded();
    await submitChange(user);
    expect(await screen.findByText('Troppe richieste. Riprova tra qualche minuto.')).toBeInTheDocument();
  });

  it('401 unauthenticated: porta all’accesso con la pagina corrente', async () => {
    api(account(), { password: () => problem('unauthenticated', 401) });
    const user = userEvent.setup();
    const { router } = await mountLoaded();
    await submitChange(user);
    await waitFor(() => expect(router.state.location.pathname).toBe('/accedi'));
    expect(router.state.location.search).toEqual({ next: '/profilo' });
  });

  it('campi vuoti: errori per campo e nessuna richiesta', async () => {
    const fake = api(account());
    const user = userEvent.setup();
    await mountLoaded();
    await user.click(screen.getByRole('button', { name: 'Cambia password' }));
    expect(screen.getByLabelText('Password attuale')).toHaveAccessibleDescription('Inserisci la password attuale.');
    expect(screen.getByLabelText('Nuova password')).toHaveAttribute('aria-invalid', 'true');
    expect(fake.to('POST', '/api/identity/account/password')).toHaveLength(0);
  });
});

describe('account senza password: «Aggiungi email e password» (REQ-008)', () => {
  const fromStrava = () => account({ email: null, hasPassword: false, stravaLinked: true });

  it('mostra il modulo al posto del cambio password, con autocomplete corretti', async () => {
    api(fromStrava());
    await mountLoaded();
    expect(screen.getByRole('heading', { level: 2, name: 'Aggiungi email e password' })).toBeInTheDocument();
    expect(screen.queryByLabelText('Password attuale')).not.toBeInTheDocument();
    expect(screen.getByLabelText('Email')).toHaveAttribute('autocomplete', 'email');
    expect(screen.getByLabelText('Password')).toHaveAttribute('autocomplete', 'new-password');
    expect(screen.getByLabelText('Password')).toHaveAccessibleDescription('Almeno 12 caratteri.');
  });

  it('a successo mostra la conferma e passa al cambio password', async () => {
    const fake = api(fromStrava());
    const user = userEvent.setup();
    await mountLoaded();
    await user.type(screen.getByLabelText('Email'), 'nuova@example.com');
    await user.type(screen.getByLabelText('Password'), 'una password lunga');
    await user.click(screen.getByRole('button', { name: 'Aggiungi' }));
    expect(await screen.findByLabelText('Password attuale')).toBeInTheDocument();
    expect(screen.queryByRole('heading', { name: 'Aggiungi email e password' })).not.toBeInTheDocument();
    expect(screen.getByText('nuova@example.com')).toBeInTheDocument();
    const [call] = fake.to('POST', '/api/identity/account/credentials');
    expect(call?.csrf).toBe('1');
    expect(call?.body).toEqual({ email: 'nuova@example.com', password: 'una password lunga' });
  });

  it.each([
    ['email-in-use', 409, 'Email', 'Esiste già un account con questa email.'],
    ['invalid-email', 400, 'Email', 'Inserisci un indirizzo email valido.'],
    ['weak-password', 400, 'Password', 'La password deve avere da 12 a 128 caratteri.'],
  ])('%s: errore sul campo %s', async (code, status, label, text) => {
    api(fromStrava(), { credentials: () => problem(code, status) });
    const user = userEvent.setup();
    await mountLoaded();
    await user.type(screen.getByLabelText('Email'), 'nuova@example.com');
    await user.type(screen.getByLabelText('Password'), 'una password lunga');
    await user.click(screen.getByRole('button', { name: 'Aggiungi' }));
    const field = await screen.findByLabelText(label);
    await waitFor(() => expect(field).toHaveAttribute('aria-invalid', 'true'));
    expect(field).toHaveAccessibleDescription(expect.stringContaining(text));
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
  });

  it('already-has-password: ricarica il profilo (ora ha la password)', async () => {
    let calls = 0;
    api(fromStrava(), {
      me: () => json(++calls === 1 ? fromStrava() : account({ email: 'x@example.com', hasPassword: true })),
      credentials: () => problem('already-has-password', 409),
    });
    const user = userEvent.setup();
    await mountLoaded();
    await user.type(screen.getByLabelText('Email'), 'nuova@example.com');
    await user.type(screen.getByLabelText('Password'), 'una password lunga');
    await user.click(screen.getByRole('button', { name: 'Aggiungi' }));
    expect(await screen.findByLabelText('Password attuale')).toBeInTheDocument();
  });

  it('401 unauthenticated: porta all’accesso', async () => {
    api(fromStrava(), { credentials: () => problem('unauthenticated', 401) });
    const user = userEvent.setup();
    const { router } = await mountLoaded();
    await user.type(screen.getByLabelText('Email'), 'nuova@example.com');
    await user.type(screen.getByLabelText('Password'), 'una password lunga');
    await user.click(screen.getByRole('button', { name: 'Aggiungi' }));
    await waitFor(() => expect(router.state.location.pathname).toBe('/accedi'));
  });
});

describe('Strava', () => {
  it('non collegato e disponibile: «Collega Strava» è una navigazione a pagina intera verso link, con ritorno al profilo', async () => {
    api(account({ stravaLinked: false }), { providers: true });
    await mountLoaded();
    expect(await screen.findByText('Strava non è collegato.')).toBeInTheDocument();
    const link = await screen.findByRole('link', { name: 'Collega Strava' });
    expect(link).toHaveAttribute('href', '/api/identity/external/strava/link?returnUrl=%2Fprofilo');
    expect(screen.queryByRole('button', { name: 'Scollega Strava' })).not.toBeInTheDocument();
  });

  it('non collegato e non disponibile: nessun pulsante, solo la spiegazione', async () => {
    api(account({ stravaLinked: false }), { providers: false });
    await mountLoaded();
    expect(await screen.findByText(/non è disponibile al momento/)).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: 'Collega Strava' })).not.toBeInTheDocument();
  });

  it('collegato: stato e «Scollega Strava»; a successo lo stato torna «non collegato»', async () => {
    const fake = api(account({ stravaLinked: true }), { providers: true });
    const user = userEvent.setup();
    await mountLoaded();
    expect(await screen.findByText('Strava è collegato.')).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: 'Collega Strava' })).not.toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Scollega Strava' }));
    expect(await screen.findByText('Strava non è collegato.')).toBeInTheDocument();
    const [del] = fake.to('DELETE', '/api/identity/external/strava');
    expect(del?.csrf).toBe('1');
    expect(await screen.findByRole('link', { name: 'Collega Strava' })).toBeInTheDocument();
  });

  it('strava-last-login: errore chiaro, resta collegato', async () => {
    api(account({ stravaLinked: true, hasPassword: false, email: null }), {
      unlink: () => problem('strava-last-login', 409),
    });
    const user = userEvent.setup();
    await mountLoaded();
    await user.click(await screen.findByRole('button', { name: 'Scollega Strava' }));
    const alert = await screen.findByText(
      'Strava è il tuo unico modo di accedere: aggiungi prima email e password.',
    );
    expect(alert).toBeInTheDocument();
    expect(screen.getByText('Strava è collegato.')).toBeInTheDocument();
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
  });

  it('errore generico nello scollegamento: messaggio tradotto', async () => {
    api(account({ stravaLinked: true }), { unlink: () => new Response(null, { status: 500 }) });
    const user = userEvent.setup();
    await mountLoaded();
    await user.click(await screen.findByRole('button', { name: 'Scollega Strava' }));
    expect(await screen.findByText('Non è stato possibile scollegare Strava. Riprova.')).toBeInTheDocument();
  });

  it('401 unauthenticated nello scollegamento: porta all’accesso', async () => {
    api(account({ stravaLinked: true }), { unlink: () => problem('unauthenticated', 401) });
    const user = userEvent.setup();
    const { router } = await mountLoaded();
    await user.click(await screen.findByRole('button', { name: 'Scollega Strava' }));
    await waitFor(() => expect(router.state.location.pathname).toBe('/accedi'));
    expect(router.state.location.search).toEqual({ next: '/profilo' });
  });

  it('con i provider non raggiungibili e Strava collegato si può comunque scollegare', async () => {
    api(account({ stravaLinked: true }), { providers: () => new Response(null, { status: 500 }) });
    await mountLoaded();
    expect(await screen.findByRole('button', { name: 'Scollega Strava' })).toBeInTheDocument();
  });
});

describe('esito del collegamento con Strava (?error=)', () => {
  const MESSAGES = {
    'strava-already-linked': 'Non è stato possibile collegare Strava: quell’account Strava è già in uso, oppure ne hai già collegato un altro.',
    'strava-session': 'La sessione è cambiata durante il collegamento. Riprova a collegare Strava.',
    'strava-denied': 'Il collegamento con Strava non è stato completato.',
    'strava-unavailable': 'Strava non è raggiungibile in questo momento. Riprova più tardi.',
  } as const;

  it.each(Object.entries(MESSAGES))('«%s» mostra un messaggio tradotto con role="alert" e ripulisce l’indirizzo', async (code, message) => {
    api(account({ stravaLinked: false }));
    const result = await renderApp(`/profilo?error=${code}`);
    disposeTheme = result.disposeTheme;
    await screen.findByLabelText('Nome visualizzato');
    expect(screen.getByRole('alert')).toHaveTextContent(message);
    await waitFor(() => expect(result.router.state.location.search).toEqual({}));
    expect(result.router.state.location.pathname).toBe('/profilo');
    // Il messaggio resta anche dopo la pulizia dell'indirizzo.
    expect(screen.getByRole('alert')).toHaveTextContent(message);
  });

  it('in inglese il messaggio è tradotto', async () => {
    api(account({ stravaLinked: false }));
    const result = await renderApp('/profilo?error=strava-denied');
    disposeTheme = result.disposeTheme;
    expect(await screen.findByRole('alert')).toHaveTextContent('Il collegamento con Strava non è stato completato.');
    await act(() => i18n.changeLanguage('en'));
    expect(screen.getByRole('alert')).toHaveTextContent('Linking Strava was not completed.');
  });

  it.each(['', 'altro', 'strava-denied%20', '%3Cscript%3E', 'constructor', '__proto__', 'Strava-Denied'])(
    'un codice non in elenco («%s») non mostra nulla e viene scartato dall’indirizzo',
    async (value) => {
      api(account({ stravaLinked: false }));
      const result = await renderApp(`/profilo?error=${value}`);
      disposeTheme = result.disposeTheme;
      await screen.findByLabelText('Nome visualizzato');
      expect(screen.queryByRole('alert')).not.toBeInTheDocument();
      expect(result.router.state.location.search).toEqual({});
    },
  );

  it('un testo arbitrario del server nell’indirizzo non compare mai nella pagina', async () => {
    api(account({ stravaLinked: false }));
    const result = await renderApp('/profilo?error=strava-denied&message=Hacked&detail=evil');
    disposeTheme = result.disposeTheme;
    await screen.findByLabelText('Nome visualizzato');
    expect(document.body).not.toHaveTextContent('Hacked');
    expect(document.body).not.toHaveTextContent('evil');
  });

  it('senza ?error= nessun avviso', async () => {
    api(account({ stravaLinked: false }));
    await mountLoaded();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });
});
