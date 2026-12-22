import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { i18n } from '@/shared/i18n';
import { deferred } from '@/test/fakeActivitiesApi';
import { activityMetrics, activityZone, json, problem, SERVER_DETAIL, SERVER_TITLE } from '@/test/fakeAnalyticsApi';
import { bikeDetail, DETAIL_ID, mountActivityDetail } from '@/test/mountActivityDetail';
import { resetPersistedPreferences } from '@/test/resetPreferences';

// Zone e carico nel dettaglio dell'attività (REQ-028, REQ-029; AC-024, AC-025): le metriche vengono da
// `GET /activities/{id}/metrics`; i testi sono sempre da codici (mai dal server) e un errore non blocca il resto del dettaglio.
// Tutti i dati sono sintetici e fissi (nessuna dipendenza dalla data odierna).

let disposeTheme: (() => void) | undefined;

beforeEach(() => {
  resetPersistedPreferences();
  document.documentElement.classList.remove('dark');
});

afterEach(async () => {
  disposeTheme?.();
  disposeTheme = undefined;
  await i18n.changeLanguage('it');
});

async function mount(...args: Parameters<typeof mountActivityDetail>) {
  const view = await mountActivityDetail(...args);
  disposeTheme = view.disposeTheme;
  return view;
}

// La sezione si carica a richiesta (chunk lazy): `rawRegion` aspetta che compaia (con il suo stato di caricamento), `region`
// anche che le metriche abbiano risposto (caricamento finito), come serve alle verifiche sui dati.
const rawRegion = () => screen.findByRole('region', { name: 'Zone e carico' });
const region = async () => {
  const section = await rawRegion();
  await waitFor(() => expect(within(section).queryByText('Caricamento delle metriche…')).not.toBeInTheDocument());
  return section;
};

/** Il valore sotto un'etichetta (`dt` → `dd` successivo) dentro la regione. */
function stat(container: HTMLElement, label: string): HTMLElement {
  const term = within(container).getByText(label, { selector: 'dt' });
  const value = term.nextElementSibling;
  if (!(value instanceof HTMLElement)) throw new Error(`nessun valore per ${label}`);
  return value;
}

function ride(overrides = {}) {
  return { [DETAIL_ID]: activityMetrics(DETAIL_ID, overrides) };
}

const cellsOf = (row: HTMLElement) => within(row).getAllByRole('cell').map((cell) => cell.textContent);

