import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { i18n } from '@/shared/i18n';
import {
  addDaysIso,
  daysBetween,
  json,
  loadResponse,
  problem,
  queryOf,
  SERVER_DETAIL,
  SERVER_TITLE,
  todayUtc,
  type LoadResponse,
} from '@/test/fakeAnalyticsApi';
import { mountAnalysis } from '@/test/mountAnalysis';
import { resetPersistedPreferences } from '@/test/resetPreferences';

// Curva CTL/ATL/TSB (T18; REQ-015, REQ-027, REQ-029; AC-014, AC-023, AC-025): intervallo scelto, grafico con alternativa testuale,
// costanti usate, stati e errori da codice. I valori sono sintetici; la tabella è l'alternativa accessibile del grafico (in jsdom non
// si provano i pixel del grafico, ma la tabella, le sintesi testuali e le proprietà dei dati).

let disposeTheme: (() => void) | undefined;

beforeEach(() => resetPersistedPreferences());
afterEach(() => {
  disposeTheme?.();
  disposeTheme = undefined;
  resetPersistedPreferences();
});

const today = todayUtc();

/** Tre giorni noti che terminano oggi: la curva "vera" dei test. */
function knownLoad(range: { from: string; to: string }, overrides: Partial<LoadResponse> = {}): LoadResponse {
  return loadResponse(range, {
    seriesStart: addDaysIso(range.to, -2),
    days: [
      { day: addDaysIso(range.to, -2), load: 100, ctl: 2.4, atl: 14.3, tsb: 0 },
      { day: addDaysIso(range.to, -1), load: 0, ctl: 2.3, atl: 12.2, tsb: -11.9 },
      { day: range.to, load: 60, ctl: 12.34, atl: 30.56, tsb: -9.9 },
    ],
    ctlDays: 42,
    atlDays: 7,
    ...overrides,
  });
}

async function mount(options: Parameters<typeof mountAnalysis>[0] = {}) {
  const view = await mountAnalysis(options);
  disposeTheme = view.disposeTheme;
  const region = await screen.findByRole('region', { name: 'Curva di forma' });
  return { ...view, region };
}

describe('intervallo e richiesta', () => {
  it('parte dagli ultimi 90 giorni (oggi UTC compreso) e chiede /load con date yyyy-MM-dd', async () => {
    const { api, region } = await mount();
    await within(region).findByRole('img', { name: /^Curva di forma dal/ });
    const calls = api.to('GET /load');
    expect(calls).toHaveLength(1);
    expect(queryOf(calls[0]!)).toEqual({ from: addDaysIso(today, -89), to: today });
    expect(within(region).getByRole('button', { name: 'Ultimi 90 giorni' })).toHaveAttribute('aria-pressed', 'true');
  });

  it.each([
    ['Ultimi 30 giorni', 30],
    ['Ultimi 180 giorni', 180],
  ])('il preimpostato «%s» cambia l\'intervallo e rilegge', async (name, days) => {
    const user = userEvent.setup();
    const { api, region } = await mount();
    await within(region).findByRole('img', { name: /^Curva di forma dal/ });
    await user.click(within(region).getByRole('button', { name: name }));
    await waitFor(() => expect(api.to('GET /load')).toHaveLength(2));
    expect(queryOf(api.to('GET /load')[1]!)).toEqual({ from: addDaysIso(today, -(days - 1)), to: today });
    expect(within(region).getByRole('button', { name })).toHaveAttribute('aria-pressed', 'true');
  });

  it('personalizzato: due date UTC, validate prima di chiamare (invertito, futuro, oltre 1830 giorni, mancanti)', async () => {
    const user = userEvent.setup();
    const { api, region } = await mount();
    await within(region).findByRole('img', { name: /^Curva di forma dal/ });
    await user.click(within(region).getByRole('button', { name: 'Intervallo personalizzato' }));
    const from = within(region).getByLabelText('Dal');
    const to = within(region).getByLabelText('Al');
    expect(from).toHaveAttribute('type', 'date');
    expect(to).toHaveAttribute('max', today);
    const apply = within(region).getByRole('button', { name: 'Applica' });
    const calls = () => api.to('GET /load').length;
    const before = calls();

    // Mancanti.
    await user.clear(from);
    await user.clear(to);
    await user.click(apply);
    expect(within(region).getAllByText('Inserisci la data.')).toHaveLength(2);
    expect(from).toHaveAttribute('aria-invalid', 'true');

    // Invertito.
    await user.type(from, '2026-12-05');
    await user.type(to, '2026-12-01');
    await user.click(apply);
    expect(await within(region).findByText('La data iniziale non può seguire quella finale.')).toBeInTheDocument();

    // Nel futuro (oggi è il giorno UTC).
    await user.clear(to);
    await user.type(to, addDaysIso(today, 1));
    await user.click(apply);
    expect(within(region).getByText('La data finale non può essere nel futuro (oggi, in UTC).')).toBeInTheDocument();

    // Oltre 1830 giorni.
    await user.clear(from);
    await user.type(from, addDaysIso(today, -1830));
    await user.clear(to);
    await user.type(to, today);
    await user.click(apply);
    expect(within(region).getByText('L\'intervallo è troppo ampio: al massimo 1830 giorni.')).toBeInTheDocument();
    expect(calls()).toBe(before);

    // Esattamente 1830 giorni: accettato.
    await user.clear(from);
    await user.type(from, addDaysIso(today, -1829));
    await user.click(apply);
    await waitFor(() => expect(calls()).toBe(before + 1));
    expect(queryOf(api.to('GET /load').at(-1)!)).toEqual({ from: addDaysIso(today, -1829), to: today });
    expect(within(region).queryByText(/troppo ampio/)).not.toBeInTheDocument();
  });
});

