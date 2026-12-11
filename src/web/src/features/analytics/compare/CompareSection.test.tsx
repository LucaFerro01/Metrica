import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { i18n } from '@/shared/i18n';
import {
  addDaysIso,
  compareResponse,
  json,
  problem,
  queryOf,
  SERVER_DETAIL,
  SERVER_TITLE,
  todayUtc,
  totals,
  totalsComparison,
  type Call,
} from '@/test/fakeAnalyticsApi';
import { mountAnalysis } from '@/test/mountAnalysis';
import { resetPersistedPreferences } from '@/test/resetPreferences';

// Confronto tra due periodi (T18; REQ-017, AC-016): intervalli A (base) e B, differenza assoluta e percentuale (assente = «—» con
// testo accessibile quando A vale zero), anche per sport, con segno e freccia che non dipendono dal colore.

let disposeTheme: (() => void) | undefined;

beforeEach(() => resetPersistedPreferences());
afterEach(() => {
  disposeTheme?.();
  disposeTheme = undefined;
  resetPersistedPreferences();
});

const today = todayUtc();
const range = (from: string, to: string) => ({ from, to });
const rangeOf = (call: Call, prefix: 'a' | 'b') => range(queryOf(call)[`${prefix}From`]!, queryOf(call)[`${prefix}To`]!);

async function mount(build: (a: { from: string; to: string }, b: { from: string; to: string }) => Response = (a, b) => json(compareResponse(a, b))) {
  const view = await mountAnalysis({ handlers: { 'GET /compare': (call) => build(rangeOf(call, 'a'), rangeOf(call, 'b')) } });
  disposeTheme = view.disposeTheme;
  return { ...view, region: await screen.findByRole('region', { name: 'Confronto tra periodi' }) };
}

function rowOf(table: HTMLElement, name: string) {
  const row = within(table).getAllByRole('row').find((r) => within(r).queryByRole('rowheader', { name }));
  if (!row) throw new Error(`riga «${name}» non trovata`);
  return row;
}

describe('scelta dei periodi', () => {
  it('parte da «ultime 4 settimane rispetto alle 4 precedenti»: B = ultimi 28 giorni, A = i 28 precedenti, adiacenti', async () => {
    const { api, region } = await mount();
    await within(region).findByRole('table', { name: 'Confronto: Totale' });
    const q = queryOf(api.to('GET /compare')[0]!);
    expect(q).toEqual({
      aFrom: addDaysIso(today, -55),
      aTo: addDaysIso(today, -28),
      bFrom: addDaysIso(today, -27),
      bTo: today,
    });
    expect(within(region).getByLabelText('Dal (A)')).toHaveValue(q.aFrom);
    expect(within(region).getByLabelText('Al (B)')).toHaveValue(today);
    expect(within(region).getByRole('group', { name: 'Periodo A (la base del confronto)' })).toBeInTheDocument();
    expect(within(region).getByRole('group', { name: 'Periodo B' })).toBeInTheDocument();
  });

  it.each([
    ['Ultimi 30 giorni rispetto ai 30 precedenti', 30],
    ['Ultime 12 settimane rispetto alle 12 precedenti', 84],
  ])('la preimpostazione «%s» riempie i campi e rilegge', async (name, days) => {
    const user = userEvent.setup();
    const { api, region } = await mount();
    await within(region).findByRole('table', { name: 'Confronto: Totale' });
    await user.click(within(region).getByRole('button', { name }));
    await waitFor(() => expect(api.to('GET /compare')).toHaveLength(2));
    expect(queryOf(api.to('GET /compare')[1]!)).toEqual({
      aFrom: addDaysIso(today, -(2 * days - 1)),
      aTo: addDaysIso(today, -days),
      bFrom: addDaysIso(today, -(days - 1)),
      bTo: today,
    });
    expect(within(region).getByLabelText('Dal (B)')).toHaveValue(addDaysIso(today, -(days - 1)));
  });

  it('periodi scelti a mano: valida ciascuno (invertito, futuro, oltre 1830 giorni, mancante) prima di chiamare', async () => {
    const user = userEvent.setup();
    const { api, region } = await mount();
    await within(region).findByRole('table', { name: 'Confronto: Totale' });
    const before = api.to('GET /compare').length;
    const set = async (label: string, value: string) => {
      const field = within(region).getByLabelText(label);
      await user.clear(field);
      if (value) await user.type(field, value);
    };
    const confirm = () => user.click(within(region).getByRole('button', { name: 'Confronta' }));

    await set('Dal (A)', '2026-12-05');
    await set('Al (A)', '2026-12-01');
    await confirm();
    expect(within(region).getByText('Periodo A: la data iniziale non può seguire quella finale.')).toBeInTheDocument();
    expect(within(region).getByLabelText('Dal (A)')).toHaveAttribute('aria-invalid', 'true');

    await set('Dal (A)', '2026-11-01');
    await set('Al (A)', '2026-11-30');
    await set('Al (B)', addDaysIso(today, 1));
    await confirm();
    expect(within(region).getByText('Periodo B: la data finale non può essere nel futuro (oggi, in UTC).')).toBeInTheDocument();

    await set('Al (B)', today);
    await set('Dal (B)', addDaysIso(today, -1830));
    await confirm();
    expect(within(region).getByText('Periodo B: l\'intervallo è troppo ampio, al massimo 1830 giorni.')).toBeInTheDocument();

    await set('Dal (B)', '');
    await confirm();
    expect(within(region).getByText('Periodo B: inserisci la data.')).toBeInTheDocument();
    expect(api.to('GET /compare')).toHaveLength(before);

    await set('Dal (B)', '2026-12-01');
    await confirm();
    await waitFor(() => expect(api.to('GET /compare')).toHaveLength(before + 1));
    expect(queryOf(api.to('GET /compare').at(-1)!)).toEqual({ aFrom: '2026-11-01', aTo: '2026-11-30', bFrom: '2026-12-01', bTo: today });
    expect(within(region).queryByText(/Periodo B: /)).not.toBeInTheDocument();
  });
});

