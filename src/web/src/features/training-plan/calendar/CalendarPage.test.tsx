import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { i18n } from '@/shared/i18n';
import {
  calendarEntryItem,
  plannedLoad,
  problem,
  SERVER_DETAIL,
  SERVER_TITLE,
  templateResponse,
  uuid,
  validationProblem,
} from '@/test/fakeTrainingPlanApi';
import { seedDependentCaches, notInvalidated } from '../testing/dependentCaches';
import { mountCalendar } from '@/test/mountCalendar';
import { resetPersistedPreferences } from '@/test/resetPreferences';
import { trainingPlanKeys } from '../data/trainingPlanApi';
import { RUN_DOCUMENT } from '../testing/workoutSamples';

// Calendario (T22; REQ-034, REQ-038, AC-025): viste settimana e mese in giorni UTC, voci con stato, aderenza e carico pianificato,
// totali per giorno e settimana (un totale parziale è «almeno … (parziale)», mai completo), Sposta/Copia con selettore di data,
// modifica e cancellazione con If-Match, esportazione ICS, tabella equivalente, tastiera. «Adesso» è mercoledì 2026-12-16 (UTC).
// Valori sintetici.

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

afterEach(async () => {
  disposeTheme?.();
  disposeTheme = undefined;
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  await i18n.changeLanguage('it');
  resetPersistedPreferences();
});

async function mount(options: Parameters<typeof mountCalendar>[0] = {}, extra?: Parameters<typeof mountCalendar>[1]) {
  const view = await mountCalendar(options, extra);
  disposeTheme = view.disposeTheme;
  return { ...view, user: userEvent.setup() };
}

const calendarCalls = (api: { calls: { method: string; path: string; search: string }[] }) =>
  api.calls.filter((c) => c.method === 'GET' && c.path === '/calendar').map((c) => c.search);
const article = (title: string) => screen.findByRole('article', { name: title });
const WEEK = '?from=2026-12-14&to=2026-12-20';

describe('settimana', () => {
  it('di predefinito mostra la settimana ISO di oggi (UTC), lunedì-domenica, e lo dichiara', async () => {
    const { api } = await mount({ entries: [calendarEntryItem(1)] });
    expect(await screen.findByRole('heading', { level: 2, name: /Settimana 51.*14 dic.*20 dic 2026/ })).toBeInTheDocument();
    expect(calendarCalls(api)).toEqual([WEEK]);
    const days = screen.getAllByRole('heading', { level: 3 }).filter((h) => /^(lunedì|martedì|mercoledì|giovedì|venerdì|sabato|domenica)/.test(h.textContent ?? ''));
    expect(days.map((h) => h.textContent)).toEqual([
      'lunedì 14 dicembre',
      'martedì 15 dicembre',
      'mercoledì 16 dicembre (oggi)',
      'giovedì 17 dicembre',
      'venerdì 18 dicembre',
      'sabato 19 dicembre',
      'domenica 20 dicembre',
    ]);
    expect(screen.getByText(/giorni UTC/)).toHaveTextContent('Oggi (UTC): 2026-12-16');
  });

  it('mostra la voce nel suo giorno con titolo, sport, stato e carico pianificato', async () => {
    await mount({ entries: [calendarEntryItem(1, { title: 'Fondo lento', day: '2026-12-15', sport: 'run' })] });
    const card = await article('Fondo lento');
    expect(within(card).getByRole('heading', { level: 4, name: 'Fondo lento' })).toBeInTheDocument();
    expect(card.closest('section')).toHaveAccessibleName(/martedì 15 dicembre/);
    expect(within(card).getByText('Corsa')).toBeInTheDocument();
    expect(within(card).getByText('Pianificato')).toBeInTheDocument();
    expect(within(card).getByText(/durata 1:00:00/)).toBeInTheDocument();
    expect(within(card).getByText(/distanza 10,00 km/)).toBeInTheDocument();
    expect(within(card).getByText(/carico 55 TSS/)).toBeInTheDocument();
  });

  it('un valore pianificato parziale è «almeno … (parziale)», uno senza valori noti «non calcolabile»; mai presentati come completi', async () => {
    await mount({
      entries: [
        calendarEntryItem(1, {
          title: 'Parziale',
          planned: plannedLoad({ durationSeconds: 2700, durationPartial: true, distanceMeters: null, distancePartial: true, loadTss: 40.5, loadPartial: true }),
        }),
        calendarEntryItem(2, { title: 'Ignoto', planned: plannedLoad({ durationSeconds: null, durationPartial: false, distanceMeters: 5000, loadTss: null, loadPartial: true }) }),
      ],
    });
    const partial = await article('Parziale');
    expect(partial).toHaveTextContent('durata almeno 45:00 (parziale)');
    expect(partial).toHaveTextContent('distanza non calcolabile');
    expect(partial).toHaveTextContent('carico almeno 40,5 TSS (parziale)');
    expect(partial).not.toHaveTextContent('durata 45:00');
    const unknown = await article('Ignoto');
    expect(unknown).toHaveTextContent('durata non disponibile');
    expect(unknown).toHaveTextContent('carico non calcolabile');
  });

  it('mostra i totali del giorno e quelli della settimana con la parzialità dichiarata', async () => {
    await mount({
      entries: [
        calendarEntryItem(1, { day: '2026-12-14', planned: plannedLoad({ durationSeconds: 3600, distanceMeters: 10000, loadTss: 50 }) }),
        calendarEntryItem(2, { day: '2026-12-14', planned: plannedLoad({ durationSeconds: 1800, distanceMeters: 5000, loadTss: null, loadPartial: true }) }),
        calendarEntryItem(3, { day: '2026-12-18', planned: plannedLoad({ durationSeconds: 3600, distanceMeters: 20000, loadTss: 70 }) }),
      ],
    });
    await article('Voce sintetica 1');
    const monday = screen.getByRole('region', { name: /lunedì 14 dicembre/ });
    expect(within(monday).getByText(/2 allenamenti/)).toBeInTheDocument();
    expect(within(monday).getByTestId('day-total')).toHaveTextContent('durata 1:30:00');
    expect(within(monday).getByTestId('day-total')).toHaveTextContent('distanza 15,00 km');
    expect(within(monday).getByTestId('day-total')).toHaveTextContent('carico almeno 50 TSS (parziale)');
    const totals = screen.getByRole('region', { name: 'Carico pianificato per settimana' });
    const week = within(totals).getByRole('listitem');
    expect(week).toHaveTextContent('Settimana 51');
    expect(week).toHaveTextContent('3 allenamenti');
    expect(week).toHaveTextContent('durata 2:30:00');
    expect(week).toHaveTextContent('carico almeno 120 TSS (parziale)');
  });

  it('un giorno senza voci lo dice', async () => {
    await mount({ entries: [calendarEntryItem(1, { day: '2026-12-15' })] });
    await article('Voce sintetica 1');
    const wednesday = screen.getByRole('region', { name: /mercoledì 16 dicembre/ });
    expect(within(wednesday).getByText('Nessun allenamento.')).toBeInTheDocument();
  });

  it('dice lo stato di ogni voce: automatico, manuale, sciolto (col motivo), non svolto, non abbinabile', async () => {
    await mount({
      entries: [
        calendarEntryItem(1, {
          title: 'Auto',
          state: 'matched',
          matchState: 'automatic',
          match: { state: 'automatic', score: 0.9, activityId: uuid(1) },
          adherence: { volume: { durationRatio: 0.954, distanceRatio: 0.8 } },
        }),
        calendarEntryItem(2, {
          title: 'Manuale',
          state: 'matched',
          matchState: 'manual',
          match: { state: 'manual', score: null, activityId: uuid(2) },
          adherence: { volume: { durationRatio: 1.2, distanceRatio: null } },
        }),
        calendarEntryItem(3, { title: 'Sciolto', state: 'planned', matchState: 'dissolved', dissolvedReason: 'entry-moved' }),
        calendarEntryItem(4, { title: 'Perso', state: 'missed' }),
        calendarEntryItem(5, { title: 'Triathlon', sport: 'multisport', state: 'notMatchable', matchState: 'notMatchable', notMatchableReason: 'multisport' }),
        calendarEntryItem(6, { title: 'Nuovo motivo', matchState: 'dissolved', dissolvedReason: 'motivo-sconosciuto' }),
      ],
    });
    const auto = await article('Auto');
    expect(auto).toHaveTextContent('Svolto, abbinato automaticamente');
    expect(auto).toHaveTextContent(/Aderenza di volume: durata 95\s?%, distanza 80\s?%/);
    const manual = await article('Manuale');
    expect(manual).toHaveTextContent('Svolto, abbinato a mano');
    expect(manual).toHaveTextContent(/durata 120\s?%, distanza non disponibile/);
    const dissolved = await article('Sciolto');
    expect(dissolved).toHaveTextContent("Abbinamento sciolto: l'allenamento è stato spostato oltre 3 giorni dall'attività");
    expect(dissolved).toHaveTextContent('Pianificato');
    expect(await article('Perso')).toHaveTextContent('Non svolto');
    expect(await article('Triathlon')).toHaveTextContent('Non abbinabile (multisport)');
    expect(await article('Triathlon')).toHaveTextContent('Multisport');
    expect(await article('Nuovo motivo')).toHaveTextContent('Abbinamento sciolto: motivo non descritto');
    expect(document.body.textContent).not.toMatch(/entry-moved|motivo-sconosciuto|automatic\b/);
    expect(await article('Perso')).not.toHaveTextContent('Aderenza');
  });

  it("naviga per settimane: precedente, successiva, oggi; a cavallo dell'anno e con la settimana 53", async () => {
    const { api, user } = await mount();
    await user.click(await screen.findByRole('button', { name: 'Periodo successivo' }));
    expect(await screen.findByRole('heading', { level: 2, name: /Settimana 52.*21 dic.*27 dic 2026/ })).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Periodo successivo' }));
    expect(await screen.findByRole('heading', { level: 2, name: /Settimana 53.*28 dic.*3 gen 2027/ })).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Periodo successivo' }));
    expect(await screen.findByRole('heading', { level: 2, name: /Settimana 1:.*4 gen.*10 gen 2027/ })).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Oggi' }));
    expect(await screen.findByRole('heading', { level: 2, name: /Settimana 51/ })).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Periodo precedente' }));
    expect(await screen.findByRole('heading', { level: 2, name: /Settimana 50.*7 dic.*13 dic 2026/ })).toBeInTheDocument();
    expect(calendarCalls(api)).toEqual([WEEK, '?from=2026-12-21&to=2026-12-27', '?from=2026-12-28&to=2027-01-03', '?from=2027-01-04&to=2027-01-10', WEEK, '?from=2026-12-07&to=2026-12-13']);
  });
});

