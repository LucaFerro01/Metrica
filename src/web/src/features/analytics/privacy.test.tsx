import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { activityMetrics, entry, proposal } from '@/test/fakeAnalyticsApi';
import { DETAIL_ID, mountActivityDetail } from '@/test/mountActivityDetail';
import { mountAnalysis } from '@/test/mountAnalysis';
import { resetPersistedPreferences } from '@/test/resetPreferences';
import { storedKeys, storedText } from '@/test/storedText';

// Dati sulla salute (REQ-009, REQ-027): peso, altezza, età, sesso e frequenze non finiscono mai in localStorage, sessionStorage,
// indirizzo, query string, console né telemetria. Valori SINTETICI e riconoscibili: se compaiono fuori dalla pagina, il test fallisce.

// Valori scelti apposta, distinti dai numeri comuni della pagina.
const SECRETS = ['71.3', '71,3', '178', '1988-03-09', '187', '263', 'female'];
const SENTINEL_VALUES = [
  entry(1, 'weight', '2026-02-01', 71.3),
  entry(2, 'height', '2026-02-01', 178),
  entry(3, 'birth_date', '2026-02-01', '1988-03-09'),
  entry(4, 'sex', '2026-02-01', 'female'),
  entry(5, 'hr_max', '2026-02-01', 187),
  entry(6, 'ftp', '2026-02-01', 263),
];

let disposeTheme: (() => void) | undefined;

beforeEach(() => {
  resetPersistedPreferences();
});

afterEach(() => {
  disposeTheme?.();
  disposeTheme = undefined;
  resetPersistedPreferences();
});

function spyOnConsole() {
  return (['log', 'info', 'warn', 'error', 'debug', 'trace'] as const).map((method) => vi.spyOn(console, method).mockImplementation(() => undefined));
}

const CALENDAR_PARAMS = new Set(['from', 'to', 'period', 'aFrom', 'aTo', 'bFrom', 'bTo']);

/** Le richieste non hanno query, salvo le letture di analisi: solo date `yyyy-MM-dd` e il periodo `week|month`, mai dati del profilo. */
function expectOnlyCalendarQueries(calls: { method: string; path: string; search: string }[]) {
  for (const call of calls) {
    const label = `${call.method} ${call.path}`;
    const params = [...new URLSearchParams(call.search)];
    if (call.method !== 'GET') expect(params, label).toEqual([]);
    for (const [key, value] of params) {
      expect(CALENDAR_PARAMS.has(key), `${label}: parametro ${key}`).toBe(true);
      expect(value, `${label}: ${key}`).toMatch(/^(\d{4}-\d{2}-\d{2}|week|month)$/);
    }
  }
}

function consoleText(spies: ReturnType<typeof spyOnConsole>): string {
  return JSON.stringify(spies.flatMap((spy) => spy.mock.calls.map((args) => args.map((arg) => String(arg)))));
}