describe('bici con potenza e frequenza cardiaca', () => {
  it('mostra carico con il metodo, NP e IF, e il tempo nelle zone di FC e potenza', async () => {
    await mount({ activityMetrics: ride() });
    const section = await region();
    expect(within(section).getByRole('heading', { level: 2, name: 'Zone e carico' })).toBeInTheDocument();

    expect(stat(section, 'Carico (TSS)')).toHaveTextContent('85');
    expect(stat(section, 'Carico (TSS)')).toHaveTextContent('Metodo: Potenza normalizzata (Coggan)');
    expect(stat(section, 'Potenza normalizzata (NP)')).toHaveTextContent('212 W');
    expect(stat(section, 'Fattore di intensità (IF)')).toHaveTextContent('0,85');
    expect(within(section).queryByText('Ritmo per 100 m')).not.toBeInTheDocument();

    expect(within(section).getByRole('heading', { level: 3, name: 'Tempo nelle zone: Potenza' })).toBeInTheDocument();
    expect(within(section).getByRole('heading', { level: 3, name: 'Tempo nelle zone: Frequenza cardiaca' })).toBeInTheDocument();
    // Solo questa sezione: il dettaglio ospita anche «Abbinamento», che qui non ha un'API e prima o poi mostra il suo errore.
    expect(within(section).queryByRole('alert')).not.toBeInTheDocument();
  });

  it('la tabella della potenza ha intestazioni, nomi di zona dalle traduzioni, limiti, tempi e quote', async () => {
    await mount({ activityMetrics: ride() });
    const section = await region();
    const table = within(section).getByRole('table', { name: 'Tempo nelle zone: Potenza' });
    expect(within(table).getAllByRole('columnheader').map((cell) => cell.textContent)).toEqual(['Zona', 'Da', 'A', 'Tempo', 'Quota']);

    const rows = within(table).getAllByRole('row').slice(1);
    expect(rows).toHaveLength(7);
    // Zona 1: nessun limite inferiore, 300 s su 4.800 s (6,3%).
    expect(within(rows[0]!).getByRole('rowheader')).toHaveTextContent('1 Recupero attivo');
    const first = cellsOf(rows[0]!);
    expect(first[0]).toBe('senza limite');
    expect(first[1]).toBe('110 W');
    expect(first[2]).toBe('5:00');
    expect(first[3]).toContain('6,3%');
    // Zona 3: 150-180 W, 1.500 s (25:00, 31,3%).
    expect(within(rows[2]!).getByRole('rowheader')).toHaveTextContent('3 Tempo');
    const third = cellsOf(rows[2]!);
    expect(third.slice(0, 3)).toEqual(['150 W', '180 W', '25:00']);
    expect(third[3]).toContain('31,3%');
    // Ultima zona: nessun limite superiore.
    expect(within(rows[6]!).getByRole('rowheader')).toHaveTextContent('7 Neuromuscolare');
    expect(cellsOf(rows[6]!).slice(0, 2)).toEqual(['300 W', 'senza limite']);
    expect(within(section).getAllByText('Tempo totale con dati: 1:20:00').length).toBeGreaterThan(0);
  });

  it('la tabella della FC mostra i limiti in bpm', async () => {
    await mount({ activityMetrics: ride() });
    const table = within(await region()).getByRole('table', { name: 'Tempo nelle zone: Frequenza cardiaca' });
    const rows = within(table).getAllByRole('row').slice(1);
    expect(rows).toHaveLength(5);
    expect(cellsOf(rows[1]!).slice(0, 3)).toEqual(['120 bpm', '130 bpm', '20:00']);
  });

  it('nessuna informazione è solo a colore: le barre sono decorative e accanto c\'è il numero', async () => {
    await mount({ activityMetrics: ride() });
    const table = within(await region()).getByRole('table', { name: 'Tempo nelle zone: Potenza' });
    const bars = table.querySelectorAll('[data-zone-bar]');
    expect(bars).toHaveLength(7);
    for (const bar of bars) expect(bar).toHaveAttribute('aria-hidden', 'true');
  });

  it('il nome delle zone non viene mai dal server', async () => {
    const zone = { ...activityZone('power', [110, 150, 180, 210, 240, 300], [1, 2, 3, 4, 5, 6, 7]), name: SERVER_TITLE, names: [SERVER_DETAIL] };
    await mount({ activityMetrics: ride({ zones: [zone] }) });
    await region();
    expect(document.body.textContent).not.toContain(SERVER_TITLE);
    expect(document.body.textContent).not.toContain(SERVER_DETAIL);
  });

  it('chiede solo le metriche dell\'attività, senza query né dati nell\'indirizzo', async () => {
    const { api } = await mount({ activityMetrics: ride() });
    await region();
    const calls = api.to('GET /activities/{id}/metrics');
    expect(calls).toHaveLength(1);
    expect(calls[0]!.path).toBe(`/api/analytics/activities/${DETAIL_ID}/metrics`);
    expect(calls[0]!.search).toBe('');
  });

  it('metriche con numeri non finiti o zone incoerenti non rompono la pagina', async () => {
    await mount({
      activityMetrics: ride({
        normalizedPower: 0,
        zones: [activityZone('power', [110, 150], [1, 2, 3, 4, 5, 6, 7]), activityZone('hr', [120, 130, 140, 150], [0, 0, 0, 0, 0])],
      }),
    });
    const section = await region();
    // Zona di potenza con limiti incoerenti: non si disegna; zona di FC senza tempo: tabella con quote a 0.
    expect(within(section).queryByRole('table', { name: 'Tempo nelle zone: Potenza' })).not.toBeInTheDocument();
    expect(within(section).getByRole('table', { name: 'Tempo nelle zone: Frequenza cardiaca' })).toBeInTheDocument();
    expect(section.textContent).not.toContain('NaN');
  });
});

