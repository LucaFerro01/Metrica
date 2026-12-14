import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { i18n } from '@/shared/i18n';
import {
  addDaysIso,
  json,
  problem,
  queryOf,
  SERVER_DETAIL,
  SERVER_TITLE,
  todayUtc,
  totals,
  type Call,
  type SummariesResponse,
} from '@/test/fakeAnalyticsApi';
import { mountAnalysis } from '@/test/mountAnalysis';
import { resetPersistedPreferences } from '@/test/resetPreferences';

// Riepiloghi settimanali e mensili (T18; REQ-016, AC-015): tabella con volume, tempo in movimento, dislivello e carico, totali e per
// sport, periodi che sporgono indicati, periodi vuoti inclusi, grafico a barre opzionale con la tabella come alternativa.

let disposeTheme: (() => void) | undefined;

beforeEach(() => resetPersistedPreferences());
afterEach(() => {
  disposeTheme?.();
  disposeTheme = undefined;
  resetPersistedPreferences();
});

const today = todayUtc();

const RUN_1 = totals({ distanceMeters: 10_000, movingSeconds: 3000, elevationGainMeters: 50, tss: 70, activityCount: 1 });
const RIDE_1 = totals({ distanceMeters: 20_000, movingSeconds: 6000, elevationGainMeters: 200, tss: 50, activityCount: 1 });
const RUN_3 = totals({ distanceMeters: 42_200, movingSeconds: 12_600, elevationGainMeters: 400, tss: 210, activityCount: 3 });

/** Tre settimane note: la prima e l'ultima sporgono dall'intervallo, quella in mezzo è vuota. Totali: 72.200 m, 21.600 s, 650 m, 330. */
function knownWeeks(period: 'week' | 'month' = 'week', overrides: Partial<SummariesResponse> = {}): SummariesResponse {
  return {
    period,
    from: '2026-11-25',
    to: '2026-12-10',
    method: 'calendar-summaries-utc',
    periods: [
      {
        start: '2026-11-23',
        end: '2026-11-29',
        total: totals({ distanceMeters: 30_000, movingSeconds: 9000, elevationGainMeters: 250, tss: 120, activityCount: 2 }),
        bySport: [
          { sport: 'run', totals: RUN_1 },
          { sport: 'ride', totals: RIDE_1 },
        ],
      },
      { start: '2026-11-30', end: '2026-12-06', total: totals(), bySport: [] },
      { start: '2026-12-07', end: '2026-12-13', total: RUN_3, bySport: [{ sport: 'run', totals: RUN_3 }] },
    ],
    total: totals({ distanceMeters: 72_200, movingSeconds: 21_600, elevationGainMeters: 650, tss: 330, activityCount: 5 }),
    bySport: [
      { sport: 'run', totals: totals({ distanceMeters: 52_200, movingSeconds: 15_600, elevationGainMeters: 450, tss: 280, activityCount: 4 }) },
      { sport: 'ride', totals: RIDE_1 },
    ],
    algorithmVersion: 1,
    recomputing: false,
    ...overrides,
  };
}

async function mount(response: SummariesResponse | ((call: Call) => Response) = knownWeeks()) {
  const view = await mountAnalysis({
    handlers: { 'GET /summaries': (call) => (typeof response === 'function' ? response(call) : json({ ...response, period: queryOf(call).period === 'month' ? 'month' : 'week' })) },
  });
  disposeTheme = view.disposeTheme;
  const region = await screen.findByRole('region', { name: 'Riepiloghi' });
  return { ...view, region };
}

function cellsOf(row: HTMLElement) {
  return within(row).getAllByRole('cell').map((cell) => (cell.textContent ?? '').replace(/\u00a0/g, ' '));
}