describe('nessun dato sulla salute fuori dalla pagina', () => {
  it('un percorso completo (aggiungi, correggi, cancella, conferma, zone, costanti) non scrive nulla in storage, indirizzo, console o richieste GET', async () => {
    const user = userEvent.setup();
    const consoleSpies = spyOnConsole();
    const beacon = vi.fn();
    Object.defineProperty(navigator, 'sendBeacon', { value: beacon, configurable: true });
    const { api, router, disposeTheme: dispose } = await mountAnalysis({
      values: SENTINEL_VALUES,
      proposals: [proposal(1, { value: 263 })],
    });
    disposeTheme = dispose;

    // Aggiunta di un peso.
    await user.click(screen.getByRole('button', { name: 'Aggiungi valore: Peso' }));
    await user.type(screen.getByLabelText('Valore (kg)'), '71,3');
    await user.click(within(screen.getByRole('group', { name: /^Valore: / })).getByRole('button', { name: 'Salva' }));
    await screen.findByText('Valore salvato.');

    // Correzione dell'altezza.
    const height = screen.getByRole('article', { name: 'Altezza' });
    await user.click(within(height).getByRole('button', { name: 'Correggi il valore del 1 feb 2026' }));
    const heightField = within(height).getByLabelText('Valore (cm)');
    await user.clear(heightField);
    await user.type(heightField, '178');
    await user.click(within(height).getByRole('button', { name: 'Salva' }));
    await within(height).findByText('Valore salvato.');

    // Cancellazione della FC massima.
    const maxHr = screen.getByRole('article', { name: 'Frequenza cardiaca massima' });
    await user.click(within(maxHr).getByRole('button', { name: 'Cancella il valore del 1 feb 2026' }));
    await user.click(within(maxHr).getByRole('button', { name: 'Sì, cancella' }));
    await within(maxHr).findByText('Valore cancellato.');

    // Conferma della proposta di FTP.
    await user.click(screen.getByRole('button', { name: 'Conferma la proposta: FTP (soglia di potenza)' }));
    await screen.findByText('Proposta confermata: la soglia vale da oggi.');

    // Zone: nuovi limiti di ritmo (4:46 /km = 286 s).
    await user.click(screen.getByRole('button', { name: 'Modifica i limiti: Ritmo in corsa' }));
    const group = screen.getByRole('group', { name: 'Limiti: Ritmo in corsa' });
    const first = within(group).getAllByRole('textbox')[0]!;
    await user.clear(first);
    await user.type(first, '5:46');
    await user.click(within(group).getByRole('button', { name: 'Salva i limiti' }));
    await screen.findByText('Limiti salvati: il tempo nelle zone si sta ricalcolando.');

    // Costanti di carico.
    const load = screen.getByRole('region', { name: 'Costanti di carico' });
    const ctl = within(load).getByLabelText('Costante CTL (giorni)');
    await waitFor(() => expect(ctl).toHaveValue('42'));
    await user.clear(ctl);
    await user.type(ctl, '60');
    await user.click(within(load).getByRole('button', { name: 'Salva' }));
    await screen.findByText(/Costanti salvate/);

    // Storage: solo le preferenze di tema e lingua, mai dati del profilo.
    const stored = storedText();
    for (const secret of SECRETS) expect(stored, `storage contiene ${secret}`).not.toContain(secret);
    const keys = storedKeys();
    expect(keys.session).toHaveLength(0);
    for (const key of keys.local) expect(['metrica.language', 'metrica.theme']).toContain(key);

    // Indirizzo e query string.
    for (const secret of SECRETS) {
      expect(router.state.location.href, `indirizzo con ${secret}`).not.toContain(secret);
      expect(window.location.href).not.toContain(secret);
    }
    expect(router.state.location.search).toEqual({});

    // Richieste: i valori viaggiano solo nel corpo di PUT, mai in percorso o query; le uniche query sono le date e il periodo
    // delle letture di analisi (parametri di calendario).
    expectOnlyCalendarQueries(api.calls);
    for (const call of api.calls) {
      for (const secret of SECRETS) expect(call.path).not.toContain(secret);
    }
    for (const call of api.calls.filter((c) => c.method === 'GET')) expect(call.body).toBeUndefined();

    // Console e telemetria.
    for (const secret of SECRETS) expect(consoleText(consoleSpies), `console con ${secret}`).not.toContain(secret);
    expect(beacon).not.toHaveBeenCalled();
  });

  it('le sezioni di lettura (forma, riepiloghi, record, stime, confronto) non scrivono nulla in storage, indirizzo o console, e non leggono il profilo', async () => {
    const user = userEvent.setup();
    const consoleSpies = spyOnConsole();
    const beacon = vi.fn();
    Object.defineProperty(navigator, 'sendBeacon', { value: beacon, configurable: true });
    const { api, router, disposeTheme: dispose } = await mountAnalysis({ values: SENTINEL_VALUES });
    disposeTheme = dispose;

    // Forma: preimpostato, tabella, spiegazione.
    const fitness = await screen.findByRole('region', { name: 'Curva di forma' });
    await within(fitness).findByRole('img', { name: /^Curva di forma dal/ });
    await user.click(within(fitness).getByRole('button', { name: 'Ultimi 30 giorni' }));
    await user.click(await within(fitness).findByRole('button', { name: 'Mostra la tabella dei valori' }));
    await user.click(within(fitness).getByRole('button', { name: 'Come si calcola: CTL, ATL e TSB' }));
    // Riepiloghi: mesi e sport.
    const summaries = screen.getByRole('region', { name: 'Riepiloghi' });
    await within(summaries).findByRole('table', { name: 'Riepiloghi per settimana' });
    await user.selectOptions(within(summaries).getByLabelText('Periodo'), 'month');
    await within(summaries).findByRole('table', { name: 'Riepiloghi per mese' });
    // Stime e confronto: spiegazioni e intervalli.
    const estimates = screen.getByRole('region', { name: 'Stime fisiologiche' });
    await user.click(await within(estimates).findByRole('button', { name: 'Come si calcola: FTP stimata' }));
    await user.click(within(estimates).getByRole('button', { name: 'Ultimi 90 giorni' }));
    const compare = screen.getByRole('region', { name: 'Confronto tra periodi' });
    await within(compare).findByRole('table', { name: 'Confronto: Totale' });
    await user.click(within(compare).getByRole('button', { name: 'Ultimi 30 giorni rispetto ai 30 precedenti' }));
    await screen.findByRole('region', { name: 'Record personali' });

    const stored = storedText();
    for (const secret of SECRETS) expect(stored, `storage contiene ${secret}`).not.toContain(secret);
    const keys = storedKeys();
    expect(keys.session).toHaveLength(0);
    for (const key of keys.local) expect(['metrica.language', 'metrica.theme']).toContain(key);
    for (const secret of SECRETS) {
      expect(router.state.location.href).not.toContain(secret);
      expect(window.location.href).not.toContain(secret);
    }
    // Gli intervalli scelti stanno nello stato dei componenti: l'indirizzo della pagina non cambia.
    expect(router.state.location.search).toEqual({});
    expect(router.state.location.pathname).toBe('/analisi');
    expectOnlyCalendarQueries(api.calls);
    expect(api.to('GET /load').length).toBeGreaterThan(1);
    for (const secret of SECRETS) expect(consoleText(consoleSpies), `console con ${secret}`).not.toContain(secret);
    expect(beacon).not.toHaveBeenCalled();
    // Nessuna richiesta di scrittura da parte delle sezioni di lettura.
    expect(api.calls.filter((c) => c.method !== 'GET')).toHaveLength(0);
  });

  it('zone e carico nel dettaglio dell\'attività non scrivono nulla in storage, indirizzo o console e non leggono né scrivono il profilo', async () => {
    const user = userEvent.setup();
    const consoleSpies = spyOnConsole();
    const beacon = vi.fn();
    Object.defineProperty(navigator, 'sendBeacon', { value: beacon, configurable: true });
    const { api, router, disposeTheme: dispose } = await mountActivityDetail({
      values: SENTINEL_VALUES,
      activityMetrics: {
        [DETAIL_ID]: activityMetrics(DETAIL_ID, {
          anomalies: [{ stream: 'heart_rate', kind: 'heart-rate-above-max', count: 2, firstOffsetSeconds: 0, lastOffsetSeconds: 5, affectedSeconds: 5 }],
          omitted: [{ key: 'zones.power', reason: 'missing-threshold' }],
        }),
      },
    });
    disposeTheme = dispose;

    const section = await screen.findByRole('region', { name: 'Zone e carico' });
    await within(section).findByRole('table', { name: 'Tempo nelle zone: Potenza' });
    await user.click(within(section).getByRole('button', { name: 'Come si calcola: Carico (TSS)' }));
    // Finché si resta nel dettaglio la sezione chiede solo le metriche (senza query) e lo stato del ricalcolo: non legge né scrive il profilo.
    const analyticsCalls = api.calls.filter((call) => call.path.startsWith('/api/analytics'));
    expect(analyticsCalls.every((call) => call.method === 'GET')).toBe(true);
    expect(new Set(analyticsCalls.map((call) => call.path))).toEqual(new Set([`/api/analytics/activities/${DETAIL_ID}/metrics`, '/api/analytics/status']));
    for (const call of analyticsCalls) expect(call.search).toBe('');

    await user.click(within(section).getByRole('link', { name: 'Imposta le soglie nella pagina Analisi' }));
    await screen.findByRole('heading', { level: 1, name: 'Analisi' });

    const stored = storedText();
    for (const secret of SECRETS) expect(stored, `storage contiene ${secret}`).not.toContain(secret);
    const keys = storedKeys();
    expect(keys.session).toHaveLength(0);
    for (const key of keys.local) expect(['metrica.language', 'metrica.theme']).toContain(key);
    for (const secret of SECRETS) {
      expect(router.state.location.href).not.toContain(secret);
      expect(window.location.href).not.toContain(secret);
    }
    for (const secret of SECRETS) expect(consoleText(consoleSpies), `console con ${secret}`).not.toContain(secret);
    expect(beacon).not.toHaveBeenCalled();
  });

  it('un errore di validazione non riporta il valore né in pagina né in console', async () => {
    const user = userEvent.setup();
    const consoleSpies = spyOnConsole();
    const { disposeTheme: dispose } = await mountAnalysis({ values: SENTINEL_VALUES });
    disposeTheme = dispose;
    await user.click(screen.getByRole('button', { name: 'Aggiungi valore: Peso' }));
    await user.type(screen.getByLabelText('Valore (kg)'), '71300');
    await user.click(within(screen.getByRole('group', { name: /^Valore: / })).getByRole('button', { name: 'Salva' }));
    const alert = await screen.findByText('Inserisci un valore da 20 a 400 kg.');
    expect(alert.textContent).not.toContain('71300');
    expect(consoleText(consoleSpies)).not.toContain('71300');
  });

  it('il codice della feature non usa mai storage del browser né console', async () => {
    const sources = import.meta.glob(['./**/*.ts', './**/*.tsx', '!./**/*.test.ts', '!./**/*.test.tsx'], {
      query: '?raw',
      import: 'default',
      eager: true,
    }) as Record<string, string>;
    expect(Object.keys(sources).length).toBeGreaterThan(10);
    for (const [file, code] of Object.entries(sources)) {
      expect(code, file).not.toMatch(/localStorage|sessionStorage|@\/shared\/lib\/storage|indexedDB|document\.cookie|sendBeacon/);
      expect(code, file).not.toMatch(/console\.(log|info|warn|error|debug|trace)/);
    }
  });
});