describe('altri sport', () => {
  it('corsa: zone di ritmo con i limiti da m/s a min/km, senza NP né ritmo per 100 m', async () => {
    const run = activityMetrics(DETAIL_ID, {
      sport: 'run',
      load: { tss: 62.2, method: 'pace-run-rtss' },
      normalizedPower: null,
      intensityFactor: 0.9,
      zones: [activityZone('run_pace', [2.5, 3, 3.4, 3.8], [600, 900, 1200, 600, 300])],
    });
    await mount({ activityMetrics: { [DETAIL_ID]: run } }, bikeDetail({ sport: 'run' }));
    const section = await region();
    expect(stat(section, 'Carico (TSS)')).toHaveTextContent('Metodo: Ritmo di corsa (rTSS)');
    expect(within(section).queryByText('Potenza normalizzata (NP)')).not.toBeInTheDocument();
    expect(within(section).queryByText('Ritmo per 100 m')).not.toBeInTheDocument();
    expect(stat(section, 'Fattore di intensità (IF)')).toHaveTextContent('0,9');
    const table = within(section).getByRole('table', { name: 'Tempo nelle zone: Ritmo in corsa' });
    const rows = within(table).getAllByRole('row').slice(1);
    // La zona 1 è la più lenta: nessun limite sul lato lento, fino a 6:40 min/km (2,5 m/s).
    expect(cellsOf(rows[0]!).slice(0, 2)).toEqual(['senza limite', '6:40 min/km']);
    expect(cellsOf(rows[1]!).slice(0, 2)).toEqual(['6:40 min/km', '5:33 min/km']);
    expect(cellsOf(rows[4]!).slice(0, 2)).toEqual(['4:23 min/km', 'senza limite']);
  });

  it('nuoto: ritmo per 100 m in min/100 m e zone di ritmo di nuoto', async () => {
    const swim = activityMetrics(DETAIL_ID, {
      sport: 'swim',
      load: { tss: 40, method: 'pace-swim-stss' },
      normalizedPower: null,
      intensityFactor: null,
      pacePer100m: 105,
      zones: [activityZone('swim_pace', [0.8, 0.9, 1, 1.1], [300, 300, 300, 300, 300])],
    });
    await mount({ activityMetrics: { [DETAIL_ID]: swim } }, bikeDetail({ sport: 'swim' }));
    const section = await region();
    expect(stat(section, 'Ritmo per 100 m')).toHaveTextContent('1:45 min/100 m');
    expect(stat(section, 'Carico (TSS)')).toHaveTextContent('Metodo: Ritmo di nuoto (sTSS)');
    expect(within(section).queryByText('Potenza normalizzata (NP)')).not.toBeInTheDocument();
    expect(within(section).queryByText('Fattore di intensità (IF)')).not.toBeInTheDocument();
    const table = within(section).getByRole('table', { name: 'Tempo nelle zone: Ritmo a nuoto' });
    const rows = within(table).getAllByRole('row').slice(1);
    expect(cellsOf(rows[1]!)[0]).toBe('2:05 min/100 m');
  });

  it('il carico da FC dichiara il metodo (anche con il sesso nel suffisso)', async () => {
    await mount({ activityMetrics: ride({ load: { tss: 50, method: 'hr-banister-trimp-female' }, normalizedPower: null, intensityFactor: null }) });
    const section = await region();
    expect(stat(section, 'Carico (TSS)')).toHaveTextContent('Metodo: Frequenza cardiaca (TRIMP di Banister)');
  });

  it('un metodo di carico nuovo si mostra con un testo generico, mai il codice', async () => {
    await mount({ activityMetrics: ride({ load: { tss: 50, method: 'metodo-del-futuro' } }) });
    const section = await region();
    expect(stat(section, 'Carico (TSS)')).toHaveTextContent('Metodo di calcolo non riconosciuto');
    expect(section.textContent).not.toContain('metodo-del-futuro');
  });
});

