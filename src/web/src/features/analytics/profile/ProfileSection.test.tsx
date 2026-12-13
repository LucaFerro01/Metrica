import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import {
  entry,
  json,
  noContent,
  problem,
  proposal,
  SERVER_DETAIL,
  SERVER_TITLE,
  uuid,
  validationProblem,
} from '@/test/fakeAnalyticsApi';
import { mountAnalysis, TODAY } from '@/test/mountAnalysis';
import { resetPersistedPreferences } from '@/test/resetPreferences';

// Sezione Profilo (T17; REQ-006, REQ-007, REQ-008, REQ-009, REQ-029; AC-006, AC-007, AC-008; DEC-015): valori correnti e storico per
// tipo, aggiunta, correzione e cancellazione con errori per campo da codice, proposte da confermare o rifiutare. Valori sintetici.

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

const card = (name: string) => screen.getByRole('article', { name });

/** «Salva» del modulo del profilo aperto (la sezione delle costanti di carico ha un suo «Salva»). */
function saveButton() {
  return within(screen.getByRole('group', { name: /^Valore: / })).getByRole('button', { name: 'Salva' });
}

async function openAdd(user: ReturnType<typeof userEvent.setup>, kind: string) {
  await user.click(screen.getByRole('button', { name: `Aggiungi valore: ${kind}` }));
}

/** Una promessa risolvibile dall'esterno, per tenere una risposta «in volo». */
function gate() {
  let release: () => void = () => undefined;
  const promise = new Promise<void>((resolve) => {
    release = resolve;
  });
  return { promise, release };
}

describe('valori correnti e storico', () => {
  it("mostra una scheda per ognuno dei nove tipi, nell'ordine del profilo, con unità e «non impostato»", async () => {
    await mount();
    const names = within(screen.getByRole('region', { name: 'Profilo fisiologico' })).getAllByRole('article').map((el) => within(el).getByRole('heading', { level: 3 }).textContent);
    expect(names.slice(0, 9)).toEqual([
      'Frequenza cardiaca massima',
      'Frequenza cardiaca a riposo',
      'FTP (soglia di potenza)',
      'Soglia di ritmo in corsa',
      'CSS (velocità critica di nuoto)',
      'Peso',
      'Altezza',
      'Data di nascita',
      'Sesso',
    ]);
    expect(within(card('Frequenza cardiaca massima')).getByText('186 bpm')).toBeInTheDocument();
    expect(within(card('FTP (soglia di potenza)')).getByText('240 W')).toBeInTheDocument();
    expect(within(card('Peso')).getByText('70,5 kg')).toBeInTheDocument();
    expect(within(card('Altezza')).getByText('Non impostato')).toBeInTheDocument();
    expect(within(card('Sesso')).getByText('Non impostato')).toBeInTheDocument();
  });

  it('il valore in vigore dice da quando; lo storico elenca tutti i valori con quello in vigore segnalato (AC-006)', async () => {
    await mount();
    const maxHr = card('Frequenza cardiaca massima');
    expect(within(maxHr).getByText('In vigore dal 1 lug 2026')).toBeInTheDocument();
    const history = within(maxHr).getByRole('list', { name: 'Storico: Frequenza cardiaca massima' });
    const items = within(history).getAllByRole('listitem');
    expect(items).toHaveLength(2);
    // Il più recente per primo.
    expect(items[0]).toHaveTextContent('1 lug 2026');
    expect(items[0]).toHaveTextContent('186 bpm');
    expect(items[0]).toHaveTextContent('In vigore');
    expect(items[1]).toHaveTextContent('1 gen 2026');
    expect(items[1]).toHaveTextContent('190 bpm');
    expect(items[1]).not.toHaveTextContent('In vigore');
  });

  it("mostra l'unità di ritmo e CSS (m/s) con la conversione leggibile in min/km e min/100 m", async () => {
    await mount({ values: [entry(1, 'run_threshold_pace', '2026-02-01', 4), entry(2, 'css', '2026-02-01', 1)] });
    const run = card('Soglia di ritmo in corsa');
    expect(within(run).getAllByText(/4 m\/s/).length).toBeGreaterThan(0);
    expect(within(run).getAllByText('= 4:10 min/km').length).toBeGreaterThan(0);
    expect(within(card('CSS (velocità critica di nuoto)')).getAllByText('= 1:40 min/100 m').length).toBeGreaterThan(0);
  });

  it('data di nascita e sesso si mostrano con testi tradotti', async () => {
    await mount({ values: [entry(1, 'birth_date', '2026-01-01', '1990-05-17'), entry(2, 'sex', '2026-01-01', 'female')] });
    expect(within(card('Data di nascita')).getByText('17 mag 1990')).toBeInTheDocument();
    expect(within(card('Sesso')).getByText('Femmina')).toBeInTheDocument();
  });

  it('con più di 5 valori mostra gli ultimi e permette di vederli tutti', async () => {
    const user = userEvent.setup();
    await mount({ values: Array.from({ length: 7 }, (_, i) => entry(i + 1, 'weight', `2026-0${i + 1}-01`, 70 + i)) });
    const weight = card('Peso');
    expect(within(weight).getAllByRole('listitem')).toHaveLength(5);
    await user.click(within(weight).getByRole('button', { name: 'Mostra tutto (7)' }));
    expect(within(weight).getAllByRole('listitem')).toHaveLength(7);
    await user.click(within(weight).getByRole('button', { name: 'Mostra meno' }));
    expect(within(weight).getAllByRole('listitem')).toHaveLength(5);
  });

  it('spiega il comportamento retroattivo delle date (DEC-015) e che i dati non restano nel browser', async () => {
    await mount();
    expect(screen.getByText(/Il primo valore di un tipo vale anche per le date precedenti/)).toBeInTheDocument();
    expect(screen.getByText(/non vengono salvati nel browser/)).toBeInTheDocument();
  });

  it('un tipo sconosciuto nella risposta si ignora', async () => {
    await mount({ values: [entry(1, 'ftp', '2026-03-15', 240), entry(2, 'tipo-futuro', '2026-03-15', 1)] });
    expect(screen.queryByText('tipo-futuro')).not.toBeInTheDocument();
    expect(within(screen.getByRole('region', { name: 'Profilo fisiologico' })).getAllByRole('article')).toHaveLength(9);
  });
});