describe('stati di caricamento, vuoto ed errore', () => {
  it('senza voci mostra il vuoto con la griglia ancora usabile', async () => {
    await mount();
    expect(await screen.findByText('Nessun allenamento pianificato in questo periodo.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Pianifica un allenamento' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Periodo successivo' })).toBeInTheDocument();
  });

  it("durante la prima lettura c'è uno stato di caricamento annunciato (role=status)", async () => {
    let finish: (() => void) | undefined;
    const held = new Promise<void>((resolve) => {
      finish = resolve;
    });
    await mount({ entries: [calendarEntryItem(1)] }, { holdCalendar: held });
    const status = await screen.findByText('Caricamento del calendario…');
    expect(status.closest('[role="status"]')).toHaveAttribute('aria-live', 'polite');
    expect(screen.queryByText('Nessun allenamento pianificato in questo periodo.')).not.toBeInTheDocument();
    finish?.();
    await article('Voce sintetica 1');
    expect(screen.queryByText('Caricamento del calendario…')).not.toBeInTheDocument();
  });

  it('un errore di lettura ha un testo proprio e «Riprova» rilegge; mai il testo del server', async () => {
    let failing = true;
    const { user, api } = await mount({
      entries: [calendarEntryItem(1)],
      override: (call) => (call.method === 'GET' && call.path === '/calendar' && failing ? problem('internal-error', 500) : undefined),
    });
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Il servizio non risponde in questo momento. Riprova tra poco.');
    expect(document.body.textContent).not.toContain(SERVER_TITLE);
    expect(document.body.textContent).not.toContain(SERVER_DETAIL);
    failing = false;
    await user.click(within(alert).getByRole('button', { name: 'Riprova' }));
    await article('Voce sintetica 1');
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    expect(calendarCalls(api)).toHaveLength(2);
  });

  it('senza rete dice che il server non è raggiungibile', async () => {
    await mount({
      override: (call) => {
        if (call.path === '/calendar') throw new TypeError('rete assente');
        return undefined;
      },
    });
    expect(await screen.findByRole('alert')).toHaveTextContent('Impossibile raggiungere il server. Controlla la connessione e riprova.');
  });
});

describe('mese', () => {
  it("mostra la griglia del mese con le settimane intere (lunedì-domenica) e legge l'intervallo visibile", async () => {
    const { api, user } = await mount({ entries: [calendarEntryItem(1, { day: '2026-12-15' })] });
    await user.click(await screen.findByRole('button', { name: 'Mese' }));
    expect(await screen.findByRole('heading', { level: 2, name: 'dicembre 2026' })).toBeInTheDocument();
    expect(calendarCalls(api).at(-1)).toBe('?from=2026-11-30&to=2027-01-03');
    const grid = screen.getByRole('group', { name: 'Giorni del mese' });
    expect(within(grid).getAllByRole('button')).toHaveLength(35);
    expect(within(grid).getByRole('button', { name: /^martedì 15 dicembre 2026: 1 allenamento/ })).toBeInTheDocument();
    expect(within(grid).getByRole('button', { name: /^mercoledì 16 dicembre 2026: nessun allenamento/ })).toHaveAttribute('aria-current', 'date');
    expect(screen.getAllByTestId('weekday').map((cell) => cell.textContent?.toLowerCase())).toEqual(['lun', 'mar', 'mer', 'gio', 'ven', 'sab', 'dom']);
  });

  it('scegliere un giorno mostra le sue voci sotto la griglia, con le stesse azioni', async () => {
    const { user } = await mount({ entries: [calendarEntryItem(1, { day: '2026-12-15', title: 'Soglia' }), calendarEntryItem(2, { day: '2026-12-22', title: 'Lungo' })] });
    await user.click(await screen.findByRole('button', { name: 'Mese' }));
    await screen.findByRole('heading', { level: 2, name: 'dicembre 2026' });
    await user.click(screen.getByRole('button', { name: /^martedì 22 dicembre 2026/ }));
    const detail = await screen.findByRole('region', { name: 'Giorno selezionato: martedì 22 dicembre' });
    expect(within(detail).getByRole('article', { name: 'Lungo' })).toBeInTheDocument();
    expect(within(detail).getByRole('button', { name: 'Sposta: Lungo' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /^martedì 22 dicembre 2026/ })).toHaveAttribute('aria-pressed', 'true');
    await user.click(screen.getByRole('button', { name: /^martedì 15 dicembre 2026/ }));
    expect(screen.getByRole('region', { name: 'Giorno selezionato: martedì 15 dicembre' })).toBeInTheDocument();
    expect(screen.queryByRole('article', { name: 'Lungo' })).not.toBeInTheDocument();
  });

  it("naviga per mesi (a fine mese e a cavallo dell'anno) e mostra i totali di ogni settimana", async () => {
    const { api, user } = await mount({ entries: [calendarEntryItem(1, { day: '2026-12-15' }), calendarEntryItem(2, { day: '2026-12-30' })] });
    await user.click(await screen.findByRole('button', { name: 'Mese' }));
    const totals = await screen.findByRole('region', { name: 'Carico pianificato per settimana' });
    await waitFor(() => expect(within(totals).getAllByRole('listitem')).toHaveLength(5));
    expect(within(totals).getAllByRole('listitem')[0]).toHaveTextContent('Settimana 49');
    expect(within(totals).getAllByRole('listitem')[2]).toHaveTextContent('1 allenamento');
    await user.click(screen.getByRole('button', { name: 'Periodo successivo' }));
    expect(await screen.findByRole('heading', { level: 2, name: 'gennaio 2027' })).toBeInTheDocument();
    expect(calendarCalls(api).at(-1)).toBe('?from=2026-12-28&to=2027-01-31');
    await user.click(screen.getByRole('button', { name: 'Periodo precedente' }));
    await user.click(screen.getByRole('button', { name: 'Periodo precedente' }));
    expect(await screen.findByRole('heading', { level: 2, name: 'novembre 2026' })).toBeInTheDocument();
    expect(calendarCalls(api).at(-1)).toBe('?from=2026-10-26&to=2026-12-06');
  });

  it("con le frecce si passa da un giorno all'altro della griglia e Invio sceglie il giorno", async () => {
    const { user } = await mount({ entries: [calendarEntryItem(1, { day: '2026-12-17', title: 'Giovedì' })] });
    await user.click(await screen.findByRole('button', { name: 'Mese' }));
    await screen.findByRole('heading', { level: 2, name: 'dicembre 2026' });
    const today = screen.getByRole('button', { name: /^mercoledì 16 dicembre 2026/ });
    expect(today).toHaveAttribute('tabindex', '0');
    expect(screen.getByRole('button', { name: /^giovedì 17 dicembre 2026/ })).toHaveAttribute('tabindex', '-1');
    today.focus();
    await user.keyboard('{ArrowRight}');
    expect(screen.getByRole('button', { name: /^giovedì 17 dicembre 2026/ })).toHaveFocus();
    await user.keyboard('{Enter}');
    expect(screen.getByRole('button', { name: /^giovedì 17 dicembre 2026/ })).toHaveAttribute('aria-pressed', 'true');
    expect(await screen.findByRole('article', { name: 'Giovedì' })).toBeInTheDocument();
    await user.keyboard('{ArrowDown}');
    expect(screen.getByRole('button', { name: /^giovedì 24 dicembre 2026/ })).toHaveFocus();
    await user.keyboard('{ArrowLeft}{ArrowUp}');
    expect(screen.getByRole('button', { name: /^mercoledì 16 dicembre 2026/ })).toHaveFocus();
    await user.keyboard('{Home}');
    expect(screen.getByRole('button', { name: /^lunedì 14 dicembre 2026/ })).toHaveFocus();
    await user.keyboard('{End}');
    expect(screen.getByRole('button', { name: /^domenica 20 dicembre 2026/ })).toHaveFocus();
  });
});

describe('navigazione: ancora, mese e cambio periodo (T22, note di revisione)', () => {
  /** Dal momento in cui si chiama, le letture del calendario restano in attesa finché non si chiama `release`. */
  function holdCalendarReads() {
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    const inner = globalThis.fetch;
    vi.stubGlobal('fetch', async (request: Request) => {
      if (new URL(request.url).pathname.endsWith('/calendar')) await gate;
      return inner(request);
    });
    return release;
  }

  it('dal mese alla settimana la settimana mostrata è quella del giorno scelto, non quella di prima', async () => {
    const { api, user } = await mount({ entries: [calendarEntryItem(1, { day: '2026-12-29', title: 'Fine anno' })] });
    await user.click(await screen.findByRole('button', { name: 'Mese' }));
    await screen.findByRole('heading', { level: 2, name: 'dicembre 2026' });
    await user.click(screen.getByRole('button', { name: /^martedì 29 dicembre 2026/ }));
    await user.click(screen.getByRole('button', { name: 'Settimana' }));
    expect(await screen.findByRole('heading', { level: 2, name: /Settimana 53.*28 dic.*3 gen 2027/ })).toBeInTheDocument();
    expect(calendarCalls(api).at(-1)).toBe('?from=2026-12-28&to=2027-01-03');
    expect(await article('Fine anno')).toBeInTheDocument();
  });

  it('i mesi non «scivolano»: dal 31 gennaio, febbraio e poi marzo tornano al 31 (non al 28)', async () => {
    const { user } = await mount({ entries: [calendarEntryItem(1, { title: 'Fine gennaio', day: '2026-12-15' })] });
    await article('Fine gennaio');
    await user.click(screen.getByRole('button', { name: 'Sposta: Fine gennaio' }));
    const day = screen.getByLabelText('Nuovo giorno');
    await user.clear(day);
    await user.type(day, '2027-01-31');
    await user.click(screen.getByRole('button', { name: 'Conferma lo spostamento' }));
    await screen.findByText(/spostato al/);
    await user.click(screen.getByRole('button', { name: 'Mese' }));
    await screen.findByRole('heading', { level: 2, name: 'gennaio 2027' });
    await user.click(screen.getByRole('button', { name: 'Periodo successivo' }));
    expect(await screen.findByRole('heading', { level: 2, name: 'febbraio 2027' })).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Periodo successivo' }));
    expect(await screen.findByRole('heading', { level: 2, name: 'marzo 2027' })).toBeInTheDocument();
    expect(await screen.findByRole('region', { name: 'Giorno selezionato: mercoledì 31 marzo' })).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Periodo precedente' }));
    expect(await screen.findByRole('region', { name: 'Giorno selezionato: domenica 28 febbraio' })).toBeInTheDocument();
  });

  it("all'esportazione ICS l'intervallo modificato e il messaggio di esito restano passando al periodo successivo", async () => {
    const { user } = await mount({ entries: [calendarEntryItem(1)] });
    await article('Voce sintetica 1');
    const panel = screen.getByRole('region', { name: 'Esporta in ICS' });
    const from = within(panel).getByLabelText('Dal');
    await user.clear(from);
    await user.type(from, '2026-12-01');
    await user.click(within(panel).getByRole('button', { name: 'Scarica ICS' }));
    expect(await within(panel).findByText('File scaricato: metrica-calendario.ics.')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Periodo successivo' }));
    await screen.findByRole('heading', { level: 2, name: /Settimana 52/ });
    const after = screen.getByRole('region', { name: 'Esporta in ICS' });
    expect(within(after).getByLabelText('Dal')).toHaveValue('2026-12-01');
    expect(within(after).getByText('File scaricato: metrica-calendario.ics.')).toBeInTheDocument();
  });

  it("un intervallo ICS mai toccato continua invece a seguire il periodo visibile", async () => {
    const { user } = await mount();
    await screen.findByRole('region', { name: 'Esporta in ICS' });
    await user.click(screen.getByRole('button', { name: 'Periodo successivo' }));
    await screen.findByRole('heading', { level: 2, name: /Settimana 52/ });
    const panel = screen.getByRole('region', { name: 'Esporta in ICS' });
    expect(within(panel).getByLabelText('Dal')).toHaveValue('2026-12-21');
    expect(within(panel).getByLabelText('Al')).toHaveValue('2026-12-27');
  });

  it('cambiando periodo i dati di prima restano visibili, attenuati, con «Aggiornamento in corso…» (niente sfarfallio)', async () => {
    const { user } = await mount({ entries: [calendarEntryItem(1, { title: 'Soglia', day: '2026-12-15' })] });
    await article('Soglia');
    const release = holdCalendarReads();
    await user.click(screen.getByRole('button', { name: 'Periodo successivo' }));
    expect(await screen.findByText('Aggiornamento in corso…')).toBeInTheDocument();
    expect(screen.getByRole('article', { name: 'Soglia' })).toBeInTheDocument();
    expect(screen.queryByText('Caricamento del calendario…')).not.toBeInTheDocument();
    expect(screen.getByRole('heading', { level: 2, name: /Settimana 52/ })).toBeInTheDocument();
    release();
    await waitFor(() => expect(screen.queryByText('Aggiornamento in corso…')).not.toBeInTheDocument());
    expect(screen.queryByRole('article', { name: 'Soglia' })).not.toBeInTheDocument();
  });

  it('PageDown e PageUp nella griglia del mese passano al mese dopo e prima, mantenendo il giorno del mese e il focus sulla griglia', async () => {
    const { user } = await mount();
    await user.click(await screen.findByRole('button', { name: 'Mese' }));
    await screen.findByRole('heading', { level: 2, name: 'dicembre 2026' });
    screen.getByRole('button', { name: /^mercoledì 16 dicembre 2026/ }).focus();
    await user.keyboard('{PageDown}');
    expect(await screen.findByRole('heading', { level: 2, name: 'gennaio 2027' })).toBeInTheDocument();
    await waitFor(() => expect(screen.getByRole('button', { name: /^sabato 16 gennaio 2027/ })).toHaveFocus());
    await user.keyboard('{PageUp}{PageUp}');
    expect(await screen.findByRole('heading', { level: 2, name: 'novembre 2026' })).toBeInTheDocument();
    await waitFor(() => expect(screen.getByRole('button', { name: /^lunedì 16 novembre 2026/ })).toHaveFocus());
  });
});

describe('tabella equivalente alla griglia', () => {
  it('«Mostra la tabella dei valori» elenca ogni voce con giorno, sport, stato, aderenza e carico', async () => {
    const { user } = await mount({
      entries: [
        calendarEntryItem(1, { title: 'Soglia', day: '2026-12-15' }),
        calendarEntryItem(2, {
          title: 'Lungo',
          day: '2026-12-19',
          state: 'matched',
          matchState: 'manual',
          adherence: { volume: { durationRatio: 0.9, distanceRatio: 1 } },
          planned: plannedLoad({ durationSeconds: 5400, durationPartial: true }),
        }),
      ],
    });
    await article('Soglia');
    await user.click(screen.getByRole('button', { name: 'Mostra la tabella dei valori' }));
    const table = await screen.findByRole('table', { name: 'Allenamenti del periodo, con giorno, stato, aderenza e carico pianificato' });
    expect(within(table).getAllByRole('columnheader').map((h) => h.textContent)).toEqual(['Giorno (UTC)', 'Allenamento', 'Sport', 'Stato', 'Aderenza', 'Durata', 'Distanza', 'Carico (TSS)']);
    const rows = within(table).getAllByRole('row').slice(1);
    expect(rows).toHaveLength(2);
    expect(rows[0]).toHaveTextContent('2026-12-15');
    expect(rows[0]).toHaveTextContent('Soglia');
    expect(rows[0]).toHaveTextContent('Pianificato');
    expect(rows[1]).toHaveTextContent('Svolto, abbinato a mano');
    expect(rows[1]).toHaveTextContent(/durata 90\s?%, distanza 100\s?%/);
    expect(rows[1]).toHaveTextContent('almeno 1:30:00 (parziale)');
    const weeks = screen.getByRole('table', { name: 'Carico pianificato per settimana' });
    expect(within(weeks).getAllByRole('row')).toHaveLength(2);
    expect(within(weeks).getAllByRole('row')[1]).toHaveTextContent('2 allenamenti');
    await user.click(screen.getByRole('button', { name: 'Nascondi la tabella dei valori' }));
    expect(screen.queryByRole('table', { name: /Allenamenti del periodo/ })).not.toBeInTheDocument();
  });
});

describe('totali per giorno nella tabella equivalente (REQ-034)', () => {
  const entries = [
    calendarEntryItem(1, { day: '2026-12-14', planned: plannedLoad({ durationSeconds: 3600, distanceMeters: 10000, loadTss: 50 }) }),
    calendarEntryItem(2, { day: '2026-12-14', planned: plannedLoad({ durationSeconds: 1800, distanceMeters: 5000, loadTss: null, loadPartial: true }) }),
    calendarEntryItem(3, { day: '2026-12-18', planned: plannedLoad({ durationSeconds: 3600, distanceMeters: 20000, loadTss: 70 }) }),
  ];

  it('c\'è una tabella del carico pianificato per giorno, con intestazioni di colonna e di riga, un giorno per riga', async () => {
    const { user } = await mount({ entries });
    await article('Voce sintetica 1');
    await user.click(screen.getByRole('button', { name: 'Mostra la tabella dei valori' }));
    const table = await screen.findByRole('table', { name: 'Carico pianificato per giorno' });
    expect(within(table).getAllByRole('columnheader').map((h) => h.textContent)).toEqual(['Giorno (UTC)', 'Allenamenti', 'Durata', 'Distanza', 'Carico (TSS)']);
    const rows = within(table).getAllByRole('row').slice(1);
    expect(rows).toHaveLength(2);
    expect(within(rows[0] as HTMLElement).getByRole('rowheader')).toHaveTextContent('2026-12-14');
    expect(rows[0]).toHaveTextContent('2 allenamenti');
    expect(rows[0]).toHaveTextContent('1:30:00');
    expect(rows[0]).toHaveTextContent('15,00 km');
    expect(within(rows[1] as HTMLElement).getByRole('rowheader')).toHaveTextContent('2026-12-18');
  });

  it('un totale parziale è «almeno … (parziale)» e mai presentato come completo', async () => {
    const { user } = await mount({ entries });
    await article('Voce sintetica 1');
    await user.click(screen.getByRole('button', { name: 'Mostra la tabella dei valori' }));
    const rows = within(await screen.findByRole('table', { name: 'Carico pianificato per giorno' })).getAllByRole('row').slice(1);
    expect(rows[0]).toHaveTextContent('almeno 50 TSS (parziale)');
    expect(rows[0]).not.toHaveTextContent(/^.*[^e] 50 TSS(?! \(parziale)/);
    expect(rows[1]).toHaveTextContent('70 TSS');
    expect(rows[1]).not.toHaveTextContent('parziale');
  });

  it('senza voci nell\'intervallo la tabella dei giorni non c\'è e lo dice', async () => {
    const { user } = await mount({ entries: [] });
    await screen.findByText('Nessun allenamento pianificato in questo periodo.');
    await user.click(screen.getByRole('button', { name: 'Mostra la tabella dei valori' }));
    expect(screen.queryByRole('table', { name: 'Carico pianificato per giorno' })).not.toBeInTheDocument();
    expect(await screen.findByText('Nessun giorno con allenamenti in questo periodo.')).toBeInTheDocument();
  });

  it('in inglese tabella, intestazioni e parzialità sono tradotte', async () => {
    const { user } = await mount({ entries });
    await article('Voce sintetica 1');
    await act(async () => {
      await i18n.changeLanguage('en');
    });
    await user.click(screen.getByRole('button', { name: 'Show the table of values' }));
    const table = await screen.findByRole('table', { name: 'Planned load by day' });
    expect(within(table).getAllByRole('columnheader').map((h) => h.textContent)).toEqual(['Day (UTC)', 'Workouts', 'Duration', 'Distance', 'Load (TSS)']);
    expect(within(table).getAllByRole('row')[1]).toHaveTextContent('at least 50 TSS (partial)');
  });
});

describe('Sposta', () => {
  it('sposta con If-Match e il giorno scelto; il focus va al messaggio; la voce compare nel nuovo giorno', async () => {
    const { user, api } = await mount({ entries: [calendarEntryItem(1, { title: 'Soglia', day: '2026-12-15', version: 3 })] });
    await article('Soglia');
    await user.click(screen.getByRole('button', { name: 'Sposta: Soglia' }));
    const form = screen.getByRole('form', { name: 'Sposta: Soglia' });
    const day = within(form).getByLabelText('Nuovo giorno');
    expect(day).toHaveFocus();
    expect(day).toHaveValue('2026-12-15');
    expect(within(form).getByText(/giorno UTC/i)).toBeInTheDocument();
    await user.clear(day);
    await user.type(day, '2026-12-18');
    await user.click(within(form).getByRole('button', { name: 'Conferma lo spostamento' }));
    const done = await screen.findByText('«Soglia» spostato al 18 dicembre 2026.');
    await waitFor(() => expect(done).toHaveFocus());
    const call = api.calls.find((c) => c.path.endsWith('/move'));
    expect(call).toMatchObject({ method: 'POST', path: `/calendar/entries/${uuid(501)}/move`, ifMatch: '"3"', body: { day: '2026-12-18' }, csrf: expect.any(String) });
    const moved = await article('Soglia');
    await waitFor(() => expect(moved.closest('section')).toHaveAccessibleName(/venerdì 18 dicembre/));
    expect(screen.queryByRole('form', { name: 'Sposta: Soglia' })).not.toBeInTheDocument();
  });

  it('Annulla (e Esc) chiudono il modulo e riportano il focus sul pulsante che lo ha aperto', async () => {
    const { user, api } = await mount({ entries: [calendarEntryItem(1, { title: 'Soglia' })] });
    await article('Soglia');
    const trigger = screen.getByRole('button', { name: 'Sposta: Soglia' });
    await user.click(trigger);
    await user.click(screen.getByRole('button', { name: 'Annulla' }));
    expect(screen.queryByRole('form', { name: 'Sposta: Soglia' })).not.toBeInTheDocument();
    expect(trigger).toHaveFocus();
    await user.click(trigger);
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('form', { name: 'Sposta: Soglia' })).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Sposta: Soglia' })).toHaveFocus();
    expect(api.calls.filter((c) => c.method === 'POST')).toHaveLength(0);
  });

  it('si può fare solo da tastiera: Invio sul pulsante, data digitata, Invio per confermare', async () => {
    const { user, api } = await mount({ entries: [calendarEntryItem(1, { title: 'Soglia', day: '2026-12-15' })] });
    await article('Soglia');
    screen.getByRole('button', { name: 'Sposta: Soglia' }).focus();
    await user.keyboard('{Enter}');
    const day = screen.getByLabelText('Nuovo giorno');
    expect(day).toHaveFocus();
    await user.clear(day);
    await user.type(day, '2026-12-19{Enter}');
    expect(await screen.findByText('«Soglia» spostato al 19 dicembre 2026.')).toBeInTheDocument();
    expect(api.calls.find((c) => c.path.endsWith('/move'))?.body).toEqual({ day: '2026-12-19' });
  });

  it("spostare fuori dall'intervallo visibile porta il calendario sulla nuova data", async () => {
    const { user, api } = await mount({ entries: [calendarEntryItem(1, { title: 'Soglia', day: '2026-12-15' })] });
    await article('Soglia');
    await user.click(screen.getByRole('button', { name: 'Sposta: Soglia' }));
    const day = screen.getByLabelText('Nuovo giorno');
    await user.clear(day);
    await user.type(day, '2027-01-05');
    await user.click(screen.getByRole('button', { name: 'Conferma lo spostamento' }));
    expect(await screen.findByRole('heading', { level: 2, name: /Settimana 1:.*4 gen.*10 gen 2027/ })).toBeInTheDocument();
    await waitFor(() => expect(calendarCalls(api).at(-1)).toBe('?from=2027-01-04&to=2027-01-10'));
    const moved = await article('Soglia');
    await waitFor(() => expect(moved.closest('section')).toHaveAccessibleName(/martedì 5 gennaio/));
  });

  it('senza giorno non invia nulla e dice perché', async () => {
    const { user, api } = await mount({ entries: [calendarEntryItem(1, { title: 'Soglia' })] });
    await article('Soglia');
    await user.click(screen.getByRole('button', { name: 'Sposta: Soglia' }));
    const day = screen.getByLabelText('Nuovo giorno');
    await user.clear(day);
    await user.click(screen.getByRole('button', { name: 'Conferma lo spostamento' }));
    expect(await screen.findByText('Questo campo è obbligatorio.')).toBeInTheDocument();
    expect(day).toHaveAttribute('aria-invalid', 'true');
    expect(day).toHaveFocus();
    expect(api.calls.filter((c) => c.method === 'POST')).toHaveLength(0);
  });

  it('un errore per campo del servizio compare accanto alla data, nel nostro testo', async () => {
    const { user } = await mount({
      entries: [calendarEntryItem(1, { title: 'Soglia' })],
      override: (call) => (call.path.endsWith('/move') ? validationProblem(['day', 'out-of-range']) : undefined),
    });
    await article('Soglia');
    await user.click(screen.getByRole('button', { name: 'Sposta: Soglia' }));
    await user.click(screen.getByRole('button', { name: 'Conferma lo spostamento' }));
    expect(await screen.findByText('Il valore è fuori dai limiti ammessi.')).toBeInTheDocument();
    expect(screen.getByLabelText('Nuovo giorno')).toHaveAttribute('aria-invalid', 'true');
    expect(document.body.textContent).not.toContain(SERVER_TITLE);
  });

  it('409: dice che la voce è cambiata e che le modifiche non salvate si scartano; «Ricarica» rilegge e chiude il modulo', async () => {
    let stale = true;
    const { user, api } = await mount({
      entries: [calendarEntryItem(1, { title: 'Soglia', version: 1 })],
      override: (call) => (call.path.endsWith('/move') && stale ? problem('version-conflict', 409) : undefined),
    });
    await article('Soglia');
    await user.click(screen.getByRole('button', { name: 'Sposta: Soglia' }));
    await user.click(screen.getByRole('button', { name: 'Conferma lo spostamento' }));
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('La voce è stata modificata altrove');
    expect(alert).toHaveTextContent('le modifiche non salvate vengono scartate');
    expect(document.body.textContent).not.toContain(SERVER_DETAIL);
    stale = false;
    const before = calendarCalls(api).length;
    await user.click(within(alert).getByRole('button', { name: 'Ricarica il calendario' }));
    await waitFor(() => expect(calendarCalls(api).length).toBeGreaterThan(before));
    await waitFor(() => expect(screen.queryByRole('form', { name: 'Sposta: Soglia' })).not.toBeInTheDocument());
    expect(await screen.findByText('Calendario ricaricato.')).toBeInTheDocument();
  });

  it.each([
    ['428 precondition-required', 'precondition-required', 428],
    ['400 invalid-if-match', 'invalid-if-match', 400],
  ] as const)("%s non è un errore dell'utente: testo generico, nessun codice né testo del server", async (_name, code, status) => {
    const { user } = await mount({
      entries: [calendarEntryItem(1, { title: 'Soglia' })],
      override: (call) => (call.path.endsWith('/move') ? problem(code, status) : undefined),
    });
    await article('Soglia');
    await user.click(screen.getByRole('button', { name: 'Sposta: Soglia' }));
    await user.click(screen.getByRole('button', { name: 'Conferma lo spostamento' }));
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Risposta inattesa dal server. Riprova.');
    expect(document.body.textContent).not.toMatch(/precondition|if-match|428/i);
    expect(document.body.textContent).not.toContain(SERVER_TITLE);
  });

  it('404: la voce non esiste più, con un testo proprio', async () => {
    const { user } = await mount({
      entries: [calendarEntryItem(1, { title: 'Soglia' })],
      override: (call) => (call.path.endsWith('/move') ? problem('entry-not-found', 404) : undefined),
    });
    await article('Soglia');
    await user.click(screen.getByRole('button', { name: 'Sposta: Soglia' }));
    await user.click(screen.getByRole('button', { name: 'Conferma lo spostamento' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Questo allenamento non esiste più');
  });
});

describe('Copia', () => {
  it("crea una voce nuova nel giorno scelto e lascia l'originale", async () => {
    const { user, api } = await mount({ entries: [calendarEntryItem(1, { title: 'Soglia', day: '2026-12-15', version: 2 })] });
    await article('Soglia');
    await user.click(screen.getByRole('button', { name: 'Copia: Soglia' }));
    const form = screen.getByRole('form', { name: 'Copia: Soglia' });
    const day = within(form).getByLabelText('Giorno della copia');
    expect(day).toHaveFocus();
    await user.clear(day);
    await user.type(day, '2026-12-19');
    await user.click(within(form).getByRole('button', { name: 'Conferma la copia' }));
    expect(await screen.findByText('«Soglia» copiato al 19 dicembre 2026.')).toBeInTheDocument();
    expect(screen.queryByRole('form', { name: 'Copia: Soglia' })).not.toBeInTheDocument();
    expect(api.calls.find((c) => c.path.endsWith('/copy'))).toMatchObject({ method: 'POST', ifMatch: '"2"', body: { day: '2026-12-19' } });
    await waitFor(() => expect(screen.getAllByRole('article', { name: 'Soglia' })).toHaveLength(2));
    const days = screen.getAllByRole('article', { name: 'Soglia' }).map((a) => a.closest('section')?.querySelector('h3')?.textContent);
    expect(days.some((label) => /martedì 15 dicembre/.test(label ?? ''))).toBe(true);
    expect(days.some((label) => /sabato 19 dicembre/.test(label ?? ''))).toBe(true);
  });

  it('409 sulla copia dice che la voce è cambiata', async () => {
    const { user } = await mount({
      entries: [calendarEntryItem(1, { title: 'Soglia' })],
      override: (call) => (call.path.endsWith('/copy') ? problem('version-conflict', 409) : undefined),
    });
    await article('Soglia');
    await user.click(screen.getByRole('button', { name: 'Copia: Soglia' }));
    await user.click(screen.getByRole('button', { name: 'Conferma la copia' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('La voce è stata modificata altrove');
  });

  it('il limite di 5000 voci ha un testo proprio', async () => {
    const { user } = await mount({
      entries: [calendarEntryItem(1, { title: 'Soglia' })],
      override: (call) => (call.path.endsWith('/copy') ? problem('limit-exceeded', 409) : undefined),
    });
    await article('Soglia');
    await user.click(screen.getByRole('button', { name: 'Copia: Soglia' }));
    await user.click(screen.getByRole('button', { name: 'Conferma la copia' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('limite di 5000 allenamenti');
  });
});

describe('Modifica', () => {
  it('cambia il titolo con PUT e If-Match, rimandando sport e documento letti dalla voce', async () => {
    const template = templateResponse(1, { document: RUN_DOCUMENT as never });
    const { user, api } = await mount({ templates: [template], entries: [calendarEntryItem(1, { title: 'Soglia', version: 4, sport: 'run' })] });
    await article('Soglia');
    const trigger = screen.getByRole('button', { name: 'Modifica: Soglia' });
    expect(trigger).not.toHaveAttribute('aria-controls');
    await user.click(trigger);
    const form = await screen.findByRole('form', { name: 'Modifica: Soglia' });
    expect(document.getElementById(trigger.getAttribute('aria-controls') ?? '')).toContainElement(form);
    const title = within(form).getByLabelText('Titolo');
    await waitFor(() => expect(title).toHaveFocus());
    expect(title).toHaveValue('Soglia');
    await user.clear(title);
    await user.type(title, 'Soglia lunga');
    await waitFor(() => expect(within(form).getByRole('button', { name: 'Salva' })).toBeEnabled());
    await user.click(within(form).getByRole('button', { name: 'Salva' }));
    expect(await screen.findByText('Allenamento salvato.')).toBeInTheDocument();
    expect(screen.queryByRole('form', { name: /^Modifica: / })).not.toBeInTheDocument();
    const put = api.calls.find((c) => c.method === 'PUT');
    expect(put).toMatchObject({ path: `/calendar/entries/${uuid(501)}`, ifMatch: '"4"', body: { title: 'Soglia lunga', sport: 'run', document: expect.any(Object) } });
    expect(api.calls.some((c) => c.method === 'GET' && c.path === `/calendar/entries/${uuid(501)}`)).toBe(true);
    expect(await article('Soglia lunga')).toBeInTheDocument();
  });

  it('un titolo vuoto non parte e lo dice sul campo; il campo ha un limite di 120 caratteri', async () => {
    const { user, api } = await mount({ entries: [calendarEntryItem(1, { title: 'Soglia' })] });
    await article('Soglia');
    await user.click(screen.getByRole('button', { name: 'Modifica: Soglia' }));
    const title = await screen.findByLabelText('Titolo');
    expect(title).toHaveAttribute('maxlength', '120');
    await waitFor(() => expect(title).toHaveFocus());
    await user.clear(title);
    await user.click(screen.getByRole('button', { name: 'Salva' }));
    expect(await screen.findByText('Questo campo è obbligatorio.')).toBeInTheDocument();
    expect(title).toHaveAttribute('aria-invalid', 'true');
    expect(api.calls.filter((c) => c.method === 'PUT')).toHaveLength(0);
  });

  it('409 alla modifica: messaggio di conflitto con «le modifiche non salvate vengono scartate» e ricarica', async () => {
    const { user } = await mount({
      entries: [calendarEntryItem(1, { title: 'Soglia' })],
      override: (call) => (call.method === 'PUT' ? problem('version-conflict', 409) : undefined),
    });
    await article('Soglia');
    await user.click(screen.getByRole('button', { name: 'Modifica: Soglia' }));
    await screen.findByRole('form', { name: 'Modifica: Soglia' });
    await waitFor(() => expect(screen.getByRole('button', { name: 'Salva' })).toBeEnabled());
    await user.click(screen.getByRole('button', { name: 'Salva' }));
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('le modifiche non salvate vengono scartate');
    await user.click(within(alert).getByRole('button', { name: 'Ricarica il calendario' }));
    expect(await screen.findByText('Calendario ricaricato.')).toBeInTheDocument();
    expect(screen.queryByRole('form', { name: 'Modifica: Soglia' })).not.toBeInTheDocument();
  });
});

describe('Modifica degli step di una voce (REQ-010)', () => {
  const DOC = {
    schemaVersion: 1,
    sport: 'run',
    nodes: [
      { type: 'step', kind: 'work', duration: { kind: 'time', value: 1800 } },
      { type: 'step', kind: 'cooldown', duration: { kind: 'time', value: 600 } },
    ],
  };
  const ENTRY = uuid(501);
  const openEdit = async (title = 'Soglia') => {
    await article(title);
    return title;
  };
  const edit = async (user: ReturnType<typeof userEvent.setup>, title = 'Soglia') => {
    await user.click(screen.getByRole('button', { name: `Modifica: ${title}` }));
    return screen.findByRole('form', { name: `Modifica: ${title}` });
  };
  const waitReady = (form: HTMLElement) => waitFor(() => expect(within(form).getByRole('button', { name: 'Salva' })).toBeEnabled());

  it("legge la voce e mostra l'editor degli step di quella voce, dicendo che il template di origine non cambia", async () => {
    const { user, api } = await mount({ entries: [calendarEntryItem(1, { title: 'Soglia', version: 4 })], entryDocuments: { [ENTRY]: DOC } });
    await openEdit();
    const form = await edit(user);
    expect(await within(form).findByRole('region', { name: 'Step 1' })).toBeInTheDocument();
    expect(within(form).getByRole('region', { name: 'Step 2' })).toBeInTheDocument();
    expect(within(form).getAllByLabelText('Tempo (secondi)')[0]).toHaveValue('1800');
    expect(within(form).getByLabelText('Sport')).toHaveValue('run');
    expect(within(form).getByText(/valgono solo per questo allenamento/)).toBeInTheDocument();
    expect(api.calls.some((c) => c.method === 'GET' && c.path === `/calendar/entries/${ENTRY}`)).toBe(true);
  });

  it('salva gli step modificati con PUT, If-Match e titolo e sport: prima la lettura, nessuna scrittura sul template', async () => {
    const { user, api } = await mount({
      templates: [templateResponse(1, { document: DOC as never })],
      entries: [calendarEntryItem(1, { title: 'Soglia', version: 4, sport: 'run' })],
      entryDocuments: { [ENTRY]: DOC },
    });
    await openEdit();
    const form = await edit(user);
    await within(form).findByRole('region', { name: 'Step 1' });
    await waitReady(form);
    const seconds = within(form).getAllByLabelText('Tempo (secondi)')[0] as HTMLElement;
    await user.clear(seconds);
    await user.type(seconds, '2400');
    await user.click(within(form).getByRole('button', { name: 'Rimuovi: Step 2' }));
    await user.click(within(form).getByRole('button', { name: 'Salva' }));
    expect(await screen.findByText('Allenamento salvato.')).toBeInTheDocument();
    expect(screen.queryByRole('form', { name: /^Modifica: / })).not.toBeInTheDocument();
    const calls = api.calls.filter((c) => c.path.startsWith('/calendar/entries/') || c.path.startsWith('/templates'));
    const methods = calls.map((c) => `${c.method} ${c.path}`);
    expect(methods.indexOf(`GET /calendar/entries/${ENTRY}`)).toBeLessThan(methods.indexOf(`PUT /calendar/entries/${ENTRY}`));
    const put = api.calls.find((c) => c.method === 'PUT');
    expect(put).toMatchObject({ ifMatch: '"4"', body: { title: 'Soglia', sport: 'run', document: { schemaVersion: 1, sport: 'run', nodes: [{ type: 'step', kind: 'work', duration: { kind: 'time', value: 2400 } }] } } });
    expect(api.calls.some((c) => c.path.startsWith('/templates') && c.method !== 'GET')).toBe(false);
  });

  it('dopo il salvataggio la voce è segnata «Modificato a mano» e rilegge il calendario', async () => {
    const { user, api } = await mount({ entries: [calendarEntryItem(1, { title: 'Soglia' })], entryDocuments: { [ENTRY]: DOC } });
    const card = await article('Soglia');
    expect(within(card).queryByText('Modificato a mano')).not.toBeInTheDocument();
    const form = await edit(user);
    await waitReady(form);
    await user.click(within(form).getByRole('button', { name: 'Salva' }));
    await screen.findByText('Allenamento salvato.');
    expect(within(await article('Soglia')).getByText('Modificato a mano')).toBeInTheDocument();
    expect(calendarCalls(api).length).toBeGreaterThanOrEqual(2);
  });

  it('un errore del servizio su un campo degli step compare sul campo, nel nostro testo, con il focus e il riepilogo', async () => {
    const { user, api } = await mount({
      entries: [calendarEntryItem(1, { title: 'Soglia' })],
      entryDocuments: { [ENTRY]: DOC },
      entryValidate: () => [['document.nodes[0].duration.value', 'out-of-range']],
    });
    await openEdit();
    const form = await edit(user);
    await waitReady(form);
    await user.click(within(form).getByRole('button', { name: 'Salva' }));
    const field = within(form).getAllByLabelText('Tempo (secondi)')[0] as HTMLElement;
    await waitFor(() => expect(field).toHaveAttribute('aria-invalid', 'true'));
    expect(await within(form).findByText('Il valore è fuori dai limiti ammessi.')).toBeInTheDocument();
    await waitFor(() => expect(field).toHaveFocus());
    expect(within(form).getByText(/non è stato salvato: correggi il campo evidenziato/)).toBeInTheDocument();
    expect(screen.queryByText(SERVER_DETAIL)).not.toBeInTheDocument();
    expect(api.calls.filter((c) => c.method === 'PUT')).toHaveLength(1);
  });

  it('una voce abbinata dice che salvando l\'abbinamento viene rivalutato (manuale solo con lo stesso sport e entro 3 giorni)', async () => {
    const { user } = await mount({
      entries: [calendarEntryItem(1, { title: 'Soglia', day: '2026-12-14' })],
      entryDocuments: { [ENTRY]: DOC },
      activities: [{ id: uuid(7), sport: 'run', day: '2026-12-14', movingSeconds: 3600, distanceMeters: 10000 }],
      matches: [{ entryId: ENTRY, activityId: uuid(7), state: 'manual' }],
    });
    await openEdit();
    const form = await edit(user);
    expect(within(form).getByText(/abbinata a un'attività/)).toHaveTextContent(/rivalutato/);
    expect(within(form).getByText(/abbinata a un'attività/)).toHaveTextContent(/3 giorni/);
  });

  it('senza abbinamento non mostra la nota sul matching', async () => {
    const { user } = await mount({ entries: [calendarEntryItem(1, { title: 'Soglia' })], entryDocuments: { [ENTRY]: DOC } });
    await openEdit();
    const form = await edit(user);
    await within(form).findByRole('region', { name: 'Step 1' });
    expect(within(form).queryByText(/abbinata a un'attività/)).not.toBeInTheDocument();
  });

  it('cambiando sport di una voce con abbinamento manuale, il servizio lo scioglie e la scheda lo dice (sport-changed)', async () => {
    const { user } = await mount({
      entries: [calendarEntryItem(1, { title: 'Soglia', day: '2026-12-14' })],
      entryDocuments: { [ENTRY]: DOC },
      activities: [{ id: uuid(7), sport: 'run', day: '2026-12-14', movingSeconds: 3600, distanceMeters: 10000 }],
      matches: [{ entryId: ENTRY, activityId: uuid(7), state: 'manual' }],
    });
    const card = await article('Soglia');
    expect(within(card).getByText('Svolto, abbinato a mano')).toBeInTheDocument();
    const form = await edit(user);
    await within(form).findByRole('region', { name: 'Step 1' });
    await waitReady(form);
    await user.selectOptions(within(form).getByLabelText('Sport'), 'ride');
    await user.click(within(form).getByRole('button', { name: 'Salva' }));
    await screen.findByText('Allenamento salvato.');
    const after = await article('Soglia');
    await waitFor(() => expect(within(after).getByText(/lo sport dell'allenamento è cambiato/)).toBeInTheDocument());
  });

  it('il documento è multisport: modifica i segmenti', async () => {
    const MULTI = {
      schemaVersion: 1,
      sport: 'multisport',
      segments: [
        { type: 'sport', sport: 'swim', nodes: [{ type: 'step', kind: 'work', duration: { kind: 'distance', value: 750 } }] },
        { type: 'transition', durationSeconds: 120 },
        { type: 'sport', sport: 'ride', nodes: [{ type: 'step', kind: 'work', duration: { kind: 'time', value: 3600 } }] },
      ],
    };
    const { user, api } = await mount({ entries: [calendarEntryItem(1, { title: 'Triathlon', sport: 'multisport' })], entryDocuments: { [ENTRY]: MULTI } });
    await article('Triathlon');
    const form = await edit(user, 'Triathlon');
    expect(await within(form).findByLabelText('Durata della transizione (secondi)')).toHaveValue('120');
    await waitReady(form);
    const transition = within(form).getByLabelText('Durata della transizione (secondi)');
    await user.clear(transition);
    await user.type(transition, '90');
    await user.click(within(form).getByRole('button', { name: 'Salva' }));
    await screen.findByText('Allenamento salvato.');
    expect(api.calls.find((c) => c.method === 'PUT')).toMatchObject({ body: { sport: 'multisport', document: { segments: [{}, { durationSeconds: 90 }, {}] } } });
  });

  it('un documento che non ha la forma attesa non si può salvare e lo dice', async () => {
    const { user, api } = await mount({ entries: [calendarEntryItem(1, { title: 'Soglia' })], entryDocuments: { [ENTRY]: { sport: 'run' } } });
    await openEdit();
    const form = await edit(user);
    expect(await within(form).findByText('Risposta inattesa dal server. Riprova.')).toBeInTheDocument();
    expect(within(form).getByRole('button', { name: 'Salva' })).toBeDisabled();
    expect(api.calls.filter((c) => c.method === 'PUT')).toHaveLength(0);
  });

  it('le modifiche non salvate sono dichiarate e Esc le scarta chiudendo il modulo', async () => {
    const { user, api } = await mount({ entries: [calendarEntryItem(1, { title: 'Soglia' })], entryDocuments: { [ENTRY]: DOC } });
    await openEdit();
    const form = await edit(user);
    await within(form).findByRole('region', { name: 'Step 1' });
    expect(within(form).queryByText('Modifiche non salvate')).not.toBeInTheDocument();
    await user.click(within(form).getByRole('button', { name: 'Rimuovi: Step 2' }));
    expect(within(form).getByText('Modifiche non salvate')).toBeInTheDocument();
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('form', { name: 'Modifica: Soglia' })).not.toBeInTheDocument();
    expect(api.calls.filter((c) => c.method === 'PUT')).toHaveLength(0);
  });

  it('dopo una modifica segna da rileggere dashboard, abbinamento della voce e abbinamento delle attività', async () => {
    const { user, queryClient } = await mount({ entries: [calendarEntryItem(1, { title: 'Soglia' })], entryDocuments: { [ENTRY]: DOC } });
    const keys = [trainingPlanKeys.dashboard(), trainingPlanKeys.entryMatch(ENTRY), trainingPlanKeys.activityMatch(uuid(7))];
    for (const key of keys) queryClient.setQueryData(key, { seeded: true });
    await openEdit();
    const form = await edit(user);
    await waitReady(form);
    await user.click(within(form).getByRole('button', { name: 'Salva' }));
    await screen.findByText('Allenamento salvato.');
    for (const key of keys) expect(queryClient.getQueryState(key)?.isInvalidated).toBe(true);
  });
});

describe('le scritture rileggono ciò che ne dipende (T24, nota di revisione)', () => {
  const dependents = async (queryClient: Parameters<typeof seedDependentCaches>[0]) => {
    await waitFor(() => expect(notInvalidated(queryClient)).toEqual([]));
  };

  it('Sposta segna da rileggere Dashboard, abbinamenti e confronto dei piani', async () => {
    const { user, queryClient } = await mount({ entries: [calendarEntryItem(1, { title: 'Soglia', day: '2026-12-15' })] });
    await article('Soglia');
    seedDependentCaches(queryClient);
    await user.click(screen.getByRole('button', { name: 'Sposta: Soglia' }));
    const day = screen.getByLabelText('Nuovo giorno');
    await user.clear(day);
    await user.type(day, '2026-12-18');
    await user.click(screen.getByRole('button', { name: 'Conferma lo spostamento' }));
    await screen.findByText(/spostato al/);
    await dependents(queryClient);
  });

  it('Copia, Elimina e «Aggiungi allenamento» fanno lo stesso', async () => {
    const { user, queryClient } = await mount({ templates: [templateResponse(1, { document: RUN_DOCUMENT as never })], entries: [calendarEntryItem(1, { title: 'Soglia', day: '2026-12-15' })] });
    await article('Soglia');
    seedDependentCaches(queryClient);
    await user.click(screen.getByRole('button', { name: 'Copia: Soglia' }));
    await user.click(screen.getByRole('button', { name: 'Conferma la copia' }));
    await screen.findByText(/copiato/);
    await dependents(queryClient);

    seedDependentCaches(queryClient);
    await user.click(screen.getAllByRole('button', { name: 'Elimina: Soglia' })[0] as HTMLElement);
    await user.click(screen.getByRole('button', { name: "Conferma l'eliminazione" }));
    await screen.findByText(/eliminato/);
    await dependents(queryClient);

    seedDependentCaches(queryClient);
    await user.click(screen.getByRole('button', { name: 'Pianifica un allenamento' }));
    await user.selectOptions(await screen.findByLabelText('Template'), uuid(1));
    await user.click(screen.getByRole('button', { name: 'Pianifica' }));
    await screen.findByText(/pianificato per il/);
    await dependents(queryClient);
  });
});

describe('Elimina', () => {
  it('chiede conferma; «Annulla» riporta il focus su «Elimina»', async () => {
    const { user, api } = await mount({ entries: [calendarEntryItem(1, { title: 'Soglia', day: '2026-12-15' })] });
    await article('Soglia');
    const trigger = screen.getByRole('button', { name: 'Elimina: Soglia' });
    await user.click(trigger);
    const confirm = screen.getByRole('group', { name: 'Elimina: Soglia' });
    expect(confirm).toHaveTextContent("Eliminare «Soglia» del 15 dicembre 2026? L'operazione non si può annullare.");
    expect(within(confirm).getByRole('button', { name: 'Annulla' })).toHaveFocus();
    await user.click(within(confirm).getByRole('button', { name: 'Annulla' }));
    expect(trigger).toHaveFocus();
    expect(api.calls.filter((c) => c.method === 'DELETE')).toHaveLength(0);
  });

  it('elimina con If-Match; la voce sparisce e il focus va al messaggio di esito', async () => {
    const { user, api } = await mount({ entries: [calendarEntryItem(1, { title: 'Soglia', version: 6 }), calendarEntryItem(2, { title: 'Altra' })] });
    await article('Soglia');
    await user.click(screen.getByRole('button', { name: 'Elimina: Soglia' }));
    await user.click(screen.getByRole('button', { name: "Conferma l'eliminazione" }));
    const done = await screen.findByText('«Soglia» eliminato.');
    await waitFor(() => expect(done).toHaveFocus());
    expect(api.calls.find((c) => c.method === 'DELETE')).toMatchObject({ path: `/calendar/entries/${uuid(501)}`, ifMatch: '"6"' });
    await waitFor(() => expect(screen.queryByRole('article', { name: 'Soglia' })).not.toBeInTheDocument());
    expect(screen.getByRole('article', { name: 'Altra' })).toBeInTheDocument();
  });

  it("409 all'eliminazione: conflitto con ricarica, la voce non è stata eliminata", async () => {
    const { user, api } = await mount({
      entries: [calendarEntryItem(1, { title: 'Soglia' })],
      override: (call) => (call.method === 'DELETE' ? problem('version-conflict', 409) : undefined),
    });
    await article('Soglia');
    await user.click(screen.getByRole('button', { name: 'Elimina: Soglia' }));
    await user.click(screen.getByRole('button', { name: "Conferma l'eliminazione" }));
    expect(await screen.findByRole('alert')).toHaveTextContent('La voce è stata modificata altrove');
    expect(screen.getByRole('article', { name: 'Soglia' })).toBeInTheDocument();
    expect(api.entries.size).toBe(1);
  });
});

describe('Pianifica da un template', () => {
  it('crea una voce da un template nel giorno scelto e la mostra', async () => {
    const template = templateResponse(1, { name: 'Ripetute', document: RUN_DOCUMENT as never });
    const { user, api } = await mount({ templates: [template, templateResponse(2, { name: 'Fondo' })] });
    await screen.findByText('Nessun allenamento pianificato in questo periodo.');
    await user.click(screen.getByRole('button', { name: 'Pianifica un allenamento' }));
    const form = await screen.findByRole('form', { name: 'Pianifica un allenamento' });
    const select = await within(form).findByLabelText('Template');
    await waitFor(() => expect(select).toHaveFocus());
    await waitFor(() => expect(within(select).getAllByRole('option').map((o) => o.textContent)).toEqual(['Scegli un template', 'Ripetute', 'Fondo']));
    expect(within(form).getByLabelText('Giorno')).toHaveValue('2026-12-16');
    await user.selectOptions(select, 'Ripetute');
    const day = within(form).getByLabelText('Giorno');
    await user.clear(day);
    await user.type(day, '2026-12-17');
    await user.click(within(form).getByRole('button', { name: 'Pianifica' }));
    expect(await screen.findByText('«Ripetute» pianificato per il 17 dicembre 2026.')).toBeInTheDocument();
    expect(api.calls.find((c) => c.method === 'POST' && c.path === '/calendar/entries')?.body).toMatchObject({ day: '2026-12-17', templateId: uuid(1) });
    expect(await article('Ripetute')).toBeInTheDocument();
  });

  it('senza una scelta non parte nulla e lo dice', async () => {
    const { user, api } = await mount({ templates: [templateResponse(1, { name: 'Ripetute' })] });
    await user.click(await screen.findByRole('button', { name: 'Pianifica un allenamento' }));
    const form = await screen.findByRole('form', { name: 'Pianifica un allenamento' });
    await within(form).findByLabelText('Template');
    await user.click(within(form).getByRole('button', { name: 'Pianifica' }));
    expect(await within(form).findByText('Scegli un template.')).toBeInTheDocument();
    expect(api.calls.filter((c) => c.method === 'POST')).toHaveLength(0);
  });

  it('senza template invita a crearne uno nella Libreria', async () => {
    const { user } = await mount();
    await user.click(await screen.findByRole('button', { name: 'Pianifica un allenamento' }));
    const form = await screen.findByRole('form', { name: 'Pianifica un allenamento' });
    expect(await within(form).findByText(/Non hai ancora nessun template/)).toBeInTheDocument();
    expect(within(form).getByRole('link', { name: 'Vai alla Libreria' })).toHaveAttribute('href', '/libreria');
  });

  it('il pulsante «Aggiungi allenamento» di un giorno apre il modulo con quel giorno', async () => {
    const { user } = await mount({ templates: [templateResponse(1)] });
    await user.click(await screen.findByRole('button', { name: 'Aggiungi allenamento: venerdì 18 dicembre' }));
    const form = await screen.findByRole('form', { name: 'Pianifica un allenamento' });
    expect(within(form).getByLabelText('Giorno')).toHaveValue('2026-12-18');
    await user.click(within(form).getByRole('button', { name: 'Annulla' }));
    expect(screen.getByRole('button', { name: 'Aggiungi allenamento: venerdì 18 dicembre' })).toHaveFocus();
  });
});

describe('Esporta in ICS', () => {
  it("scarica l'intervallo visibile con il client autenticato e dice il nome del file", async () => {
    const { user, api } = await mount({ entries: [calendarEntryItem(1)] });
    await article('Voce sintetica 1');
    const panel = screen.getByRole('region', { name: 'Esporta in ICS' });
    expect(within(panel).getByLabelText('Dal')).toHaveValue('2026-12-14');
    expect(within(panel).getByLabelText('Al')).toHaveValue('2026-12-20');
    await user.click(within(panel).getByRole('button', { name: 'Scarica ICS' }));
    expect(await within(panel).findByText('File scaricato: metrica-calendario.ics.')).toBeInTheDocument();
    expect(downloads).toEqual([{ download: 'metrica-calendario.ics', href: 'blob:finto' }]);
    const call = api.calls.find((c) => c.path === '/calendar/export.ics');
    expect(call).toMatchObject({ method: 'GET', search: '?from=2026-12-14&to=2026-12-20' });
    expect(URL.revokeObjectURL).not.toHaveBeenCalled();
  });

  it("segue l'intervallo visibile del mese e dichiara il limite di 366 giorni e il giorno UTC", async () => {
    const { user } = await mount();
    await user.click(await screen.findByRole('button', { name: 'Mese' }));
    await screen.findByRole('heading', { level: 2, name: 'dicembre 2026' });
    const panel = screen.getByRole('region', { name: 'Esporta in ICS' });
    expect(within(panel).getByLabelText('Dal')).toHaveValue('2026-11-30');
    expect(within(panel).getByLabelText('Al')).toHaveValue('2027-01-03');
    expect(panel).toHaveTextContent('al massimo 366 giorni');
    expect(panel).toHaveTextContent('UTC');
  });

  it('un intervallo oltre 366 giorni non parte e lo dice; uno invertito idem', async () => {
    const { user, api } = await mount();
    const panel = await screen.findByRole('region', { name: 'Esporta in ICS' });
    const from = within(panel).getByLabelText('Dal');
    const to = within(panel).getByLabelText('Al');
    await user.clear(from);
    await user.type(from, '2026-01-01');
    await user.clear(to);
    await user.type(to, '2027-01-02');
    await user.click(within(panel).getByRole('button', { name: 'Scarica ICS' }));
    expect(await within(panel).findByText("L'intervallo può durare al massimo 366 giorni.")).toBeInTheDocument();
    await user.clear(to);
    await user.type(to, '2026-12-31');
    await user.click(within(panel).getByRole('button', { name: 'Scarica ICS' }));
    expect(await within(panel).findByText('File scaricato: metrica-calendario.ics.')).toBeInTheDocument();
    await user.clear(from);
    await user.type(from, '2027-02-01');
    await user.click(within(panel).getByRole('button', { name: 'Scarica ICS' }));
    expect(await within(panel).findByText('La data iniziale non può essere dopo quella finale.')).toBeInTheDocument();
    expect(api.calls.filter((c) => c.path === '/calendar/export.ics')).toHaveLength(1);
  });

  it('un errore del servizio o di rete ha il suo testo e non scarica nulla', async () => {
    let mode: 'server' | 'network' = 'server';
    const { user } = await mount({
      override: (call) => {
        if (call.path !== '/calendar/export.ics') return undefined;
        if (mode === 'network') throw new TypeError('rete assente');
        return problem('stored-document-invalid', 500);
      },
    });
    const panel = await screen.findByRole('region', { name: 'Esporta in ICS' });
    await user.click(within(panel).getByRole('button', { name: 'Scarica ICS' }));
    expect(await within(panel).findByText('Il servizio non risponde in questo momento. Riprova tra poco.')).toBeInTheDocument();
    mode = 'network';
    await user.click(within(panel).getByRole('button', { name: 'Scarica ICS' }));
    expect(await within(panel).findByText('Impossibile raggiungere il server. Controlla la connessione e riprova.')).toBeInTheDocument();
    expect(downloads).toEqual([]);
  });
});

describe('lingua e testi', () => {
  it('in inglese tutti i testi cambiano (settimana, stato, azioni, UTC)', async () => {
    const { user } = await mount({
      entries: [calendarEntryItem(1, { title: 'Tempo run', state: 'matched', matchState: 'automatic', adherence: { volume: { durationRatio: 0.9, distanceRatio: 0.8 } } })],
    });
    await article('Tempo run');
    await act(async () => {
      await i18n.changeLanguage('en');
    });
    expect(await screen.findByRole('heading', { level: 1, name: 'Calendar' })).toBeInTheDocument();
    expect(screen.getByRole('heading', { level: 2, name: /Week 51.*Dec 14.*Dec 20, 2026/ })).toBeInTheDocument();
    const card = screen.getByRole('article', { name: 'Tempo run' });
    expect(card).toHaveTextContent('Completed, matched automatically');
    expect(card).toHaveTextContent('Volume adherence: duration 90%, distance 80%');
    expect(within(card).getByRole('button', { name: 'Move: Tempo run' })).toBeInTheDocument();
    expect(within(card).getByRole('button', { name: 'Copy: Tempo run' })).toBeInTheDocument();
    expect(screen.getByText(/UTC days/)).toBeInTheDocument();
    expect(card).toHaveTextContent('duration 1:00:00');
    await user.click(screen.getByRole('button', { name: 'Month' }));
    expect(await screen.findByRole('heading', { level: 2, name: 'December 2026' })).toBeInTheDocument();
  });
});