describe('dati mancanti', () => {
  it('senza stream: dice quali dati mancano con il motivo da codice e nessuna tabella', async () => {
    await mount({
      activityMetrics: ride({
        load: null,
        normalizedPower: null,
        intensityFactor: null,
        zones: [],
        omitted: [
          { key: 'intensity_factor', reason: 'missing-stream' },
          { key: 'normalized_power', reason: 'missing-stream' },
          { key: 'tss', reason: 'missing-stream' },
          { key: 'zones.hr', reason: 'missing-stream' },
          { key: 'zones.power', reason: 'missing-stream' },
        ],
      }),
    });
    const section = await region();
    expect(within(section).queryByRole('table')).not.toBeInTheDocument();
    expect(within(section).getByRole('heading', { level: 3, name: 'Dati mancanti' })).toBeInTheDocument();
    const items = within(within(section).getByRole('list', { name: 'Dati mancanti' })).getAllByRole('listitem');
    // «Fattore di intensità» ha lo stesso motivo del carico: non si ripete.
    expect(items.map((item) => item.textContent)).toEqual([
      expect.stringContaining('Carico (TSS)'),
      expect.stringContaining('Potenza normalizzata (NP)'),
      expect.stringContaining('Tempo nelle zone: Frequenza cardiaca'),
      expect.stringContaining('Tempo nelle zone: Potenza'),
    ]);
    for (const item of items) expect(item.textContent).toContain("Nell'attività non è registrato il dato necessario");
    expect(section.textContent).not.toContain('missing-stream');
    expect(within(section).queryByRole('button', { name: /Come si calcola/ })).not.toBeInTheDocument();
    expect(within(section).getByText("Versione dell'algoritmo: 1")).toBeInTheDocument();
  });

  it('soglia mancante: invita a impostarla nel profilo con un link alla pagina Analisi', async () => {
    await mount({
      activityMetrics: ride({
        load: { tss: 50, method: 'hr-banister-trimp' },
        normalizedPower: 200,
        intensityFactor: null,
        zones: [activityZone('hr', [120, 130, 140, 150], [600, 1200, 1800, 900, 300])],
        omitted: [
          { key: 'intensity_factor', reason: 'missing-threshold' },
          { key: 'tss.primary', reason: 'missing-threshold' },
          { key: 'zones.power', reason: 'missing-threshold' },
        ],
      }),
    });
    const section = await region();
    const list = within(section).getByRole('list', { name: 'Dati mancanti' });
    expect(within(list).getAllByRole('listitem')).toHaveLength(2);
    expect(within(list).getByText(/Carico da potenza/)).toBeInTheDocument();
    expect(within(list).getAllByText(/Manca la soglia necessaria/)).toHaveLength(2);
    const links = within(list).getAllByRole('link', { name: 'Imposta le soglie nella pagina Analisi' });
    expect(links).toHaveLength(2);
    for (const link of links) expect(link).toHaveAttribute('href', '/analisi');
    // Il carico c'è (da FC) e dichiara il metodo.
    expect(stat(section, 'Carico (TSS)')).toHaveTextContent('Metodo: Frequenza cardiaca (TRIMP di Banister)');
  });

  it('il link porta alla pagina Analisi', async () => {
    const user = userEvent.setup();
    await mount({ activityMetrics: ride({ load: null, zones: [], omitted: [{ key: 'tss', reason: 'missing-threshold' }] }) });
    const section = await region();
    await user.click(within(section).getByRole('link', { name: 'Imposta le soglie nella pagina Analisi' }));
    expect(await screen.findByRole('heading', { level: 1, name: 'Analisi' })).toBeInTheDocument();
  });

  it.each([
    ['missing-stream', "Nell'attività non è registrato il dato necessario"],
    ['missing-threshold', 'Manca la soglia necessaria'],
    ['unsupported-sport', 'non è previsto per questo sport'],
    ['missing-distance', 'Mancano la distanza o la durata'],
    ['insufficient-data', 'I dati validi non bastano'],
    ['invalid-threshold', 'La soglia del profilo non è utilizzabile'],
    ['invalid-limits', 'I limiti di zona personalizzati non sono validi'],
    ['invalid-input', 'I dati registrati sono incoerenti'],
    ['range-too-large', 'parametri di calcolo non validi'],
    ['invalid-range', 'parametri di calcolo non validi'],
    ['invalid-constant', 'parametri di calcolo non validi'],
    ['unchanged-threshold', 'parametri di calcolo non validi'],
  ])('il motivo %s ha un testo proprio, mai il codice', async (code, text) => {
    await mount({ activityMetrics: ride({ load: null, zones: [], omitted: [{ key: 'tss', reason: code }] }) });
    const section = await region();
    const item = within(within(section).getByRole('list', { name: 'Dati mancanti' })).getByRole('listitem');
    expect(item).toHaveTextContent(text);
    expect(item.textContent).not.toContain(code);
  });

  it('un motivo sconosciuto e una chiave sconosciuta danno un testo generico, mai il codice del server', async () => {
    await mount({
      activityMetrics: ride({
        load: null,
        zones: [],
        omitted: [
          { key: 'tss', reason: 'motivo-nuovo' },
          { key: 'chiave-nuova', reason: 'missing-stream' },
        ],
      }),
    });
    const section = await region();
    const items = within(within(section).getByRole('list', { name: 'Dati mancanti' })).getAllByRole('listitem');
    expect(items).toHaveLength(2);
    expect(items[0]).toHaveTextContent('Carico (TSS): Motivo non descritto');
    expect(items[1]).toHaveTextContent("Un altro valore: Nell'attività non è registrato il dato necessario");
    expect(section.textContent).not.toContain('motivo-nuovo');
    expect(section.textContent).not.toContain('chiave-nuova');
  });

  it('le omissioni di record, VO2max ed energia non si elencano (non sono zone né carico)', async () => {
    await mount({
      activityMetrics: ride({
        omitted: [
          { key: 'record.power.5s', reason: 'insufficient-data' },
          { key: 'vo2max', reason: 'missing-threshold' },
          { key: 'energy', reason: 'missing-stream' },
        ],
      }),
    });
    const section = await region();
    expect(within(section).queryByRole('heading', { name: 'Dati mancanti' })).not.toBeInTheDocument();
  });
});

