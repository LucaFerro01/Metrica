import { screen, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { i18n } from '@/shared/i18n';
import { planComparison, planSummary, planWeek, problem, SERVER_DETAIL, SERVER_TITLE, type PlanComparisonResponse } from '@/test/fakeTrainingPlanApi';
import { mountPlans, openPlan } from '@/test/mountPlans';
import { resetPersistedPreferences } from '@/test/resetPreferences';
import { SMALL_DOCUMENT } from '../testing/planSamples';

// Confronto settimanale tra carico pianificato e svolto (T23; REQ-021, REQ-038, AC-026, DEC-015): le settimane future mostrano solo il
// pianificato, quella in corso è parziale, un rapporto svolto/pianificato non è presentato come «aderenza» senza contesto, e le
// parzialità e l'indisponibilità di analytics sono dichiarate in parole. «Adesso» è mercoledì 2026-12-16 (UTC). Valori sintetici.

let disposeTheme: (() => void) | undefined;

beforeEach(() => {
  resetPersistedPreferences();
});

afterEach(async () => {
  disposeTheme?.();
  disposeTheme = undefined;
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  await i18n.changeLanguage('it');
  resetPersistedPreferences();
});

const plan = planSummary(1, { name: 'Piano applicato', weeks: 4, startDate: '2026-11-30' });
const ID = plan.id;

function weeks(): ReturnType<typeof planWeek>[] {
  return [
    planWeek(0, '2026-11-30', {
      state: 'past',
      plannedTss: 300,
      plannedHours: 5,
      performedTss: 246,
      performedHours: 4.5,
      tssDeviation: -54,
      tssDeviationPercent: -18,
      hoursDeviation: -0.5,
      hoursDeviationPercent: -10,
      tssAdherence: 0.82,
      hoursAdherence: 0.9,
    }),
    planWeek(1, '2026-12-07', {
      state: 'past',
      isRecovery: true,
      phase: 'recovery',
      plannedTss: 150,
      plannedTargetTss: 150,
      performedTss: 0,
      performedHours: 0,
      tssAdherence: 0,
      hoursAdherence: 0,
    }),
    planWeek(2, '2026-12-14', { state: 'current', isPartial: true, plannedTss: 320, plannedTargetTss: 320, performedTss: 120, performedHours: 1.5, tssAdherence: 0.375, hoursAdherence: 0.3 }),
    planWeek(3, '2026-12-21', {
      plannedTargetTss: null,
      plannedTargetHours: null,
      plannedEntryCount: 2,
      plannedEntriesTss: 200,
      plannedEntriesTssPartial: true,
      plannedEntriesHours: 3,
      plannedTss: 200,
      plannedTssSource: 'entries',
      plannedHours: 3,
      plannedHoursSource: 'entries',
    }),
  ];
}

async function mount(comparison: PlanComparisonResponse | undefined = planComparison(ID, weeks()), options: Parameters<typeof mountPlans>[0] = {}) {
  const view = await mountPlans({ plans: [plan], planDocuments: { [ID]: { ...SMALL_DOCUMENT, startDate: '2026-11-30' } }, ...(comparison ? { comparison: { [ID]: comparison } } : {}), ...options });
  disposeTheme = view.disposeTheme;
  await openPlan(view.user, 'Piano applicato');
  return view;
}

const tableName = 'Confronto settimanale tra carico pianificato e svolto';
const rowOf = async (week: number) => within(await screen.findByRole('table', { name: tableName })).getByRole('row', { name: new RegExp(`Settimana ${week}\\b`) });

describe('confronto settimanale', () => {
  it('legge GET /plans/{id}/comparison e mostra una riga per settimana con date UTC, stato, fase e valori', async () => {
    const { api } = await mount();
    expect(await rowOf(1)).toHaveTextContent('2026-11-30 – 2026-12-06');
    expect(api.calls.find((call) => call.path === `/plans/${ID}/comparison`)).toMatchObject({ method: 'GET' });
    const table = screen.getByRole('table', { name: tableName });
    expect(within(table).getAllByRole('row')).toHaveLength(5);
    const headers = within(table).getAllByRole('columnheader').map((header) => header.textContent);
    expect(headers).toEqual([
      'Settimana',
      'Date (UTC)',
      'Stato',
      'Fase',
      'TSS pianificato',
      'TSS svolto',
      'TSS svolto / pianificato',
      'Ore pianificate',
      'Ore svolte',
      'Ore svolte / pianificate',
    ]);
    const first = await rowOf(1);
    expect(first).toHaveTextContent('Passata');
    expect(first).toHaveTextContent('Base');
    expect(first).toHaveTextContent('300 (obiettivo)');
    expect(first).toHaveTextContent('246');
    expect(first).toHaveTextContent('82 %');
  });

  it('una settimana svolta a zero mostra 0 (non «non disponibile») e il rapporto 0 %', async () => {
    await mount();
    const row = await rowOf(2);
    expect(row).toHaveTextContent('Recupero');
    expect(within(row).getAllByRole('cell').map((cell) => cell.textContent)).toEqual(expect.arrayContaining(['0', '0 %']));
    expect(row).not.toHaveTextContent('non disponibile');
  });

  it('la settimana in corso dichiara che lo svolto è parziale (fino a oggi) mentre il pianificato è dell\'intera settimana', async () => {
    await mount();
    const row = await rowOf(3);
    expect(row).toHaveTextContent('In corso: svolto fino a oggi (parziale)');
    expect(row).toHaveTextContent('320 (obiettivo)');
    expect(row).toHaveTextContent('120');
  });

  it('le settimane future mostrano solo il pianificato: nessun valore svolto né rapporto, e lo dicono', async () => {
    await mount();
    const row = await rowOf(4);
    expect(row).toHaveTextContent('Futura: solo pianificato');
    const cells = within(row).getAllByRole('cell').map((cell) => cell.textContent);
    // Stato, fase, TSS pianificato, TSS svolto, rapporto, ore pianificate, ore svolte, rapporto (le date sono la prima cella dopo l'intestazione).
    expect(cells.filter((text) => text === '—')).toHaveLength(4);
    expect(row).not.toHaveTextContent('%');
  });

  it('un pianificato che viene dalle voci del piano lo dice, e se è parziale è «almeno … (parziale)»', async () => {
    await mount();
    const row = await rowOf(4);
    expect(row).toHaveTextContent('almeno 200 (voci del piano, parziale)');
    expect(row).toHaveTextContent('3 (voci del piano)');
  });

  it('dichiara il riepilogo delle settimane e il perimetro del confronto (finestre di 7 giorni UTC dalla data di inizio)', async () => {
    await mount();
    await rowOf(1);
    expect(screen.getByText('2 settimane passate, 1 in corso, 1 futura.')).toBeInTheDocument();
    expect(screen.getByText(/finestre di 7 giorni dalla data di inizio del piano \(non necessariamente da lunedì a domenica\), in giorni UTC/)).toBeInTheDocument();
    expect(screen.getByText(/La settimana in corso è parziale e le settimane future mostrano solo il pianificato/)).toBeInTheDocument();
  });

  it('il rapporto svolto/pianificato non è presentato come aderenza: intestazioni «svolto / pianificato» e una nota che dice cosa non è', async () => {
    await mount();
    await rowOf(1);
    expect(screen.queryByRole('columnheader', { name: /aderenza/i })).not.toBeInTheDocument();
    const note = screen.getByRole('note', { name: 'Come leggere il rapporto' });
    expect(note).toHaveTextContent('divide il carico svolto per quello pianificato');
    expect(note).toHaveTextContent('non misura la qualità dell\'allenamento né l\'aderenza alle singole sedute');
    expect(note).toHaveTextContent('non è un obiettivo da raggiungere o superare');
  });

  it('ha un grafico accessibile con legenda (pianificato, svolto) e scelta della grandezza', async () => {
    const { user } = await mount();
    await rowOf(1);
    expect(screen.getByRole('img', { name: 'Confronto settimanale tra carico pianificato e svolto in TSS' })).toBeInTheDocument();
    const legend = within(screen.getByRole('region', { name: 'Confronto settimanale: pianificato e svolto' })).getByRole('list', { name: 'Legenda' });
    expect(legend).toHaveTextContent('Pianificato');
    expect(legend).toHaveTextContent('Svolto');
    await user.selectOptions(screen.getByLabelText('Grandezza del confronto'), 'Ore');
    expect(screen.getByRole('img', { name: 'Confronto settimanale tra carico pianificato e svolto in ore' })).toBeInTheDocument();
  });
});

describe('analytics non disponibile o parziale', () => {
  it('se analytics non risponde il confronto resta leggibile con il solo pianificato e lo dice in parole, col motivo', async () => {
    const unavailable = planComparison(
      ID,
      weeks().map((week) => ({ ...week, performedTss: null, performedHours: null, tssAdherence: null, hoursAdherence: null, tssDeviation: null, hoursDeviation: null })),
      { analytics: { available: false, reason: 'timeout' } },
    );
    await mount(unavailable);
    const status = await screen.findByRole('status', { name: 'Stato del carico svolto' });
    expect(status).toHaveTextContent('Il carico svolto non è disponibile in questo momento: il servizio di analisi non ha risposto in tempo. Vedi solo il pianificato.');
    const past = await rowOf(1);
    expect(past).toHaveTextContent('300 (obiettivo)');
    expect(past).toHaveTextContent('non disponibile');
    expect(past).not.toHaveTextContent('%');
    // Le settimane future non sono «non disponibili»: non hanno svolto per definizione.
    expect(await rowOf(4)).not.toHaveTextContent('non disponibile');
  });

  it.each([
    ['unauthorized', 'l\'accesso al servizio di analisi non è stato autorizzato'],
    ['server-error', 'il servizio di analisi ha avuto un errore'],
    ['qualcosa-di-nuovo', 'motivo non riconosciuto'],
  ])('motivo «%s» in parole nostre', async (reason, text) => {
    await mount(planComparison(ID, weeks(), { analytics: { available: false, reason } }));
    expect(await screen.findByRole('status', { name: 'Stato del carico svolto' })).toHaveTextContent(text);
  });

  it('con analytics segnalato ma valori svolti presenti dice che alcuni valori possono mancare o essere parziali, senza nasconderli', async () => {
    await mount(planComparison(ID, weeks(), { analytics: { available: false, reason: 'unauthorized' } }));
    const status = await screen.findByRole('status', { name: 'Stato del carico svolto' });
    expect(status).toHaveTextContent('Analytics ha segnalato un problema (l\'accesso al servizio di analisi non è stato autorizzato): alcuni valori possono mancare o essere parziali.');
    expect(await rowOf(1)).toHaveTextContent('246');
  });

  it('con analytics disponibile non c\'è nessun avviso di indisponibilità', async () => {
    await mount();
    await rowOf(1);
    expect(screen.queryByRole('status', { name: 'Stato del carico svolto' })).not.toBeInTheDocument();
  });
});

describe('stati della sezione', () => {
  it('un piano non ancora applicato non chiede il confronto e dice come ottenerlo', async () => {
    const { api, user, disposeTheme: dispose } = await mountPlans({ plans: [planSummary(1, { name: 'Piano applicato', weeks: 5 })], planDocuments: { [ID]: SMALL_DOCUMENT } });
    disposeTheme = dispose;
    await openPlan(user, 'Piano applicato');
    expect(await screen.findByText('Applica il piano al calendario per confrontarlo con quanto svolto.')).toBeInTheDocument();
    expect(api.calls.some((call) => call.path.endsWith('/comparison'))).toBe(false);
  });

  it('mentre carica mostra uno stato accessibile', async () => {
    let release: () => void = () => undefined;
    const held = new Promise<void>((resolve) => (release = resolve));
    const view = await mountPlans({
      plans: [plan],
      planDocuments: { [ID]: { ...SMALL_DOCUMENT, startDate: '2026-11-30' } },
    });
    disposeTheme = view.disposeTheme;
    const inner = globalThis.fetch;
    vi.stubGlobal('fetch', async (request: Request) => {
      if (new URL(request.url).pathname.endsWith('/comparison')) await held;
      return inner(request);
    });
    await openPlan(view.user, 'Piano applicato');
    expect(await screen.findByText('Caricamento del confronto…')).toBeInTheDocument();
    release();
    expect(await screen.findByRole('table', { name: tableName })).toBeInTheDocument();
  });

  it('un errore del servizio mostra un testo nostro con «Riprova», mai quello del server', async () => {
    let failing = true;
    const { api, user } = await mount(undefined, { override: (call) => (failing && call.path.endsWith('/comparison') ? problem('internal-error', 500) : undefined) });
    const alert = await screen.findByRole('alert', { name: 'Confronto non disponibile' });
    expect(alert).toHaveTextContent('Non è stato possibile caricare il confronto.');
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
    failing = false;
    await user.click(within(alert).getByRole('button', { name: 'Riprova' }));
    expect(await screen.findByRole('table', { name: tableName })).toBeInTheDocument();
    expect(api.calls.filter((call) => call.path.endsWith('/comparison'))).toHaveLength(2);
  });

  it('plan-not-applied dal servizio (piano senza data nonostante la riga dica il contrario) è trattato come «non applicato»', async () => {
    await mount(undefined, { override: (call) => (call.path.endsWith('/comparison') ? problem('plan-not-applied', 400) : undefined) });
    expect(await screen.findByText('Applica il piano al calendario per confrontarlo con quanto svolto.')).toBeInTheDocument();
    expect(screen.queryByRole('alert', { name: 'Confronto non disponibile' })).not.toBeInTheDocument();
  });

  it('la tabella larga scorre dentro di sé (regione raggiungibile da tastiera), non la pagina', async () => {
    await mount();
    const region = await screen.findByRole('region', { name: tableName });
    expect(region).toHaveAttribute('tabindex', '0');
    expect(region).toContainElement(screen.getByRole('table', { name: tableName }));
  });
});

describe('inglese', () => {
  it('intestazioni, stati e note in inglese', async () => {
    await mount();
    await rowOf(1);
    await i18n.changeLanguage('en');
    const table = await screen.findByRole('table', { name: 'Weekly comparison of planned and performed load' });
    expect(within(table).getAllByRole('columnheader').map((header) => header.textContent)).toEqual([
      'Week',
      'Dates (UTC)',
      'Status',
      'Phase',
      'Planned TSS',
      'Performed TSS',
      'Performed / planned TSS',
      'Planned hours',
      'Performed hours',
      'Performed / planned hours',
    ]);
    expect(within(table).getByRole('row', { name: /Week 4/ })).toHaveTextContent('Future: planned only');
    expect(screen.getByRole('note', { name: 'How to read the ratio' })).toHaveTextContent('does not measure workout quality');
  });
});
