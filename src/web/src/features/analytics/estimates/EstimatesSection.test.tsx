import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { i18n } from '@/shared/i18n';
import {
  addDaysIso,
  entry,
  estimatesResponse,
  json,
  problem,
  queryOf,
  SERVER_DETAIL,
  SERVER_TITLE,
  todayUtc,
  uuid,
  type EstimatesResponse,
} from '@/test/fakeAnalyticsApi';
import { mountAnalysis } from '@/test/mountAnalysis';
import { resetPersistedPreferences } from '@/test/resetPreferences';

// Stime di VO2max, FTP e TDEE (T18; REQ-018, AC-017): valore, confidenza, dati usati, limiti e avvertenza di indicatività SEMPRE
// visibile; con dati insufficienti la stima è assente e dice perché, da codice. Nessun valore del profilo compare nelle stime.

let disposeTheme: (() => void) | undefined;

beforeEach(() => resetPersistedPreferences());
afterEach(() => {
  disposeTheme?.();
  disposeTheme = undefined;
  resetPersistedPreferences();
});

const today = todayUtc();
const DISCLAIMER = 'Stima indicativa: non è un consiglio medico né un test di laboratorio.';

async function mount(build: (range: { from: string; to: string }) => EstimatesResponse = (range) => estimatesResponse(range), values?: Parameters<typeof mountAnalysis>[0]) {
  const view = await mountAnalysis({
    ...values,
    handlers: { 'GET /estimates': (call) => json(build({ from: queryOf(call).from!, to: queryOf(call).to! })) },
  });
  disposeTheme = view.disposeTheme;
  return { ...view, region: await screen.findByRole('region', { name: 'Stime fisiologiche' }) };
}

describe('richiesta', () => {
  it('parte dagli ultimi 30 giorni (oggi UTC compreso) e cambia con gli intervalli preimpostati', async () => {
    const user = userEvent.setup();
    const { api, region } = await mount();
    await within(region).findByRole('article', { name: 'VO2max' });
    expect(queryOf(api.to('GET /estimates')[0]!)).toEqual({ from: addDaysIso(today, -29), to: today });
    expect(within(region).getByRole('button', { name: 'Ultimi 30 giorni' })).toHaveAttribute('aria-pressed', 'true');
    await user.click(within(region).getByRole('button', { name: 'Ultimi 90 giorni' }));
    await waitFor(() => expect(queryOf(api.to('GET /estimates').at(-1)!)).toEqual({ from: addDaysIso(today, -89), to: today }));
  });
});

describe('VO2max', () => {
  it('mostra l\'ultimo valore con unità e confidenza, l\'avvertenza visibile e il grafico con la tabella equivalente', async () => {
    const user = userEvent.setup();
    const { region } = await mount();
    const card = await within(region).findByRole('article', { name: 'VO2max' });
    expect(within(card).getByRole('heading', { level: 3, name: 'VO2max' })).toBeInTheDocument();
    expect(within(card).getByText('52,3 ml/kg/min')).toBeInTheDocument();
    expect(within(card).getByText('Confidenza: media')).toBeInTheDocument();
    expect(within(card).getByText(DISCLAIMER)).toBeVisible();
    expect(within(card).getByRole('img', { name: /^Andamento del VO2max dal .* al .*\./ })).toBeInTheDocument();

    await user.click(within(card).getByRole('button', { name: 'Mostra la tabella dei valori' }));
    const table = within(card).getByRole('table', { name: 'Valori dell\'andamento del VO2max' });
    expect(within(table).getAllByRole('columnheader').map((h) => h.textContent)).toEqual([
      'Giorno',
      'Campione (ml/kg/min)',
      'Valore a 28 giorni (ml/kg/min)',
      'Campioni nella finestra',
      'Metodo',
    ]);
    const rows = within(table).getAllByRole('row').slice(1);
    expect(rows).toHaveLength(3);
    expect(within(rows[2]!).getAllByRole('cell').map((c) => c.textContent)).toEqual(['52,6', '52,3', '3', 'Corsa (ACSM, FC di riserva)']);
  });

  it('senza dati sufficienti la stima è assente e dice perché, da codice', async () => {
    const { region } = await mount((range) =>
      estimatesResponse(range, {
        vo2max: { ...estimatesResponse(range).vo2max, omittedReason: 'insufficient-data', latest: null, confidence: null, points: [], dataUsed: [], limits: [] },
      }),
    );
    const card = await within(region).findByRole('article', { name: 'VO2max' });
    expect(within(card).getByText('Stima non disponibile: dati insufficienti. Servono più attività con i dati necessari.')).toBeInTheDocument();
    expect(within(card).queryByRole('img')).not.toBeInTheDocument();
    expect(within(card).queryByText(/ml\/kg\/min/)).not.toBeInTheDocument();
  });

  it('spiega il numero: metodo, dati usati e limiti dai codici, con le fonti', async () => {
    const user = userEvent.setup();
    const { region } = await mount();
    const card = await within(region).findByRole('article', { name: 'VO2max' });
    await user.click(within(card).getByRole('button', { name: 'Come si calcola: VO2max' }));
    const panel = within(card).getByRole('region', { name: 'Spiegazione: VO2max' });
    expect(within(panel).getByText(/finestra mobile di 28 giorni/i)).toBeInTheDocument();
    expect(within(panel).getByText('Campioni di VO2max: 3')).toBeInTheDocument();
    expect(within(panel).getByText('Campioni nella finestra dell\'ultimo punto: 3')).toBeInTheDocument();
    expect(within(panel).getByText(/Manca la pendenza/)).toBeInTheDocument();
    expect(within(panel).getByText(/riserva di FC/)).toBeInTheDocument();
  });
});

