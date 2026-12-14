import { screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { i18n } from '@/shared/i18n';
import { json, problem, recordsResponse, SERVER_DETAIL, SERVER_TITLE, uuid } from '@/test/fakeAnalyticsApi';
import { mountAnalysis } from '@/test/mountAnalysis';
import { resetPersistedPreferences } from '@/test/resetPreferences';

// Record personali (T18; REQ-014, REQ-027): 13 voci raggruppate per sport, valore con unità, data e collegamento all'attività,
// oppure il motivo dell'assenza da codice.

let disposeTheme: (() => void) | undefined;

beforeEach(() => resetPersistedPreferences());
afterEach(() => {
  disposeTheme?.();
  disposeTheme = undefined;
  resetPersistedPreferences();
});

const KNOWN = {
  'run:1km': [215, '2026-10-04', uuid(501)],
  'run:marathon': [12_345, '2026-09-20', uuid(504)],
  'ride:5s': [910, '2026-09-12', uuid(502)],
  'ride:20min': [301, '2026-11-02', uuid(503)],
} as Parameters<typeof recordsResponse>[0];

async function mount(handler: () => Response = () => json(recordsResponse(KNOWN))) {
  const view = await mountAnalysis({ handlers: { 'GET /records': handler } });
  disposeTheme = view.disposeTheme;
  return { ...view, region: await screen.findByRole('region', { name: 'Record personali' }) };
}

describe('record raggruppati per sport', () => {
  it('mostra le 13 voci in tre gruppi (corsa, bici, nuoto) con h3 e una tabella ciascuno', async () => {
    const { region } = await mount();
    const run = await within(region).findByRole('article', { name: 'Corsa' });
    const ride = within(region).getByRole('article', { name: 'Bici' });
    const swim = within(region).getByRole('article', { name: 'Nuoto' });
    expect(within(run).getByRole('heading', { level: 3, name: 'Corsa' })).toBeInTheDocument();
    expect(within(run).getAllByRole('row').slice(1)).toHaveLength(5);
    expect(within(ride).getAllByRole('row').slice(1)).toHaveLength(5);
    expect(within(swim).getAllByRole('row').slice(1)).toHaveLength(3);
    expect(within(region).getAllByRole('row').filter((row) => within(row).queryByRole('rowheader'))).toHaveLength(13);
  });

  it('i tempi si leggono come durate e le potenze in watt, ciascuno con la data (nella lingua) e la finestra', async () => {
    const { region } = await mount();
    const run = await within(region).findByRole('table', { name: 'Record: Corsa' });
    const rows = within(run).getAllByRole('row').slice(1);
    expect(within(rows[0]!).getByRole('rowheader')).toHaveTextContent('1 km');
    expect(within(rows[0]!).getAllByRole('cell').slice(0, 2).map((c) => c.textContent)).toEqual(['3:35', '4 ott 2026']);
    expect(within(rows[4]!).getByRole('rowheader')).toHaveTextContent('Maratona');
    expect(within(rows[4]!).getAllByRole('cell').slice(0, 2).map((c) => c.textContent)).toEqual(['3:25:45', '20 set 2026']);
    const ride = within(region).getByRole('table', { name: 'Record: Bici' });
    const rideRows = within(ride).getAllByRole('row').slice(1);
    expect(within(rideRows[0]!).getByRole('rowheader')).toHaveTextContent('5 secondi');
    expect(within(rideRows[0]!).getAllByRole('cell').slice(0, 2).map((c) => (c.textContent ?? '').replace(/\u00a0/g, ' '))).toEqual(['910 W', '12 set 2026']);
    expect(within(rideRows[3]!).getAllByRole('cell').slice(0, 2).map((c) => (c.textContent ?? '').replace(/\u00a0/g, ' '))).toEqual(['301 W', '2 nov 2026']);
  });

  it('collega ogni record all\'attività con il percorso del dettaglio e un nome che dice quale record', async () => {
    const { region } = await mount();
    const link = await within(region).findByRole('link', { name: 'Vedi attività: 20 minuti (Bici)' });
    expect(link).toHaveAttribute('href', `/activities/${uuid(503)}`);
    expect(within(region).getByRole('link', { name: 'Vedi attività: 1 km (Corsa)' })).toHaveAttribute('href', `/activities/${uuid(501)}`);
    expect(within(region).getAllByRole('link')).toHaveLength(4);
  });

  it('una finestra senza dati dice perché, da codice, e non ha collegamento', async () => {
    const { region } = await mount();
    const swim = await within(region).findByRole('table', { name: 'Record: Nuoto' });
    const rows = within(swim).getAllByRole('row').slice(1);
    for (const row of rows) {
      expect(row).toHaveTextContent('Dati insufficienti per questo record.');
      expect(within(row).queryByRole('link')).not.toBeInTheDocument();
    }
  });

  it('un motivo sconosciuto dà il testo generico, mai il codice né il testo del server', async () => {
    const response = recordsResponse(KNOWN);
    response.items[2] = { ...response.items[2]!, omittedReason: 'motivo-nuovo-del-server' };
    const { region } = await mount(() => json(response));
    const run = await within(region).findByRole('table', { name: 'Record: Corsa' });
    expect(within(run).getByText('Record non disponibile.')).toBeInTheDocument();
    expect(region).not.toHaveTextContent('motivo-nuovo');
  });

  it('ogni gruppo ha la sua spiegazione (metodo, dati e limiti) costruita dai codici', async () => {
    const user = userEvent.setup();
    const { region } = await mount();
    const ride = await within(region).findByRole('article', { name: 'Bici' });
    await user.click(within(ride).getByRole('button', { name: 'Come si calcola: Bici' }));
    const panel = within(ride).getByRole('region', { name: 'Spiegazione: Bici' });
    expect(within(panel).getByText(/potenza media migliore/i)).toBeInTheDocument();
    expect(within(panel).getByText(/non attraversa pause/i)).toBeInTheDocument();
    const run = within(region).getByRole('article', { name: 'Corsa' });
    await user.click(within(run).getByRole('button', { name: 'Come si calcola: Corsa' }));
    expect(within(run).getByText(/miglior tempo/i)).toBeInTheDocument();
  });
});

describe('stati', () => {
  it('senza nessun record spiega come ottenerli e mostra comunque le finestre con il motivo', async () => {
    const { region } = await mount(() => json(recordsResponse({})));
    expect(await within(region).findByText(/Non ci sono ancora record/)).toBeInTheDocument();
    expect(within(region).getAllByText('Dati insufficienti per questo record.')).toHaveLength(13);
  });

  it('mostra il caricamento con role="status"', async () => {
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    const view = await mountAnalysis({
      handlers: {
        'GET /records': async () => {
          await gate;
          return json(recordsResponse(KNOWN));
        },
      },
    });
    disposeTheme = view.disposeTheme;
    const region = await screen.findByRole('region', { name: 'Record personali' });
    expect(within(region).getByText('Caricamento dei record…').closest('[role="status"]')).not.toBeNull();
    release();
    await within(region).findByRole('table', { name: 'Record: Corsa' });
  });

  it('un errore ha il testo da codice e «Riprova», senza toccare le altre sezioni', async () => {
    const user = userEvent.setup();
    let fail = true;
    const { region } = await mount(() => (fail ? problem('internal-error', 500) : json(recordsResponse(KNOWN))));
    expect(await within(region).findByRole('alert')).toHaveTextContent('Il servizio non risponde in questo momento. Riprova tra poco.');
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
    expect(await screen.findByRole('region', { name: 'Curva di forma' })).toBeInTheDocument();
    fail = false;
    await user.click(within(region).getByRole('button', { name: 'Riprova' }));
    await within(region).findByRole('table', { name: 'Record: Corsa' });
  });

  it('con recomputing=true segnala «dati in aggiornamento»', async () => {
    await mount(() => json(recordsResponse(KNOWN, { recomputing: true })));
    expect(await screen.findByText(/Dati in aggiornamento/)).toBeInTheDocument();
  });

  it('in inglese i testi vengono dalle traduzioni', async () => {
    const { region } = await mount();
    await within(region).findByRole('table', { name: 'Record: Corsa' });
    await i18n.changeLanguage('en');
    const english = await screen.findByRole('region', { name: 'Personal records' });
    const table = within(english).getByRole('table', { name: 'Records: Run' });
    expect(within(table).getByRole('rowheader', { name: 'Marathon' })).toBeInTheDocument();
    expect(within(english).getByRole('link', { name: 'View activity: 20 minutes (Ride)' })).toBeInTheDocument();
    expect(within(english).getAllByText('Not enough data for this record.')).toHaveLength(9);
  });
});