describe('aggiunta di un valore', () => {
  it("apre il modulo con il focus sul valore e la data di oggi come predefinita; salva con il corpo giusto e l'intestazione CSRF", async () => {
    const user = userEvent.setup();
    const { api } = await mount();
    await openAdd(user, 'FTP (soglia di potenza)');
    const group = screen.getByRole('group', { name: 'Valore: FTP (soglia di potenza)' });
    const value = within(group).getByLabelText('Valore (W)');
    expect(value).toHaveFocus();
    expect(within(group).getByLabelText('In vigore dal')).toHaveValue(TODAY);
    expect(within(group).getByText(/Predefinita: oggi/)).toBeInTheDocument();

    await user.type(value, '255');
    await user.click(within(group).getByRole('button', { name: 'Salva' }));

    await waitFor(() => expect(api.to('PUT /profile/values')).toHaveLength(1));
    const call = api.to('PUT /profile/values')[0]!;
    expect(call.body).toEqual({ kind: 'ftp', validFrom: TODAY, value: 255 });
    expect(call.csrf).toBe('1');
    expect(call.search).toBe('');

    const ftp = card('FTP (soglia di potenza)');
    expect(await within(ftp).findByText('Valore salvato.')).toBeInTheDocument();
    expect(await within(ftp).findByText('255 W')).toBeInTheDocument();
    // Il modulo si chiude e il focus va al messaggio di esito.
    expect(within(ftp).queryByRole('group', { name: /Valore:/ })).not.toBeInTheDocument();
    expect(within(ftp).getByText('Valore salvato.')).toHaveFocus();
  });

  it('accetta la virgola decimale e invia un numero', async () => {
    const user = userEvent.setup();
    const { api } = await mount();
    await openAdd(user, 'Peso');
    await user.type(screen.getByLabelText('Valore (kg)'), '71,3');
    await user.click(saveButton());
    await waitFor(() => expect(api.to('PUT /profile/values')).toHaveLength(1));
    expect(api.to('PUT /profile/values')[0]!.body).toMatchObject({ kind: 'weight', value: 71.3 });
  });

  it("per il ritmo e il CSS mostra l'unità m/s e la conversione leggibile mentre si scrive", async () => {
    const user = userEvent.setup();
    await mount();
    await openAdd(user, 'Soglia di ritmo in corsa');
    const value = screen.getByLabelText('Valore (m/s)');
    expect(screen.getByText('Da 1 a 8 m/s.')).toBeInTheDocument();
    await user.type(value, '4');
    const group = screen.getByRole('group', { name: /^Valore: / });
    expect(within(group).getByText('= 4:10 min/km')).toBeInTheDocument();
    await user.clear(value);
    await user.type(value, '3,2');
    expect(within(group).getByText('= 5:13 min/km')).toBeInTheDocument();
    await user.clear(value);
    await user.type(value, '99');
    expect(within(group).queryByText(/min\/km/)).not.toBeInTheDocument();
  });

  it('data di nascita e sesso hanno il controllo adatto e inviano il testo con validFrom 1970-01-01', async () => {
    const user = userEvent.setup();
    const { api } = await mount();
    await openAdd(user, 'Sesso');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Sesso' }), 'female');
    await user.click(saveButton());
    await waitFor(() => expect(api.to('PUT /profile/values')).toHaveLength(1));
    expect(api.to('PUT /profile/values')[0]!.body).toEqual({ kind: 'sex', validFrom: '1970-01-01', value: 'female' });
    await screen.findByText('Valore salvato.');

    await openAdd(user, 'Data di nascita');
    await user.type(screen.getByLabelText('Data di nascita', { selector: 'input' }), '1990-05-17');
    await user.click(saveButton());
    await waitFor(() => expect(api.to('PUT /profile/values')).toHaveLength(2));
    expect(api.to('PUT /profile/values')[1]!.body).toEqual({ kind: 'birth_date', validFrom: '1970-01-01', value: '1990-05-17' });
  });

  it('«Annulla» chiude il modulo senza chiamate e riporta il focus al pulsante', async () => {
    const user = userEvent.setup();
    const { api } = await mount();
    await openAdd(user, 'Peso');
    await user.click(within(screen.getByRole('group', { name: /^Valore: / })).getByRole('button', { name: 'Annulla' }));
    expect(screen.queryByRole('group', { name: 'Valore: Peso' })).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Aggiungi valore: Peso' })).toHaveFocus();
    expect(api.to('PUT /profile/values')).toHaveLength(0);
  });
});

