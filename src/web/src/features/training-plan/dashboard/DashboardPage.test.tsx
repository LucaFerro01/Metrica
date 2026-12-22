import { screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { i18n } from '@/shared/i18n';
import { json as analyticsJson } from '@/test/fakeAnalyticsApi';
import {
  calendarEntryItem,
  dashboardResponse,
  plannedLoad,
  problem,
  SERVER_DETAIL,
  SERVER_TITLE,
  uuid,
  type DashboardResponse,
} from '@/test/fakeTrainingPlanApi';
import { mountDashboard } from '@/test/mountDashboard';
import { resetPersistedPreferences } from '@/test/resetPreferences';

// Dashboard (T24; REQ-021, REQ-036, REQ-038; AC-026; DEC-015, DEC-021, DEC-022): settimana corrente con stato e aderenza, prossimi allenamenti,
// carico svolto e pianificato (il rapporto mai come «aderenza» senza contesto), curva CTL/ATL/TSB di analytics iniettata da `app` (fino a oggi),
// piano attivo, limiti dichiarati e stati di caricamento, vuoto ed errore. «Oggi» è quello della risposta: mercoledì 2026-12-16 (UTC). Dati sintetici.

let disposeTheme: (() => void) | undefined;

beforeEach(() => {
  resetPersistedPreferences();
});

afterEach(async () => {
  disposeTheme?.();
  disposeTheme = undefined;
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  await i18n.changeLanguage('it');
  resetPersistedPreferences();
});

async function mount(options: Parameters<typeof mountDashboard>[0] = {}, extra?: Parameters<typeof mountDashboard>[1]) {
  const view = await mountDashboard(options, extra);
  disposeTheme = view.disposeTheme;
  return view;
}

const region = (name: string) => screen.findByRole('region', { name });

const WEEK_ENTRIES = [
  calendarEntryItem(1, {
    title: 'Corsa lenta',
    day: '2026-12-14',
    state: 'matched',
    matchState: 'automatic',
    match: { state: 'automatic', score: 0.95, activityId: uuid(1) },
    adherence: { volume: { durationRatio: 0.97, distanceRatio: 0.98 } },
  }),
  calendarEntryItem(2, {
    title: 'Bici di soglia',
    sport: 'ride',
    day: '2026-12-15',
    state: 'matched',
    matchState: 'manual',
    match: { state: 'manual', score: null, activityId: uuid(2) },
    adherence: { volume: { durationRatio: 1.1, distanceRatio: null } },
  }),
  calendarEntryItem(3, { title: 'Ripetute', day: '2026-12-15', state: 'missed' }),
  calendarEntryItem(4, { title: 'Fondo lungo', day: '2026-12-19', state: 'planned' }),
  calendarEntryItem(5, { title: 'Brick di prova', sport: 'multisport', day: '2026-12-18', state: 'notMatchable', matchState: 'notMatchable', notMatchableReason: 'multisport' }),
  calendarEntryItem(6, { title: 'Nuoto tecnico', sport: 'swim', day: '2026-12-14', state: 'missed', matchState: 'dissolved', dissolvedReason: 'athlete-dissolved' }),
];

function fullDashboard(overrides: Partial<DashboardResponse> = {}): DashboardResponse {
  return dashboardResponse({
    entries: WEEK_ENTRIES,
    plannedLoad: { entryCount: 6, week: plannedLoad({ durationSeconds: 18000, distanceMeters: 50000, loadTss: 250 }), days: [] },
    performedLoad: { tss: 123.4, movingSeconds: 14400, distanceMeters: 42000, activityCount: 3 },
    adherence: {
      matchedEntryCount: 2,
      volume: { durationRatio: 1.03, distanceRatio: 0.98 },
      load: { performedTss: 123.4, plannedTss: 250, ratio: 0.4936 },
      loadUnavailableReason: null,
    },
    upcoming: [
      { entryId: uuid(504), day: '2026-12-19', title: 'Fondo lungo', sport: 'run', state: 'planned', planned: plannedLoad({ durationSeconds: 5400 }) },
      { entryId: uuid(505), day: '2026-12-18', title: 'Brick di prova', sport: 'multisport', state: 'notMatchable', planned: plannedLoad({ durationSeconds: 7200 }) },
    ],
    activePlan: {
      id: uuid(901),
      name: 'Mezza di primavera',
      goalName: 'Mezza di prova',
      goalDate: '2027-01-24',
      startDate: '2026-12-14',
      endDate: '2027-01-17',
      weekNumber: 1,
      totalWeeks: 5,
      currentPhase: 'base',
      version: 3,
    },
    ...overrides,
  });
}

describe('caricamento, richiesta e stati', () => {
  it('mentre carica mostra uno stato accessibile; chiede solo GET /dashboard, una volta e senza parametri', async () => {
    let release: () => void = () => undefined;
    const { api } = await mount({ dashboard: fullDashboard() }, { holdDashboard: new Promise<void>((resolve) => (release = resolve)) });
    const status = await screen.findByText('Caricamento della Dashboard…');
    expect(status.closest('[role="status"]')).toHaveAttribute('aria-live', 'polite');
    release();
    expect(await region('Settimana corrente')).toBeInTheDocument();
    expect(api.calls.filter((call) => call.path === '/dashboard')).toEqual([expect.objectContaining({ method: 'GET', search: '' })]);
  });

  it('un errore del servizio dà un avviso con «Riprova» (mai il testo del server) e riprova davvero', async () => {
    let fail = true;
    const { user } = await mount({ dashboard: fullDashboard(), override: (call) => (call.path === '/dashboard' && fail ? problem('stored-document-invalid', 500) : undefined) });
    const alert = await screen.findByRole('alert', { name: 'Dashboard non disponibile' });
    expect(alert).toHaveTextContent('Non è stato possibile caricare la Dashboard.');
    expect(document.body.textContent).not.toContain(SERVER_TITLE);
    expect(document.body.textContent).not.toContain(SERVER_DETAIL);
    expect(document.body.textContent).not.toContain('stored-document-invalid');
    fail = false;
    await user.click(within(alert).getByRole('button', { name: 'Riprova' }));
    expect(await region('Settimana corrente')).toBeInTheDocument();
    expect(screen.queryByRole('alert', { name: 'Dashboard non disponibile' })).not.toBeInTheDocument();
  });

  it('con la rete assente l\'errore è lo stesso, dentro il guscio', async () => {
    await mount({
      override: (call) => {
        if (call.path === '/dashboard') throw new TypeError('rete assente');
        return undefined;
      },
    });
    expect(await screen.findByRole('alert', { name: 'Dashboard non disponibile' })).toBeInTheDocument();
    expect(screen.getByRole('navigation', { name: 'Barra laterale' })).toBeInTheDocument();
  });

  it('una settimana senza voci, senza prossimi allenamenti e senza piano mostra gli stati vuoti', async () => {
    await mount({ dashboard: dashboardResponse() });
    expect(await screen.findByText('Nessun allenamento pianificato questa settimana.')).toBeInTheDocument();
    expect(screen.getByText('Nessun allenamento da svolgere nei prossimi 90 giorni.')).toBeInTheDocument();
    expect(screen.getByText(/Nessun piano attivo oggi/)).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Vai ai piani' })).toHaveAttribute('href', '/piani');
    expect(screen.getByText(/Nessuna voce abbinata finora/)).toBeInTheDocument();
  });
});

describe('settimana corrente (AC-026)', () => {
  it('mostra l\'intervallo UTC della settimana e ogni voce con sport, stato e aderenza di volume', async () => {
    await mount({ dashboard: fullDashboard() });
    const week = await region('Settimana corrente');
    expect(week).toHaveTextContent('Da lunedì 14 dicembre a domenica 20 dicembre 2026 (giorni UTC). Oggi è mercoledì 16 dicembre.');
    const list = within(week).getByRole('list', { name: 'Allenamenti della settimana' });
    const items = within(list).getAllByRole('listitem');
    expect(items).toHaveLength(6);
    const item = (title: string) => items.find((li) => within(li).queryByText(title)) as HTMLElement;

    const auto = item('Corsa lenta');
    expect(auto).toHaveTextContent(/lun 14 dic/);
    expect(auto).toHaveTextContent('Corsa');
    expect(auto).toHaveTextContent('Svolto, abbinato automaticamente');
    expect(auto).toHaveTextContent(/Aderenza di volume: durata 97\s?%, distanza 98\s?%/);

    const manual = item('Bici di soglia');
    expect(manual).toHaveTextContent('Bici');
    expect(manual).toHaveTextContent('Svolto, abbinato a mano');
    expect(manual).toHaveTextContent(/durata 110\s?%, distanza non disponibile/);

    expect(item('Ripetute')).toHaveTextContent('Non svolto');
    expect(item('Ripetute')).not.toHaveTextContent('Aderenza');
    expect(item('Fondo lungo')).toHaveTextContent('Pianificato');
    expect(item('Brick di prova')).toHaveTextContent('Non abbinabile (multisport)');
    expect(item('Nuoto tecnico')).toHaveTextContent("Abbinamento sciolto: lo hai sciolto tu");
    expect(item('Corsa lenta')).toHaveTextContent(/Previsto: durata .*carico 55 TSS/);
    // Nessun codice del servizio in chiaro.
    expect(week.textContent).not.toMatch(/athlete-dissolved|automatic\b|notMatchable|missed/);
  });

  it('un valore parziale del carico pianificato è dichiarato parziale', async () => {
    await mount({
      dashboard: dashboardResponse({
        entries: [calendarEntryItem(1, { title: 'Con parziale', planned: plannedLoad({ loadTss: 40.5, loadPartial: true }) })],
        plannedLoad: { entryCount: 1, week: plannedLoad({ loadTss: 40.5, loadPartial: true }), days: [] },
      }),
    });
    expect(await screen.findByText(/carico almeno 40,5 TSS \(parziale\)/, { selector: 'li p' })).toBeInTheDocument();
    expect(within(await region('Carico della settimana')).getByText(/carico almeno 40,5 TSS \(parziale\)/)).toBeInTheDocument();
  });
});

describe('prossimi allenamenti', () => {
  it('elenca i prossimi con giorno, sport, stato e carico previsto, e dichiara cosa mostra', async () => {
    await mount({ dashboard: fullDashboard() });
    const section = await region('Prossimi allenamenti');
    expect(section).toHaveTextContent('I primi 5 allenamenti ancora da svolgere da oggi in poi, entro 90 giorni.');
    const items = within(within(section).getByRole('list', { name: 'Elenco dei prossimi allenamenti' })).getAllByRole('listitem');
    expect(items).toHaveLength(2);
    expect(items[0]).toHaveTextContent('Fondo lungo');
    expect(items[0]).toHaveTextContent(/sab 19 dic/);
    expect(items[0]).toHaveTextContent('Corsa');
    expect(items[0]).toHaveTextContent('Pianificato');
    expect(items[0]).toHaveTextContent('durata 1:30:00');
    expect(items[1]).toHaveTextContent('Non abbinabile (multisport)');
  });
});

describe('carico della settimana (REQ-021, DEC-015)', () => {
  it('mostra pianificato (intera settimana), svolto fino a oggi, rapporto con il suo contesto e volume sulle sole voci abbinate', async () => {
    await mount({ dashboard: fullDashboard() });
    const section = await region('Carico della settimana');
    expect(section).toHaveTextContent(/Carico pianificato \(intera settimana\)/);
    expect(section).toHaveTextContent(/durata 5:00:00, distanza .*, carico 250 TSS/);
    expect(section).toHaveTextContent('Carico svolto (fino a oggi)');
    expect(section).toHaveTextContent(/123,4 TSS in 3 attività \(durata 4:00:00, distanza .*\)/);
    const ratio = within(section).getByText(/rapporto 49\s?%/);
    expect(ratio).toHaveTextContent('123,4 TSS svolti fino a oggi su 250 TSS pianificati per l\'intera settimana');
    // Il rapporto non è mai presentato come aderenza: ha il suo nome e subito la nota che lo dice.
    const block = ratio.closest('dd') as HTMLElement;
    expect(block).toHaveTextContent('Non è una percentuale di aderenza');
    expect(block).toHaveTextContent('a inizio settimana è basso per costruzione');
    expect(within(section).getByText('Rapporto carico svolto/pianificato', { selector: 'dt' })).toBeInTheDocument();
    expect(section).toHaveTextContent(/Voci abbinate: 2\. Volume svolto sul pianificato di queste sole voci: durata 103\s?%, distanza 98\s?%/);
  });

  it('un rapporto assente (pianificato zero) non inventa una percentuale', async () => {
    await mount({
      dashboard: fullDashboard({
        adherence: { matchedEntryCount: 0, volume: { durationRatio: null, distanceRatio: null }, load: { performedTss: 80, plannedTss: 0, ratio: null }, loadUnavailableReason: null },
      }),
    });
    const section = await region('Carico della settimana');
    expect(section).toHaveTextContent('Il carico pianificato della settimana è zero: nessun rapporto da mostrare.');
    expect(within(section).queryByText(/rapporto \d/)).not.toBeInTheDocument();
  });

  it('con analytics non raggiungibile dice che il carico svolto manca, con il motivo in parole, e mostra solo il pianificato', async () => {
    await mount({
      dashboard: fullDashboard({
        analytics: { available: false, reason: 'timeout' },
        performedLoad: null,
        performedLoadUnavailableReason: 'timeout',
        adherence: { matchedEntryCount: 2, volume: { durationRatio: 1, distanceRatio: 1 }, load: null, loadUnavailableReason: 'timeout' },
      }),
    });
    const section = await region('Carico della settimana');
    expect(section).toHaveTextContent('Il carico svolto non è disponibile in questo momento: il servizio di analisi non ha risposto in tempo. Vedi solo il pianificato.');
    expect(section).toHaveTextContent('Rapporto non calcolabile: il servizio di analisi non ha risposto in tempo.');
    expect(section).toHaveTextContent(/carico 250 TSS/);
    expect(section.textContent).not.toMatch(/timeout/);
    expect(within(section).queryByText(/rapporto \d/)).not.toBeInTheDocument();
  });

  it.each([
    ['thresholds-missing', 'mancano le soglie o le zone'],
    ['planned-load-unavailable', 'il carico pianificato non è calcolabile o è parziale'],
    ['not-computed', 'analytics non ha ancora calcolato il carico'],
    ['motivo-nuovo', 'motivo non riconosciuto'],
  ])('il motivo %s del rapporto è tradotto, mai mostrato come codice', async (code, text) => {
    await mount({
      dashboard: fullDashboard({
        adherence: { matchedEntryCount: 1, volume: { durationRatio: 1, distanceRatio: 1 }, load: null, loadUnavailableReason: code },
      }),
    });
    const section = await region('Carico della settimana');
    expect(section).toHaveTextContent(`Rapporto non calcolabile: ${text}`);
    expect(section.textContent).not.toContain(code);
  });
});

describe('curva CTL/ATL/TSB (DEC-015, DEC-022)', () => {
  it('la compone `app`: chiede /load per gli ultimi 90 giorni fino a oggi (UTC, mai il futuro) e offre grafico e tabella', async () => {
    const { analyticsApi, user } = await mount({ dashboard: fullDashboard() });
    const section = await region('Curva di forma (CTL, ATL, TSB)');
    expect(await within(section).findByRole('img', { name: /^Curva di forma dal/ })).toBeInTheDocument();
    const loads = analyticsApi.to('GET /load');
    expect(loads).toHaveLength(1);
    expect(new URLSearchParams(loads[0]?.search)).toEqual(new URLSearchParams({ from: '2026-09-18', to: '2026-12-16' }));
    expect(section).toHaveTextContent('Ultimi 90 giorni fino a oggi (giorni UTC): i giorni futuri non hanno un carico svolto e non fanno parte della curva.');
    await user.click(within(section).getByRole('button', { name: 'Mostra la tabella dei valori' }));
    expect(within(section).getByRole('table', { name: 'Valori della curva di forma' })).toBeInTheDocument();
  });

  it('se la curva non si legge, l\'errore resta nella sua sezione e il resto della Dashboard è intatto', async () => {
    await mount({ dashboard: fullDashboard() }, { analytics: { handlers: { 'GET /load': () => analyticsJson({ type: 'urn:metrica:problem:internal-error' }, 500) } } });
    const section = await region('Curva di forma (CTL, ATL, TSB)');
    await waitFor(() => expect(within(section).getByRole('alert')).toBeInTheDocument());
    expect(within(await region('Settimana corrente')).getByRole('list', { name: 'Allenamenti della settimana' })).toBeInTheDocument();
    expect(await region('Carico della settimana')).toBeInTheDocument();
  });
});

describe('piano attivo', () => {
  it('mostra nome, obiettivo, settimana e fase, e rimanda ai piani', async () => {
    await mount({ dashboard: fullDashboard() });
    const section = await region('Piano attivo');
    expect(section).toHaveTextContent('Mezza di primavera');
    expect(section).toHaveTextContent('Settimana 1 di 5 · Fase: Base');
    expect(section).toHaveTextContent('Obiettivo: Mezza di prova, 24 gennaio 2027');
    expect(section).toHaveTextContent('Dal 14 dicembre 2026 al 17 gennaio 2027 (giorni UTC)');
    expect(within(section).getByRole('link', { name: 'Apri i piani' })).toHaveAttribute('href', '/piani');
  });

  it('senza obiettivo non lo inventa; una fase nuova ha il testo generico', async () => {
    await mount({
      dashboard: fullDashboard({
        activePlan: { id: uuid(901), name: 'Base libera', goalName: null, goalDate: null, startDate: '2026-12-14', endDate: '2027-02-07', weekNumber: 2, totalWeeks: 8, currentPhase: 'fase-nuova', version: 1 },
      }),
    });
    const section = await region('Piano attivo');
    expect(section).not.toHaveTextContent('Obiettivo');
    expect(section).toHaveTextContent('Fase: non descritta');
    expect(section.textContent).not.toContain('fase-nuova');
  });
});

describe('limiti dichiarati (REQ-038)', () => {
  it('dice in chiaro giorni UTC, multisport senza abbinamento, mescolanza di passato e futuro e provenienza del carico svolto', async () => {
    await mount({ dashboard: fullDashboard() });
    const section = await region('Limiti da conoscere');
    const items = within(section).getAllByRole('listitem');
    expect(items).toHaveLength(4);
    expect(items[0]).toHaveTextContent('I giorni e le settimane sono in UTC');
    expect(items[1]).toHaveTextContent('multisport');
    expect(items[1]).toHaveTextContent('mai abbinati');
    expect(items[2]).toHaveTextContent('mescola giorni già passati e giorni ancora da svolgere');
    expect(items[3]).toHaveTextContent('analytics');
  });
});

describe('struttura, tastiera e lingue (REQ-038)', () => {
  it('ha un solo h1 e un h2 per sezione, e le liste hanno un nome', async () => {
    await mount({ dashboard: fullDashboard() });
    await region('Settimana corrente');
    expect(screen.getAllByRole('heading', { level: 1 })).toHaveLength(1);
    expect(screen.getAllByRole('heading', { level: 2 }).map((h) => h.textContent)).toEqual([
      'Settimana corrente',
      'Prossimi allenamenti',
      'Carico della settimana',
      'Curva di forma (CTL, ATL, TSB)',
      'Piano attivo',
      'Limiti da conoscere',
    ]);
    // Le liste delle voci hanno un nome (ce ne sono due sulla pagina, oltre alla navigazione).
    expect(screen.getByRole('list', { name: 'Allenamenti della settimana' })).toBeInTheDocument();
    expect(screen.getByRole('list', { name: 'Elenco dei prossimi allenamenti' })).toBeInTheDocument();
  });

  it('in inglese titoli, stati e note cambiano lingua senza chiavi mancanti', async () => {
    await mount({ dashboard: fullDashboard() });
    await region('Settimana corrente');
    await i18n.changeLanguage('en');
    expect(await screen.findByRole('region', { name: 'Current week' })).toBeInTheDocument();
    for (const name of ['Upcoming workouts', 'Weekly load', 'Fitness curve (CTL, ATL, TSB)', 'Active plan', 'Limits to be aware of']) {
      expect(screen.getByRole('region', { name })).toBeInTheDocument();
    }
    const load = screen.getByRole('region', { name: 'Weekly load' });
    expect(load).toHaveTextContent("This is not an adherence percentage");
    expect(document.body.textContent).not.toMatch(/trainingPlan\.dashboard/);
  });
});
