import { screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { i18n } from '@/shared/i18n';
import {
  calendarEntryItem,
  type Call,
  notCandidate,
  plannedLoad,
  problem,
  SERVER_DETAIL,
  SERVER_TITLE,
  uuid,
  type StubOptions,
} from '@/test/fakeTrainingPlanApi';
import { MATCH_ACTIVITY_ID, mountActivityMatch } from '@/test/mountActivityMatch';
import { resetPersistedPreferences } from '@/test/resetPreferences';
import { MANUAL_WINDOW_DAYS, MATCH_TOLERANCE_PERCENT } from '../data/matchRules';
import { trainingPlanKeys } from '../data/trainingPlanApi';

// Sezione «Allenamento abbinato» del dettaglio attività (T24; REQ-029, REQ-037, REQ-038; AC-027; DEC-020): stato dell'abbinamento
// (automatico, a mano, nessuno), spiegazione dell'esito in parole, aderenza, e le azioni Conferma, Cambia (tra gli allenamenti dello stesso
// sport entro 3 giorni UTC) e Sciogli, tutte con `If-Match`. «Adesso» è mercoledì 2026-12-16 (UTC). Dati sintetici.

const NOW = '2026-12-16T10:00:00Z';
const A = uuid(501);
const B = uuid(502);
const OTHER_ACTIVITY = uuid(8);

let disposeTheme: (() => void) | undefined;

beforeEach(() => {
  resetPersistedPreferences();
  vi.useFakeTimers({ toFake: ['Date'], now: new Date(NOW) });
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

const entryA = (overrides: Parameters<typeof calendarEntryItem>[1] = {}) => calendarEntryItem(1, { title: 'Corsa lenta', day: '2026-12-14', version: 3, ...overrides });
const entryB = (overrides: Parameters<typeof calendarEntryItem>[1] = {}) =>
  calendarEntryItem(2, { title: 'Corsa alternativa', day: '2026-12-15', version: 1, planned: plannedLoad({ durationSeconds: 5400, distanceMeters: 15000, loadTss: 80 }), ...overrides });
const bike = calendarEntryItem(3, { title: 'Bici sullo stesso giorno', sport: 'ride', day: '2026-12-14' });
const farAway = calendarEntryItem(4, { title: 'Corsa lontana', day: '2026-12-20' });

const activity = (overrides: Partial<NonNullable<StubOptions['activities']>[number]> = {}) => ({
  id: MATCH_ACTIVITY_ID,
  sport: 'run',
  day: '2026-12-14',
  movingSeconds: 3500,
  distanceMeters: 9800,
  performedTss: 50,
  ...overrides,
});

const automatic = { entryId: A, activityId: MATCH_ACTIVITY_ID, state: 'automatic', score: 0.97 } as const;

async function mount(options: StubOptions = {}, extra?: Parameters<typeof mountActivityMatch>[1]) {
  const view = await mountActivityMatch({ entries: [entryA(), entryB(), bike, farAway], activities: [activity()], ...options }, extra);
  disposeTheme = view.disposeTheme;
  return view;
}

const section = () => screen.findByRole('region', { name: 'Allenamento abbinato' });
const matchCalls = (api: { calls: Call[] }, method: string) => api.calls.filter((call) => call.method === method && call.path.endsWith('/match'));

describe('lettura', () => {
  it('mentre carica mostra uno stato accessibile e chiede una sola volta l\'abbinamento dell\'attività', async () => {
    let release: () => void = () => undefined;
    const { api } = await mount({ matches: [automatic] }, { holdMatch: new Promise<void>((resolve) => (release = resolve)) });
    const status = await screen.findByText('Caricamento dell\'abbinamento…');
    expect(status.closest('[role="status"]')).toHaveAttribute('aria-live', 'polite');
    release();
    await section();
    expect(await screen.findByText('Corsa lenta')).toBeInTheDocument();
    expect(matchCalls(api, 'GET').map((call) => call.path)).toEqual([`/activities/${MATCH_ACTIVITY_ID}/match`, `/calendar/entries/${A}/match`]);
  });

  it('abbinamento automatico: allenamento, stato, spiegazione con punteggio e tolleranza, aderenza di volume e di carico, e le tre azioni', async () => {
    await mount({ matches: [automatic] });
    const box = await section();
    expect(await within(box).findByText('Corsa lenta')).toBeInTheDocument();
    expect(box).toHaveTextContent('14 dicembre 2026');
    expect(box).toHaveTextContent('Svolto, abbinato automaticamente');
    expect(box).toHaveTextContent(/Abbinato in automatico: stesso sport e stesso giorno \(UTC\) dell'allenamento, e la durata differisce meno del 30\s?% da quella pianificata\. Punteggio 0,97 su 1\./);
    expect(box).toHaveTextContent(/Aderenza di volume: durata 97\s?%, distanza 98\s?%/);
    expect(box).toHaveTextContent(/Carico: 50 TSS svolti su 55 TSS pianificati per questo allenamento \(rapporto 91\s?%\)/);
    expect(within(box).getByRole('button', { name: "Conferma l'abbinamento" })).toBeInTheDocument();
    expect(within(box).getByRole('button', { name: 'Cambia allenamento' })).toBeInTheDocument();
    expect(within(box).getByRole('button', { name: "Sciogli l'abbinamento" })).toBeInTheDocument();
    expect(box.textContent).not.toMatch(/auto-same-day-tolerance|automatic\b|athlete-choice/);
  });

  it('la spiegazione usa solo i valori del servizio: la tolleranza del criterio (distanza o durata), non un 30% fisso', async () => {
    await mount({ matches: [automatic], autoExplanation: { criterion: 'distance', durationTolerance: 0.3, distanceTolerance: 0.4 } });
    const box = await section();
    await within(box).findByText('Corsa lenta');
    expect(box).toHaveTextContent(/la distanza differisce meno del 40\s?% da quella pianificata/);
    expect(box).not.toHaveTextContent(/meno del 30/);
  });

  it('un abbinamento automatico senza criterio non afferma nessuna percentuale', async () => {
    await mount({ matches: [automatic], autoExplanation: { criterion: null } });
    const box = await section();
    await within(box).findByText('Corsa lenta');
    expect(box).toHaveTextContent("Abbinato in automatico: stesso sport e stesso giorno (UTC) dell'allenamento.");
    expect(box).not.toHaveTextContent(/differisce meno del/);
    expect(box).not.toHaveTextContent(/Abbinato in automatico[^.]*\d\s?%/);
  });

  it('dopo una scrittura, se l\'attività non c\'è più la lettura dice «attività non trovata» e non «elaborazione in corso»', async () => {
    let gone = false;
    const { user, queryClient } = await mount({ matches: [automatic], override: (call) => (gone && call.method === 'GET' && call.path === `/activities/${MATCH_ACTIVITY_ID}/match` ? problem('activity-not-found', 404) : undefined) });
    const box = await section();
    await within(box).findByText('Corsa lenta');
    gone = true;
    await queryClient.invalidateQueries({ queryKey: trainingPlanKeys.activityMatch(MATCH_ACTIVITY_ID) });
    const alert = await within(box).findByRole('alert', { name: 'Abbinamento non disponibile' });
    expect(alert).toHaveTextContent('Attività non trovata');
    expect(alert).not.toHaveTextContent('elaborazione');
    expect(user).toBeDefined();
  });

  it('l\'attività mai vista (non ancora importata) resta «elaborazione in corso»', async () => {
    await mount({ activities: [] });
    const box = await section();
    expect(await within(box).findByRole('alert', { name: 'Abbinamento non disponibile' })).toHaveTextContent('elaborazione');
  });

  it('i limiti dell\'abbinamento nei testi vengono da una sola definizione (30% e 3 giorni)', async () => {
    await mount({ entries: [bike, farAway] });
    const box = await section();
    expect(await within(box).findByText(/entro il 30\s?% del previsto/)).toBeInTheDocument();
    expect(MATCH_TOLERANCE_PERCENT).toBe(30);
    expect(MANUAL_WINDOW_DAYS).toBe(3);
    expect(box).toHaveTextContent(`entro ${MANUAL_WINDOW_DAYS} giorni UTC`);
  });

  it('i pulsanti che aprono un pannello puntano ad esso con aria-controls solo quando è aperto', async () => {
    const { user } = await mount({ matches: [automatic] });
    const box = await section();
    const change = await within(box).findByRole('button', { name: 'Cambia allenamento' });
    expect(change).not.toHaveAttribute('aria-controls');
    await user.click(change);
    const panelId = change.getAttribute('aria-controls');
    expect(panelId).toBeTruthy();
    expect(document.getElementById(panelId ?? '')).toContainElement(within(box).getByRole('button', { name: 'Annulla' }));
    expect(change).toHaveAttribute('aria-expanded', 'true');
  });

  it('abbinamento a mano: lo dice e la spiegazione è la scelta dell\'atleta; Conferma non c\'è più', async () => {
    await mount({ matches: [{ entryId: A, activityId: MATCH_ACTIVITY_ID, state: 'manual' }] });
    const box = await section();
    expect(await within(box).findByText('Svolto, abbinato a mano')).toBeInTheDocument();
    expect(box).toHaveTextContent("Abbinato da te: l'hai scelto o confermato tu. A mano si abbina un'attività dello stesso sport entro 3 giorni UTC dall'allenamento.");
    expect(within(box).queryByRole('button', { name: "Conferma l'abbinamento" })).not.toBeInTheDocument();
    expect(within(box).getByRole('button', { name: 'Cambia allenamento' })).toBeInTheDocument();
    expect(within(box).getByRole('button', { name: "Sciogli l'abbinamento" })).toBeInTheDocument();
  });

  it('il carico non calcolabile è detto in parole, senza il codice del servizio', async () => {
    await mount({ matches: [automatic], activities: [activity({ performedTss: null })] });
    const box = await section();
    expect(await within(box).findByText(/Carico non calcolabile/)).toHaveTextContent('Carico non calcolabile: analytics non ha ancora calcolato il carico.');
    expect(box.textContent).not.toContain('not-computed');
  });

  it('senza abbinamento lo dice, spiega le regole e offre di abbinarne uno a mano', async () => {
    await mount();
    const box = await section();
    expect(await within(box).findByText('Nessun allenamento abbinato a questa attività.')).toBeInTheDocument();
    expect(box).toHaveTextContent(/Si abbina in automatico a un allenamento dello stesso sport e dello stesso giorno \(UTC\) con durata o distanza entro il 30\s?% del previsto\./);
    expect(box).toHaveTextContent('A mano puoi sceglierne uno dello stesso sport entro 3 giorni UTC.');
    expect(within(box).getByRole('button', { name: 'Abbina un allenamento' })).toBeInTheDocument();
    expect(within(box).queryByRole('button', { name: "Conferma l'abbinamento" })).not.toBeInTheDocument();
    expect(within(box).queryByRole('button', { name: "Sciogli l'abbinamento" })).not.toBeInTheDocument();
  });

  it('senza candidati non offre un\'azione che non può riuscire', async () => {
    await mount({ entries: [bike, farAway] });
    const box = await section();
    expect(await within(box).findByText('Nessun allenamento dello stesso sport entro 3 giorni UTC: non c\'è nulla da abbinare.')).toBeInTheDocument();
    expect(within(box).queryByRole('button')).not.toBeInTheDocument();
  });

  it('un\'attività non ancora nota al servizio: messaggio in parole e «Riprova» che ripete la lettura', async () => {
    const { api, user } = await mount({ activities: [] });
    const box = await section();
    const alert = await within(box).findByRole('alert', { name: 'Abbinamento non disponibile' });
    expect(alert).toHaveTextContent("L'attività non è ancora disponibile per l'abbinamento: l'elaborazione può richiedere qualche istante. Riprova tra poco.");
    api.activities.set(MATCH_ACTIVITY_ID, activity());
    await user.click(within(alert).getByRole('button', { name: 'Riprova' }));
    expect(await within(box).findByText('Nessun allenamento abbinato a questa attività.')).toBeInTheDocument();
    expect(matchCalls(api, 'GET')).toHaveLength(2);
  });

  it('un errore del servizio dà un avviso con «Riprova», mai il testo del server; il resto del dettaglio resta', async () => {
    await mount({ override: (call) => (call.method === 'GET' && call.path.startsWith('/activities/') ? problem('internal-error', 500) : undefined) });
    const box = await section();
    const alert = await within(box).findByRole('alert', { name: 'Abbinamento non disponibile' });
    expect(alert).toHaveTextContent("Non è stato possibile caricare l'abbinamento.");
    expect(document.body.textContent).not.toContain(SERVER_TITLE);
    expect(document.body.textContent).not.toContain(SERVER_DETAIL);
    expect(screen.getByRole('heading', { level: 1, name: 'Corsa' })).toBeInTheDocument();
  });
});

describe('Conferma', () => {
  it('invia PUT con If-Match della versione letta, passa a «a mano», annuncia l\'esito e sposta il focus sul messaggio', async () => {
    const { api, user } = await mount({ matches: [automatic] });
    const box = await section();
    await user.click(await within(box).findByRole('button', { name: "Conferma l'abbinamento" }));
    const notice = await within(box).findByText("Abbinamento confermato: da ora è un abbinamento a mano.");
    expect(matchCalls(api, 'PUT')).toEqual([expect.objectContaining({ path: `/calendar/entries/${A}/match`, ifMatch: '"3"', body: { activityId: MATCH_ACTIVITY_ID } })]);
    expect(notice).toHaveFocus();
    expect(await within(box).findByText('Svolto, abbinato a mano')).toBeInTheDocument();
    expect(within(box).queryByRole('button', { name: "Conferma l'abbinamento" })).not.toBeInTheDocument();
    expect(api.entries.get(A)?.version).toBe(4);
  });

  it('mentre la richiesta è in corso il pulsante è occupato e un secondo clic non invia un\'altra richiesta', async () => {
    const { api, user } = await mount({ matches: [automatic] });
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => (release = resolve));
    const inner = globalThis.fetch;
    vi.stubGlobal('fetch', async (request: Request) => {
      if (request.method === 'PUT') await gate;
      return inner(request);
    });
    const box = await section();
    const confirm = await within(box).findByRole('button', { name: "Conferma l'abbinamento" });
    await user.click(confirm);
    expect(confirm).toBeDisabled();
    expect(confirm).toHaveAttribute('aria-busy', 'true');
    await user.click(confirm);
    release();
    await within(box).findByText('Abbinamento confermato: da ora è un abbinamento a mano.');
    expect(matchCalls(api, 'PUT')).toHaveLength(1);
  });
});

describe('Cambia (AC-027)', () => {
  it('offre solo gli allenamenti dello stesso sport entro 3 giorni, per punteggio, con focus e tastiera', async () => {
    const { user } = await mount({ matches: [automatic] });
    const box = await section();
    const trigger = await within(box).findByRole('button', { name: 'Cambia allenamento' });
    await user.click(trigger);
    const group = within(box).getByRole('group', { name: "Scegli l'allenamento da abbinare" });
    const radios = within(group).getAllByRole('radio');
    // Il corrente (Corsa lenta) non c'è; la bici (altro sport) e la corsa lontana (oltre 3 giorni) nemmeno.
    expect(radios).toHaveLength(1);
    expect(within(group).getByRole('radio', { name: /Corsa alternativa/ })).toHaveFocus();
    expect(group).toHaveTextContent(/15 dicembre 2026/);
    expect(group).not.toHaveTextContent('Bici sullo stesso giorno');
    expect(group).not.toHaveTextContent('Corsa lontana');
    await user.keyboard('{Escape}');
    expect(within(box).queryByRole('group', { name: "Scegli l'allenamento da abbinare" })).not.toBeInTheDocument();
    expect(trigger).toHaveFocus();
  });

  it('senza una scelta avvisa e rimette il focus sulla prima opzione; «Annulla» chiude e riporta il focus su «Cambia»', async () => {
    const { api, user } = await mount({ matches: [automatic] });
    const box = await section();
    const trigger = await within(box).findByRole('button', { name: 'Cambia allenamento' });
    await user.click(trigger);
    await user.click(within(box).getByRole('button', { name: 'Abbina a questo allenamento' }));
    expect(await within(box).findByRole('alert')).toHaveTextContent('Scegli un allenamento da abbinare.');
    expect(within(box).getByRole('radio', { name: /Corsa alternativa/ })).toHaveFocus();
    expect(matchCalls(api, 'PUT')).toHaveLength(0);
    await user.click(within(box).getByRole('button', { name: 'Annulla' }));
    expect(trigger).toHaveFocus();
  });

  it('sposta l\'abbinamento su un altro allenamento: nuovo stato «a mano», il precedente risulta non svolto (nel calendario)', async () => {
    const { api, user, router } = await mount({ matches: [automatic] });
    const box = await section();
    await user.click(await within(box).findByRole('button', { name: 'Cambia allenamento' }));
    await user.click(within(box).getByRole('radio', { name: /Corsa alternativa/ }));
    await user.click(within(box).getByRole('button', { name: 'Abbina a questo allenamento' }));

    expect(matchCalls(api, 'PUT')).toEqual([expect.objectContaining({ path: `/calendar/entries/${B}/match`, ifMatch: '"1"', body: { activityId: MATCH_ACTIVITY_ID } })]);
    const notice = await within(box).findByText(/Abbinamento aggiornato: ora è «Corsa alternativa» \(a mano\)\. L'allenamento «Corsa lenta» non risulta più svolto\./);
    expect(notice).toHaveFocus();
    expect(await within(box).findByText('Corsa alternativa')).toBeInTheDocument();
    expect(box).toHaveTextContent('Svolto, abbinato a mano');
    expect(box).toHaveTextContent("Abbinato da te");
    expect(within(box).queryByRole('group', { name: "Scegli l'allenamento da abbinare" })).not.toBeInTheDocument();

    // Il servizio (DEC-020): B è manuale; A, che teneva l'attività, è sciolto «activity-reassigned» (l'attività è andata a un'altra voce);
    // ognuno ha la versione salita una volta.
    expect(api.matches).toEqual([
      expect.objectContaining({ entryId: A, state: 'dissolved', dissolvedReason: 'activity-reassigned' }),
      expect.objectContaining({ entryId: B, state: 'manual' }),
    ]);
    expect([api.entries.get(A)?.version, api.entries.get(B)?.version]).toEqual([4, 2]);

    // Il calendario (stessa applicazione, dati riletti): l'allenamento precedente non è più svolto.
    await router.navigate({ to: '/calendario' });
    const previous = await screen.findByRole('article', { name: 'Corsa lenta' });
    expect(previous).toHaveTextContent('Non svolto');
    expect(previous).toHaveTextContent("Abbinamento sciolto: l'attività è stata abbinata a un altro allenamento");
    expect(await screen.findByRole('article', { name: 'Corsa alternativa' })).toHaveTextContent('Svolto, abbinato a mano');
  });

  it('senza abbinamento scegliere un allenamento lo crea a mano', async () => {
    const { api, user } = await mount();
    const box = await section();
    await user.click(await within(box).findByRole('button', { name: 'Abbina un allenamento' }));
    expect(within(box).getAllByRole('radio').map((radio) => radio.closest('label')?.textContent ?? '')).toEqual([
      expect.stringContaining('Corsa lenta'),
      expect.stringContaining('Corsa alternativa'),
    ]);
    await user.click(within(box).getByRole('radio', { name: /Corsa lenta/ }));
    await user.click(within(box).getByRole('button', { name: 'Abbina a questo allenamento' }));
    expect(await within(box).findByText(/Abbinamento creato: «Corsa lenta» \(a mano\)\./)).toBeInTheDocument();
    expect(matchCalls(api, 'PUT')[0]).toMatchObject({ path: `/calendar/entries/${A}/match`, ifMatch: '"3"' });
    expect(box).toHaveTextContent('Svolto, abbinato a mano');
  });

  it('avvisa quando l\'allenamento scelto ha già un\'altra attività: l\'abbinamento precedente verrà sciolto', async () => {
    const { api, user } = await mount({
      matches: [automatic, { entryId: B, activityId: OTHER_ACTIVITY, state: 'automatic', score: 0.9 }],
      activities: [activity(), { id: OTHER_ACTIVITY, sport: 'run', day: '2026-12-15', movingSeconds: 5300, distanceMeters: 14800 }],
    });
    const box = await section();
    await user.click(await within(box).findByRole('button', { name: 'Cambia allenamento' }));
    const radio = within(box).getByRole('radio', { name: /Corsa alternativa/ });
    expect(radio.closest('label')).toHaveTextContent("Ha già un'altra attività abbinata: quell'abbinamento verrà sciolto.");
    await user.click(radio);
    await user.click(within(box).getByRole('button', { name: 'Abbina a questo allenamento' }));
    await within(box).findByText(/Abbinamento aggiornato/);
    expect(api.matches.find((row) => row.activityId === OTHER_ACTIVITY)).toMatchObject({ state: 'dissolved', dissolvedReason: 'manual-replaced' });
  });

  it.each([
    ['sport-mismatch', "Non si può abbinare: l'allenamento e l'attività sono di sport diversi."],
    ['outside-window', "Non si può abbinare: l'attività è a più di 3 giorni UTC dall'allenamento."],
    ['multisport', 'Non si può abbinare: gli allenamenti multisport non si abbinano mai.'],
  ])('il 422 %s è spiegato in parole dentro la scelta, che resta aperta (mai codice o testo del server)', async (reason, text) => {
    const { user } = await mount({ matches: [automatic], override: (call) => (call.method === 'PUT' ? notCandidate(reason) : undefined) });
    const box = await section();
    await user.click(await within(box).findByRole('button', { name: 'Cambia allenamento' }));
    await user.click(within(box).getByRole('radio', { name: /Corsa alternativa/ }));
    await user.click(within(box).getByRole('button', { name: 'Abbina a questo allenamento' }));
    const group = within(box).getByRole('group', { name: "Scegli l'allenamento da abbinare" });
    expect(await within(group).findByRole('alert')).toHaveTextContent(text);
    expect(document.body.textContent).not.toMatch(/sport-mismatch|outside-window|activity-not-candidate/);
    expect(document.body.textContent).not.toContain(SERVER_TITLE);
    expect(document.body.textContent).not.toContain(SERVER_DETAIL);
    expect(within(group).getByRole('radio', { name: /Corsa alternativa/ })).toBeChecked();
  });
});

describe('Sciogli', () => {
  it('chiede conferma (focus su «Annulla»), poi invia DELETE con If-Match e lo dice; l\'allenamento non risulta più svolto', async () => {
    const { api, user } = await mount({ matches: [automatic] });
    const box = await section();
    const trigger = await within(box).findByRole('button', { name: "Sciogli l'abbinamento" });
    await user.click(trigger);
    const confirm = within(box).getByRole('group', { name: "Sciogli l'abbinamento" });
    expect(confirm).toHaveTextContent("Sciogliere l'abbinamento con «Corsa lenta»? L'allenamento tornerà non svolto e la coppia non verrà più riproposta in automatico.");
    const cancel = within(confirm).getByRole('button', { name: 'Annulla' });
    expect(cancel).toHaveFocus();
    await user.click(cancel);
    expect(trigger).toHaveFocus();
    expect(matchCalls(api, 'DELETE')).toHaveLength(0);

    await user.click(trigger);
    await user.click(within(box).getByRole('button', { name: 'Sì, sciogli' }));
    const notice = await within(box).findByText("Abbinamento sciolto. L'allenamento «Corsa lenta» non risulta più svolto e non verrà riproposto in automatico.");
    expect(notice).toHaveFocus();
    expect(matchCalls(api, 'DELETE')).toEqual([expect.objectContaining({ path: `/calendar/entries/${A}/match`, ifMatch: '"3"' })]);
    expect(await within(box).findByText('Nessun allenamento abbinato a questa attività.')).toBeInTheDocument();
    expect(api.matches[0]).toMatchObject({ state: 'dissolved', dissolvedReason: 'athlete-dissolved' });
  });

  it('Esc chiude la conferma senza inviare nulla', async () => {
    const { api, user } = await mount({ matches: [automatic] });
    const box = await section();
    const trigger = await within(box).findByRole('button', { name: "Sciogli l'abbinamento" });
    await user.click(trigger);
    await user.keyboard('{Escape}');
    expect(within(box).queryByRole('group', { name: "Sciogli l'abbinamento" })).not.toBeInTheDocument();
    expect(trigger).toHaveFocus();
    expect(matchCalls(api, 'DELETE')).toHaveLength(0);
  });

  it('se l\'abbinamento non c\'è più (409 no-active-match) lo dice e ricarica', async () => {
    const { api, user } = await mount({ matches: [automatic] });
    const box = await section();
    const trigger = await within(box).findByRole('button', { name: "Sciogli l'abbinamento" });
    // L'abbinamento sparisce dal servizio senza che la voce cambi versione (ad esempio per un'attività rimossa): nulla da sciogliere.
    api.matches.length = 0;
    await user.click(trigger);
    await user.click(within(box).getByRole('button', { name: 'Sì, sciogli' }));
    expect(await within(box).findByRole('alert')).toHaveTextContent("Non c'è più un abbinamento da sciogliere: ho ricaricato i dati.");
    expect(await within(box).findByText('Nessun allenamento abbinato a questa attività.')).toBeInTheDocument();
  });
});

describe('errori delle scritture', () => {
  it('409 version-conflict: dice che le modifiche non salvate sono scartate, ricarica e permette di riprovare con la versione nuova', async () => {
    const { api, user } = await mount({ matches: [automatic] });
    const box = await section();
    const confirm = await within(box).findByRole('button', { name: "Conferma l'abbinamento" });
    // La voce cambia altrove (versione 3 → 9) dopo che l'abbiamo letta.
    api.entries.set(A, { ...entryA(), version: 9 });
    await user.click(confirm);
    const alert = await within(box).findByRole('alert');
    expect(alert).toHaveTextContent("L'allenamento è stato modificato altrove: ho ricaricato i dati e le modifiche non salvate sono state scartate. Ripeti l'azione se serve.");
    expect(alert).toHaveFocus();
    // La lettura è ripetuta: ora il pulsante usa la versione nuova.
    await waitFor(() => expect(matchCalls(api, 'GET').filter((call) => call.path.startsWith('/activities/'))).toHaveLength(2));
    await user.click(await within(box).findByRole('button', { name: "Conferma l'abbinamento" }));
    await within(box).findByText('Abbinamento confermato: da ora è un abbinamento a mano.');
    expect(matchCalls(api, 'PUT').map((call) => call.ifMatch)).toEqual(['"3"', '"9"']);
  });

  it('se si stava scegliendo, il 409 scarta anche la scelta non salvata (la scelta si chiude)', async () => {
    const { api, user } = await mount({ matches: [automatic] });
    const box = await section();
    await user.click(await within(box).findByRole('button', { name: 'Cambia allenamento' }));
    await user.click(within(box).getByRole('radio', { name: /Corsa alternativa/ }));
    api.entries.set(B, { ...entryB(), version: 5 });
    await user.click(within(box).getByRole('button', { name: 'Abbina a questo allenamento' }));
    expect(await within(box).findByRole('alert')).toHaveTextContent('le modifiche non salvate sono state scartate');
    expect(within(box).queryByRole('group', { name: "Scegli l'allenamento da abbinare" })).not.toBeInTheDocument();
  });

  it('404 entry-not-found: la voce non c\'è più, si ricarica', async () => {
    const { user } = await mount({ matches: [automatic], override: (call) => (call.method === 'PUT' ? problem('entry-not-found', 404) : undefined) });
    const box = await section();
    await user.click(await within(box).findByRole('button', { name: "Conferma l'abbinamento" }));
    expect(await within(box).findByRole('alert')).toHaveTextContent("L'allenamento non esiste più: ho ricaricato i dati.");
  });

  it('404 activity-not-found: l\'attività non è disponibile per l\'abbinamento', async () => {
    const { user } = await mount({ matches: [automatic], override: (call) => (call.method === 'PUT' ? problem('activity-not-found', 404) : undefined) });
    const box = await section();
    await user.click(await within(box).findByRole('button', { name: "Conferma l'abbinamento" }));
    expect(await within(box).findByRole('alert')).toHaveTextContent("L'attività non è disponibile per l'abbinamento.");
  });

  it.each([
    ['428 precondition-required', problem('precondition-required', 428)],
    ['400 invalid-if-match', problem('invalid-if-match', 400)],
    ['400 invalid-body', problem('invalid-body', 400)],
    ['un codice nuovo', problem('codice-mai-visto', 418)],
  ])('%s non è un errore dell\'utente: testo generico, nessun codice né testo del server', async (_name, response) => {
    const { user } = await mount({ matches: [automatic], override: (call) => (call.method === 'PUT' ? response.clone() : undefined) });
    const box = await section();
    await user.click(await within(box).findByRole('button', { name: "Conferma l'abbinamento" }));
    expect(await within(box).findByRole('alert')).toHaveTextContent("Non è stato possibile completare l'operazione.");
    expect(document.body.textContent).not.toMatch(/precondition-required|invalid-if-match|invalid-body|codice-mai-visto/);
    expect(document.body.textContent).not.toContain(SERVER_TITLE);
    expect(document.body.textContent).not.toContain(SERVER_DETAIL);
  });

  it('rete assente e errore del servizio hanno il loro messaggio e i pulsanti restano utilizzabili', async () => {
    let mode: 'network' | 'server' = 'network';
    const { user } = await mount({
      matches: [automatic],
      override: (call) => {
        if (call.method !== 'PUT') return undefined;
        if (mode === 'network') throw new TypeError('rete assente');
        return problem('internal-error', 500);
      },
    });
    const box = await section();
    const confirm = await within(box).findByRole('button', { name: "Conferma l'abbinamento" });
    await user.click(confirm);
    expect(await within(box).findByRole('alert')).toHaveTextContent('Non è stato possibile raggiungere il servizio. Riprova.');
    expect(confirm).toBeEnabled();
    mode = 'server';
    await user.click(confirm);
    await waitFor(() => expect(within(box).getByRole('alert')).toHaveTextContent('Il servizio ha avuto un errore. Riprova più tardi.'));
  });
});

describe('cache dopo un cambio di abbinamento', () => {
  it('segna da rileggere dashboard, calendario, confronto dei piani e abbinamenti (non template né piani)', async () => {
    const { user, queryClient } = await mount({ matches: [automatic] });
    const box = await section();
    const keys = [
      trainingPlanKeys.dashboard(),
      trainingPlanKeys.calendar({ from: '2026-12-14', to: '2026-12-20' }),
      trainingPlanKeys.planComparison(uuid(901)),
      trainingPlanKeys.entryMatch(B),
    ];
    for (const key of [...keys, trainingPlanKeys.templates(), trainingPlanKeys.plans()]) queryClient.setQueryData(key, { seeded: true });
    await user.click(await within(box).findByRole('button', { name: "Conferma l'abbinamento" }));
    await within(box).findByText(/Abbinamento confermato/);
    expect(keys.map((key) => queryClient.getQueryState(key)?.isInvalidated)).toEqual([true, true, true, true]);
    expect([trainingPlanKeys.templates(), trainingPlanKeys.plans()].map((key) => queryClient.getQueryState(key)?.isInvalidated)).toEqual([false, false]);
  });
});

describe('lingue', () => {
  it('in inglese titoli, stati, spiegazione e azioni cambiano lingua senza chiavi mancanti', async () => {
    await mount({ matches: [automatic] });
    await section();
    await screen.findByText('Corsa lenta');
    await i18n.changeLanguage('en');
    const box = await screen.findByRole('region', { name: 'Matched workout' });
    expect(box).toHaveTextContent('Completed, matched automatically');
    expect(within(box).getByRole('button', { name: 'Confirm the match' })).toBeInTheDocument();
    expect(within(box).getByRole('button', { name: 'Change workout' })).toBeInTheDocument();
    expect(within(box).getByRole('button', { name: 'Dissolve the match' })).toBeInTheDocument();
    expect(box).toHaveTextContent(/Matched automatically: same sport and same UTC day/);
    expect(document.body.textContent).not.toMatch(/trainingPlan\.match/);
  });
});