describe('anomalie', () => {
  it('sono avvisi da codice, con conteggio e tempo coinvolto, senza testo del server', async () => {
    await mount({
      activityMetrics: ride({
        anomalies: [
          { stream: 'power', kind: 'out-of-range', count: 3, firstOffsetSeconds: 10, lastOffsetSeconds: 400, affectedSeconds: 7 },
          { stream: 'heart_rate', kind: 'heart-rate-above-max', count: 12, firstOffsetSeconds: 0, lastOffsetSeconds: 60, affectedSeconds: 65 },
          { stream: 'flusso-nuovo', kind: 'tipo-nuovo', count: 1, firstOffsetSeconds: 0, lastOffsetSeconds: 0, affectedSeconds: 1 },
        ],
      }),
    });
    const section = await region();
    expect(within(section).getByRole('heading', { level: 3, name: 'Avvisi sui dati' })).toBeInTheDocument();
    const items = within(within(section).getByRole('list', { name: 'Avvisi sui dati' })).getAllByRole('listitem');
    expect(items).toHaveLength(3);
    expect(items[0]).toHaveTextContent("Potenza: Valori fuori dall'intervallo plausibile");
    expect(items[0]).toHaveTextContent('Occorrenze: 3');
    expect(items[0]).toHaveTextContent('Tempo coinvolto: 0:07');
    expect(items[1]).toHaveTextContent('Frequenza cardiaca: Frequenza cardiaca sopra la FC massima del profilo');
    expect(items[2]).toHaveTextContent('Altro dato: Anomalia non descritta');
    expect(section.textContent).not.toContain('tipo-nuovo');
    expect(section.textContent).not.toContain('flusso-nuovo');
  });

  it('senza anomalie non c\'è l\'elenco', async () => {
    await mount({ activityMetrics: ride() });
    const section = await region();
    expect(within(section).queryByRole('heading', { name: 'Avvisi sui dati' })).not.toBeInTheDocument();
  });
});