describe('valori, grafico e alternativa testuale', () => {
  it('mostra la sintesi dei valori finali, le costanti usate e il grafico con nome e descrizione', async () => {
    const { region } = await mount({ handlers: { 'GET /load': (call) => json(knownLoad({ from: queryOf(call).from!, to: queryOf(call).to! })) } });
    const status = await within(region).findByText(/forma \(CTL\) 12,3/);
    expect(status).toHaveTextContent('forma (CTL) 12,3, fatica (ATL) 30,6, freschezza (TSB) -9,9');
    expect(status.closest('[aria-live="polite"]')).not.toBeNull();
    expect(within(region).getByText('Costanti usate: CTL 42 giorni, ATL 7 giorni.')).toBeInTheDocument();
    const chart = within(region).getByRole('img', { name: /^Curva di forma dal .* al .*: CTL, ATL e TSB giorno per giorno/ });
    expect(chart).toHaveAccessibleDescription(/tabella/i);
    // Legenda testuale delle tre serie, non solo colori.
    for (const name of ['CTL (forma)', 'ATL (fatica)', 'TSB (freschezza)']) expect(within(region).getAllByText(name).length).toBeGreaterThan(0);
  });

  it('la tabella equivalente è consultabile (disclosure con aria-expanded) e riporta tutti i giorni con i valori esatti', async () => {
    const user = userEvent.setup();
    const { region } = await mount({ handlers: { 'GET /load': (call) => json(knownLoad({ from: queryOf(call).from!, to: queryOf(call).to! })) } });
    await within(region).findByRole('img', { name: /^Curva di forma dal/ });
    expect(within(region).queryByRole('table')).not.toBeInTheDocument();
    const toggle = within(region).getByRole('button', { name: 'Mostra la tabella dei valori' });
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    await user.click(toggle);
    expect(toggle).toHaveAccessibleName('Nascondi la tabella dei valori');
    expect(toggle).toHaveAttribute('aria-expanded', 'true');
    const table = within(region).getByRole('table', { name: 'Valori della curva di forma' });
    const headers = within(table).getAllByRole('columnheader').map((h) => h.textContent);
    expect(headers).toEqual(['Giorno', 'Carico (TSS)', 'CTL', 'ATL', 'TSB']);
    const rows = within(table).getAllByRole('row').slice(1);
    expect(rows).toHaveLength(3);
    const last = within(rows[2]!).getAllByRole('cell').map((c) => c.textContent);
    expect(last).toEqual(['60', '12,3', '30,6', '-9,9']);
    // Il contenitore con scorrimento interno è raggiungibile con la tastiera e ha un nome.
    expect(table.closest('[tabindex="0"]')).toHaveAccessibleName('Valori della curva di forma');
    await user.click(toggle);
    expect(within(region).queryByRole('table')).not.toBeInTheDocument();
  });

  it('spiega i numeri: metodo, dati e limiti, costanti e partenza delle medie dai parametri della risposta', async () => {
    const user = userEvent.setup();
    const { region } = await mount({ handlers: { 'GET /load': (call) => json(knownLoad({ from: queryOf(call).from!, to: queryOf(call).to! })) } });
    await within(region).findByRole('img', { name: /^Curva di forma dal/ });
    await user.click(within(region).getByRole('button', { name: 'Come si calcola: CTL, ATL e TSB' }));
    const panel = within(region).getByRole('region', { name: 'Spiegazione: CTL, ATL e TSB' });
    expect(within(panel).getByText('Costante CTL: 42 giorni')).toBeInTheDocument();
    expect(within(panel).getByText('Costante ATL: 7 giorni')).toBeInTheDocument();
    expect(within(panel).getByText(/Le medie partono dal/)).toBeInTheDocument();
    expect(within(panel).getByText("Versione dell'algoritmo: 1")).toBeInTheDocument();
  });

  it('con 1830 giorni la tabella non è nel DOM finché non si apre e il grafico non crea un elemento per punto', async () => {
    const user = userEvent.setup();
    const { region } = await mount({
      handlers: {
        'GET /load': (call) => {
          const { from, to } = queryOf(call);
          const days = daysBetween(addDaysIso(to!, -1829), to!).map((day, i) => ({ day, load: i % 4 === 0 ? 80 : 0, ctl: i / 100, atl: i / 50, tsb: -i / 80 }));
          return json(loadResponse({ from: from!, to: to! }, { days, seriesStart: days[0]!.day }));
        },
      },
    });
    await user.click(within(region).getByRole('button', { name: 'Intervallo personalizzato' }));
    await user.clear(within(region).getByLabelText('Dal'));
    await user.type(within(region).getByLabelText('Dal'), addDaysIso(today, -1829));
    await user.click(within(region).getByRole('button', { name: 'Applica' }));
    await within(region).findByRole('img', { name: /^Curva di forma dal/ });
    expect(within(region).queryAllByRole('row')).toHaveLength(0);
    expect(region.querySelectorAll('.recharts-line-dot')).toHaveLength(0);
    expect(region.querySelectorAll('*').length).toBeLessThan(400);
    await user.click(within(region).getByRole('button', { name: 'Mostra la tabella dei valori' }));
    expect(within(region).getAllByRole('row')).toHaveLength(1831);
  });
});

