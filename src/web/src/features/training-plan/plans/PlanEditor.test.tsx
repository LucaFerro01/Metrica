import { act, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { i18n } from '@/shared/i18n';
import {
  planComparison,
  planSummary,
  planWeek,
  planWarning,
  problem,
  SERVER_DETAIL,
  SERVER_TITLE,
  templateResponse,
  uuid,
  validationProblem,
  type PlanWarning,
} from '@/test/fakeTrainingPlanApi';
import { notInvalidated, seedDependentCaches } from '../testing/dependentCaches';
import { mountPlans, openPlan } from '@/test/mountPlans';
import { resetPersistedPreferences } from '@/test/resetPreferences';
import { APPLIED_DOCUMENT, bigDocument, SMALL_DOCUMENT } from '../testing/planSamples';

// Editor dei piani (T23; REQ-013, REQ-014, REQ-015, REQ-019, REQ-035, REQ-038, AC-008..AC-012): macrociclo, mesocicli, microcicli e
// allenamenti nei giorni; anteprima del carico con tabella; avvisi come convenzioni (mai errori); errori per campo e di coerenza dai
// codici del `type`; conflitto 409 che dice che le modifiche non salvate si scartano; applicazione e riapplicazione con i conteggi.
// «Adesso» è mercoledì 2026-12-16 (UTC). Valori sintetici.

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

const plan = planSummary(1, { name: 'Mezza di prova', weeks: 5 });
const ID = plan.id;
const appliedPlan = planSummary(1, { name: 'Mezza di prova', weeks: 5, startDate: '2026-12-21' });

async function mount(options: Parameters<typeof mountPlans>[0] = {}, name = 'Mezza di prova') {
  const view = await mountPlans({ plans: [plan], planDocuments: { [ID]: SMALL_DOCUMENT }, ...options });
  disposeTheme = view.disposeTheme;
  await openPlan(view.user, name);
  return view;
}

type Calls = { calls: { method: string; path: string; search: string; body: unknown; ifMatch: string | null }[] };
const putCall = (api: Calls) => api.calls.filter((call) => call.method === 'PUT' && call.path === `/plans/${ID}`);
type Doc = {
  mesocycles: {
    phase: string;
    microcycles: { targetHours?: number; targetTss?: number; isRecovery: boolean; workouts: { dayIndex: number; templateId: string; sport?: string }[] }[];
  }[];
  goal?: { date?: string; name?: string; raceType?: string };
  startDate?: string;
};
const savedDocument = (api: Calls, nth = 0) => (putCall(api)[nth]?.body as { document: Doc }).document;

describe('lettura del piano', () => {
  it('mostra nome, sport, struttura e carichi di ogni settimana, e la data di inizio non ancora impostata', async () => {
    const { api } = await mount();
    expect(api.calls.find((call) => call.path === `/plans/${ID}`)).toMatchObject({ method: 'GET' });
    expect(screen.getByLabelText('Nome del piano')).toHaveValue('Mezza di prova');
    expect(screen.getByLabelText('Sport')).toHaveValue('run');
    expect(screen.getByRole('heading', { level: 4, name: 'Mesociclo 1: Base' })).toBeInTheDocument();
    expect(screen.getByRole('heading', { level: 4, name: 'Mesociclo 2: Taper' })).toBeInTheDocument();
    expect(screen.getByText('Settimane totali: 5 su un massimo di 104')).toBeInTheDocument();
    expect(screen.getAllByRole('heading', { level: 5 }).map((heading) => heading.textContent)).toEqual(['Settimana 1', 'Settimana 2', 'Settimana 3', 'Settimana 4', 'Settimana 5']);
    expect(screen.getByLabelText('Ore obiettivo, settimana 2')).toHaveValue('5.5');
    expect(screen.getByLabelText('TSS obiettivo, settimana 2')).toHaveValue('');
    expect(screen.getByLabelText('Settimana di scarico, settimana 4')).toBeChecked();
    expect(screen.getByLabelText('Settimana di scarico, settimana 3')).not.toBeChecked();
    expect(screen.getByLabelText('Durata del taper del mesociclo 2 (giorni)')).toHaveValue('7');
    expect(screen.getByLabelText('Riduzione del volume del mesociclo 2 (%)')).toHaveValue('50');
    expect(screen.getByText(/Data di inizio: non ancora impostata/)).toBeInTheDocument();
  });

  it('il titolo dell\'editor prende il focus all\'apertura', async () => {
    await mount();
    expect(screen.getByRole('heading', { level: 2, name: 'Modifica il piano' })).toHaveFocus();
  });

  it('un piano che non c\'è più (404) lo dice con un testo nostro e permette di tornare all\'elenco', async () => {
    const { user, disposeTheme: dispose } = await mountPlans({ plans: [plan], override: (call) => (call.path === `/plans/${ID}` ? problem('plan-not-found', 404) : undefined) });
    disposeTheme = dispose;
    await user.click(await screen.findByRole('button', { name: 'Apri il piano: Mezza di prova' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Il piano non esiste più.');
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    await user.click(screen.getByRole('button', { name: 'Torna all\'elenco' }));
    expect(await screen.findByRole('list', { name: 'Elenco dei piani' })).toBeInTheDocument();
  });

  it('un documento che non ha la forma attesa non si modifica: errore generico, mai il documento', async () => {
    const { user, disposeTheme: dispose } = await mountPlans({ plans: [plan], planDocuments: { [ID]: { schemaVersion: 1, sport: 'run', mesocycles: 'no' } } });
    disposeTheme = dispose;
    await user.click(await screen.findByRole('button', { name: 'Apri il piano: Mezza di prova' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('La risposta del servizio non è nel formato atteso.');
    expect(screen.queryByRole('button', { name: 'Salva il piano' })).not.toBeInTheDocument();
  });
});

describe('modifica e salvataggio', () => {
  it('cambiare un carico segnala le modifiche non salvate; salva con If-Match e il documento intero, e riparte dalla versione nuova', async () => {
    const { user, api } = await mount();
    expect(screen.queryByText('Modifiche non salvate')).not.toBeInTheDocument();
    const hours = screen.getByLabelText('Ore obiettivo, settimana 2');
    await user.clear(hours);
    await user.type(hours, '7');
    expect(screen.getByText('Modifiche non salvate')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    const saved = await screen.findByText('Piano salvato.');
    expect(saved).toHaveFocus();
    expect(putCall(api)[0]).toMatchObject({ ifMatch: '"1"', body: { name: 'Mezza di prova', sport: 'run' } });
    expect(savedDocument(api).mesocycles[0]?.microcycles.map((week) => week.targetHours)).toEqual([5, 7, 6, 3]);
    expect(savedDocument(api).mesocycles[1]).toMatchObject({ phase: 'taper', taperDays: 7, taperReductionPercent: 50 });
    expect(screen.queryByText('Modifiche non salvate')).not.toBeInTheDocument();
    // La seconda modifica usa la versione nuova.
    await user.type(screen.getByLabelText('TSS obiettivo, settimana 1'), '250');
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    await waitFor(() => expect(putCall(api)).toHaveLength(2));
    expect(putCall(api)[1]?.ifMatch).toBe('"2"');
  });

  it('un carico svuotato non viene scritto nel documento (nessun null)', async () => {
    const { user, api } = await mount();
    await user.clear(screen.getByLabelText('Ore obiettivo, settimana 1'));
    await user.type(screen.getByLabelText('TSS obiettivo, settimana 1'), '200');
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    await screen.findByText('Piano salvato.');
    expect(JSON.stringify(savedDocument(api).mesocycles[0]?.microcycles[0])).toBe('{"targetTss":200,"isRecovery":false,"workouts":[]}');
  });

  it('segnare una settimana di scarico e cambiare la fase di un mesociclo finiscono nel documento', async () => {
    const { user, api } = await mount();
    await user.click(screen.getByLabelText('Settimana di scarico, settimana 2'));
    await user.selectOptions(screen.getByLabelText('Fase del mesociclo 1'), 'Sviluppo');
    expect(screen.getByRole('heading', { level: 4, name: 'Mesociclo 1: Sviluppo' })).toBeInTheDocument();
    await user.type(screen.getByLabelText('Nome del mesociclo 1 (facoltativo)'), 'Blocco invernale');
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    await screen.findByText('Piano salvato.');
    const meso = savedDocument(api).mesocycles[0] as unknown as { phase: string; name: string; microcycles: { isRecovery: boolean }[] };
    expect(meso.phase).toBe('build');
    expect(meso.name).toBe('Blocco invernale');
    expect(meso.microcycles[1]?.isRecovery).toBe(true);
  });

  it('obiettivo: data e nome della gara si scrivono nel documento (la data è un giorno UTC)', async () => {
    const { user, api } = await mount();
    await user.type(screen.getByLabelText('Nome dell\'obiettivo'), 'Mezza di prova');
    await user.type(screen.getByLabelText('Data della gara'), '2027-01-24');
    await user.type(screen.getByLabelText('Tipo di gara'), 'half-marathon');
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    await screen.findByText('Piano salvato.');
    expect(savedDocument(api).goal).toEqual({ name: 'Mezza di prova', date: '2027-01-24', raceType: 'half-marathon' });
  });

  it('modificando un piano già applicato la data di inizio del documento si conserva (altrimenti il confronto sparirebbe)', async () => {
    const { user, api } = await mount({ plans: [appliedPlan], planDocuments: { [ID]: APPLIED_DOCUMENT } });
    await user.type(screen.getByLabelText('Nome del piano'), ' bis');
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    await screen.findByText('Piano salvato.');
    expect(savedDocument(api).startDate).toBe('2026-12-21');
    expect(screen.getByText(/Data di inizio: 2026-12-21/)).toBeInTheDocument();
  });
});

describe('struttura', () => {
  it('aggiunge una settimana con i carichi dell\'ultima e porta il focus sul suo campo; la toglie riportando il focus sul pulsante', async () => {
    const { user } = await mount();
    await user.click(screen.getByRole('button', { name: 'Aggiungi una settimana al mesociclo 1' }));
    expect(screen.getByRole('heading', { level: 5, name: 'Settimana 5' })).toBeInTheDocument();
    expect(screen.getByText('Settimane totali: 6 su un massimo di 104')).toBeInTheDocument();
    expect(screen.getByLabelText('Ore obiettivo, settimana 5')).toHaveValue('3');
    expect(screen.getByLabelText('Ore obiettivo, settimana 5')).toHaveFocus();
    await user.click(screen.getByRole('button', { name: 'Rimuovi la settimana 5' }));
    expect(screen.queryByRole('heading', { level: 5, name: 'Settimana 6' })).not.toBeInTheDocument();
    expect(screen.getByText('Settimane totali: 5 su un massimo di 104')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Aggiungi una settimana al mesociclo 1' })).toHaveFocus();
  });

  it('un mesociclo ha da 1 a 6 settimane: l\'ultima non si toglie e oltre la sesta non si aggiunge, e lo dice', async () => {
    const { user } = await mount();
    expect(screen.getByRole('button', { name: 'Rimuovi la settimana 5' })).toBeDisabled();
    await user.click(screen.getByRole('button', { name: 'Aggiungi una settimana al mesociclo 1' }));
    await user.click(screen.getByRole('button', { name: 'Aggiungi una settimana al mesociclo 1' }));
    expect(screen.getByRole('button', { name: 'Aggiungi una settimana al mesociclo 1' })).toBeDisabled();
    expect(screen.getAllByText('Un mesociclo ha da 1 a 6 settimane.').length).toBeGreaterThan(0);
  });

  it('a 104 settimane non si aggiunge più nulla e lo dice', async () => {
    await mount({ plans: [planSummary(1, { name: 'Mezza di prova', weeks: 104 })], planDocuments: { [ID]: bigDocument(104) } });
    expect(screen.getByText('Settimane totali: 104 su un massimo di 104')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Aggiungi il mesociclo' })).toBeDisabled();
    expect(screen.getByText('Hai raggiunto il massimo di 104 settimane.')).toBeInTheDocument();
    const last = screen.getAllByRole('heading', { level: 4 }).length;
    expect(screen.getByRole('button', { name: `Aggiungi una settimana al mesociclo ${last}` })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Rimuovi la settimana 1' })).toBeEnabled();
  });

  it('aggiunge, sposta e rimuove mesocicli; le fasi hanno il nome italiano', async () => {
    const { user, api } = await mount();
    await user.selectOptions(screen.getByLabelText('Fase del nuovo mesociclo'), 'Picco');
    await user.click(screen.getByRole('button', { name: 'Aggiungi il mesociclo' }));
    expect(screen.getByRole('heading', { level: 4, name: 'Mesociclo 3: Picco' })).toBeInTheDocument();
    expect(screen.getByText('Settimane totali: 7 su un massimo di 104')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Sposta su il mesociclo 3' }));
    expect(screen.getByRole('heading', { level: 4, name: 'Mesociclo 2: Picco' })).toBeInTheDocument();
    expect(screen.getByRole('heading', { level: 4, name: 'Mesociclo 3: Taper' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Sposta su il mesociclo 1' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Sposta giù il mesociclo 3' })).toBeDisabled();
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    await screen.findByText('Piano salvato.');
    expect(savedDocument(api).mesocycles.map((meso) => meso.phase)).toEqual(['base', 'peak', 'taper']);
    await user.click(screen.getByRole('button', { name: 'Rimuovi il mesociclo 2' }));
    expect(screen.queryByRole('heading', { level: 4, name: /Picco/ })).not.toBeInTheDocument();
    expect(screen.getByText('Settimane totali: 5 su un massimo di 104')).toBeInTheDocument();
  });

  it('dichiara l\'intervallo di settimane di ogni fase come convenzione del servizio, che resta l\'arbitro', async () => {
    await mount();
    expect(screen.getAllByText(/Durata indicativa della fase: 2–6 settimane/).length).toBeGreaterThan(0);
    expect(screen.getAllByText(/convenzione del servizio/).length).toBeGreaterThan(0);
  });
});

describe('allenamenti nei giorni', () => {
  const run = templateResponse(1, { name: 'Corsa lenta', sport: 'run' });
  const ride = templateResponse(2, { name: 'Giro in bici', sport: 'ride' });

  it('elenca i template dello sport del piano, aggiunge un allenamento in un giorno e lo salva nel documento', async () => {
    const { user, api } = await mount({ templates: [run, ride] });
    await user.click(screen.getByRole('button', { name: 'Aggiungi un allenamento alla settimana 2' }));
    const template = await screen.findByLabelText('Template dell\'allenamento 1, settimana 2');
    expect(template).toHaveFocus();
    expect(api.calls.some((call) => call.method === 'GET' && call.path === '/templates' && call.search === '?sport=run')).toBe(true);
    expect(within(template).getByRole('option', { name: 'Corsa lenta' })).toBeInTheDocument();
    expect(within(template).queryByRole('option', { name: 'Giro in bici' })).not.toBeInTheDocument();
    await user.selectOptions(template, 'Corsa lenta');
    await user.selectOptions(screen.getByLabelText('Giorno dell\'allenamento 1, settimana 2'), 'Giorno 3');
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    await screen.findByText('Piano salvato.');
    expect(savedDocument(api).mesocycles[0]?.microcycles[1]?.workouts).toEqual([{ dayIndex: 2, templateId: run.id }]);
  });

  it('senza scegliere il template il servizio dice «obbligatorio» sul campo giusto', async () => {
    const { user } = await mount({
      templates: [run],
      planValidate: () => [['document.mesocycles[0].microcycles[1].workouts[0].templateId', 'required']],
    });
    await user.click(screen.getByRole('button', { name: 'Aggiungi un allenamento alla settimana 2' }));
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    const template = await screen.findByLabelText('Template dell\'allenamento 1, settimana 2');
    await waitFor(() => expect(template).toHaveAttribute('aria-invalid', 'true'));
    expect(template).toHaveFocus();
    expect(screen.getByText('Il campo è obbligatorio.')).toBeInTheDocument();
  });

  it('un template che non è più nella libreria resta visibile come tale e si può togliere', async () => {
    const first = SMALL_DOCUMENT.mesocycles[0]!;
    const withWorkout = {
      ...SMALL_DOCUMENT,
      mesocycles: [{ ...first, microcycles: [{ targetHours: 5, isRecovery: false, workouts: [{ dayIndex: 1, templateId: uuid(77) }] }, ...first.microcycles.slice(1)] }, SMALL_DOCUMENT.mesocycles[1]!],
    };
    const { user } = await mount({ templates: [run], planDocuments: { [ID]: withWorkout } });
    const template = await screen.findByLabelText('Template dell\'allenamento 1, settimana 1');
    expect(within(template).getByRole('option', { name: 'Template non più disponibile' })).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Rimuovi l\'allenamento 1, settimana 1' }));
    expect(screen.queryByLabelText('Template dell\'allenamento 1, settimana 1')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Aggiungi un allenamento alla settimana 1' })).toHaveFocus();
  });

  it('i giorni mostrano la data UTC quando le date del piano sono note', async () => {
    const { user } = await mount({ plans: [appliedPlan], planDocuments: { [ID]: APPLIED_DOCUMENT }, templates: [run] });
    await user.click(screen.getByRole('button', { name: 'Aggiungi un allenamento alla settimana 2' }));
    const day = await screen.findByLabelText('Giorno dell\'allenamento 1, settimana 2');
    expect(within(day).getByRole('option', { name: 'Giorno 1 (28 dicembre)' })).toBeInTheDocument();
    expect(within(day).getByRole('option', { name: 'Giorno 7 (3 gennaio)' })).toBeInTheDocument();
  });
});

describe('avvisi di convenzione', () => {
  const warnings = [
    planWarning('load-increase-over-10-percent', 'mesocycles[0].microcycles[1]', 'Il carico sale del 25% rispetto alla settimana di riferimento, oltre il 10%: avviso, convenzione, non soglia di sicurezza.'),
    planWarning('no-recovery-week-over-4', 'mesocycles[0].microcycles[2]'),
    planWarning('taper-shorter-than-7-days', 'mesocycles[1]'),
    planWarning('goal-date-past', 'goal.date'),
    planWarning('un-codice-del-futuro', 'mesocycles[0]'),
  ];

  it('li mostra come avvisi (mai come errori), con la settimana e la dichiarazione di convenzione; non bloccano nulla', async () => {
    const { user, api } = await mount({ planWarnings: { [ID]: warnings } });
    const region = screen.getByRole('region', { name: 'Avvisi di convenzione' });
    expect(region).toHaveTextContent('Sono convenzioni di allenamento, non soglie di sicurezza né indicazioni mediche: non bloccano il salvataggio.');
    const items = within(region).getAllByRole('listitem');
    expect(items).toHaveLength(5);
    expect(items[0]).toHaveTextContent('Settimana 2: il carico sale di oltre il 10% rispetto alla settimana di riferimento.');
    expect(items[0]).toHaveTextContent('È una convenzione di allenamento, non una soglia di sicurezza.');
    expect(items[0]).toHaveTextContent('Il carico sale del 25% rispetto alla settimana di riferimento');
    expect(items[1]).toHaveTextContent('Settimana 3: più di 4 settimane consecutive senza una settimana di scarico.');
    expect(items[2]).toHaveTextContent('Mesociclo 2: il taper dura meno di 7 giorni.');
    expect(items[3]).toHaveTextContent('La data dell\'obiettivo è già passata.');
    expect(items[4]).toHaveTextContent('Avviso del servizio');
    expect(within(region).queryByRole('alert')).not.toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    // Si può salvare comunque.
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    await screen.findByText('Piano salvato.');
    expect(putCall(api)).toHaveLength(1);
  });

  it('senza avvisi lo dice, e con modifiche non salvate precisa che gli avvisi riguardano la versione salvata', async () => {
    const { user } = await mount();
    const region = screen.getByRole('region', { name: 'Avvisi di convenzione' });
    expect(region).toHaveTextContent('Nessun avviso sull\'ultima versione salvata.');
    await user.type(screen.getByLabelText('Nome del piano'), 'x');
    expect(region).toHaveTextContent('Gli avvisi si riferiscono all\'ultima versione salvata, non alle modifiche in corso.');
  });

  it('dopo il salvataggio gli avvisi sono quelli della risposta del servizio', async () => {
    const planWarnings: Record<string, PlanWarning[]> = {};
    const { user } = await mount({ planWarnings });
    expect(screen.getByRole('region', { name: 'Avvisi di convenzione' })).toHaveTextContent('Nessun avviso');
    planWarnings[ID] = [planWarning('no-recovery-week-over-4', 'mesocycles[0].microcycles[2]')];
    await user.type(screen.getByLabelText('Nome del piano'), 'x');
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    await screen.findByText('Piano salvato.');
    const region = screen.getByRole('region', { name: 'Avvisi di convenzione' });
    expect(within(region).getAllByRole('listitem')).toHaveLength(1);
    expect(region).toHaveTextContent('Settimana 3: più di 4 settimane consecutive senza una settimana di scarico.');
  });
});

describe('anteprima del carico', () => {
  it('ha un grafico con nome e legenda, e la stessa serie in una tabella accessibile con scarico e vuoti dichiarati', async () => {
    const { user } = await mount();
    expect(screen.getByRole('img', { name: 'Carico settimanale obiettivo in ore, per settimana del piano' })).toBeInTheDocument();
    const legend = screen.getByRole('list', { name: 'Legenda' });
    expect(legend).toHaveTextContent('Settimane di carico');
    expect(legend).toHaveTextContent('Settimane di scarico');
    await user.click(screen.getByRole('button', { name: 'Mostra la tabella dei valori' }));
    const table = screen.getByRole('table', { name: 'Carico obiettivo per settimana' });
    const rows = within(table).getAllByRole('row');
    expect(rows).toHaveLength(6);
    expect(within(rows[4] as HTMLElement).getByRole('rowheader', { name: 'Settimana 4' })).toBeInTheDocument();
    expect(rows[4]).toHaveTextContent('Base');
    expect(rows[4]).toHaveTextContent('Sì');
    expect(rows[5]).toHaveTextContent('Taper');
    expect(within(rows[2] as HTMLElement).getAllByRole('cell').map((cell) => cell.textContent)).toContain('—'); // TSS non impostato
  });

  it('segue le modifiche non salvate (l\'anteprima è del documento in corso)', async () => {
    const { user } = await mount();
    await user.click(screen.getByRole('button', { name: 'Mostra la tabella dei valori' }));
    const hours = screen.getByLabelText('Ore obiettivo, settimana 2');
    await user.clear(hours);
    await user.type(hours, '9');
    const row = within(screen.getByRole('table', { name: 'Carico obiettivo per settimana' })).getByRole('row', { name: /Settimana 2/ });
    expect(row).toHaveTextContent('9');
  });

  it('si può scegliere TSS o ore; i valori mancanti si dichiarano e nel grafico sono vuoti', async () => {
    const first = SMALL_DOCUMENT.mesocycles[0]!;
    const document_ = {
      ...SMALL_DOCUMENT,
      mesocycles: [{ ...first, microcycles: [{ targetTss: 300, targetHours: 5, isRecovery: false, workouts: [] }, ...first.microcycles.slice(1)] }, SMALL_DOCUMENT.mesocycles[1]!],
    };
    const { user } = await mount({ planDocuments: { [ID]: document_ } });
    const metric = screen.getByLabelText('Grandezza dell\'anteprima');
    expect(within(metric).getByRole('option', { name: 'TSS obiettivo' })).toBeEnabled();
    await user.selectOptions(metric, 'TSS obiettivo');
    expect(screen.getByRole('img', { name: 'Carico settimanale obiettivo in TSS, per settimana del piano' })).toBeInTheDocument();
    expect(screen.getByText('4 settimane senza questo valore: nel grafico sono vuote.')).toBeInTheDocument();
  });

  it('senza TSS nel piano l\'opzione TSS è disabilitata', async () => {
    await mount();
    expect(within(screen.getByLabelText('Grandezza dell\'anteprima')).getByRole('option', { name: 'TSS obiettivo' })).toBeDisabled();
  });

  it('senza nessun carico dice cosa fare invece di disegnare un grafico vuoto', async () => {
    const { user, disposeTheme: dispose } = await mountPlans();
    disposeTheme = dispose;
    await user.click(await screen.findByRole('button', { name: 'Nuovo piano' }));
    expect(await screen.findByText('Nessuna settimana ha un carico obiettivo: inserisci TSS o ore per vedere l\'anteprima.')).toBeInTheDocument();
    expect(screen.queryByRole('img', { name: /Carico settimanale obiettivo/ })).not.toBeInTheDocument();
  });

  it('con date note la tabella ha la colonna delle date UTC', async () => {
    const { user } = await mount({ plans: [appliedPlan], planDocuments: { [ID]: APPLIED_DOCUMENT } });
    await user.click(screen.getByRole('button', { name: 'Mostra la tabella dei valori' }));
    const table = screen.getByRole('table', { name: 'Carico obiettivo per settimana' });
    expect(within(table).getByRole('columnheader', { name: 'Date (UTC)' })).toBeInTheDocument();
    expect(within(table).getByRole('row', { name: /Settimana 2/ })).toHaveTextContent('2026-12-28 – 2027-01-03');
    expect(screen.queryByText(/Date dedotte dalla data della gara/)).not.toBeInTheDocument();
  });

  it('senza data di inizio ma con la gara le date sono dedotte e il testo lo dichiara', async () => {
    const deduced = { ...APPLIED_DOCUMENT, startDate: undefined };
    const { user } = await mount({ planDocuments: { [ID]: deduced } });
    await user.click(screen.getByRole('button', { name: 'Mostra la tabella dei valori' }));
    expect(screen.getByText(/Date dedotte dalla data della gara: l'ultimo giorno del piano è il giorno di gara/)).toBeInTheDocument();
    expect(within(screen.getByRole('table', { name: 'Carico obiettivo per settimana' })).getByRole('row', { name: /Settimana 1/ })).toHaveTextContent('2026-12-21 – 2026-12-27');
  });

  it('senza nessuna data la colonna delle date non c\'è', async () => {
    const { user } = await mount();
    await user.click(screen.getByRole('button', { name: 'Mostra la tabella dei valori' }));
    expect(screen.queryByRole('columnheader', { name: 'Date (UTC)' })).not.toBeInTheDocument();
  });
});

describe('errori del salvataggio', () => {
  it('errori per campo dai codici del type: testo nostro sul campo, riepilogo, focus sul primo campo non valido; mai il testo del server', async () => {
    const { user } = await mount({
      planValidate: () => [
        ['document.mesocycles[0].microcycles[1].targetHours', 'out-of-range'],
        ['name', 'required'],
      ],
    });
    await user.clear(screen.getByLabelText('Nome del piano'));
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    expect(await screen.findByText('Il piano non è stato salvato: correggi i 2 campi evidenziati.')).toBeInTheDocument();
    const name = screen.getByLabelText('Nome del piano');
    expect(name).toHaveAttribute('aria-invalid', 'true');
    expect(name).toHaveFocus();
    expect(screen.getByLabelText('Ore obiettivo, settimana 2')).toHaveAttribute('aria-invalid', 'true');
    expect(screen.getByText('Valore fuori dall\'intervallo consentito.')).toBeInTheDocument();
    expect(screen.getByText('Il campo è obbligatorio.')).toBeInTheDocument();
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
    // Modificare un campo toglie gli errori (si salva di nuovo).
    await user.type(screen.getByLabelText('Nome del piano'), 'Nuovo nome');
    expect(screen.getByLabelText('Nome del piano')).not.toHaveAttribute('aria-invalid');
  });

  it('un solo campo usa il singolare', async () => {
    const { user } = await mount({ planValidate: () => [['document.goal.raceType', 'out-of-range']] });
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    expect(await screen.findByText('Il piano non è stato salvato: correggi il campo evidenziato.')).toBeInTheDocument();
    expect(screen.getByLabelText('Tipo di gara')).toHaveAttribute('aria-invalid', 'true');
  });

  it('errori di coerenza (buchi, fasi fuori ordine, taper che non termina alla gara) sono errori in parole, accanto ai campi', async () => {
    const { user } = await mount({
      planValidate: () => [
        ['document.goal.date', 'taper-not-at-race'],
        ['document.mesocycles[1].phase', 'phase-order'],
        ['document.mesocycles[1].startWeek', 'gap'],
      ],
    });
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    const alert = await screen.findByRole('alert', { name: 'Il piano non è coerente' });
    expect(alert).toHaveTextContent('Il taper non termina il giorno della gara');
    expect(alert).toHaveTextContent('Mesociclo 2: l\'ordine delle fasi non è valido');
    expect(alert).toHaveTextContent('Mesociclo 2: tra questo mesociclo e il precedente c\'è un buco di settimane');
    expect(screen.getByLabelText('Data della gara')).toHaveAttribute('aria-invalid', 'true');
    expect(screen.getByLabelText('Fase del mesociclo 2')).toHaveAttribute('aria-invalid', 'true');
  });

  it('un codice di errore sconosciuto ha un testo generico (non rompe nulla)', async () => {
    const { user } = await mount({ planValidate: () => [['document.mesocycles[0].microcycles[0].targetTss', 'codice-del-futuro']] });
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    expect(await screen.findByText('Valore non valido.')).toBeInTheDocument();
  });

  it('un errore su un campo che l\'editor non mostra è riconosciuto nel riepilogo (non si perde)', async () => {
    const { user } = await mount({ planValidate: () => [['body', 'unknown-field']] });
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    expect(await screen.findByText(/Alcuni errori non riguardano un campo che puoi modificare/)).toBeInTheDocument();
  });

  it('errore del servizio: testo nostro, mai quello del server', async () => {
    const { user } = await mount({ override: (call) => (call.method === 'PUT' ? problem('internal-error', 500) : undefined) });
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Il servizio dei piani ha avuto un problema: riprova tra poco.');
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
  });

  it('428 e 400 di If-Match non sono per l\'utente: testo generico, senza codici', async () => {
    const { user } = await mount({ override: (call) => (call.method === 'PUT' ? problem('precondition-required', 428) : undefined) });
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Non è stato possibile completare l\'operazione.');
    expect(alert).not.toHaveTextContent(/428|precondition|If-Match/);
  });

  it('409: dice che il piano è cambiato altrove e che le modifiche non salvate vengono scartate; «Ricarica il piano» riparte dai dati del servizio', async () => {
    const { user, api } = await mount();
    const hours = screen.getByLabelText('Ore obiettivo, settimana 2');
    await user.clear(hours);
    await user.type(hours, '9');
    api.plans.set(ID, { ...plan, version: 2, name: 'Nome cambiato altrove' });
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Il piano è stato modificato altrove');
    expect(alert).toHaveTextContent('le modifiche non salvate vengono scartate');
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    await user.click(within(alert).getByRole('button', { name: 'Ricarica il piano' }));
    expect(await screen.findByText('Piano ricaricato.')).toBeInTheDocument();
    expect(screen.getByLabelText('Nome del piano')).toHaveValue('Nome cambiato altrove');
    expect(screen.getByLabelText('Ore obiettivo, settimana 2')).toHaveValue('5.5');
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    await waitFor(() => expect(putCall(api)).toHaveLength(2));
    expect(putCall(api)[1]?.ifMatch).toBe('"2"');
  });
});

describe('applica al calendario', () => {
  it('propone il lunedì successivo a oggi (UTC), dichiara i giorni UTC e applica con If-Match e la data scelta', async () => {
    const { user, api } = await mount();
    const day = screen.getByLabelText('Data di inizio dell\'applicazione');
    expect(day).toHaveValue('2026-12-21');
    expect(screen.getByText(/giorni UTC/)).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Applica al calendario' }));
    const result = await screen.findByRole('region', { name: 'Esito dell\'applicazione' });
    expect(api.calls.find((c) => c.path === `/plans/${ID}/apply`)).toMatchObject({ method: 'POST', ifMatch: '"1"', body: { startDate: '2026-12-21' } });
    expect(result).toHaveFocus();
    expect(result).toHaveTextContent('Sostituite: 0');
    expect(result).toHaveTextContent('Aggiunte: 0');
    expect(result).toHaveTextContent('Preservate: 0');
    expect(screen.getByRole('link', { name: 'Vai al calendario' })).toHaveAttribute('href', '/calendario');
    // La data di inizio del piano è ora quella applicata, e il pulsante diventa «Riapplica».
    expect(screen.getByText(/Data di inizio: 2026-12-21/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Riapplica al calendario' })).toBeInTheDocument();
  });

  it('una data scelta dall\'atleta si invia così com\'è; senza data non parte', async () => {
    const { user, api } = await mount();
    const day = screen.getByLabelText('Data di inizio dell\'applicazione');
    await user.clear(day);
    await user.click(screen.getByRole('button', { name: 'Applica al calendario' }));
    expect(await screen.findByText('Il campo è obbligatorio.')).toBeInTheDocument();
    expect(api.calls.some((c) => c.path.endsWith('/apply'))).toBe(false);
    await user.type(day, '2026-12-28');
    await user.click(screen.getByRole('button', { name: 'Applica al calendario' }));
    await screen.findByRole('region', { name: 'Esito dell\'applicazione' });
    expect(api.calls.find((c) => c.path.endsWith('/apply'))?.body).toEqual({ startDate: '2026-12-28' });
  });

  it('con modifiche non salvate l\'applicazione è disabilitata e dice perché (usa la versione salvata)', async () => {
    const { user } = await mount();
    await user.type(screen.getByLabelText('Nome del piano'), 'x');
    expect(screen.getByRole('button', { name: 'Applica al calendario' })).toBeDisabled();
    expect(screen.getByText('Salva le modifiche prima di applicare: l\'applicazione usa la versione salvata del piano.')).toBeInTheDocument();
  });

  it('la riapplicazione chiede conferma dicendo cosa sostituisce e cosa conserva, poi mostra sostituite e preservate con i motivi', async () => {
    const { user, api } = await mount({
      plans: [appliedPlan],
      planDocuments: { [ID]: APPLIED_DOCUMENT },
      applyResults: [
        {
          replaced: 3,
          added: 2,
          unchanged: 4,
          preserved: 3,
          preservedEntries: [
            { entryId: uuid(501), reason: 'past' },
            { entryId: uuid(502), reason: 'matched' },
            { entryId: uuid(503), reason: 'modified' },
          ],
        },
      ],
    });
    expect(screen.getByLabelText('Data di inizio dell\'applicazione')).toHaveValue('2026-12-21');
    await user.click(screen.getByRole('button', { name: 'Riapplica al calendario' }));
    expect(screen.getByText(/sostituisce solo le voci del piano future, non abbinate e non modificate a mano/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Annulla' })).toHaveFocus();
    expect(api.calls.some((c) => c.path.endsWith('/apply'))).toBe(false);
    await user.click(screen.getByRole('button', { name: 'Conferma la riapplicazione' }));
    const result = await screen.findByRole('region', { name: 'Esito dell\'applicazione' });
    expect(within(result).getAllByRole('listitem').map((item) => item.textContent)).toEqual([
      'Sostituite: 3',
      'Aggiunte: 2',
      'Rimaste uguali: 4',
      'Preservate: 3 (1 già passata, 1 abbinata a un\'attività, 1 modificata a mano)',
    ]);
    expect(api.calls.find((c) => c.path.endsWith('/apply'))).toMatchObject({ ifMatch: '"1"', body: { startDate: '2026-12-21' } });
  });

  it('«Annulla» nella conferma di riapplicazione non scrive nulla e riporta il focus su «Riapplica»', async () => {
    const { user, api } = await mount({ plans: [appliedPlan], planDocuments: { [ID]: APPLIED_DOCUMENT } });
    await user.click(screen.getByRole('button', { name: 'Riapplica al calendario' }));
    await user.click(screen.getByRole('button', { name: 'Annulla' }));
    expect(screen.getByRole('button', { name: 'Riapplica al calendario' })).toHaveFocus();
    expect(api.calls.some((c) => c.path.endsWith('/apply'))).toBe(false);
  });

  it('un motivo di preservazione sconosciuto non rompe il testo', async () => {
    const { user } = await mount({
      plans: [appliedPlan],
      planDocuments: { [ID]: APPLIED_DOCUMENT },
      applyResults: [{ preserved: 1, preservedEntries: [{ entryId: uuid(501), reason: 'motivo-del-futuro' }] }],
    });
    await user.click(screen.getByRole('button', { name: 'Riapplica al calendario' }));
    await user.click(screen.getByRole('button', { name: 'Conferma la riapplicazione' }));
    expect(await screen.findByText('Preservate: 1 (1 per un altro motivo)')).toBeInTheDocument();
  });

  it('errori di applicazione: piano o template non validi in parole, limite di voci, conflitto con avviso di modifiche scartate', async () => {
    let mode: 'invalid' | 'conflict' | 'limit' = 'invalid';
    const { user } = await mount({
      override: (call) => {
        if (!call.path.endsWith('/apply')) return undefined;
        if (mode === 'invalid') return validationProblem(['document.mesocycles[0].microcycles[0].workouts[0].templateId', 'template-not-found']);
        if (mode === 'conflict') return problem('version-conflict', 409);
        return problem('limit-exceeded', 409);
      },
    });
    await user.click(screen.getByRole('button', { name: 'Applica al calendario' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Il piano non può essere applicato: controlla la data di inizio e che i template degli allenamenti esistano ancora e siano dello sport del piano.');
    mode = 'limit';
    await user.click(screen.getByRole('button', { name: 'Applica al calendario' }));
    await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent('Il calendario ha raggiunto il numero massimo di voci'));
    mode = 'conflict';
    await user.click(screen.getByRole('button', { name: 'Applica al calendario' }));
    await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent('le modifiche non salvate vengono scartate'));
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
  });

  it('dopo l\'applicazione il confronto si rilegge (cache invalidata)', async () => {
    const { user, api } = await mount({ plans: [appliedPlan], planDocuments: { [ID]: APPLIED_DOCUMENT } });
    await screen.findByRole('table', { name: 'Confronto settimanale tra carico pianificato e svolto' });
    const before = api.calls.filter((c) => c.path === `/plans/${ID}/comparison`).length;
    await user.click(screen.getByRole('button', { name: 'Riapplica al calendario' }));
    await user.click(screen.getByRole('button', { name: 'Conferma la riapplicazione' }));
    await screen.findByRole('region', { name: 'Esito dell\'applicazione' });
    await waitFor(() => expect(api.calls.filter((c) => c.path === `/plans/${ID}/comparison`).length).toBeGreaterThan(before));
  });
});

describe('confronto e piano salvato', () => {
  const weeksFor = (planned: number) => Array.from({ length: 5 }, (_, i) => planWeek(i, ['2026-12-21', '2026-12-28', '2027-01-04', '2027-01-11', '2027-01-18'][i]!, { plannedTss: planned, plannedTargetTss: planned }));

  it('dopo un salvataggio il confronto si rilegge e mostra il pianificato nuovo', async () => {
    const comparison = { [ID]: planComparison(ID, weeksFor(300)) };
    const { user, api } = await mount({ plans: [appliedPlan], planDocuments: { [ID]: APPLIED_DOCUMENT }, comparison });
    const table = await screen.findByRole('table', { name: 'Confronto settimanale tra carico pianificato e svolto' });
    expect(within(table).getByRole('row', { name: /Settimana 1\b/ })).toHaveTextContent('300 (obiettivo)');
    const before = api.calls.filter((c) => c.path === `/plans/${ID}/comparison`).length;
    comparison[ID] = planComparison(ID, weeksFor(450));
    await user.type(screen.getByLabelText('TSS obiettivo, settimana 1'), '450');
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    await screen.findByText('Piano salvato.');
    await waitFor(() => expect(api.calls.filter((c) => c.path === `/plans/${ID}/comparison`).length).toBeGreaterThan(before));
    await waitFor(() => expect(within(screen.getByRole('table', { name: 'Confronto settimanale tra carico pianificato e svolto' })).getByRole('row', { name: /Settimana 1\b/ })).toHaveTextContent('450 (obiettivo)'));
  });

  it('dopo «Ricarica il piano» (conflitto) il confronto si rilegge', async () => {
    const { user, api } = await mount({ plans: [appliedPlan], planDocuments: { [ID]: APPLIED_DOCUMENT }, comparison: { [ID]: planComparison(ID, weeksFor(300)) } });
    await screen.findByRole('table', { name: 'Confronto settimanale tra carico pianificato e svolto' });
    const before = api.calls.filter((c) => c.path === `/plans/${ID}/comparison`).length;
    api.plans.set(ID, { ...appliedPlan, version: 2 });
    await user.type(screen.getByLabelText('Nome del piano'), 'x');
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    await user.click(within(await screen.findByRole('alert')).getByRole('button', { name: 'Ricarica il piano' }));
    await screen.findByText('Piano ricaricato.');
    await waitFor(() => expect(api.calls.filter((c) => c.path === `/plans/${ID}/comparison`).length).toBeGreaterThan(before));
  });
});

describe('piano multisport', () => {
  const run = templateResponse(1, { name: 'Corsa lenta', sport: 'run' });
  const ride = templateResponse(2, { name: 'Giro in bici', sport: 'ride' });
  const swim = templateResponse(3, { name: 'Vasche', sport: 'swim' });

  it('elenca i template di ogni sport (con lo sport nell\'etichetta), e salva quello scelto senza errori di sport', async () => {
    const multi = planSummary(1, { name: 'Mezza di prova', weeks: 5, sport: 'multisport' });
    const { user, api } = await mount({ plans: [multi], planDocuments: { [ID]: { ...SMALL_DOCUMENT, sport: 'multisport' } }, templates: [run, ride, swim] });
    await user.click(screen.getByRole('button', { name: 'Aggiungi un allenamento alla settimana 2' }));
    const template = await screen.findByLabelText('Template dell\'allenamento 1, settimana 2');
    expect(api.calls.some((call) => call.method === 'GET' && call.path === '/templates' && call.search === '')).toBe(true);
    expect(within(template).getByRole('option', { name: 'Corsa lenta (Corsa)' })).toBeInTheDocument();
    expect(within(template).getByRole('option', { name: 'Giro in bici (Bici)' })).toBeInTheDocument();
    expect(within(template).getByRole('option', { name: 'Vasche (Nuoto)' })).toBeInTheDocument();
    await user.selectOptions(template, 'Corsa lenta (Corsa)');
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    await screen.findByText('Piano salvato.');
    expect(savedDocument(api).mesocycles[0]?.microcycles[1]?.workouts).toEqual([{ dayIndex: 0, templateId: run.id }]);
  });

  it('un piano di un solo sport continua a mostrare solo i template di quello sport, senza lo sport nell\'etichetta', async () => {
    const { user } = await mount({ templates: [run, ride] });
    await user.click(screen.getByRole('button', { name: 'Aggiungi un allenamento alla settimana 2' }));
    const template = await screen.findByLabelText('Template dell\'allenamento 1, settimana 2');
    expect(within(template).getByRole('option', { name: 'Corsa lenta' })).toBeInTheDocument();
    expect(within(template).queryByRole('option', { name: /Giro in bici/ })).not.toBeInTheDocument();
  });
});

describe('cambio di sport del piano (T23, nota di revisione)', () => {
  const tpl = templateResponse(1, { name: 'Corsa lenta', sport: 'run' });
  const withWorkouts = {
    ...SMALL_DOCUMENT,
    mesocycles: [
      {
        ...SMALL_DOCUMENT.mesocycles[0],
        microcycles: [
          { targetHours: 5, isRecovery: false, workouts: [{ dayIndex: 0, templateId: tpl.id }, { dayIndex: 2, templateId: tpl.id }] },
          ...(SMALL_DOCUMENT.mesocycles[0]?.microcycles.slice(1) ?? []),
        ],
      },
      ...SMALL_DOCUMENT.mesocycles.slice(1),
    ],
  } as never;

  it('con allenamenti già inseriti avvisa (senza bloccare) che quelli di un altro sport vanno controllati; ripristinando lo sport l\'avviso sparisce', async () => {
    const { user, api } = await mount({ planDocuments: { [ID]: withWorkouts }, templates: [tpl] });
    expect(screen.queryByRole('note', { name: 'Sport cambiato' })).not.toBeInTheDocument();
    await user.selectOptions(screen.getByLabelText('Sport'), 'ride');
    const note = await screen.findByRole('note', { name: 'Sport cambiato' });
    expect(note).toHaveTextContent('2 allenamenti');
    expect(note).toHaveTextContent(/altro sport/);
    expect(screen.getByRole('button', { name: 'Salva il piano' })).toBeEnabled();
    await user.selectOptions(screen.getByLabelText('Sport'), 'run');
    expect(screen.queryByRole('note', { name: 'Sport cambiato' })).not.toBeInTheDocument();
    expect(putCall(api)).toHaveLength(0);
  });

  it('senza allenamenti nel piano non c\'è nulla da avvisare', async () => {
    const { user } = await mount();
    await user.selectOptions(screen.getByLabelText('Sport'), 'ride');
    expect(screen.queryByRole('note', { name: 'Sport cambiato' })).not.toBeInTheDocument();
  });
});

describe('le scritture dei piani rileggono ciò che ne dipende (T24, nota di revisione)', () => {
  it('salvare, applicare ed eliminare un piano segnano da rileggere Dashboard, abbinamenti e confronto', async () => {
    const { user, queryClient } = await mount({ plans: [appliedPlan], planDocuments: { [ID]: APPLIED_DOCUMENT } });
    seedDependentCaches(queryClient, uuid(501), uuid(777));
    await user.clear(screen.getByLabelText('Nome del piano'));
    await user.type(screen.getByLabelText('Nome del piano'), 'Mezza rinominata');
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    await screen.findByText('Piano salvato.');
    await waitFor(() => expect(notInvalidated(queryClient, uuid(501), uuid(777))).toEqual([]));

    seedDependentCaches(queryClient, uuid(501), uuid(777));
    await user.click(screen.getByRole('button', { name: 'Riapplica al calendario' }));
    await user.click(await screen.findByRole('button', { name: 'Conferma la riapplicazione' }));
    await screen.findByRole('region', { name: 'Esito dell\'applicazione' });
    await waitFor(() => expect(notInvalidated(queryClient, uuid(501), uuid(777))).toEqual([]));

    seedDependentCaches(queryClient, uuid(501), uuid(777));
    await user.click(screen.getByRole('button', { name: 'Elimina il piano' }));
    await user.click(screen.getByRole('button', { name: 'Conferma l\'eliminazione' }));
    await screen.findByText(/eliminato/);
    await waitFor(() => expect(notInvalidated(queryClient, uuid(501), uuid(777))).toEqual([]));
  });
});

describe('inglese', () => {
  it('editor, avvisi e applicazione in inglese', async () => {
    await mount({ planWarnings: { [ID]: [planWarning('no-recovery-week-over-4', 'mesocycles[0].microcycles[2]')] } });
    await act(async () => {
      await i18n.changeLanguage('en');
    });
    expect(await screen.findByRole('heading', { level: 2, name: 'Edit the plan' })).toBeInTheDocument();
    expect(screen.getByRole('region', { name: 'Convention warnings' })).toHaveTextContent('They are training conventions, not safety thresholds or medical advice');
    expect(screen.getByRole('heading', { level: 4, name: 'Mesocycle 1: Base' })).toBeInTheDocument();
    expect(screen.getByLabelText('Target hours, week 2')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Apply to the calendar' })).toBeInTheDocument();
    expect(screen.getByRole('img', { name: 'Weekly target load in hours, by plan week' })).toBeInTheDocument();
  });
});
