import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { defaultZones, problem, SERVER_DETAIL, SERVER_TITLE, validationProblem, zoneSet } from '@/test/fakeAnalyticsApi';
import { mountAnalysis } from '@/test/mountAnalysis';
import { resetPersistedPreferences } from '@/test/resetPreferences';

// Zone e costanti di carico (T17; REQ-010, REQ-021, REQ-027, REQ-029; AC-009, AC-025): lettura, sostituzione dei limiti con la
// stessa validazione del servizio, ripristino dei predefiniti, costanti CTL e ATL (1-365). Testi dai codici, mai dal server.

let disposeTheme: (() => void) | undefined;

beforeEach(() => {
  resetPersistedPreferences();
});

afterEach(() => {
  disposeTheme?.();
  disposeTheme = undefined;
  resetPersistedPreferences();
});

async function mount(options: Parameters<typeof mountAnalysis>[0] = {}) {
  const result = await mountAnalysis(options);
  disposeTheme = result.disposeTheme;
  return result;
}

const zoneCard = (name: string) => screen.getByRole('article', { name });

describe('lettura delle zone', () => {
  it('mostra una scheda per metrica con sport, origine, metodo e una riga per zona con i nomi tradotti (mai quelli del server)', async () => {
    await mount();
    const hr = zoneCard('Frequenza cardiaca');
    expect(within(hr).getByText('Sport: Corsa, Bici, Nuoto, Altro')).toBeInTheDocument();
    expect(within(hr).getByText('Predefinite (dalle soglie del profilo)')).toBeInTheDocument();
    expect(within(hr).getByText('Metodo: Karvonen, 5 zone')).toBeInTheDocument();
    const table = within(hr).getByRole('table', { name: 'Zone: Frequenza cardiaca' });
    const rows = within(table).getAllByRole('row');
    expect(rows).toHaveLength(6); // intestazione + 5 zone
    expect(rows[1]).toHaveTextContent('1 Molto leggera');
    expect(rows[1]).toHaveTextContent('0 bpm');
    expect(rows[1]).toHaveTextContent('120 bpm');
    expect(rows[5]).toHaveTextContent('5 Massimale');
    expect(rows[5]).toHaveTextContent('150 bpm');
    expect(rows[5]).toHaveTextContent('senza limite');
    expect(document.body).not.toHaveTextContent('NOME-SERVER');

    expect(within(zoneCard('Potenza')).getAllByRole('row')).toHaveLength(8);
  });

  it('il ritmo si legge come m:ss, dalla zona più lenta alla più veloce, con l\'unità', async () => {
    await mount();
    const run = zoneCard('Ritmo in corsa');
    const rows = within(within(run).getByRole('table')).getAllByRole('row');
    expect(rows[1]).toHaveTextContent('senza limite');
    expect(rows[1]).toHaveTextContent('5:30 min/km');
    expect(rows[2]).toHaveTextContent('5:30 min/km');
    expect(rows[2]).toHaveTextContent('5:00 min/km');
    expect(within(zoneCard('Ritmo a nuoto')).getAllByRole('row')[2]).toHaveTextContent('2:10 min/100 m');
  });

  it('zone mancanti: dice perché (da codice) e invita ad aggiungere le soglie', async () => {
    await mount({ zones: { on: '2026-12-10', metrics: [zoneSet('hr', null), zoneSet('power', null, { omittedReason: 'invalid-threshold' }), zoneSet('run_pace', null, { omittedReason: 'testo-nuovo' }), zoneSet('swim_pace', null)] } });
    expect(within(zoneCard('Frequenza cardiaca')).getByText('Mancano le soglie necessarie: aggiungile nel profilo.')).toBeInTheDocument();
    expect(within(zoneCard('Frequenza cardiaca')).queryByRole('table')).not.toBeInTheDocument();
    expect(within(zoneCard('Potenza')).getByText('Le soglie del profilo non sono utilizzabili per calcolare le zone.')).toBeInTheDocument();
    expect(within(zoneCard('Ritmo in corsa')).getByText('Le zone non sono disponibili.')).toBeInTheDocument();
    expect(document.body).not.toHaveTextContent('testo-nuovo');
  });

  it('i limiti personalizzati sono segnalati come tali', async () => {
    const zones = defaultZones();
    zones.metrics[0] = zoneSet('hr', [110, 125, 140, 160], { source: 'custom', method: 'custom' });
    await mount({ zones });
    const hr = zoneCard('Frequenza cardiaca');
    expect(within(hr).getByText('Personalizzate')).toBeInTheDocument();
    expect(within(hr).getByText('Metodo: limiti personalizzati')).toBeInTheDocument();
    expect(within(hr).getByRole('button', { name: 'Ripristina le zone predefinite: Frequenza cardiaca' })).toBeInTheDocument();
    // Il ripristino c'è solo per le metriche personalizzate.
    expect(within(zoneCard('Potenza')).queryByRole('button', { name: /Ripristina/ })).not.toBeInTheDocument();
  });
});