describe('validazione lato client (AC-007)', () => {
  it('un valore mancante non parte: errore sul campo collegato con aria-describedby e aria-invalid, focus sul campo', async () => {
    const user = userEvent.setup();
    const { api } = await mount();
    await openAdd(user, 'FTP (soglia di potenza)');
    await user.click(saveButton());
    const value = screen.getByLabelText('Valore (W)');
    expect(value).toHaveAttribute('aria-invalid', 'true');
    const message = screen.getByText('Inserisci un valore.');
    expect(value.getAttribute('aria-describedby')?.split(' ')).toContain(message.id);
    expect(value).toHaveFocus();
    expect(api.to('PUT /profile/values')).toHaveLength(0);
  });

  it.each([
    ['FTP (soglia di potenza)', '-250', 'Inserisci un valore da 20 a 2500 W.'],
    ['Frequenza cardiaca massima', '300', 'Inserisci un valore da 100 a 250 bpm.'],
    ['Peso', '70000', 'Inserisci un valore da 20 a 400 kg.'],
    ['Altezza', '1750', 'Inserisci un valore da 80 a 260 cm.'],
    ['FTP (soglia di potenza)', 'abc', 'Inserisci un numero valido, ad esempio 52,5.'],
  ])('«%s» con «%s» → testo dal codice, nessuna richiesta', async (label, text, message) => {
    const user = userEvent.setup();
    const { api } = await mount();
    await openAdd(user, label);
    await user.type(screen.getByLabelText(/^Valore \(/), text);
    await user.click(saveButton());
    expect(await screen.findByText(message)).toBeInTheDocument();
    expect(api.to('PUT /profile/values')).toHaveLength(0);
  });

  it('data di nascita futura e «in vigore dal» fuori dai limiti sono rifiutate prima di inviare', async () => {
    const user = userEvent.setup();
    const { api } = await mount();
    await openAdd(user, 'Data di nascita');
    await user.type(screen.getByLabelText('Data di nascita', { selector: 'input' }), '2999-01-01');
    await user.click(saveButton());
    expect(await screen.findByText('La data di nascita deve essere passata e non più vecchia di 120 anni.')).toBeInTheDocument();

    expect(api.to('PUT /profile/values')).toHaveLength(0);
  });

  it('«in vigore dal» fuori dai limiti è rifiutato prima di inviare (tipi con data)', async () => {
    const user = userEvent.setup();
    const { api } = await mount();
    await openAdd(user, 'Peso');
    await user.type(screen.getByLabelText('Valore (kg)'), '70');
    const from = screen.getByLabelText('In vigore dal');
    await user.clear(from);
    await user.type(from, '1969-01-01');
    await user.click(saveButton());
    expect(await screen.findByText(/La data deve essere compresa tra il 1 gen 1970 e il /)).toBeInTheDocument();
    expect(from).toHaveAttribute('aria-invalid', 'true');
    expect(api.to('PUT /profile/values')).toHaveLength(0);
  });

  it("un campo corretto toglie l'errore alla modifica", async () => {
    const user = userEvent.setup();
    await mount();
    await openAdd(user, 'FTP (soglia di potenza)');
    await user.click(saveButton());
    expect(screen.getByText('Inserisci un valore.')).toBeInTheDocument();
    await user.type(screen.getByLabelText('Valore (W)'), '2');
    expect(screen.queryByText('Inserisci un valore.')).not.toBeInTheDocument();
    expect(screen.getByLabelText('Valore (W)')).not.toHaveAttribute('aria-invalid');
  });
});

describe('errori del servizio: sempre testi da codice, mai testo del server né il valore (AC-007)', () => {
  it.each([
    ['out-of-range', 'Inserisci un valore da 20 a 2500 W.'],
    ['invalid-format', 'Inserisci un numero valido, ad esempio 52,5.'],
    ['required', 'Inserisci un valore.'],
    ['codice-nuovo', 'La richiesta non è valida. Controlla i dati e riprova.'],
  ])('400 sul campo value con «%s»', async (code, message) => {
    const user = userEvent.setup();
    await mount({ handlers: { 'PUT /profile/values': () => validationProblem(['value', code]) } });
    await openAdd(user, 'FTP (soglia di potenza)');
    await user.type(screen.getByLabelText('Valore (W)'), '237');
    await user.click(saveButton());
    expect(await screen.findByText(message)).toBeInTheDocument();
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
    expect(screen.getByLabelText('Valore (W)')).toHaveAttribute('aria-invalid', 'true');
    // Il valore inserito non compare nei messaggi di errore.
    for (const alert of screen.queryAllByRole('alert')) expect(alert.textContent).not.toContain('237');
  });

  it("400 sul campo validFrom → l'errore sta sulla data", async () => {
    const user = userEvent.setup();
    await mount({ handlers: { 'PUT /profile/values': () => validationProblem(['validFrom', 'out-of-range']) } });
    await openAdd(user, 'Peso');
    await user.type(screen.getByLabelText('Valore (kg)'), '70');
    await user.click(saveButton());
    expect(await screen.findByText(/La data deve essere compresa tra il/)).toBeInTheDocument();
    expect(screen.getByLabelText('In vigore dal')).toHaveAttribute('aria-invalid', 'true');
    expect(screen.getByLabelText('Valore (kg)')).not.toHaveAttribute('aria-invalid');
  });

  it('FC a riposo non inferiore alla massima: testo dedicato sul campo valore', async () => {
    const user = userEvent.setup();
    await mount({ handlers: { 'PUT /profile/values': () => validationProblem(['value', 'hr-rest-not-below-hr-max']) } });
    await openAdd(user, 'Frequenza cardiaca a riposo');
    await user.type(screen.getByLabelText('Valore (bpm)'), '110');
    await user.click(saveButton());
    expect(
      await screen.findByText('La frequenza a riposo deve essere inferiore alla frequenza massima in vigore alla stessa data.'),
    ).toBeInTheDocument();
  });

  it('409 profile-value-limit → messaggio del modulo (role="alert") da codice, il modulo resta aperto', async () => {
    const user = userEvent.setup();
    await mount({ handlers: { 'PUT /profile/values': () => problem('profile-value-limit', 409) } });
    await openAdd(user, 'Peso');
    await user.type(screen.getByLabelText('Valore (kg)'), '70');
    await user.click(saveButton());
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent(
      'Hai raggiunto il numero massimo di valori per questo tipo: cancellane qualcuno prima di aggiungerne altri.',
    );
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
    expect(screen.getByLabelText('Valore (kg)')).toHaveValue('70');
  });

  it.each([
    ['rete assente', () => Promise.reject(new TypeError('Failed to fetch'))],
    ['500', () => Promise.resolve(problem('internal-error', 500))],
  ])('%s → messaggio generico e il modulo resta aperto', async (_name, respond) => {
    const user = userEvent.setup();
    await mount({ handlers: { 'PUT /profile/values': () => respond() as Promise<Response> } });
    await openAdd(user, 'Peso');
    await user.type(screen.getByLabelText('Valore (kg)'), '70');
    await user.click(saveButton());
    expect(await screen.findByText('Non è stato possibile salvare il valore. Riprova.')).toBeInTheDocument();
    expect(screen.getByLabelText('Valore (kg)')).toBeInTheDocument();
    expect(saveButton()).toBeEnabled();
  });

  it('401 → la sessione è scaduta: come per gli altri servizi si torna all\'accesso, senza messaggi con testo del server', async () => {
    const user = userEvent.setup();
    await mount({ handlers: { 'PUT /profile/values': () => Promise.resolve(new Response(null, { status: 401 })) as Promise<Response> } });
    await openAdd(user, 'Peso');
    await user.type(screen.getByLabelText('Valore (kg)'), '70');
    await user.click(saveButton());
    expect(await screen.findByRole('heading', { level: 1, name: 'Accedi' })).toBeInTheDocument();
  });

  it('durante il salvataggio il pulsante è disabilitato (niente doppio invio)', async () => {
    const user = userEvent.setup();
    const hold = gate();
    const { api } = await mount({
      handlers: {
        'PUT /profile/values': async () => {
          await hold.promise;
          return json(entry(500, 'weight', TODAY, 70), 201);
        },
      },
    });
    await openAdd(user, 'Peso');
    await user.type(screen.getByLabelText('Valore (kg)'), '70');
    await user.click(saveButton());
    const saving = await screen.findByRole('button', { name: 'Salvataggio…' });
    expect(saving).toBeDisabled();
    await user.click(saving);
    hold.release();
    await screen.findByText('Valore salvato.');
    expect(api.to('PUT /profile/values')).toHaveLength(1);
  });
});

describe('correzione e cancellazione', () => {
  it('«Correggi» precompila valore e data e salva con la stessa data (idempotente per tipo e data)', async () => {
    const user = userEvent.setup();
    const { api } = await mount();
    const maxHr = card('Frequenza cardiaca massima');
    await user.click(within(maxHr).getByRole('button', { name: 'Correggi il valore del 1 lug 2026' }));
    const value = within(maxHr).getByLabelText('Valore (bpm)');
    expect(value).toHaveValue('186');
    expect(within(maxHr).getByLabelText('In vigore dal')).toHaveValue('2026-07-01');
    expect(value).toHaveFocus();
    await user.clear(value);
    await user.type(value, '184');
    await user.click(within(maxHr).getByRole('button', { name: 'Salva' }));
    await waitFor(() => expect(api.to('PUT /profile/values')).toHaveLength(1));
    expect(api.to('PUT /profile/values')[0]!.body).toEqual({ kind: 'hr_max', validFrom: '2026-07-01', value: 184 });
    expect(await within(maxHr).findByText('184 bpm')).toBeInTheDocument();
    expect(within(maxHr).getAllByRole('listitem')).toHaveLength(2);
  });

  it('«Cancella» chiede conferma; «Annulla» non cancella e riporta il focus al pulsante', async () => {
    const user = userEvent.setup();
    const { api } = await mount();
    const maxHr = card('Frequenza cardiaca massima');
    await user.click(within(maxHr).getByRole('button', { name: 'Cancella il valore del 1 gen 2026' }));
    expect(
      within(maxHr).getByText('Cancellare il valore del 1 gen 2026? Le attività interessate verranno ricalcolate.'),
    ).toBeInTheDocument();
    await user.click(within(maxHr).getByRole('button', { name: 'Annulla' }));
    expect(api.to('DELETE /profile/values/{id}')).toHaveLength(0);
    expect(within(maxHr).getByRole('button', { name: 'Cancella il valore del 1 gen 2026' })).toHaveFocus();
  });

  it('confermando cancella il valore (DELETE con CSRF), aggiorna lo storico e sposta il focus sul messaggio di esito', async () => {
    const user = userEvent.setup();
    const { api } = await mount();
    const maxHr = card('Frequenza cardiaca massima');
    await user.click(within(maxHr).getByRole('button', { name: 'Cancella il valore del 1 gen 2026' }));
    await user.click(within(maxHr).getByRole('button', { name: 'Sì, cancella' }));
    await waitFor(() => expect(api.to('DELETE /profile/values/{id}')).toHaveLength(1));
    const call = api.to('DELETE /profile/values/{id}')[0]!;
    expect(call.path).toBe(`/api/analytics/profile/values/${uuid(1)}`);
    expect(call.csrf).toBe('1');
    expect(await within(maxHr).findByText('Valore cancellato.')).toHaveFocus();
    await waitFor(() => expect(within(maxHr).getAllByRole('listitem')).toHaveLength(1));
  });

  it('409 hr-rest-not-below-hr-max alla cancellazione → testo dal codice', async () => {
    const user = userEvent.setup();
    await mount({ handlers: { 'DELETE /profile/values/{id}': () => problem('hr-rest-not-below-hr-max', 409) } });
    const maxHr = card('Frequenza cardiaca massima');
    await user.click(within(maxHr).getByRole('button', { name: 'Cancella il valore del 1 gen 2026' }));
    await user.click(within(maxHr).getByRole('button', { name: 'Sì, cancella' }));
    expect(
      await within(maxHr).findByText('Non si può cancellare: la frequenza a riposo non sarebbe più inferiore alla frequenza massima.'),
    ).toBeInTheDocument();
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
  });

  it("404 alla cancellazione: dice che il valore non c'è più e rilegge il profilo", async () => {
    const user = userEvent.setup();
    const { api } = await mount({ handlers: { 'DELETE /profile/values/{id}': () => problem('profile-value-not-found', 404) } });
    const before = api.to('GET /profile').length;
    const maxHr = card('Frequenza cardiaca massima');
    await user.click(within(maxHr).getByRole('button', { name: 'Cancella il valore del 1 gen 2026' }));
    await user.click(within(maxHr).getByRole('button', { name: 'Sì, cancella' }));
    expect(await within(maxHr).findByText("Il valore non esiste più: l'elenco è stato aggiornato.")).toBeInTheDocument();
    await waitFor(() => expect(api.to('GET /profile').length).toBeGreaterThan(before));
  });

  it('errore generico alla cancellazione → messaggio da codice', async () => {
    const user = userEvent.setup();
    await mount({ handlers: { 'DELETE /profile/values/{id}': () => problem('internal-error', 500) } });
    const maxHr = card('Frequenza cardiaca massima');
    await user.click(within(maxHr).getByRole('button', { name: 'Cancella il valore del 1 gen 2026' }));
    await user.click(within(maxHr).getByRole('button', { name: 'Sì, cancella' }));
    expect(await within(maxHr).findByText('Non è stato possibile cancellare il valore. Riprova.')).toBeInTheDocument();
  });
});

describe('proposte di soglia (AC-008)', () => {
  const pending = () => [
    proposal(1),
    proposal(2, {
      kind: 'hr_max',
      value: 192,
      confidence: 'high',
      explanation: {
        method: 'hr-max-observed',
        value: 192,
        activities: 5,
        confirming: 3,
        'tolerance-bpm': 2,
        'source-date': '2026-11-02',
        confidence: 'high',
        algorithmVersion: 1,
      },
    }),
  ];

  it('mostra le proposte in attesa con valore, confidenza, spiegazione e avvertenza di indicatività', async () => {
    await mount({ proposals: pending() });
    const panel = screen.getByRole('region', { name: 'Soglie proposte' });
    expect(within(panel).getByText(/un rifiuto non viene riproposto per gli stessi dati/)).toBeInTheDocument();
    const ftp = within(panel).getByRole('article', { name: 'FTP (soglia di potenza): 250 W' });
    expect(within(ftp).getByText('Confidenza: media')).toBeInTheDocument();
    expect(within(ftp).getByText(/Stima indicativa, non un test di laboratorio/)).toBeInTheDocument();
    expect(within(ftp).getByText('Come è stata calcolata')).toBeInTheDocument();
    expect(within(ftp).getByText('Metodo: 95% della migliore potenza media su 20 minuti.')).toBeInTheDocument();
    expect(within(ftp).getByText('Miglior potenza su 20 minuti: 263 W')).toBeInTheDocument();
    expect(within(ftp).getByText('Data di quello sforzo: 20 nov 2026')).toBeInTheDocument();
    expect(within(ftp).getByText('Finestra considerata: ultimi 90 giorni')).toBeInTheDocument();

    const hr = within(panel).getByRole('article', { name: 'Frequenza cardiaca massima: 192 bpm' });
    expect(within(hr).getByText('Confidenza: alta')).toBeInTheDocument();
    expect(within(hr).getByText('Attività che confermano il valore: 3')).toBeInTheDocument();
    expect(within(hr).getByText('Tolleranza: 2 bpm')).toBeInTheDocument();
  });

  it("non mostra proposte già decise e il pannello non c'è senza proposte", async () => {
    await mount({ proposals: [proposal(1, { status: 'rejected' })] });
    expect(screen.queryByRole('region', { name: 'Soglie proposte' })).not.toBeInTheDocument();
  });

  it('un metodo o una chiave sconosciuti non rompono né mostrano testo grezzo del server', async () => {
    await mount({
      proposals: [proposal(1, { explanation: { method: 'metodo-nuovo', 'chiave-nuova': 'TESTO-LIBERO-DEL-SERVER', value: 250 } })],
    });
    const ftp = screen.getByRole('article', { name: 'FTP (soglia di potenza): 250 W' });
    expect(within(ftp).getByText('Metodo: stima dai tuoi dati.')).toBeInTheDocument();
    expect(document.body).not.toHaveTextContent('TESTO-LIBERO-DEL-SERVER');
    expect(document.body).not.toHaveTextContent('metodo-nuovo');
  });

  it('«Conferma» crea il valore da oggi, aggiorna la scheda, toglie la proposta e dà il focus al messaggio', async () => {
    const user = userEvent.setup();
    const { api } = await mount({ proposals: pending() });
    await user.click(screen.getByRole('button', { name: 'Conferma la proposta: FTP (soglia di potenza)' }));
    await waitFor(() => expect(api.to('POST /profile/proposals/{id}/confirm')).toHaveLength(1));
    const call = api.to('POST /profile/proposals/{id}/confirm')[0]!;
    expect(call.path).toBe(`/api/analytics/profile/proposals/${uuid(1001)}/confirm`);
    expect(call.csrf).toBe('1');
    expect(await screen.findByText('Proposta confermata: la soglia vale da oggi.')).toHaveFocus();
    expect(await within(card('FTP (soglia di potenza)')).findByText('250 W')).toBeInTheDocument();
    await waitFor(() => expect(screen.queryByRole('article', { name: 'FTP (soglia di potenza): 250 W' })).not.toBeInTheDocument());
    expect(screen.getByRole('article', { name: 'Frequenza cardiaca massima: 192 bpm' })).toBeInTheDocument();
  });

  it('«Rifiuta» chiama il rifiuto e toglie la proposta senza cambiare il profilo', async () => {
    const user = userEvent.setup();
    const { api } = await mount({ proposals: pending() });
    await user.click(screen.getByRole('button', { name: 'Rifiuta la proposta: FTP (soglia di potenza)' }));
    await waitFor(() => expect(api.to('POST /profile/proposals/{id}/reject')).toHaveLength(1));
    expect(await screen.findByText('Proposta rifiutata: non verrà riproposta per gli stessi dati.')).toHaveFocus();
    await waitFor(() => expect(screen.queryByRole('article', { name: 'FTP (soglia di potenza): 250 W' })).not.toBeInTheDocument());
    expect(within(card('FTP (soglia di potenza)')).getByText('240 W')).toBeInTheDocument();
  });

  it.each([
    ['proposal-not-pending', 409, "La proposta non è più in attesa: l'elenco è stato aggiornato."],
    ['proposal-value-invalid', 409, 'Il valore proposto non è applicabile al profilo.'],
    ['profile-value-limit', 409, 'Hai raggiunto il numero massimo di valori per questo tipo: cancellane qualcuno prima di confermare.'],
    ['proposal-not-found', 404, "La proposta non esiste più: l'elenco è stato aggiornato."],
    ['internal-error', 500, "Non è stato possibile completare l'operazione. Riprova."],
  ])('conferma con %s → testo da codice, mai del server', async (code, status, message) => {
    const user = userEvent.setup();
    const { api } = await mount({
      proposals: pending(),
      handlers: { 'POST /profile/proposals/{id}/confirm': () => problem(code, status) },
    });
    const before = api.to('GET /profile').length;
    await user.click(screen.getByRole('button', { name: 'Conferma la proposta: FTP (soglia di potenza)' }));
    expect(await screen.findByRole('alert')).toHaveTextContent(message);
    expect(document.body).not.toHaveTextContent(SERVER_TITLE);
    expect(document.body).not.toHaveTextContent(SERVER_DETAIL);
    if (code === 'proposal-not-pending' || code === 'proposal-not-found') {
      await waitFor(() => expect(api.to('GET /profile').length).toBeGreaterThan(before));
    }
  });

  it('rifiuto con 409 proposal-not-pending → testo da codice', async () => {
    const user = userEvent.setup();
    await mount({
      proposals: pending(),
      handlers: { 'POST /profile/proposals/{id}/reject': () => problem('proposal-not-pending', 409) },
    });
    await user.click(screen.getByRole('button', { name: 'Rifiuta la proposta: Frequenza cardiaca massima' }));
    expect(await screen.findByRole('alert')).toHaveTextContent("La proposta non è più in attesa: l'elenco è stato aggiornato.");
  });

  it('durante la richiesta i pulsanti della proposta sono disabilitati e non parte una seconda richiesta', async () => {
    const user = userEvent.setup();
    const hold = gate();
    const { api } = await mount({
      proposals: pending(),
      handlers: {
        'POST /profile/proposals/{id}/confirm': async (call, state) => {
          await hold.promise;
          const found = state.proposals.find((p) => call.path.includes(p.id))!;
          found.status = 'confirmed';
          return json({ proposal: found, value: entry(900, found.kind, TODAY, found.value) });
        },
      },
    });
    const confirm = screen.getByRole('button', { name: 'Conferma la proposta: FTP (soglia di potenza)' });
    await user.click(confirm);
    await waitFor(() => expect(confirm).toBeDisabled());
    expect(screen.getByRole('button', { name: 'Rifiuta la proposta: FTP (soglia di potenza)' })).toBeDisabled();
    hold.release();
    await screen.findByText('Proposta confermata: la soglia vale da oggi.');
    expect(api.to('POST /profile/proposals/{id}/confirm')).toHaveLength(1);
  });
});

describe('altezza, data di nascita e sesso: senza data, valgono per tutte le attività (DEC-015)', () => {
  const STATIC_CARDS = ['Altezza', 'Data di nascita', 'Sesso'] as const;

  it.each(STATIC_CARDS)('«%s»: il modulo non ha il campo data e dice che vale per tutte le attività', async (kind) => {
    const user = userEvent.setup();
    await mount();
    await openAdd(user, kind);
    const group = screen.getByRole('group', { name: `Valore: ${kind}` });
    expect(within(group).queryByLabelText('In vigore dal')).not.toBeInTheDocument();
    expect(within(group).queryByText(/Predefinita: oggi/)).not.toBeInTheDocument();
    expect(within(group).getByText('Vale per tutte le attività')).toBeInTheDocument();
  });

  it('mostra il valore senza data né storico, con testo «Vale per tutte le attività»', async () => {
    await mount({ values: [entry(1, 'height', '1970-01-01', 178)] });
    const height = card('Altezza');
    expect(within(height).getByText('178 cm')).toBeInTheDocument();
    expect(within(height).getByText('Vale per tutte le attività')).toBeInTheDocument();
    expect(within(height).queryByText(/In vigore dal/)).not.toBeInTheDocument();
    expect(within(height).queryByRole('list')).not.toBeInTheDocument();
  });

  it('salva con validFrom 1970-01-01 e, senza valori legacy, non cancella nulla', async () => {
    const user = userEvent.setup();
    const { api } = await mount();
    await openAdd(user, 'Altezza');
    await user.type(screen.getByLabelText('Valore (cm)'), '178');
    await user.click(saveButton());
    await waitFor(() => expect(api.to('PUT /profile/values')).toHaveLength(1));
    expect(api.to('PUT /profile/values')[0]!.body).toEqual({ kind: 'height', validFrom: '1970-01-01', value: 178 });
    expect(await within(card('Altezza')).findByText('Valore salvato.')).toBeInTheDocument();
    expect(api.to('DELETE /profile/values/{id}')).toHaveLength(0);
  });

  it('modifica: precompila il valore e salva di nuovo a 1970-01-01', async () => {
    const user = userEvent.setup();
    const { api } = await mount({ values: [entry(1, 'height', '1970-01-01', 178)] });
    const height = card('Altezza');
    await user.click(within(height).getByRole('button', { name: 'Modifica: Altezza' }));
    const value = within(height).getByLabelText('Valore (cm)');
    expect(value).toHaveValue('178');
    await user.clear(value);
    await user.type(value, '180');
    await user.click(within(height).getByRole('button', { name: 'Salva' }));
    await waitFor(() => expect(api.to('PUT /profile/values')).toHaveLength(1));
    expect(api.to('PUT /profile/values')[0]!.body).toEqual({ kind: 'height', validFrom: '1970-01-01', value: 180 });
    expect(await within(height).findByText('180 cm')).toBeInTheDocument();
    expect(api.to('DELETE /profile/values/{id}')).toHaveLength(0);
  });

  it('dati legacy: mostra il più recente per data e al salvataggio cancella gli altri dopo aver salvato a 1970', async () => {
    const user = userEvent.setup();
    const { api } = await mount({
      values: [entry(1, 'height', '2025-01-01', 170), entry(2, 'height', '2026-03-01', 175), entry(3, 'weight', '2026-03-01', 70)],
    });
    const height = card('Altezza');
    expect(within(height).getByText('175 cm')).toBeInTheDocument();
    await user.click(within(height).getByRole('button', { name: 'Modifica: Altezza' }));
    const value = within(height).getByLabelText('Valore (cm)');
    expect(value).toHaveValue('175');
    await user.clear(value);
    await user.type(value, '176');
    await user.click(within(height).getByRole('button', { name: 'Salva' }));
    await waitFor(() => expect(api.to('DELETE /profile/values/{id}')).toHaveLength(2));
    expect(api.to('PUT /profile/values')[0]!.body).toEqual({ kind: 'height', validFrom: '1970-01-01', value: 176 });
    const deleted = api.to('DELETE /profile/values/{id}').map((call) => call.path).sort();
    expect(deleted).toEqual([`/api/analytics/profile/values/${uuid(1)}`, `/api/analytics/profile/values/${uuid(2)}`]);
    expect(await within(height).findByText('Valore salvato.')).toBeInTheDocument();
    expect(await within(height).findByText('176 cm')).toBeInTheDocument();
    // Il peso (tipo con data) non è toccato.
    expect(api.to('DELETE /profile/values/{id}').some((call) => call.path.endsWith(uuid(3)))).toBe(false);
  });

  it('se la cancellazione dei legacy fallisce mostra l\'errore generico e al salvataggio successivo riprova', async () => {
    const user = userEvent.setup();
    let deletes = 0;
    const { api } = await mount({
      values: [entry(1, 'sex', '2026-01-01', 'male')],
      handlers: {
        'DELETE /profile/values/{id}': (call, state) => {
          deletes += 1;
          if (deletes === 1) return problem('internal-error', 500);
          const index = state.values.findIndex((v) => call.path.endsWith(v.id));
          state.values.splice(index, 1);
          return noContent();
        },
      },
    });
    const sex = card('Sesso');
    await user.click(within(sex).getByRole('button', { name: 'Modifica: Sesso' }));
    await user.click(within(sex).getByRole('button', { name: 'Salva' }));
    expect(await within(sex).findByText('Non è stato possibile salvare il valore. Riprova.')).toBeInTheDocument();
    expect(within(sex).getByRole('group', { name: 'Valore: Sesso' })).toBeInTheDocument();
    expect(api.to('PUT /profile/values')).toHaveLength(1);
    expect(api.to('DELETE /profile/values/{id}')).toHaveLength(1);
    await user.click(within(sex).getByRole('button', { name: 'Salva' }));
    await waitFor(() => expect(api.to('DELETE /profile/values/{id}')).toHaveLength(2));
    expect(await within(sex).findByText('Valore salvato.')).toBeInTheDocument();
    expect(api.to('PUT /profile/values')[1]!.body).toEqual({ kind: 'sex', validFrom: '1970-01-01', value: 'male' });
  });

  it('«Rimuovi» chiede conferma e cancella il valore', async () => {
    const user = userEvent.setup();
    const { api } = await mount({ values: [entry(1, 'sex', '1970-01-01', 'female')] });
    const sex = card('Sesso');
    await user.click(within(sex).getByRole('button', { name: 'Rimuovi: Sesso' }));
    await user.click(within(sex).getByRole('button', { name: 'Annulla' }));
    expect(api.to('DELETE /profile/values/{id}')).toHaveLength(0);
    await user.click(within(sex).getByRole('button', { name: 'Rimuovi: Sesso' }));
    await user.click(within(sex).getByRole('button', { name: 'Sì, cancella' }));
    await waitFor(() => expect(api.to('DELETE /profile/values/{id}')).toHaveLength(1));
    expect(await within(sex).findByText('Valore cancellato.')).toBeInTheDocument();
    expect(await within(sex).findByText('Non impostato')).toBeInTheDocument();
  });

  it('un 400 sul campo value mantiene i codici di errore del servizio', async () => {
    const user = userEvent.setup();
    await mount({ handlers: { 'PUT /profile/values': () => validationProblem(['value', 'out-of-range']) } });
    await openAdd(user, 'Altezza');
    await user.type(screen.getByLabelText('Valore (cm)'), '178');
    await user.click(saveButton());
    expect(await screen.findByText('Inserisci un valore da 80 a 260 cm.')).toBeInTheDocument();
  });
});