describe('richiesta e intervallo', () => {
  it('parte da settimane e dagli ultimi 90 giorni; cambiando periodo o intervallo rilegge con i parametri giusti', async () => {
    const user = userEvent.setup();
    const { api, region } = await mount();
    await within(region).findByRole('table', { name: 'Riepiloghi per settimana' });
    expect(queryOf(api.to('GET /summaries')[0]!)).toEqual({ period: 'week', from: addDaysIso(today, -89), to: today });

    await user.selectOptions(within(region).getByLabelText('Periodo'), 'month');
    await within(region).findByRole('table', { name: 'Riepiloghi per mese' });
    expect(queryOf(api.to('GET /summaries').at(-1)!)).toEqual({ period: 'month', from: addDaysIso(today, -89), to: today });

    await user.click(within(region).getByRole('button', { name: 'Ultimi 365 giorni' }));
    await waitFor(() => expect(queryOf(api.to('GET /summaries').at(-1)!)).toEqual({ period: 'month', from: addDaysIso(today, -364), to: today }));
  });

  it('l\'intervallo personalizzato è validato come nella curva di forma (invertito, oltre 1830 giorni)', async () => {
    const user = userEvent.setup();
    const { api, region } = await mount();
    await within(region).findByRole('table', { name: 'Riepiloghi per settimana' });
    const before = api.to('GET /summaries').length;
    await user.click(within(region).getByRole('button', { name: 'Intervallo personalizzato' }));
    await user.clear(within(region).getByLabelText('Dal'));
    await user.type(within(region).getByLabelText('Dal'), '2026-12-05');
    await user.clear(within(region).getByLabelText('Al'));
    await user.type(within(region).getByLabelText('Al'), '2026-12-01');
    await user.click(within(region).getByRole('button', { name: 'Applica' }));
    expect(within(region).getByText('La data iniziale non può seguire quella finale.')).toBeInTheDocument();
    expect(api.to('GET /summaries')).toHaveLength(before);
  });
});