describe('stati', () => {
  it('mostra il caricamento con role="status" e poi il contenuto', async () => {
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    const { region } = await mount({
      handlers: {
        'GET /load': async (call) => {
          await gate;
          return json(knownLoad({ from: queryOf(call).from!, to: queryOf(call).to! }));
        },
      },
    });
    expect(within(region).getByText('Caricamento della curva di forma…').closest('[role="status"]')).not.toBeNull();
    release();
    await within(region).findByRole('img', { name: /^Curva di forma dal/ });
    expect(within(region).queryByText('Caricamento della curva di forma…')).not.toBeInTheDocument();
  });

  it('senza carico registrato fino alla data finale: stato vuoto con testo da codice, niente grafico', async () => {
    const { region } = await mount({
      handlers: { 'GET /load': (call) => json(loadResponse({ from: queryOf(call).from!, to: queryOf(call).to! }, { seriesStart: null, days: [] })) },
    });
    expect(await within(region).findByText(/Nessun carico registrato fino al/)).toBeInTheDocument();
    expect(within(region).queryByRole('img')).not.toBeInTheDocument();
  });

  it.each([
    ['range-too-large', 'L\'intervallo è troppo ampio: al massimo 1830 giorni. Scegline uno più breve.'],
    ['invalid-range', 'L\'intervallo non è valido: la data iniziale non può seguire quella finale e la data finale non può essere nel futuro (oggi, in UTC).'],
    ['invalid-query', 'Le date richieste non sono valide. Scegli di nuovo l\'intervallo.'],
  ])('errore %s del servizio: testo da codice, senza testo del server', async (code, text) => {
    const { region } = await mount({ handlers: { 'GET /load': () => problem(code, 400) } });
    expect(await within(region).findByRole('alert')).toHaveTextContent(text);
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
    // Gli altri intervalli si possono ancora scegliere e le altre sezioni restano.
    expect(within(region).getByRole('button', { name: 'Ultimi 30 giorni' })).toBeEnabled();
    expect(screen.getByRole('region', { name: 'Record personali' })).toBeInTheDocument();
  });

  it('un errore 500 ha «Riprova»: la sezione si riprende e le altre non sono toccate', async () => {
    const user = userEvent.setup();
    let fail = true;
    const { region } = await mount({
      handlers: {
        'GET /load': (call) => (fail ? problem('internal-error', 500) : json(knownLoad({ from: queryOf(call).from!, to: queryOf(call).to! }))),
      },
    });
    expect(await within(region).findByRole('alert')).toHaveTextContent('Il servizio non risponde in questo momento. Riprova tra poco.');
    expect(await screen.findByRole('table', { name: 'Record: Corsa' })).toBeInTheDocument();
    fail = false;
    await user.click(within(region).getByRole('button', { name: 'Riprova' }));
    await within(region).findByRole('img', { name: /^Curva di forma dal/ });
    expect(within(region).queryByRole('alert')).not.toBeInTheDocument();
  });

  it('con recomputing=true segnala «dati in aggiornamento» nell\'avviso della pagina', async () => {
    await mount({
      handlers: { 'GET /load': (call) => json(knownLoad({ from: queryOf(call).from!, to: queryOf(call).to! }, { recomputing: true })) },
    });
    expect(await screen.findByText(/Dati in aggiornamento/)).toBeInTheDocument();
  });

  it('in inglese i testi vengono dalle traduzioni', async () => {
    const user = userEvent.setup();
    const { region } = await mount({ handlers: { 'GET /load': (call) => json(knownLoad({ from: queryOf(call).from!, to: queryOf(call).to! })) } });
    await within(region).findByRole('img', { name: /^Curva di forma dal/ });
    await i18n.changeLanguage('en');
    const english = await screen.findByRole('region', { name: 'Fitness curve' });
    expect(within(english).getByRole('img', { name: /^Fitness curve from .* to .*: CTL, ATL and TSB day by day/ })).toBeInTheDocument();
    expect(within(english).getByText('Constants used: CTL 42 days, ATL 7 days.')).toBeInTheDocument();
    await user.click(within(english).getByRole('button', { name: 'Show the table of values' }));
    expect(within(english).getByRole('table', { name: 'Fitness curve values' })).toBeInTheDocument();
  });
});
