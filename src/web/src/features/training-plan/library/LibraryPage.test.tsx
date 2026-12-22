import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  problem,
  resolvedStep,
  resolvedTemplate,
  SERVER_DETAIL,
  SERVER_TITLE,
  templateResponse,
  uuid,
  validationProblem,
} from '@/test/fakeTrainingPlanApi';
import { mountLibrary } from '@/test/mountLibrary';
import { resetPersistedPreferences } from '@/test/resetPreferences';
import { REVOKE_DELAY_MS } from '../data/download';
import { RUN_DOCUMENT, TRIATHLON_DOCUMENT } from '../testing/workoutSamples';

// Libreria allenamenti (T21; REQ-033, REQ-038, AC-025): elenco con filtro per sport, totali con metodo e parzialità, anteprima con
// tabella equivalente, esportazione FIT (un file per segmento nel multisport, avvisi a parole), «Pianifica», conflitto 409. Sintetico.

let disposeTheme: (() => void) | undefined;
const downloads: { download: string; href: string }[] = [];

beforeEach(() => {
  resetPersistedPreferences();
  downloads.length = 0;
  vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: vi.fn(() => 'blob:finto'), revokeObjectURL: vi.fn() }));
  vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
    downloads.push({ download: this.download, href: this.href });
  });
});

afterEach(() => {
  disposeTheme?.();
  disposeTheme = undefined;
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  resetPersistedPreferences();
});

async function mount(options: Parameters<typeof mountLibrary>[0] = {}) {
  const view = await mountLibrary(options);
  disposeTheme = view.disposeTheme;
  return { ...view, user: userEvent.setup() };
}

const runTemplate = (n = 1, overrides = {}) => templateResponse(n, { name: `Corsa ${n}`, sport: 'run', document: RUN_DOCUMENT as never, ...overrides });

async function open(user: ReturnType<typeof userEvent.setup>, name: string) {
  await user.click(await screen.findByRole('button', { name: `Apri il template: ${name}` }));
  await screen.findByRole('heading', { level: 2, name: 'Versione salvata' });
}

describe('elenco', () => {
  it('mostra nome, sport, durata e distanza di ogni template; un totale parziale è «almeno …»', async () => {
    const complete = runTemplate(1);
    const partial = runTemplate(2, { sport: 'ride' });
    await mount({
      templates: [complete, partial],
      summaries: {
        [complete.id]: { durationSeconds: 3600, durationPartial: false, distanceMeters: 10000, distancePartial: false },
        [partial.id]: { durationSeconds: 1800, durationPartial: true, distanceMeters: null, distancePartial: true },
      },
    });
    const list = await screen.findByRole('list', { name: 'Elenco dei template' });
    const items = within(list).getAllByRole('listitem');
    expect(items).toHaveLength(2);
    expect(within(items[0] as HTMLElement).getByRole('heading', { level: 3, name: 'Corsa 1' })).toBeInTheDocument();
    expect(items[0]).toHaveTextContent('Corsa · Durata: 1:00:00 · Distanza: 10,00 km');
    expect(items[1]).toHaveTextContent('Bici · Durata: almeno 30:00 (parziale) · Distanza: non disponibile');
  });

  it('senza template mostra lo stato vuoto con «Nuovo template»', async () => {
    await mount();
    expect(await screen.findByText('Non hai ancora nessun template: creane uno per iniziare.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Nuovo template' })).toBeInTheDocument();
  });

  it('il filtro per sport rifà la richiesta con lo sport e mostra solo quelli', async () => {
    const { user, api } = await mount({ templates: [runTemplate(1), runTemplate(2, { sport: 'swim', name: 'Nuoto 2' })] });
    const list = await screen.findByRole('list', { name: 'Elenco dei template' });
    expect(within(list).getAllByRole('listitem')).toHaveLength(2);
    await user.selectOptions(screen.getByLabelText('Filtra per sport'), 'swim');
    await waitFor(() => expect(within(screen.getByRole('list', { name: 'Elenco dei template' })).getAllByRole('listitem')).toHaveLength(1));
    expect(screen.getByRole('heading', { level: 3, name: 'Nuoto 2' })).toBeInTheDocument();
    expect(api.calls.some((c) => c.path === '/templates' && c.search === '?sport=swim')).toBe(true);
    await user.selectOptions(screen.getByLabelText('Filtra per sport'), 'multisport');
    expect(await screen.findByText('Nessun template per questo sport.')).toBeInTheDocument();
  });

  it('un errore di caricamento ha un testo nostro e «Riprova»', async () => {
    let fail = true;
    const { user } = await mount({
      templates: [runTemplate(1)],
      override: (call) => (call.method === 'GET' && call.path === '/templates' && fail ? problem('internal-error', 500) : undefined),
    });
    expect(await screen.findByRole('alert')).toHaveTextContent('Non è stato possibile caricare i dati. Riprova.');
    expect(document.body.textContent).not.toContain(SERVER_TITLE);
    fail = false;
    await user.click(screen.getByRole('button', { name: 'Riprova' }));
    expect(await screen.findByRole('heading', { level: 3, name: 'Corsa 1' })).toBeInTheDocument();
  });
});