describe('tabelle di confronto', () => {
  it('mostra per ogni grandezza i valori di A e B, la differenza assoluta e quella percentuale, per il totale e per sport', async () => {
    const { region } = await mount();
    const total = await within(region).findByRole('table', { name: 'Confronto: Totale' });
    expect(within(total).getAllByRole('columnheader').map((h) => h.textContent)).toEqual(['Grandezza', 'Periodo A', 'Periodo B', 'Differenza', 'Variazione']);
    const distance = rowOf(total, 'Distanza');
    const cells = within(distance).getAllByRole('cell');
    expect(cells[0]).toHaveTextContent('40,00 km');
    expect(cells[1]).toHaveTextContent('52,00 km');
    expect(cells[2]).toHaveTextContent('+12,00 km');
    expect(cells[3]).toHaveTextContent('+30,0%');
    expect(within(rowOf(total, 'Tempo in movimento')).getAllByRole('cell')[2]).toHaveTextContent('+1:10:00');
    expect(within(rowOf(total, 'Carico (TSS)')).getAllByRole('cell')[3]).toHaveTextContent('+40,0%');

    const run = within(region).getByRole('table', { name: 'Confronto: Corsa' });
    expect(within(rowOf(run, 'Distanza')).getAllByRole('cell')[2]).toHaveTextContent('+10,00 km');
    expect(within(region).getByRole('table', { name: 'Confronto: Nuoto' })).toBeInTheDocument();
    expect(within(region).getAllByRole('table')).toHaveLength(3);
  });

  it('mostra gli intervalli confrontati con le date, nella lingua', async () => {
    const { region } = await mount();
    await within(region).findByRole('table', { name: 'Confronto: Totale' });
    const a = range(addDaysIso(today, -55), addDaysIso(today, -28));
    expect(region.textContent).toMatch(/Periodo A \(\d{1,2} \w+ \d{4} – \d{1,2} \w+ \d{4}\)/);
    expect(a.from < a.to).toBe(true);
  });

  it('la percentuale assente (A vale zero) è «—» con testo accessibile e una nota visibile; non è mai 0 né un numero inventato', async () => {
    const { region } = await mount();
    const total = await within(region).findByRole('table', { name: 'Confronto: Totale' });
    const elevation = within(rowOf(total, 'Dislivello')).getAllByRole('cell');
    expect(elevation[2]).toHaveTextContent('+120 m');
    expect(elevation[3]).toHaveTextContent('—');
    expect(elevation[3]).toHaveTextContent('non calcolabile: il periodo A vale zero');
    expect(within(elevation[3]!).getByText('—')).toHaveAttribute('aria-hidden', 'true');
    expect(elevation[3]).not.toHaveTextContent('%');
    const swim = within(region).getByRole('table', { name: 'Confronto: Nuoto' });
    for (const name of ['Distanza', 'Tempo in movimento', 'Dislivello', 'Carico (TSS)']) {
      const row = within(rowOf(swim, name)).getAllByRole('cell');
      expect(row[3], name).toHaveTextContent('non calcolabile');
    }
    expect(within(region).getByText(/«—» indica che la variazione percentuale non si può calcolare quando il periodo A vale zero/)).toBeInTheDocument();
  });

  it('il segno e la freccia non dipendono dal colore: aumento, calo e invariato hanno segno, freccia e testo per gli screen reader', async () => {
    const a = totals({ distanceMeters: 10_000, movingSeconds: 3600, elevationGainMeters: 100, tss: 50, activityCount: 1 });
    const b = totals({ distanceMeters: 7500, movingSeconds: 3600, elevationGainMeters: 150, tss: 50, activityCount: 1 });
    const { region } = await mount((from, to) => json(compareResponse(from, to, { total: totalsComparison(a, b), bySport: [] })));
    const total = await within(region).findByRole('table', { name: 'Confronto: Totale' });
    const distance = within(rowOf(total, 'Distanza')).getAllByRole('cell');
    expect(distance[2]).toHaveTextContent('−2,50 km');
    expect(distance[2]).toHaveTextContent('in calo');
    expect(distance[2]!.querySelector('[data-direction="down"]')).not.toBeNull();
    expect(distance[3]).toHaveTextContent('−25,0%');
    const elevation = within(rowOf(total, 'Dislivello')).getAllByRole('cell');
    expect(elevation[2]).toHaveTextContent('+50 m');
    expect(elevation[2]).toHaveTextContent('in aumento');
    expect(elevation[2]!.querySelector('[data-direction="up"]')).not.toBeNull();
    const time = within(rowOf(total, 'Tempo in movimento')).getAllByRole('cell');
    expect(time[2]).toHaveTextContent('invariato');
    expect(time[2]).toHaveTextContent('0:00');
    expect(time[2]!.querySelector('[data-direction="flat"]')).not.toBeNull();
    expect(time[3]).toHaveTextContent('0,0%');
    // Le icone sono decorative.
    for (const icon of region.querySelectorAll('[data-direction] svg')) expect(icon).toHaveAttribute('aria-hidden', 'true');
  });

  it('spiega i numeri: differenza B − A, percentuale rispetto ad A, intervalli che possono sovrapporsi', async () => {
    const user = userEvent.setup();
    const { region } = await mount();
    await within(region).findByRole('table', { name: 'Confronto: Totale' });
    await user.click(within(region).getByRole('button', { name: 'Come si calcola: Confronto tra periodi' }));
    const panel = within(region).getByRole('region', { name: 'Spiegazione: Confronto tra periodi' });
    expect(within(panel).getByText(/differenza B − A/)).toBeInTheDocument();
    expect(within(panel).getByText(/Gli intervalli possono sovrapporsi/)).toBeInTheDocument();
  });
});

