import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { i18n } from '@/shared/i18n';
import { planSummary, problem, SERVER_DETAIL, SERVER_TITLE } from '@/test/fakeTrainingPlanApi';
import { mountPlans, openPlan } from '@/test/mountPlans';
import { resetPersistedPreferences } from '@/test/resetPreferences';
import { APPLIED_DOCUMENT, SMALL_DOCUMENT } from '../testing/planSamples';

// Pagina Piani (T23; REQ-013, REQ-020, REQ-035, REQ-038): elenco con stato di applicazione, nuovo piano, cancellazione con conferma,
// creazione da una bozza con le ipotesi mostrate, modifica e conferma. «Adesso» è mercoledì 2026-12-16 (UTC). Valori sintetici.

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

async function mount(options: Parameters<typeof mountPlans>[0] = {}, extra?: Parameters<typeof mountPlans>[1]) {
  const view = await mountPlans(options, extra);
  disposeTheme = view.disposeTheme;
  return view;
}

const applied = planSummary(1, { name: 'Mezza di primavera', goalName: 'Mezza di prova', goalDate: '2027-01-24', startDate: '2026-12-21', weeks: 5 });
const free = planSummary(2, { name: 'Base libera', sport: 'ride', weeks: 8 });

describe('elenco', () => {
  it('mostra sport, settimane, obiettivo e stato di applicazione di ogni piano, e quanti ne restano', async () => {
    await mount({ plans: [applied, free] });
    const list = await screen.findByRole('list', { name: 'Elenco dei piani' });
    const items = within(list).getAllByRole('listitem');
    expect(items).toHaveLength(2);
    expect(within(items[0] as HTMLElement).getByRole('heading', { level: 3, name: 'Mezza di primavera' })).toBeInTheDocument();
    expect(items[0]).toHaveTextContent('Corsa · 5 settimane · Obiettivo: Mezza di prova, 2027-01-24 · Applicato dal 2026-12-21');
    expect(items[1]).toHaveTextContent('Bici · 8 settimane · Nessun obiettivo · Non ancora applicato');
    expect(screen.getByText('2 piani su un massimo di 50')).toBeInTheDocument();
  });

  it('una settimana e un piano al singolare', async () => {
    await mount({ plans: [planSummary(1, { weeks: 1 })] });
    const item = within(await screen.findByRole('list', { name: 'Elenco dei piani' })).getByRole('listitem');
    expect(item).toHaveTextContent('1 settimana');
    expect(screen.getByText('1 piano su un massimo di 50')).toBeInTheDocument();
  });

  it('mentre carica mostra uno stato accessibile', async () => {
    let release: () => void = () => undefined;
    await mount({ plans: [applied] }, { holdPlans: new Promise<void>((resolve) => (release = resolve)) });
    expect(await screen.findByText('Caricamento dei piani…')).toBeInTheDocument();
    release();
    expect(await screen.findByRole('list', { name: 'Elenco dei piani' })).toBeInTheDocument();
  });

  it('senza piani mostra lo stato vuoto con le due vie per iniziare', async () => {
    await mount();
    expect(await screen.findByText('Non hai ancora nessun piano: creane uno o parti da una bozza.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Nuovo piano' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Crea da una bozza' })).toBeInTheDocument();
  });

  it('un errore del servizio mostra un testo nostro con «Riprova», mai quello del server', async () => {
    let failing = true;
    const { api } = await mount({ plans: [applied], override: (call) => (failing && call.path === '/plans' ? problem('internal-error', 500) : undefined) });
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Non è stato possibile caricare i piani.');
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
    failing = false;
    await userEvent.click(within(alert).getByRole('button', { name: 'Riprova' }));
    expect(await screen.findByRole('list', { name: 'Elenco dei piani' })).toBeInTheDocument();
    expect(api.calls.filter((call) => call.path === '/plans')).toHaveLength(2);
  });
});

describe('nuovo piano', () => {
  it('«Nuovo piano» apre l\'editor con il titolo in primo piano; «Torna all\'elenco» riporta il focus su «Nuovo piano»', async () => {
    const { user } = await mount({ plans: [applied] });
    await user.click(await screen.findByRole('button', { name: 'Nuovo piano' }));
    expect(await screen.findByRole('heading', { level: 2, name: 'Nuovo piano' })).toHaveFocus();
    expect(screen.getByLabelText('Sport')).toHaveValue('run');
    expect(screen.getByRole('heading', { level: 4, name: 'Mesociclo 1: Base' })).toBeInTheDocument();
    expect(screen.getByText('Settimane totali: 4 su un massimo di 104')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Torna all\'elenco' }));
    expect(await screen.findByRole('list', { name: 'Elenco dei piani' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Nuovo piano' })).toHaveFocus();
  });

  it('salva un piano nuovo con POST /plans (nome, sport e documento) e passa alla modifica', async () => {
    const { user, api } = await mount();
    await user.click(await screen.findByRole('button', { name: 'Nuovo piano' }));
    await user.type(await screen.findByLabelText('Nome del piano'), 'Primo piano');
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    expect(await screen.findByText('Piano creato.')).toBeInTheDocument();
    const post = api.calls.find((call) => call.method === 'POST' && call.path === '/plans');
    expect(post?.ifMatch).toBeNull();
    expect(post?.body).toMatchObject({ name: 'Primo piano', sport: 'run', document: { schemaVersion: 1, sport: 'run' } });
    expect(await screen.findByRole('heading', { level: 2, name: 'Modifica il piano' })).toBeInTheDocument();
    expect(screen.getByRole('heading', { level: 3, name: 'Applica al calendario' })).toBeInTheDocument();
  });

  it('con il limite di piani raggiunto mostra un testo nostro sul salvataggio', async () => {
    const { user } = await mount({ plans: [applied], planLimit: 1 });
    await user.click(await screen.findByRole('button', { name: 'Nuovo piano' }));
    await user.type(await screen.findByLabelText('Nome del piano'), 'Uno di troppo');
    await user.click(screen.getByRole('button', { name: 'Salva il piano' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Hai raggiunto il numero massimo di piani: eliminane uno prima di crearne un altro.');
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
  });
});

describe('elimina un piano', () => {
  it('chiede conferma dicendo che le voci già generate restano; «Annulla» riporta il focus su «Elimina il piano»', async () => {
    const { user, api } = await mount({ plans: [applied], planDocuments: { [applied.id]: APPLIED_DOCUMENT } });
    await openPlan(user, 'Mezza di primavera');
    const remove = screen.getByRole('button', { name: 'Elimina il piano' });
    await user.click(remove);
    expect(screen.getByText(/Le voci di calendario già generate restano nel calendario, senza piano né fase/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Annulla' })).toHaveFocus();
    await user.keyboard('{Enter}');
    expect(screen.getByRole('button', { name: 'Elimina il piano' })).toHaveFocus();
    expect(api.calls.some((call) => call.method === 'DELETE')).toBe(false);
  });

  it('conferma: DELETE con If-Match della versione letta, torna all\'elenco e annuncia l\'esito', async () => {
    const { user, api } = await mount({ plans: [{ ...applied, version: 4 }, free], planDocuments: { [applied.id]: APPLIED_DOCUMENT } });
    await openPlan(user, 'Mezza di primavera');
    await user.click(screen.getByRole('button', { name: 'Elimina il piano' }));
    await user.click(screen.getByRole('button', { name: 'Conferma l\'eliminazione' }));
    const done = await screen.findByText('Piano «Mezza di primavera» eliminato.');
    expect(done).toHaveFocus();
    expect(api.calls.find((call) => call.method === 'DELETE')).toMatchObject({ path: `/plans/${applied.id}`, ifMatch: '"4"' });
    const list = await screen.findByRole('list', { name: 'Elenco dei piani' });
    expect(within(list).getAllByRole('listitem')).toHaveLength(1);
  });

  it('con un conflitto (409) non cancella e chiede di ricaricare', async () => {
    const { user, api } = await mount({ plans: [applied], planDocuments: { [applied.id]: APPLIED_DOCUMENT } });
    await openPlan(user, 'Mezza di primavera');
    api.plans.set(applied.id, { ...applied, version: 2 });
    await user.click(screen.getByRole('button', { name: 'Elimina il piano' }));
    await user.click(screen.getByRole('button', { name: 'Conferma l\'eliminazione' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Il piano è stato modificato altrove');
    expect(api.plans.has(applied.id)).toBe(true);
  });
});

describe('creazione da una bozza', () => {
  const draftDocument = { ...APPLIED_DOCUMENT, startDate: undefined };
  const draft = {
    plan: JSON.parse(JSON.stringify(draftDocument)) as never,
    assumptions: [
      { id: 'weeks-rule', text: 'Durata totale: 5 settimane (ipotesi di prova).' },
      { id: 'taper-convention', text: 'Taper di 7 giorni: è una convenzione, non una regola validata.' },
    ],
    warnings: [{ code: 'taper-shorter-than-7-days', message: 'Il taper dura 6 giorni, meno di 7: avviso, convenzione, non soglia di sicurezza.', location: 'mesocycles[1]' }],
  };

  async function fillDraftForm(user: ReturnType<typeof userEvent.setup>) {
    await user.click(await screen.findByRole('button', { name: 'Crea da una bozza' }));
    expect(await screen.findByRole('heading', { level: 2, name: 'Crea da una bozza' })).toHaveFocus();
    await user.type(screen.getByLabelText('Nome della gara (facoltativo)'), 'Mezza di prova');
    await user.type(screen.getByLabelText('Data della gara'), '2027-01-24');
    await user.clear(screen.getByLabelText('Ore settimanali disponibili'));
    await user.type(screen.getByLabelText('Ore settimanali disponibili'), '6');
    const days = screen.getByRole('group', { name: 'Giorni di allenamento disponibili' });
    await user.click(within(days).getByRole('checkbox', { name: 'lunedì' }));
    await user.click(within(days).getByRole('checkbox', { name: 'mercoledì' }));
    await user.click(within(days).getByRole('checkbox', { name: 'sabato' }));
  }

  it('invia solo i dati della bozza (POST /plans/draft, senza If-Match) e non salva nulla', async () => {
    const { user, api } = await mount({ draft });
    await fillDraftForm(user);
    await user.click(screen.getByRole('button', { name: 'Genera la bozza' }));
    await screen.findByRole('heading', { level: 2, name: 'Bozza da confermare' });
    const call = api.calls.find((c) => c.path === '/plans/draft');
    expect(call).toMatchObject({ method: 'POST', ifMatch: null });
    expect(call?.body).toEqual({
      raceName: 'Mezza di prova',
      raceType: null,
      raceDate: '2027-01-24',
      sport: 'run',
      weeklyHours: 6,
      availableDays: ['monday', 'wednesday', 'saturday'],
      startDate: null,
    });
    expect(api.plans.size).toBe(0);
    expect(api.calls.filter((c) => c.method === 'POST' && c.path === '/plans')).toHaveLength(0);
  });

  it('mostra le ipotesi usate, gli avvisi come convenzioni e dichiara che la bozza non è salvata', async () => {
    const { user } = await mount({ draft });
    await fillDraftForm(user);
    await user.click(screen.getByRole('button', { name: 'Genera la bozza' }));
    expect(await screen.findByRole('heading', { level: 2, name: 'Bozza da confermare' })).toHaveFocus();
    expect(screen.getByRole('note', { name: 'Bozza non salvata' })).toHaveTextContent('non è ancora salvata');
    const assumptions = screen.getByRole('list', { name: 'Ipotesi della bozza' });
    expect(within(assumptions).getAllByRole('listitem')).toHaveLength(2);
    expect(assumptions).toHaveTextContent('Durata totale: 5 settimane (ipotesi di prova).');
    expect(assumptions).toHaveTextContent('è una convenzione, non una regola validata');
    expect(screen.getByRole('heading', { level: 3, name: 'Ipotesi usate per la bozza' })).toBeInTheDocument();
    expect(screen.getByText(/convenzioni di allenamento, non prescrizioni né indicazioni mediche/)).toBeInTheDocument();
    const warnings = screen.getByRole('region', { name: 'Avvisi di convenzione' });
    expect(within(warnings).getAllByRole('listitem')).toHaveLength(1);
    expect(warnings).toHaveTextContent('convenzione di allenamento, non una soglia di sicurezza');
    expect(within(warnings).queryByRole('alert')).not.toBeInTheDocument();
  });

  it('l\'editor parte dalla bozza (nome della gara, struttura); una modifica dell\'atleta finisce nel piano salvato con POST /plans', async () => {
    const { user, api } = await mount({ draft });
    await fillDraftForm(user);
    await user.click(screen.getByRole('button', { name: 'Genera la bozza' }));
    await screen.findByRole('heading', { level: 2, name: 'Bozza da confermare' });
    expect(screen.getByLabelText('Nome del piano')).toHaveValue('Mezza di prova');
    expect(screen.getByLabelText('Data della gara')).toHaveValue('2027-01-24');
    expect(screen.getByText('Settimane totali: 5 su un massimo di 104')).toBeInTheDocument();
    const hours = screen.getByLabelText('Ore obiettivo, settimana 2');
    await user.clear(hours);
    await user.type(hours, '8');
    await user.click(screen.getByRole('button', { name: 'Conferma e salva il piano' }));
    expect(await screen.findByText('Piano creato.')).toBeInTheDocument();
    const post = api.calls.find((call) => call.method === 'POST' && call.path === '/plans');
    const body = post?.body as { name: string; sport: string; document: { mesocycles: { microcycles: { targetHours?: number }[] }[] } };
    expect(body.name).toBe('Mezza di prova');
    expect(body.sport).toBe('run');
    expect(body.document.mesocycles[0]?.microcycles[1]?.targetHours).toBe(8);
    expect(await screen.findByRole('heading', { level: 2, name: 'Modifica il piano' })).toBeInTheDocument();
    expect(screen.getByRole('heading', { level: 3, name: 'Applica al calendario' })).toBeInTheDocument();
  });

  it('un piano creato dalla bozza si può eliminare subito: torna all\'elenco e annuncia l\'esito', async () => {
    const { user, api } = await mount({ draft });
    await fillDraftForm(user);
    await user.click(screen.getByRole('button', { name: 'Genera la bozza' }));
    await screen.findByRole('heading', { level: 2, name: 'Bozza da confermare' });
    await user.click(screen.getByRole('button', { name: 'Conferma e salva il piano' }));
    await screen.findByText('Piano creato.');
    await user.click(await screen.findByRole('button', { name: 'Elimina il piano' }));
    await user.click(screen.getByRole('button', { name: 'Conferma l\'eliminazione' }));
    expect(await screen.findByText('Piano «Mezza di prova» eliminato.')).toHaveFocus();
    expect(api.plans.size).toBe(0);
  });

  it('errori della richiesta per campo, senza testi del server; la bozza non parte con i giorni vuoti', async () => {
    const { user } = await mount({ draft });
    await user.click(await screen.findByRole('button', { name: 'Crea da una bozza' }));
    await user.type(await screen.findByLabelText('Data della gara'), '2027-01-24');
    await user.clear(screen.getByLabelText('Ore settimanali disponibili'));
    await user.type(screen.getByLabelText('Ore settimanali disponibili'), '150');
    await user.click(screen.getByRole('button', { name: 'Genera la bozza' }));
    const hours = await screen.findByLabelText('Ore settimanali disponibili');
    await waitFor(() => expect(hours).toHaveAttribute('aria-invalid', 'true'));
    expect(hours).toHaveFocus();
    expect(screen.getByText('Valore fuori dall\'intervallo consentito.')).toBeInTheDocument();
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
    await user.clear(hours);
    await user.type(hours, '6');
    await user.click(screen.getByRole('button', { name: 'Genera la bozza' }));
    const days = await screen.findByRole('group', { name: 'Giorni di allenamento disponibili' });
    await waitFor(() => expect(within(days).getByRole('alert')).toHaveTextContent('Il campo è obbligatorio.'));
  });

  it('«Torna all\'elenco» dalla bozza non salvata chiede conferma e, confermata, riporta all\'elenco senza creare nulla', async () => {
    const { user, api } = await mount({ draft });
    await fillDraftForm(user);
    await user.click(screen.getByRole('button', { name: 'Genera la bozza' }));
    await screen.findByRole('heading', { level: 2, name: 'Bozza da confermare' });
    await user.click(screen.getByRole('button', { name: 'Torna all\'elenco' }));
    const group = await screen.findByRole('group', { name: 'Scartare la bozza?' });
    expect(within(group).getByRole('button', { name: 'Continua a modificare' })).toHaveFocus();
    await user.click(within(group).getByRole('button', { name: 'Scarta la bozza' }));
    expect(await screen.findByText('Non hai ancora nessun piano: creane uno o parti da una bozza.')).toBeInTheDocument();
    expect(api.plans.size).toBe(0);
  });

  it('«Continua a modificare» (o Esc) tiene la bozza e il focus torna su «Torna all\'elenco»', async () => {
    const { user } = await mount({ draft });
    await fillDraftForm(user);
    await user.click(screen.getByRole('button', { name: 'Genera la bozza' }));
    await screen.findByRole('heading', { level: 2, name: 'Bozza da confermare' });
    await user.click(screen.getByRole('button', { name: 'Torna all\'elenco' }));
    await user.click(await screen.findByRole('button', { name: 'Continua a modificare' }));
    expect(screen.queryByRole('group', { name: 'Scartare la bozza?' })).not.toBeInTheDocument();
    expect(screen.getByRole('heading', { level: 2, name: 'Bozza da confermare' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Torna all\'elenco' })).toHaveFocus();
    await user.click(screen.getByRole('button', { name: 'Torna all\'elenco' }));
    await screen.findByRole('group', { name: 'Scartare la bozza?' });
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('group', { name: 'Scartare la bozza?' })).not.toBeInTheDocument();
  });

  it('una bozza con data di inizio crea un piano NON applicato: nessuna startDate nel POST, «Applica» (non «Riapplica») con la data proposta, elenco «Non ancora applicato»', async () => {
    const dated = { ...draft, plan: JSON.parse(JSON.stringify({ ...APPLIED_DOCUMENT, startDate: '2026-12-21' })) as never };
    const { user, api } = await mount({ draft: dated });
    await fillDraftForm(user);
    await user.type(screen.getByLabelText('Data di inizio (facoltativa)'), '2026-12-21');
    await user.click(screen.getByRole('button', { name: 'Genera la bozza' }));
    await screen.findByRole('heading', { level: 2, name: 'Bozza da confermare' });
    expect(screen.getByText(/Data di inizio: non ancora impostata/)).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Conferma e salva il piano' }));
    await screen.findByText('Piano creato.');
    const post = api.calls.find((call) => call.method === 'POST' && call.path === '/plans');
    expect((post?.body as { document: { startDate?: string } }).document.startDate).toBeUndefined();
    expect(await screen.findByRole('button', { name: 'Applica al calendario' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Riapplica al calendario' })).not.toBeInTheDocument();
    expect(screen.getByLabelText("Data di inizio dell'applicazione")).toHaveValue('2026-12-21');
    expect(screen.getByText(/Data di inizio: non ancora impostata/)).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Torna all\'elenco' }));
    const list = await screen.findByRole('list', { name: 'Elenco dei piani' });
    expect(within(list).getByRole('listitem')).toHaveTextContent('Non ancora applicato');
    expect(within(list).getByRole('listitem')).not.toHaveTextContent('Applicato dal');
  });
});

describe('inglese', () => {
  it('testi in inglese e conteggio al plurale', async () => {
    await mount({ plans: [applied, free], planDocuments: { [applied.id]: APPLIED_DOCUMENT, [free.id]: SMALL_DOCUMENT } });
    await screen.findByRole('list', { name: 'Elenco dei piani' });
    await i18n.changeLanguage('en');
    expect(await screen.findByRole('heading', { level: 1, name: 'Training plans' })).toBeInTheDocument();
    expect(screen.getByText('2 plans out of a maximum of 50')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'New plan' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Create from a draft' })).toBeInTheDocument();
    expect(within(screen.getByRole('list', { name: 'Plan list' })).getAllByRole('listitem')[0]).toHaveTextContent('Run · 5 weeks · Goal: Mezza di prova, 2027-01-24 · Applied from 2026-12-21');
  });
});