describe('spiegazione', () => {
  it('si apre con un pulsante e dice metodo, dati usati e versione dai codici, senza valori del profilo', async () => {
    const user = userEvent.setup();
    await mount({ activityMetrics: ride({ algorithmVersion: 4 }) });
    const section = await region();
    const button = within(section).getByRole('button', { name: 'Come si calcola: Carico (TSS)' });
    expect(button).toHaveAttribute('aria-expanded', 'false');
    await user.click(button);
    const panel = within(section).getByRole('region', { name: 'Spiegazione: Carico (TSS)' });
    expect(within(panel).getByText('Potenza normalizzata (Coggan)', { selector: 'p' })).toBeInTheDocument();
    expect(within(panel).getByText("La potenza dell'attività")).toBeInTheDocument();
    expect(within(panel).getByText("L'FTP del profilo")).toBeInTheDocument();
    expect(within(panel).getByText("Versione dell'algoritmo: 4")).toBeInTheDocument();
    expect(panel.textContent).not.toMatch(/\b240\b/);
  });

  it('con il carico stimato dalla FC al posto di quello primario, il ripiego è tra i limiti', async () => {
    const user = userEvent.setup();
    await mount({
      activityMetrics: ride({
        load: { tss: 50, method: 'hr-banister-trimp-male' },
        omitted: [{ key: 'tss.primary', reason: 'missing-threshold' }],
      }),
    });
    const section = await region();
    await user.click(within(section).getByRole('button', { name: 'Come si calcola: Carico (TSS)' }));
    const panel = within(section).getByRole('region', { name: 'Spiegazione: Carico (TSS)' });
    expect(within(panel).getByText(/stimato dalla frequenza cardiaca perché manca il dato principale/)).toBeInTheDocument();
    expect(within(panel).getByText('La FC massima del profilo')).toBeInTheDocument();
  });
});

describe('stati', () => {
  it('mostra un caricamento accessibile finché le metriche non arrivano', async () => {
    const gate = deferred<void>();
    await mount({
      handlers: {
        'GET /activities/{id}/metrics': async () => {
          await gate.promise;
          return json(activityMetrics(DETAIL_ID));
        },
      },
    });
    const section = await rawRegion();
    const loading = within(section).getByText('Caricamento delle metriche…');
    expect(loading.closest('[role="status"]')).toHaveAttribute('aria-live', 'polite');
    gate.resolve();
    expect(await within(section).findByRole('table', { name: 'Tempo nelle zone: Potenza' })).toBeInTheDocument();
    expect(within(section).queryByText('Caricamento delle metriche…')).not.toBeInTheDocument();
  });

  it('404: dice che le metriche non sono ancora disponibili, con «Riprova»; il resto del dettaglio resta', async () => {
    const user = userEvent.setup();
    const metrics = activityMetrics(DETAIL_ID);
    let ready = false;
    await mount({
      handlers: { 'GET /activities/{id}/metrics': () => (ready ? json(metrics) : problem('activity-not-found', 404)) },
    });
    const section = await region();
    expect(await within(section).findByText(/Le metriche di questa attività non sono ancora disponibili/)).toBeInTheDocument();
    expect(section.textContent).not.toContain(SERVER_TITLE);
    expect(section.textContent).not.toContain(SERVER_DETAIL);
    // Il resto del dettaglio è usabile.
    expect(screen.getByRole('heading', { level: 1, name: 'Bici' })).toBeInTheDocument();
    expect(screen.getByRole('link', { name: "Torna all'elenco" })).toBeInTheDocument();
    expect(screen.getByText('Distanza', { selector: 'dt' })).toBeInTheDocument();

    ready = true;
    await user.click(within(section).getByRole('button', { name: 'Riprova' }));
    expect(await within(section).findByRole('table', { name: 'Tempo nelle zone: Potenza' })).toBeInTheDocument();
  });

  it('errore del server: messaggio da codice con «Riprova», nessun testo del server, il dettaglio resta', async () => {
    const user = userEvent.setup();
    const metrics = activityMetrics(DETAIL_ID);
    let ready = false;
    await mount({
      handlers: { 'GET /activities/{id}/metrics': () => (ready ? json(metrics) : problem('internal-error', 500)) },
    });
    const section = await region();
    const alert = await within(section).findByRole('alert');
    expect(alert).toHaveTextContent('Il servizio non risponde in questo momento');
    expect(section.textContent).not.toContain(SERVER_TITLE);
    expect(section.textContent).not.toContain(SERVER_DETAIL);
    expect(screen.getByRole('heading', { level: 1, name: 'Bici' })).toBeInTheDocument();
    ready = true;
    await user.click(within(section).getByRole('button', { name: 'Riprova' }));
    await within(section).findByRole('table', { name: 'Tempo nelle zone: Potenza' });
    expect(within(section).queryByRole('alert')).not.toBeInTheDocument();
  });

  it('una risposta 200 con forma inattesa è un errore generico, senza eccezioni', async () => {
    await mount({ handlers: { 'GET /activities/{id}/metrics': () => json({ zones: 'no' }) } });
    const section = await region();
    expect(await within(section).findByRole('alert')).toHaveTextContent('Risposta inattesa dal server');
  });

  it('con il ricalcolo in corso (campo recomputing) lo dice e mostra comunque i dati', async () => {
    await mount({ activityMetrics: ride({ recomputing: true }) });
    const section = await region();
    await within(section).findByRole('table', { name: 'Tempo nelle zone: Potenza' });
    const notice = await within(section).findByText(/Dati in aggiornamento/);
    expect(notice.closest('[role="status"]')).toHaveAttribute('aria-live', 'polite');
  });

  it('con il ricalcolo segnalato solo da /status lo dice', async () => {
    await mount({ activityMetrics: ride(), recomputing: true });
    const section = await region();
    expect(await within(section).findByText(/Dati in aggiornamento/)).toBeInTheDocument();
  });

  it('senza ricalcolo la regione di stato c\'è ma è vuota (annuncio affidabile)', async () => {
    await mount({ activityMetrics: ride() });
    const section = await region();
    await within(section).findByRole('table', { name: 'Tempo nelle zone: Potenza' });
    expect(within(section).queryByText(/Dati in aggiornamento/)).not.toBeInTheDocument();
    const live = section.querySelector('[role="status"][aria-live="polite"]');
    expect(live).not.toBeNull();
    expect(live).toBeEmptyDOMElement();
  });
});