describe('tabella dei riepiloghi', () => {
  it('mostra volume, tempo in movimento, dislivello e carico per periodo, con il periodo vuoto e il totale', async () => {
    const { region } = await mount();
    const table = await within(region).findByRole('table', { name: 'Riepiloghi per settimana' });
    const headers = within(table).getAllByRole('columnheader').map((h) => h.textContent);
    expect(headers).toEqual(['Periodo', 'Attività', 'Distanza', 'Tempo in movimento', 'Dislivello', 'Carico (TSS)']);
    const body = within(table).getAllByRole('row').slice(1);
    expect(body).toHaveLength(4); // tre settimane + totale
    expect(cellsOf(body[0]!)).toEqual(['2', '30,00 km', '2:30:00', '250 m', '120']);
    expect(cellsOf(body[1]!)).toEqual(['0', '0 m', '0:00', '0 m', '0']);
    expect(cellsOf(body[2]!)).toEqual(['3', '42,20 km', '3:30:00', '400 m', '210']);
    expect(cellsOf(body[3]!)).toEqual(['5', '72,20 km', '6:00:00', '650 m', '330']);
    expect(within(body[3]!).getByRole('rowheader')).toHaveTextContent('Totale');
  });

  it('segna come parziali i periodi che sporgono dall\'intervallo e spiega cosa vuol dire', async () => {
    const { region } = await mount();
    const table = await within(region).findByRole('table', { name: 'Riepiloghi per settimana' });
    const body = within(table).getAllByRole('row').slice(1);
    expect(within(body[0]!).getByRole('rowheader')).toHaveTextContent('23 nov 2026 – 29 nov 2026');
    expect(within(body[0]!).getByText('Parziale')).toBeInTheDocument();
    expect(within(body[1]!).queryByText('Parziale')).not.toBeInTheDocument();
    expect(within(body[2]!).getByText('Parziale')).toBeInTheDocument();
    expect(within(region).getByText(/«Parziale» indica un periodo che sporge dall'intervallo scelto/)).toBeInTheDocument();
  });

  it('i totali per sport dell\'intero intervallo sono in una tabella a parte, con i nomi degli sport', async () => {
    const { region } = await mount();
    const table = await within(region).findByRole('table', { name: 'Totali per sport nell\'intervallo' });
    const rows = within(table).getAllByRole('row').slice(1);
    expect(rows.map((row) => within(row).getByRole('rowheader').textContent)).toEqual(['Corsa', 'Bici']);
    expect(cellsOf(rows[0]!)).toEqual(['4', '52,20 km', '4:20:00', '450 m', '280']);
    expect(cellsOf(rows[1]!)).toEqual(['1', '20,00 km', '1:40:00', '200 m', '50']);
  });

  it('il filtro per sport mostra i valori dello sport in ogni periodo (zeri dove manca)', async () => {
    const user = userEvent.setup();
    const { region } = await mount();
    const table = await within(region).findByRole('table', { name: 'Riepiloghi per settimana' });
    await user.selectOptions(within(region).getByLabelText('Sport'), 'ride');
    const body = within(table).getAllByRole('row').slice(1);
    expect(cellsOf(body[0]!)).toEqual(['1', '20,00 km', '1:40:00', '200 m', '50']);
    expect(cellsOf(body[2]!)).toEqual(['0', '0 m', '0:00', '0 m', '0']);
    expect(cellsOf(body[3]!)).toEqual(['1', '20,00 km', '1:40:00', '200 m', '50']);
  });

  it('spiega i numeri con il metodo e il periodo scelto', async () => {
    const user = userEvent.setup();
    const { region } = await mount();
    await within(region).findByRole('table', { name: 'Riepiloghi per settimana' });
    await user.click(within(region).getByRole('button', { name: 'Come si calcola: Riepiloghi' }));
    const panel = within(region).getByRole('region', { name: 'Spiegazione: Riepiloghi' });
    expect(within(panel).getByText(/lunedì-domenica/i)).toBeInTheDocument();
    expect(within(panel).getByText("Versione dell'algoritmo: 1")).toBeInTheDocument();
  });
});

describe('grafico a barre opzionale', () => {
  it('di default mostra il carico, con nome e descrizione che rimandano alla tabella; si cambia o si toglie', async () => {
    const user = userEvent.setup();
    const { region } = await mount();
    await within(region).findByRole('table', { name: 'Riepiloghi per settimana' });
    const chart = await within(region).findByRole('img', { name: /^Grafico a barre del carico per settimana, dal .* al .*\./ });
    expect(chart).toHaveAccessibleDescription(/nella tabella dei riepiloghi/);
    await user.selectOptions(within(region).getByLabelText('Grafico'), 'distance');
    expect(await within(region).findByRole('img', { name: /^Grafico a barre della distanza per settimana/ })).toBeInTheDocument();
    await user.selectOptions(within(region).getByLabelText('Grafico'), 'none');
    expect(within(region).queryByRole('img')).not.toBeInTheDocument();
    expect(within(region).getByRole('table', { name: 'Riepiloghi per settimana' })).toBeInTheDocument();
  });
});

describe('stati', () => {
  it('senza attività nell\'intervallo mostra lo stato vuoto da codice', async () => {
    const { region } = await mount(
      knownWeeks('week', { periods: [{ start: '2026-11-30', end: '2026-12-06', total: totals(), bySport: [] }], total: totals(), bySport: [] }),
    );
    expect(await within(region).findByText('Nessuna attività nell\'intervallo scelto.')).toBeInTheDocument();
    expect(within(region).queryByRole('table', { name: 'Riepiloghi per settimana' })).not.toBeInTheDocument();
  });

  it('mostra il caricamento e poi la tabella', async () => {
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    const view = await mountAnalysis({
      handlers: {
        'GET /summaries': async () => {
          await gate;
          return json(knownWeeks());
        },
      },
    });
    disposeTheme = view.disposeTheme;
    const region = await screen.findByRole('region', { name: 'Riepiloghi' });
    expect(within(region).getByText('Caricamento dei riepiloghi…').closest('[role="status"]')).not.toBeNull();
    release();
    await within(region).findByRole('table', { name: 'Riepiloghi per settimana' });
  });

  it.each([
    ['range-too-large', 400, 'L\'intervallo è troppo ampio'],
    ['invalid-range', 400, 'L\'intervallo non è valido'],
    ['internal-error', 500, 'Il servizio non risponde in questo momento.'],
  ])('errore %s: testo da codice, nessun testo del server e le altre sezioni restano', async (code, status, text) => {
    const { region } = await mount(() => problem(code, status));
    expect(await within(region).findByRole('alert')).toHaveTextContent(text);
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
    expect(screen.getByRole('region', { name: 'Curva di forma' })).toBeInTheDocument();
  });

  it('con recomputing=true segnala «dati in aggiornamento»', async () => {
    await mount(knownWeeks('week', { recomputing: true }));
    expect(await screen.findByText(/Dati in aggiornamento/)).toBeInTheDocument();
  });

  it('un corpo di risposta inatteso dà il testo generico, senza cadere', async () => {
    const { region } = await mount(() => json({ qualcosa: 1 }));
    expect(await within(region).findByRole('alert')).toHaveTextContent('Risposta inattesa dal server. Riprova.');
  });

  it('in inglese i testi vengono dalle traduzioni', async () => {
    const { region } = await mount();
    await within(region).findByRole('table', { name: 'Riepiloghi per settimana' });
    await i18n.changeLanguage('en');
    const english = await screen.findByRole('region', { name: 'Summaries' });
    const table = within(english).getByRole('table', { name: 'Summaries by week' });
    expect(within(table).getAllByRole('columnheader').map((h) => h.textContent)).toEqual(['Period', 'Activities', 'Distance', 'Moving time', 'Elevation gain', 'Load (TSS)']);
    expect(within(table).getAllByText('Partial').length).toBe(2);
  });
});