describe('sostituzione dei limiti (AC-009)', () => {
  async function openEditor(user: ReturnType<typeof userEvent.setup>, metric = 'Frequenza cardiaca') {
    await user.click(screen.getByRole('button', { name: `Modifica i limiti: ${metric}` }));
    return screen.getByRole('group', { name: `Limiti: ${metric}` });
  }

  it('apre il modulo con un campo per limite, precompilato con i limiti attuali, e sposta il focus sul primo', async () => {
    const user = userEvent.setup();
    await mount();
    const group = await openEditor(user);
    const inputs = within(group).getAllByRole('textbox');
    expect(inputs.map((el) => (el as HTMLInputElement).value)).toEqual(['120', '130', '140', '150']);
    expect(within(group).getByLabelText('Limite tra la zona 1 e la zona 2 (bpm)')).toBe(inputs[0]);
    expect(inputs[0]).toHaveFocus();
    expect(within(group).getByText('Da 30 a 250 bpm, in ordine crescente.')).toBeInTheDocument();
    expect(screen.getByText(/ricalcola in background il tempo nelle zone di tutto lo storico/)).toBeInTheDocument();
  });

  it('salva i nuovi limiti con PUT e CSRF, aggiorna la tabella e dà il focus al messaggio', async () => {
    const user = userEvent.setup();
    const { api } = await mount();
    const group = await openEditor(user);
    const first = within(group).getByLabelText('Limite tra la zona 1 e la zona 2 (bpm)');
    await user.clear(first);
    await user.type(first, '115');
    await user.click(within(group).getByRole('button', { name: 'Salva i limiti' }));
    await waitFor(() => expect(api.to('PUT /zones/{metric}')).toHaveLength(1));
    const call = api.to('PUT /zones/{metric}')[0]!;
    expect(call.path).toBe('/api/analytics/zones/hr');
    expect(call.body).toEqual({ limits: [115, 130, 140, 150] });
    expect(call.csrf).toBe('1');
    const hr = zoneCard('Frequenza cardiaca');
    expect(await within(hr).findByText('Limiti salvati: il tempo nelle zone si sta ricalcolando.')).toHaveFocus();
    await waitFor(() => expect(within(hr).getByText('Personalizzate')).toBeInTheDocument());
    expect(within(hr).queryByRole('group', { name: /Limiti/ })).not.toBeInTheDocument();
  });

  it('il ritmo si scrive come m:ss e si invia in secondi (unità del servizio)', async () => {
    const user = userEvent.setup();
    const { api } = await mount();
    const group = await openEditor(user, 'Ritmo in corsa');
    const inputs = within(group).getAllByRole('textbox');
    expect(inputs.map((el) => (el as HTMLInputElement).value)).toEqual(['5:30', '5:00', '4:40', '4:20']);
    expect(within(group).getByText(/dal più lento al più veloce/)).toBeInTheDocument();
    await user.clear(inputs[3]!);
    await user.type(inputs[3]!, '4:10');
    await user.click(within(group).getByRole('button', { name: 'Salva i limiti' }));
    await waitFor(() => expect(api.to('PUT /zones/{metric}')).toHaveLength(1));
    expect(api.to('PUT /zones/{metric}')[0]!.body).toEqual({ limits: [330, 300, 280, 250] });
  });

  it('potenza: sei limiti', async () => {
    const user = userEvent.setup();
    await mount();
    const group = await openEditor(user, 'Potenza');
    expect(within(group).getAllByRole('textbox')).toHaveLength(6);
  });

  it('limiti non in ordine → errore del gruppo da codice, campi non validi, nessuna richiesta', async () => {
    const user = userEvent.setup();
    const { api } = await mount();
    const group = await openEditor(user);
    const second = within(group).getByLabelText('Limite tra la zona 2 e la zona 3 (bpm)');
    await user.clear(second);
    await user.type(second, '110');
    await user.click(within(group).getByRole('button', { name: 'Salva i limiti' }));
    const message = await screen.findByText('I limiti devono essere in ordine crescente: ognuno maggiore del precedente.');
    for (const input of within(group).getAllByRole('textbox')) {
      expect(input).toHaveAttribute('aria-invalid', 'true');
      expect(input.getAttribute('aria-describedby')?.split(' ')).toContain(message.id);
    }
    expect(api.to('PUT /zones/{metric}')).toHaveLength(0);
  });

  it('ritmo con limiti crescenti → messaggio dedicato (dal più lento al più veloce)', async () => {
    const user = userEvent.setup();
    await mount();
    const group = await openEditor(user, 'Ritmo in corsa');
    const inputs = within(group).getAllByRole('textbox');
    for (const [index, text] of ['4:20', '4:40', '5:00', '5:30'].entries()) {
      await user.clear(inputs[index]!);
      await user.type(inputs[index]!, text);
    }
    await user.click(within(group).getByRole('button', { name: 'Salva i limiti' }));
    expect(
      await screen.findByText('I limiti devono andare dal più lento al più veloce: ognuno più veloce (minore) del precedente.'),
    ).toBeInTheDocument();
  });

  it('un limite fuori intervallo, mancante o non numerico segna quel campo, con il testo dal codice', async () => {
    const user = userEvent.setup();
    const { api } = await mount();
    const group = await openEditor(user);
    const [a, b, c] = within(group).getAllByRole('textbox');
    await user.clear(a!);
    await user.type(a!, '20');
    await user.clear(b!);
    await user.clear(c!);
    await user.type(c!, 'x');
    await user.click(within(group).getByRole('button', { name: 'Salva i limiti' }));
    expect(a).toHaveAttribute('aria-invalid', 'true');
    expect(b).toHaveAttribute('aria-invalid', 'true');
    expect(c).toHaveAttribute('aria-invalid', 'true');
    expect(within(group).getByText('Ogni limite deve essere compreso tra 30 e 250 bpm.')).toBeInTheDocument();
    expect(within(group).getByText('Inserisci tutti i limiti.')).toBeInTheDocument();
    expect(within(group).getByText('Inserisci numeri validi.')).toBeInTheDocument();
    expect(a).toHaveFocus();
    expect(api.to('PUT /zones/{metric}')).toHaveLength(0);
  });

  it.each([
    ['not-monotonic', 'I limiti devono essere in ordine crescente: ognuno maggiore del precedente.'],
    ['out-of-range', 'Ogni limite deve essere compreso tra 30 e 250 bpm.'],
    ['invalid-count', 'Il numero di limiti non è corretto.'],
    ['required', 'Inserisci tutti i limiti.'],
    ['codice-nuovo', 'La richiesta non è valida. Controlla i dati e riprova.'],
  ])('400 del servizio con «%s» → testo da codice, mai del server', async (code, message) => {
    const user = userEvent.setup();
    await mount({ handlers: { 'PUT /zones/{metric}': () => validationProblem(['limits', code]) } });
    const group = await openEditor(user);
    await user.click(within(group).getByRole('button', { name: 'Salva i limiti' }));
    expect(await screen.findByText(message)).toBeInTheDocument();
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
  });

  it('errore generico → messaggio da codice e il modulo resta aperto', async () => {
    const user = userEvent.setup();
    await mount({ handlers: { 'PUT /zones/{metric}': () => problem('internal-error', 500) } });
    const group = await openEditor(user);
    await user.click(within(group).getByRole('button', { name: 'Salva i limiti' }));
    expect(await screen.findByText('Non è stato possibile salvare. Riprova.')).toBeInTheDocument();
    expect(screen.getByRole('group', { name: 'Limiti: Frequenza cardiaca' })).toBeInTheDocument();
  });

  it('«Annulla» chiude senza chiamate e riporta il focus al pulsante', async () => {
    const user = userEvent.setup();
    const { api } = await mount();
    const group = await openEditor(user);
    await user.click(within(group).getByRole('button', { name: 'Annulla' }));
    expect(screen.getByRole('button', { name: 'Modifica i limiti: Frequenza cardiaca' })).toHaveFocus();
    expect(api.to('PUT /zones/{metric}')).toHaveLength(0);
  });
});