describe('lingua e tastiera', () => {
  it('in inglese testi, intestazioni e unità seguono la lingua', async () => {
    await mount({
      activityMetrics: ride({
        omitted: [{ key: 'zones.hr', reason: 'missing-threshold' }],
        anomalies: [{ stream: 'power', kind: 'pause', count: 2, firstOffsetSeconds: 1, lastOffsetSeconds: 2, affectedSeconds: 30 }],
        zones: [activityZone('power', [110, 150, 180, 210, 240, 300], [300, 600, 1500, 1200, 600, 300, 300])],
      }),
    });
    await region();
    await i18n.changeLanguage('en');
    const section = await screen.findByRole('region', { name: 'Zones and load' });
    expect(within(section).getByRole('heading', { level: 3, name: 'Time in zones: Power' })).toBeInTheDocument();
    const table = within(section).getByRole('table', { name: 'Time in zones: Power' });
    expect(within(table).getAllByRole('columnheader').map((cell) => cell.textContent)).toEqual(['Zone', 'From', 'To', 'Time', 'Share']);
    expect(within(table).getAllByRole('cell')[0]).toHaveTextContent('no limit');
    expect(stat(section, 'Load (TSS)')).toHaveTextContent('Method: Normalized power (Coggan)');
    expect(stat(section, 'Normalized power (NP)')).toHaveTextContent('212 W');
    expect(stat(section, 'Intensity factor (IF)')).toHaveTextContent('0.85');
    const missing = within(section).getByRole('list', { name: 'Missing data' });
    expect(within(missing).getByRole('link', { name: 'Set the thresholds on the Analysis page' })).toHaveAttribute('href', '/analisi');
    expect(within(section).getByRole('list', { name: 'Data warnings' })).toHaveTextContent('Pauses');
  });

  it('pulsanti e link della sezione si raggiungono con il tasto Tab', async () => {
    const user = userEvent.setup();
    await mount({ activityMetrics: ride({ omitted: [{ key: 'zones.hr', reason: 'missing-threshold' }] }) });
    const section = await region();
    const link = within(section).getByRole('link', { name: 'Imposta le soglie nella pagina Analisi' });
    const button = within(section).getByRole('button', { name: 'Come si calcola: Carico (TSS)' });
    const reached = new Set<Element | null>();
    for (let i = 0; i < 40; i += 1) {
      await user.tab();
      reached.add(document.activeElement);
    }
    expect(reached.has(link)).toBe(true);
    expect(reached.has(button)).toBe(true);
  });
});