describe('FTP', () => {
  it('mostra la stima, il miglior sforzo di origine con data e collegamento, la confidenza e l\'avvertenza', async () => {
    const { region } = await mount();
    const card = await within(region).findByRole('article', { name: 'FTP stimata' });
    expect(within(card).getByText('286 W')).toBeInTheDocument();
    expect(within(card).getByText('Miglior sforzo di 20 minuti: 301 W, il 2 nov 2026')).toBeInTheDocument();
    expect(within(card).getByText('Sforzi considerati: 4 (3 vicini al migliore)')).toBeInTheDocument();
    expect(within(card).getByText('Confidenza: alta')).toBeInTheDocument();
    expect(within(card).getByText(DISCLAIMER)).toBeVisible();
    expect(within(card).getByRole('link', { name: 'Vedi attività: miglior sforzo di 20 minuti' })).toHaveAttribute('href', `/activities/${uuid(503)}`);
  });

  it.each([
    ['insufficient-data', 'Stima non disponibile: dati insufficienti. Servono più attività con i dati necessari.'],
    ['missing-threshold', 'Stima non disponibile: mancano dati del profilo. Aggiungili nel profilo.'],
    ['invalid-threshold', 'Stima non disponibile: i dati del profilo non sono utilizzabili.'],
    ['motivo-nuovo', 'Stima non disponibile.'],
  ])('assente con il motivo %s: testo da codice', async (reason, text) => {
    const { region } = await mount((range) =>
      estimatesResponse(range, {
        ftp: { ...estimatesResponse(range).ftp, omittedReason: reason, watts: null, best20MinWatts: null, sourceActivityId: null, sourceDay: null, effortCount: null, nearBestCount: null, confidence: null, dataUsed: [], limits: [] },
      }),
    );
    const card = await within(region).findByRole('article', { name: 'FTP stimata' });
    expect(within(card).getByText(text)).toBeInTheDocument();
    expect(within(card).queryByRole('link')).not.toBeInTheDocument();
    expect(card).not.toHaveTextContent('motivo-nuovo');
  });

  it('spiega il numero con dati usati e limiti dell\'API', async () => {
    const user = userEvent.setup();
    const { region } = await mount();
    const card = await within(region).findByRole('article', { name: 'FTP stimata' });
    await user.click(within(card).getByRole('button', { name: 'Come si calcola: FTP stimata' }));
    const panel = within(card).getByRole('region', { name: 'Spiegazione: FTP stimata' });
    expect(within(panel).getByText('Finestra considerata: 90 giorni')).toBeInTheDocument();
    expect(within(panel).getByText('Età del miglior sforzo: 12 giorni')).toBeInTheDocument();
    expect(within(panel).getByText(/Un 20 minuti da allenamento può non essere massimale/)).toBeInTheDocument();
  });
});