describe('ripristino dei predefiniti', () => {
  it('chiede conferma, poi DELETE con CSRF, torna alle predefinite e dà il focus al messaggio', async () => {
    const user = userEvent.setup();
    const zones = defaultZones();
    zones.metrics[0] = zoneSet('hr', [110, 125, 140, 160], { source: 'custom', method: 'custom' });
    const { api } = await mount({ zones });
    const hr = zoneCard('Frequenza cardiaca');
    await user.click(within(hr).getByRole('button', { name: 'Ripristina le zone predefinite: Frequenza cardiaca' }));
    expect(within(hr).getByText('Ripristinare le zone predefinite? Il tempo nelle zone verrà ricalcolato.')).toBeInTheDocument();
    expect(api.to('DELETE /zones/{metric}')).toHaveLength(0);
    await user.click(within(hr).getByRole('button', { name: 'Sì, ripristina' }));
    await waitFor(() => expect(api.to('DELETE /zones/{metric}')).toHaveLength(1));
    const call = api.to('DELETE /zones/{metric}')[0]!;
    expect(call.path).toBe('/api/analytics/zones/hr');
    expect(call.csrf).toBe('1');
    expect(await within(hr).findByText('Zone predefinite ripristinate: il tempo nelle zone si sta ricalcolando.')).toHaveFocus();
    await waitFor(() => expect(within(hr).getByText('Predefinite (dalle soglie del profilo)')).toBeInTheDocument());
  });

  it('«Annulla» non ripristina e riporta il focus al pulsante; un errore dà un testo da codice', async () => {
    const user = userEvent.setup();
    const zones = defaultZones();
    zones.metrics[0] = zoneSet('hr', [110, 125, 140, 160], { source: 'custom', method: 'custom' });
    const { api } = await mount({ zones, handlers: { 'DELETE /zones/{metric}': () => problem('internal-error', 500) } });
    const hr = zoneCard('Frequenza cardiaca');
    await user.click(within(hr).getByRole('button', { name: 'Ripristina le zone predefinite: Frequenza cardiaca' }));
    await user.click(within(hr).getByRole('button', { name: 'Annulla' }));
    expect(within(hr).getByRole('button', { name: 'Ripristina le zone predefinite: Frequenza cardiaca' })).toHaveFocus();
    expect(api.to('DELETE /zones/{metric}')).toHaveLength(0);

    await user.click(within(hr).getByRole('button', { name: 'Ripristina le zone predefinite: Frequenza cardiaca' }));
    await user.click(within(hr).getByRole('button', { name: 'Sì, ripristina' }));
    expect(await within(hr).findByText('Non è stato possibile ripristinare le zone. Riprova.')).toBeInTheDocument();
  });
});