describe('stati', () => {
  it('nessuna attività in nessuno dei due periodi: stato vuoto da codice', async () => {
    const zero = totalsComparison(totals(), totals());
    const { region } = await mount((a, b) => json(compareResponse(a, b, { total: zero, bySport: [] })));
    expect(await within(region).findByText('Nessuna attività in nessuno dei due periodi.')).toBeInTheDocument();
    expect(within(region).queryByRole('table')).not.toBeInTheDocument();
  });

  it('mostra il caricamento con role="status"', async () => {
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    const view = await mountAnalysis({
      handlers: {
        'GET /compare': async (call) => {
          await gate;
          return json(compareResponse(rangeOf(call, 'a'), rangeOf(call, 'b')));
        },
      },
    });
    disposeTheme = view.disposeTheme;
    const region = await screen.findByRole('region', { name: 'Confronto tra periodi' });
    expect(within(region).getByText('Caricamento del confronto…').closest('[role="status"]')).not.toBeNull();
    release();
    await within(region).findByRole('table', { name: 'Confronto: Totale' });
  });

  it.each([
    ['range-too-large', 400, 'Uno dei due intervalli è troppo ampio'],
    ['invalid-range', 400, 'Uno dei due intervalli non è valido'],
    ['internal-error', 500, 'Il servizio non risponde in questo momento.'],
  ])('errore %s: testo da codice, nessun testo del server e le altre sezioni restano', async (code, status, text) => {
    const { region } = await mount(() => problem(code, status));
    expect(await within(region).findByRole('alert')).toHaveTextContent(text);
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
    expect(screen.getByRole('region', { name: 'Record personali' })).toBeInTheDocument();
  });

  it('con recomputing=true segnala «dati in aggiornamento»', async () => {
    await mount((a, b) => json(compareResponse(a, b, { recomputing: true })));
    expect(await screen.findByText(/Dati in aggiornamento/)).toBeInTheDocument();
  });

  it('in inglese i testi vengono dalle traduzioni', async () => {
    const { region } = await mount();
    await within(region).findByRole('table', { name: 'Confronto: Totale' });
    await i18n.changeLanguage('en');
    const english = await screen.findByRole('region', { name: 'Period comparison' });
    const total = within(english).getByRole('table', { name: 'Comparison: Total' });
    expect(within(total).getAllByRole('columnheader').map((h) => h.textContent)).toEqual(['Quantity', 'Period A', 'Period B', 'Difference', 'Change']);
    expect(within(within(rowOf(total, 'Elevation gain')).getAllByRole('cell')[3]!).getByText('not computable: period A is zero')).toBeInTheDocument();
    expect(within(english).getByRole('button', { name: 'Last 4 weeks versus the previous 4' })).toBeInTheDocument();
  });
});