describe('TDEE', () => {
  it('mostra la media del periodo in kJ (e kcal), i giorni calcolati e omessi, la confidenza più bassa e l\'avvertenza', async () => {
    const { region } = await mount();
    const card = await within(region).findByRole('article', { name: 'Dispendio energetico giornaliero (TDEE)' });
    expect(within(card).getByText('8500 kJ al giorno (2032 kcal)')).toBeInTheDocument();
    expect(within(card).getByText('Giorni calcolati: 2; giorni non calcolabili: 1')).toBeInTheDocument();
    expect(within(card).getByText('Confidenza: bassa')).toBeInTheDocument();
    expect(within(card).getByText(DISCLAIMER)).toBeVisible();
  });

  it('la tabella dei giorni riporta totale, metabolismo basale ed energia delle attività', async () => {
    const user = userEvent.setup();
    const { region } = await mount();
    const card = await within(region).findByRole('article', { name: 'Dispendio energetico giornaliero (TDEE)' });
    await user.click(within(card).getByRole('button', { name: 'Mostra la tabella dei valori' }));
    const table = within(card).getByRole('table', { name: 'Valori giornalieri del TDEE' });
    expect(within(table).getAllByRole('columnheader').map((h) => h.textContent)).toEqual(['Giorno', 'Totale (kJ)', 'Metabolismo basale (kJ)', 'Attività (kJ)', 'Confidenza']);
    const rows = within(table).getAllByRole('row').slice(1);
    expect(within(rows[0]!).getAllByRole('cell').map((c) => c.textContent)).toEqual(['9000', '7500', '1500', 'media']);
    expect(within(rows[1]!).getAllByRole('cell').map((c) => c.textContent)).toEqual(['8000', '7500', '500', 'bassa']);
  });

  it('senza profilo completo: assente con il motivo, senza numeri', async () => {
    const { region } = await mount((range) =>
      estimatesResponse(range, { tdee: { ...estimatesResponse(range).tdee, omittedReason: 'missing-threshold', days: [], omittedDays: 30 } }),
    );
    const card = await within(region).findByRole('article', { name: 'Dispendio energetico giornaliero (TDEE)' });
    expect(within(card).getByText('Stima non disponibile: mancano dati del profilo. Aggiungili nel profilo.')).toBeInTheDocument();
    expect(within(card).queryByText(/kJ al giorno/)).not.toBeInTheDocument();
  });

  it('spiega il numero (Mifflin-St Jeor, energia delle attività) e unisce i limiti dei giorni senza ripeterli', async () => {
    const user = userEvent.setup();
    const { region } = await mount();
    const card = await within(region).findByRole('article', { name: 'Dispendio energetico giornaliero (TDEE)' });
    await user.click(within(card).getByRole('button', { name: 'Come si calcola: Dispendio energetico giornaliero (TDEE)' }));
    const panel = within(card).getByRole('region', { name: 'Spiegazione: Dispendio energetico giornaliero (TDEE)' });
    expect(within(panel).getAllByText(/Mifflin/).length).toBeGreaterThan(0);
    expect(within(panel).getByText('Metabolismo basale: Mifflin-St Jeor')).toBeInTheDocument();
    expect(within(panel).getAllByText(/media sulla popolazione/)).toHaveLength(1);
    expect(within(panel).getAllByText(/errore ampio/i)).toHaveLength(1);
  });
});

describe('privacy e stati', () => {
  it('nessun valore del profilo (peso, altezza, età, sesso) compare nelle stime', async () => {
    const { region } = await mount(undefined, {
      values: [
        entry(1, 'weight', '2026-02-01', 71.3),
        entry(2, 'height', '2026-02-01', 178),
        entry(3, 'birth_date', '2026-02-01', '1988-03-09'),
        entry(4, 'sex', '2026-02-01', 'female'),
        entry(5, 'hr_max', '2026-02-01', 187),
      ],
    });
    await within(region).findByRole('article', { name: 'FTP stimata' });
    for (const secret of ['71,3', '178', '1988', 'female', 'donna', '187']) expect(region).not.toHaveTextContent(secret);
  });

  it('mostra il caricamento con role="status"', async () => {
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    const view = await mountAnalysis({
      handlers: {
        'GET /estimates': async (call) => {
          await gate;
          return json(estimatesResponse({ from: queryOf(call).from!, to: queryOf(call).to! }));
        },
      },
    });
    disposeTheme = view.disposeTheme;
    const region = await screen.findByRole('region', { name: 'Stime fisiologiche' });
    expect(within(region).getByText('Caricamento delle stime…').closest('[role="status"]')).not.toBeNull();
    // L'avvertenza di indicatività c'è anche prima dei dati: è nella descrizione della sezione.
    expect(within(region).getAllByText(/non è un consiglio medico né un test di laboratorio/).length).toBeGreaterThan(0);
    release();
    await within(region).findByRole('article', { name: 'FTP stimata' });
  });

  it.each([
    ['range-too-large', 400, 'L\'intervallo è troppo ampio'],
    ['invalid-query', 400, 'Le date richieste non sono valide'],
    ['internal-error', 500, 'Il servizio non risponde in questo momento.'],
  ])('errore %s: testo da codice, senza testo del server', async (code, status, text) => {
    const view = await mountAnalysis({ handlers: { 'GET /estimates': () => problem(code, status) } });
    disposeTheme = view.disposeTheme;
    const region = await screen.findByRole('region', { name: 'Stime fisiologiche' });
    expect(await within(region).findByRole('alert')).toHaveTextContent(text);
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
    expect(screen.getByRole('region', { name: 'Record personali' })).toBeInTheDocument();
  });

  it('con recomputing=true segnala «dati in aggiornamento»', async () => {
    await mount((range) => estimatesResponse(range, { recomputing: true }));
    expect(await screen.findByText(/Dati in aggiornamento/)).toBeInTheDocument();
  });

  it('in inglese i testi vengono dalle traduzioni', async () => {
    const { region } = await mount();
    await within(region).findByRole('article', { name: 'FTP stimata' });
    await i18n.changeLanguage('en');
    const english = await screen.findByRole('region', { name: 'Physiological estimates' });
    const ftp = within(english).getByRole('article', { name: 'Estimated FTP' });
    expect(within(ftp).getByText('Confidence: high')).toBeInTheDocument();
    expect(within(ftp).getByText('Indicative estimate: not medical advice and not a laboratory test.')).toBeInTheDocument();
    expect(within(english).getByText('8,500 kJ per day (2,032 kcal)')).toBeInTheDocument();
  });
});