describe('template salvato: anteprima e totali', () => {
  const steps = [
    resolvedStep('nodes[0]', { kind: 'warmup', durationSeconds: 900, distanceMeters: null, durationKind: 'time', load: { tss: 5, totalTss: 5, intensityFactor: 0.6, method: 'pace-run-rtss', omissionReason: null, primaryOmittedReason: null } }),
    resolvedStep('nodes[1].children[0]', { repetitions: 5, durationSeconds: 240, distanceMeters: 1000 }),
    resolvedStep('nodes[1].children[1]', { kind: 'recovery', repetitions: 5, durationSeconds: 120, load: null, status: 'unresolved', unresolvedReason: 'no-target', target: null, origin: 'none', basis: null }),
    resolvedStep('nodes[2]', { kind: 'cooldown', durationKind: 'open', durationSeconds: null, distanceMeters: null, status: 'unresolved', unresolvedReason: 'no-target', target: null, load: null, durationUnknownReason: 'open-step' }),
  ];

  it('i totali parziali sono dichiarati tali, con i motivi e il metodo; mai presentati come completi', async () => {
    const template = runTemplate(1);
    const { user } = await mount({
      templates: [template],
      resolved: {
        [template.id]: resolvedTemplate(steps, {
          durationSeconds: 2400,
          durationPartial: true,
          durationPartialReasons: [{ path: 'nodes[2]', reason: 'open-step' }],
          distanceMeters: 5000,
          distancePartial: true,
          distancePartialReasons: [{ path: 'nodes[0]', reason: 'distance-unknown' }],
          loadTss: 40.5,
          loadPartial: true,
          loadPartialReasons: [{ path: 'nodes[1].children[1]', reason: 'no-target' }],
          loadMethods: ['pace-run-rtss', 'hr-banister-trimp-male'],
        }),
      },
    });
    await open(user, 'Corsa 1');
    const totals = screen.getByRole('region', { name: 'Totali' });
    expect(within(totals).getByText('almeno 40:00')).toBeInTheDocument();
    expect(within(totals).getByText('almeno 5,00 km')).toBeInTheDocument();
    expect(within(totals).getByText('almeno 40,5')).toBeInTheDocument();
    expect(within(totals).getAllByText('Totale parziale: alcuni step non hanno un valore noto.')).toHaveLength(3);
    // Nessun totale compare «nudo» (come se fosse completo).
    expect(within(totals).queryByText('40:00')).not.toBeInTheDocument();
    expect(within(totals).getByText(/Metodo del carico: ritmo di corsa \(rTSS\); frequenza cardiaca \(TRIMP di Banister, uomo\)/)).toBeInTheDocument();
    await user.click(within(totals).getAllByText('Perché è parziale (1 step)')[0] as HTMLElement);
    expect(within(totals).getByText('Step 3: durata libera')).toBeInTheDocument();
    expect(document.body.textContent).not.toContain('NOTA-DEL-SERVER');
  });

  it('un totale completo si mostra senza «almeno»; con analytics assente lo dice', async () => {
    const template = runTemplate(1);
    await mount({
      templates: [template],
      analytics: { available: false, reason: 'unavailable' },
      resolved: { [template.id]: resolvedTemplate(steps, { loadTss: null, loadPartial: true, loadMethods: [] }) },
    });
    const user = userEvent.setup();
    await open(user, 'Corsa 1');
    const totals = screen.getByRole('region', { name: 'Totali' });
    expect(within(totals).getByText('1:00:00')).toBeInTheDocument();
    expect(within(totals).getByText('non calcolabile')).toBeInTheDocument();
    expect(within(totals).getByText(/Le soglie e le zone non sono disponibili in questo momento/)).toBeInTheDocument();
    expect(within(totals).getByText(/nessun metodo applicabile/)).toBeInTheDocument();
  });

  it('il profilo di intensità è un grafico con nome e una tabella equivalente che si apre da tastiera', async () => {
    const template = runTemplate(1);
    const { user } = await mount({ templates: [template], resolved: { [template.id]: resolvedTemplate(steps) } });
    await open(user, 'Corsa 1');
    const preview = screen.getByRole('region', { name: 'Anteprima del profilo di intensità' });
    expect(within(preview).getByRole('img', { name: /Profilo di intensità del template/ })).toBeInTheDocument();
    expect(within(within(preview).getByRole('list', { name: 'Legenda' })).getByText('Intensità (1 = soglia)')).toBeInTheDocument();
    expect(within(preview).getByText(/step senza durata nota non è disegnato/)).toBeInTheDocument();

    const toggle = within(preview).getByRole('button', { name: 'Mostra la tabella dei valori' });
    toggle.focus();
    await user.keyboard('{Enter}');
    const table = within(preview).getByRole('table', { name: 'Step del template con durata, target e intensità' });
    const rows = within(table).getAllByRole('row');
    expect(rows).toHaveLength(5);
    expect(rows[1]).toHaveTextContent('Step 1');
    expect(rows[1]).toHaveTextContent('Riscaldamento');
    expect(rows[2]).toHaveTextContent('Step 2.1');
    expect(rows[2]).toHaveTextContent('290–310 s/km');
    expect(rows[2]).toHaveTextContent('0,90');
    expect(rows[3]).toHaveTextContent('lo step non ha un target');
    expect(rows[4]).toHaveTextContent('libera');
  });

  it('senza intensità disponibile non disegna un grafico vuoto e lo dice; la tabella resta', async () => {
    const template = runTemplate(1);
    const { user } = await mount({
      templates: [template],
      resolved: { [template.id]: resolvedTemplate([resolvedStep('nodes[0]', { load: null })]) },
    });
    await open(user, 'Corsa 1');
    const preview = screen.getByRole('region', { name: 'Anteprima del profilo di intensità' });
    expect(within(preview).queryByRole('img')).not.toBeInTheDocument();
    expect(within(preview).getByText(/L'intensità non è disponibile/)).toBeInTheDocument();
    expect(within(preview).getByRole('button', { name: 'Mostra la tabella dei valori' })).toBeInTheDocument();
  });

  it('un template inesistente (404) lo dice, con il ritorno all\'elenco', async () => {
    const template = runTemplate(1);
    const { user } = await mount({
      templates: [template],
      override: (call) => (call.method === 'GET' && call.path === `/templates/${uuid(1)}` ? problem('template-not-found', 404) : undefined),
    });
    await user.click(await screen.findByRole('button', { name: 'Apri il template: Corsa 1' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Questo template non esiste più.');
    await user.click(screen.getByRole('button', { name: "Torna all'elenco" }));
    expect(await screen.findByRole('list', { name: 'Elenco dei template' })).toBeInTheDocument();
  });
});

describe('esportazione FIT', () => {
  it('scarica il file dal client autenticato con il nome del servizio e non mostra avvisi se non ce ne sono', async () => {
    const template = runTemplate(1);
    const { user, api } = await mount({ templates: [template], fit: { disposition: 'attachment; filename="corsa-1.fit"; filename*=UTF-8\'\'corsa-1.fit' } });
    await open(user, 'Corsa 1');
    await user.click(screen.getByRole('button', { name: 'Scarica FIT' }));
    expect(await screen.findByText('File scaricato: corsa-1.fit.')).toBeInTheDocument();
    expect(downloads).toEqual([{ download: 'corsa-1.fit', href: 'blob:finto' }]);
    const call = api.calls.find((c) => c.path.endsWith('/export.fit'));
    expect(call?.path).toBe(`/templates/${uuid(1)}/export.fit`);
    expect(call?.search).toBe('');
    expect(screen.queryByText(/con queste avvertenze/)).not.toBeInTheDocument();
  });

  it('dice a parole gli avvisi di X-Metrica-Export-Warnings', async () => {
    const template = runTemplate(1);
    const { user } = await mount({ templates: [template], fit: { warnings: 'analytics-unavailable,thresholds-missing,unresolved-target,nuovo-codice' } });
    await open(user, 'Corsa 1');
    await user.click(screen.getByRole('button', { name: 'Scarica FIT' }));
    expect(await screen.findByText('Il file è stato scaricato, ma con queste avvertenze:')).toBeInTheDocument();
    for (const text of [
      'Alcuni step hanno un target che non è stato possibile convertire: nel file sono senza target (aperti).',
      'Manca una soglia o una zona dell\'atleta, necessaria a convertire i target relativi.',
      'Soglie e zone non erano disponibili in questo momento, quindi i target relativi non sono stati convertiti.',
      'Il servizio ha segnalato un\'avvertenza non descritta.',
    ]) {
      expect(screen.getByText(text)).toBeInTheDocument();
    }
    expect(document.body.textContent).not.toMatch(/analytics-unavailable|thresholds-missing|nuovo-codice/);
  });

  it('nel multisport un pulsante per ogni segmento di sport, con l\'indice tra i soli segmenti di sport', async () => {
    const template = templateResponse(3, { name: 'Triathlon', sport: 'multisport', document: TRIATHLON_DOCUMENT as never });
    const { user, api } = await mount({ templates: [template] });
    await open(user, 'Triathlon');
    const buttons = screen.getAllByRole('button', { name: /^Scarica FIT/ });
    expect(buttons.map((b) => b.textContent)).toEqual(['Scarica FIT: segmento 1 (Nuoto)', 'Scarica FIT: segmento 3 (Bici)', 'Scarica FIT: segmento 5 (Corsa)']);
    await user.click(buttons[1] as HTMLElement);
    await waitFor(() => expect(downloads).toHaveLength(1));
    await user.click(screen.getAllByRole('button', { name: /^Scarica FIT/ })[2] as HTMLElement);
    await waitFor(() => expect(downloads).toHaveLength(2));
    const searches = api.calls.filter((c) => c.path.endsWith('/export.fit')).map((c) => c.search);
    expect(searches).toEqual(['?segment=1', '?segment=2']);
    expect(downloads.map((d) => d.download)).toEqual(['workout-2.fit', 'workout-3.fit']);
  });

  it('too-many-steps (422) e gli errori di rete hanno un testo proprio', async () => {
    const template = runTemplate(1);
    let mode: 'steps' | 'network' = 'steps';
    const { user } = await mount({
      templates: [template],
      override: (call) => {
        if (!call.path.endsWith('/export.fit')) return undefined;
        if (mode === 'network') throw new TypeError('rete assente');
        return problem('too-many-steps', 422);
      },
    });
    await open(user, 'Corsa 1');
    await user.click(screen.getByRole('button', { name: 'Scarica FIT' }));
    expect(await screen.findByText(/L'allenamento ha troppi passi, ripetizioni comprese, per un file FIT/)).toBeInTheDocument();
    expect(downloads).toEqual([]);
    mode = 'network';
    await user.click(screen.getByRole('button', { name: 'Scarica FIT' }));
    expect(await screen.findByText('Impossibile raggiungere il server. Controlla la connessione e riprova.')).toBeInTheDocument();
    expect(document.body.textContent).not.toContain(SERVER_DETAIL);
  });
});

describe('«Pianifica»', () => {
  it('crea una voce di calendario dal template nel giorno scelto e rimanda al calendario', async () => {
    const template = runTemplate(1);
    const { user, api } = await mount({ templates: [template] });
    await open(user, 'Corsa 1');
    const day = screen.getByLabelText('Giorno');
    expect(day).toHaveAttribute('type', 'date');
    expect(screen.getByText('Il giorno è in UTC.')).toBeInTheDocument();
    await user.clear(day);
    await user.type(day, '2026-12-24');
    await user.click(screen.getByRole('button', { name: 'Pianifica' }));
    expect(await screen.findByText('Allenamento pianificato per il 2026-12-24.')).toBeInTheDocument();
    const post = api.calls.find((c) => c.method === 'POST' && c.path === '/calendar/entries');
    expect(post?.body).toEqual({ day: '2026-12-24', templateId: uuid(1), title: null, sport: null, document: null });
    expect(post?.csrf).not.toBeNull();
    expect(screen.getByRole('link', { name: 'Vai al calendario' })).toHaveAttribute('href', '/calendario');
  });

  it('un giorno non valido ha un errore sul campo; senza giorno non parte nessuna richiesta', async () => {
    const template = runTemplate(1);
    const { user, api } = await mount({
      templates: [template],
      override: (call) => (call.method === 'POST' && call.path === '/calendar/entries' ? validationProblem(['day', 'out-of-range']) : undefined),
    });
    await open(user, 'Corsa 1');
    const day = screen.getByLabelText('Giorno');
    await user.clear(day);
    await user.click(screen.getByRole('button', { name: 'Pianifica' }));
    expect(screen.getByText('Questo campo è obbligatorio.')).toBeInTheDocument();
    expect(day).toHaveAttribute('aria-invalid', 'true');
    expect(api.calls.some((c) => c.method === 'POST')).toBe(false);
    await user.type(day, '2099-01-01');
    await user.click(screen.getByRole('button', { name: 'Pianifica' }));
    expect(await screen.findByText('Il valore è fuori dai limiti ammessi.')).toBeInTheDocument();
  });

  it('il limite di voci (409 limit-exceeded) ha il suo testo', async () => {
    const template = runTemplate(1);
    const { user } = await mount({
      templates: [template],
      override: (call) => (call.method === 'POST' && call.path === '/calendar/entries' ? problem('limit-exceeded', 409) : undefined),
    });
    await open(user, 'Corsa 1');
    await user.click(screen.getByRole('button', { name: 'Pianifica' }));
    expect(await screen.findByText(/Hai raggiunto il numero massimo di voci di calendario/)).toBeInTheDocument();
  });
});

describe('conflitto di versione', () => {
  it('un 409 version-conflict avvisa e «Ricarica la versione salvata» riporta la versione attuale', async () => {
    const template = runTemplate(1, { version: 1 });
    let conflict = true;
    const { user, api } = await mount({
      templates: [template],
      override: (call) => {
        if (call.method === 'PUT' && conflict) {
          conflict = false;
          return problem('version-conflict', 409);
        }
        return undefined;
      },
    });
    await user.click(await screen.findByRole('button', { name: 'Apri il template: Corsa 1' }));
    await screen.findByRole('heading', { level: 2, name: 'Modifica template' });
    await user.type(screen.getByLabelText('Nome'), ' modificata');
    await user.click(screen.getByRole('button', { name: 'Salva' }));
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Il template è stato modificato altrove dopo che lo hai aperto, quindi non è stato salvato.');
    expect(document.body.textContent).not.toContain(SERVER_TITLE);
    expect(screen.getByLabelText('Nome')).toHaveValue('Corsa 1 modificata');

    const before = api.calls.filter((c) => c.method === 'GET' && c.path === `/templates/${uuid(1)}`).length;
    await user.click(screen.getByRole('button', { name: 'Ricarica la versione salvata' }));
    expect(await screen.findByText('Versione salvata ricaricata.')).toBeInTheDocument();
    await waitFor(() => expect(screen.getByLabelText('Nome')).toHaveValue('Corsa 1'));
    expect(api.calls.filter((c) => c.method === 'GET' && c.path === `/templates/${uuid(1)}`).length).toBeGreaterThan(before);
    expect(screen.queryByRole('button', { name: 'Ricarica la versione salvata' })).not.toBeInTheDocument();
  });
});

describe('lingua', () => {
  it('in inglese titoli, pulsanti e messaggi cambiano lingua', async () => {
    const template = runTemplate(1);
    const { user } = await mount({ templates: [template] });
    const { i18n } = await import('@/shared/i18n');
    await i18n.changeLanguage('en');
    expect(await screen.findByRole('button', { name: 'New template' })).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Open the template: Corsa 1' }));
    expect(await screen.findByRole('heading', { level: 3, name: 'Plan' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Download FIT' })).toBeInTheDocument();
    await i18n.changeLanguage('it');
  });
});

describe('cancellazione di un template (T21, note di revisione)', () => {
  it('chiede conferma (il focus parte su «Annulla»), poi cancella con If-Match, torna all\'elenco e lo dice', async () => {
    const { user, api } = await mount({ templates: [runTemplate(1, { version: 3 }), runTemplate(2)] });
    await open(user, 'Corsa 1');
    await user.click(screen.getByRole('button', { name: 'Elimina il template' }));
    const group = screen.getByRole('group', { name: 'Eliminare il template?' });
    expect(group).toHaveTextContent('Corsa 1');
    expect(group).toHaveTextContent(/voci di calendario già create restano/);
    expect(within(group).getByRole('button', { name: 'Annulla' })).toHaveFocus();
    expect(api.calls.filter((c) => c.method === 'DELETE')).toHaveLength(0);
    await user.click(within(group).getByRole('button', { name: 'Elimina' }));
    expect(await screen.findByText('Template eliminato.')).toBeInTheDocument();
    expect(api.calls.find((c) => c.method === 'DELETE')).toMatchObject({ path: `/templates/${uuid(1)}`, ifMatch: '"3"' });
    const list = await screen.findByRole('list', { name: 'Elenco dei template' });
    expect(within(list).getAllByRole('listitem')).toHaveLength(1);
    expect(within(list).queryByText('Corsa 1')).not.toBeInTheDocument();
  });

  it('«Annulla» (e Esc) non cancella nulla e riporta il focus su «Elimina il template»', async () => {
    const { user, api } = await mount({ templates: [runTemplate(1)] });
    await open(user, 'Corsa 1');
    await user.click(screen.getByRole('button', { name: 'Elimina il template' }));
    await user.click(screen.getByRole('button', { name: 'Annulla' }));
    expect(screen.getByRole('button', { name: 'Elimina il template' })).toHaveFocus();
    await user.click(screen.getByRole('button', { name: 'Elimina il template' }));
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('group', { name: 'Eliminare il template?' })).not.toBeInTheDocument();
    expect(api.calls.filter((c) => c.method === 'DELETE')).toHaveLength(0);
  });

  it('409 alla cancellazione avvisa del conflitto e non mostra mai il testo del server', async () => {
    const { user } = await mount({ templates: [runTemplate(1)], override: (call) => (call.method === 'DELETE' ? problem('version-conflict', 409) : undefined) });
    await open(user, 'Corsa 1');
    await user.click(screen.getByRole('button', { name: 'Elimina il template' }));
    await user.click(screen.getByRole('button', { name: 'Elimina' }));
    expect(await screen.findByText(/modificato altrove/)).toBeInTheDocument();
    expect(screen.queryByText(SERVER_DETAIL)).not.toBeInTheDocument();
  });
});

describe('esportazione FIT: il file si libera con ritardo (T21, nota di revisione)', () => {
  it('l\'URL locale non è liberato subito ma dopo REVOKE_DELAY_MS', async () => {
    const timers = vi.spyOn(globalThis, 'setTimeout');
    const { user } = await mount({ templates: [runTemplate(1)] });
    await open(user, 'Corsa 1');
    await user.click(screen.getByRole('button', { name: 'Scarica FIT' }));
    await screen.findByText(/File scaricato/);
    expect(URL.revokeObjectURL).not.toHaveBeenCalled();
    expect(timers.mock.calls.some(([, delay]) => delay === REVOKE_DELAY_MS)).toBe(true);
  });
});