describe('costanti di carico (CTL e ATL, 1-365)', () => {
  const section = () => screen.getByRole('region', { name: 'Costanti di carico' });

  it('mostra i valori correnti con etichette, aiuto e spiegazione', async () => {
    await mount({ load: { ctlDays: 30, atlDays: 5 } });
    const load = section();
    await waitFor(() => expect(within(load).getByLabelText('Costante CTL (giorni)')).toHaveValue('30'));
    expect(within(load).getByLabelText('Costante ATL (giorni)')).toHaveValue('5');
    expect(within(load).getAllByText('Numero intero da 1 a 365.')).toHaveLength(2);
    expect(within(load).getByText(/medie mobili del carico di allenamento/)).toBeInTheDocument();
  });

  it('salva con PUT e CSRF, annuncia l\'esito e non chiede ricalcoli', async () => {
    const user = userEvent.setup();
    const { api } = await mount();
    const load = section();
    const ctl = await within(load).findByLabelText('Costante CTL (giorni)');
    await waitFor(() => expect(ctl).toHaveValue('42'));
    await user.clear(ctl);
    await user.type(ctl, '60');
    const atl = within(load).getByLabelText('Costante ATL (giorni)');
    await user.clear(atl);
    await user.type(atl, '10');
    await user.click(within(load).getByRole('button', { name: 'Salva' }));
    await waitFor(() => expect(api.to('PUT /load/settings')).toHaveLength(1));
    const call = api.to('PUT /load/settings')[0]!;
    expect(call.body).toEqual({ ctlDays: 60, atlDays: 10 });
    expect(call.csrf).toBe('1');
    expect(await within(load).findByText('Costanti salvate. La curva si calcola alla lettura: nessun ricalcolo.')).toHaveFocus();
  });

  it.each([
    ['0', '7', 'ctl', 'Inserisci un numero di giorni da 1 a 365.'],
    ['366', '7', 'ctl', 'Inserisci un numero di giorni da 1 a 365.'],
    ['1,5', '7', 'ctl', 'Inserisci un numero intero.'],
    ['', '7', 'ctl', 'Inserisci un numero di giorni.'],
    ['42', 'abc', 'atl', 'Inserisci un numero intero.'],
    ['42', '-3', 'atl', 'Inserisci un numero di giorni da 1 a 365.'],
  ])('CTL «%s» / ATL «%s» non valido → errore sul campo %s, nessuna richiesta', async (ctlText, atlText, field, message) => {
    const user = userEvent.setup();
    const { api } = await mount();
    const load = section();
    const ctl = await within(load).findByLabelText('Costante CTL (giorni)');
    await waitFor(() => expect(ctl).toHaveValue('42'));
    const atl = within(load).getByLabelText('Costante ATL (giorni)');
    await user.clear(ctl);
    if (ctlText) await user.type(ctl, ctlText);
    await user.clear(atl);
    await user.type(atl, atlText);
    await user.click(within(load).getByRole('button', { name: 'Salva' }));
    const target = field === 'ctl' ? ctl : atl;
    expect(target).toHaveAttribute('aria-invalid', 'true');
    const text = within(load).getByText(message);
    expect(target.getAttribute('aria-describedby')?.split(' ')).toContain(text.id);
    expect(target).toHaveFocus();
    expect(api.to('PUT /load/settings')).toHaveLength(0);
  });

  it('accetta gli estremi 1 e 365', async () => {
    const user = userEvent.setup();
    const { api } = await mount();
    const load = section();
    const ctl = await within(load).findByLabelText('Costante CTL (giorni)');
    await waitFor(() => expect(ctl).toHaveValue('42'));
    await user.clear(ctl);
    await user.type(ctl, '365');
    const atl = within(load).getByLabelText('Costante ATL (giorni)');
    await user.clear(atl);
    await user.type(atl, '1');
    await user.click(within(load).getByRole('button', { name: 'Salva' }));
    await waitFor(() => expect(api.to('PUT /load/settings')).toHaveLength(1));
    expect(api.to('PUT /load/settings')[0]!.body).toEqual({ ctlDays: 365, atlDays: 1 });
  });

  it.each([
    ['ctlDays', 'out-of-range', 'Inserisci un numero di giorni da 1 a 365.'],
    ['atlDays', 'invalid-type', 'Inserisci un numero intero.'],
    ['ctlDays', 'required', 'Inserisci un numero di giorni.'],
  ])('400 del servizio sul campo %s con «%s» → testo da codice', async (field, code, message) => {
    const user = userEvent.setup();
    await mount({ handlers: { 'PUT /load/settings': () => validationProblem([field, code]) } });
    const load = section();
    await waitFor(() => expect(within(load).getByLabelText('Costante CTL (giorni)')).toHaveValue('42'));
    await user.click(within(load).getByRole('button', { name: 'Salva' }));
    expect(await within(load).findByText(message)).toBeInTheDocument();
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
    const target = within(load).getByLabelText(field === 'ctlDays' ? 'Costante CTL (giorni)' : 'Costante ATL (giorni)');
    expect(target).toHaveAttribute('aria-invalid', 'true');
  });

  it('errore generico → messaggio da codice', async () => {
    const user = userEvent.setup();
    await mount({ handlers: { 'PUT /load/settings': () => problem('internal-error', 500) } });
    const load = section();
    await waitFor(() => expect(within(load).getByLabelText('Costante CTL (giorni)')).toHaveValue('42'));
    await user.click(within(load).getByRole('button', { name: 'Salva' }));
    expect(await within(load).findByText('Non è stato possibile salvare le costanti. Riprova.')).toBeInTheDocument();
  });
});
