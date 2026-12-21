import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { problem, SERVER_DETAIL, SERVER_TITLE, templateResponse, uuid, validationProblem } from '@/test/fakeTrainingPlanApi';
import { mountLibrary } from '@/test/mountLibrary';
import { resetPersistedPreferences } from '@/test/resetPreferences';
import { RIDE_DOCUMENT, RUN_DOCUMENT } from '../testing/workoutSamples';

// Editor degli step (T21; REQ-033, REQ-038): aggiunta, ordine con «su/giù», ripetizioni annidate, target relativo e assoluto, segmenti
// multisport, salvataggio con il corpo del servizio ed errori per campo da codice. Valori sintetici.

let disposeTheme: (() => void) | undefined;

beforeEach(() => {
  resetPersistedPreferences();
});

afterEach(() => {
  disposeTheme?.();
  disposeTheme = undefined;
  resetPersistedPreferences();
});

async function openNew(options: Parameters<typeof mountLibrary>[0] = {}) {
  const view = await mountLibrary(options);
  disposeTheme = view.disposeTheme;
  const user = userEvent.setup();
  await screen.findByText('Non hai ancora nessun template: creane uno per iniziare.');
  await user.click(screen.getByRole('button', { name: 'Nuovo template' }));
  await screen.findByRole('heading', { level: 2, name: 'Nuovo template' });
  return { ...view, user };
}

async function openExisting(name: string, options: Parameters<typeof mountLibrary>[0]) {
  const view = await mountLibrary(options);
  disposeTheme = view.disposeTheme;
  const user = userEvent.setup();
  await user.click(await screen.findByRole('button', { name: `Apri il template: ${name}` }));
  await screen.findByRole('heading', { level: 2, name: 'Modifica template' });
  return { ...view, user };
}

const step = (name: string) => screen.getByRole('region', { name });
const stepNames = () =>
  screen
    .getAllByRole('region')
    .map((region) => region.getAttribute('aria-label') ?? '')
    .filter((label) => /^(Step|Ripetizione|Segmento)/.test(label));

describe('step e ordine', () => {
  it('un template nuovo parte con un solo step; «Aggiungi step» ne aggiunge un altro e lo annuncia', async () => {
    const { user } = await openNew();
    expect(stepNames()).toEqual(['Step 1']);
    await user.click(screen.getByRole('button', { name: 'Aggiungi step' }));
    expect(stepNames()).toEqual(['Step 1', 'Step 2']);
    expect(screen.getByText('Step aggiunto.')).toBeInTheDocument();
    expect(screen.getByText('Step: 2 su 200 (le ripetizioni non si contano due volte).')).toBeInTheDocument();
  });

  it('«Sposta giù» e «Sposta su» cambiano l\'ordine, riportano il focus sullo step spostato e lo annunciano', async () => {
    const { user } = await openNew();
    await user.click(screen.getByRole('button', { name: 'Aggiungi step' }));
    // Distinguo i due step dal tipo.
    await user.selectOptions(within(step('Step 2')).getByLabelText('Tipo di step'), 'cooldown');
    expect(within(step('Step 1')).getByLabelText('Tipo di step')).toHaveValue('work');

    await user.click(screen.getByRole('button', { name: 'Sposta su: Step 2' }));
    expect(within(step('Step 1')).getByLabelText('Tipo di step')).toHaveValue('cooldown');
    expect(within(step('Step 2')).getByLabelText('Tipo di step')).toHaveValue('work');
    expect(step('Step 1')).toHaveFocus();
    expect(screen.getByText('Step 1 spostato in posizione 1 di 2.')).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Sposta giù: Step 1' }));
    expect(within(step('Step 1')).getByLabelText('Tipo di step')).toHaveValue('work');
    expect(step('Step 2')).toHaveFocus();
  });

  it('ai bordi «su» del primo e «giù» dell\'ultimo sono disattivati', async () => {
    const { user } = await openNew();
    await user.click(screen.getByRole('button', { name: 'Aggiungi step' }));
    expect(screen.getByRole('button', { name: 'Sposta su: Step 1' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Sposta giù: Step 2' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Sposta giù: Step 1' })).toBeEnabled();
  });

  it('«Rimuovi» toglie lo step e porta il focus alla lista', async () => {
    const { user } = await openNew();
    await user.click(screen.getByRole('button', { name: 'Aggiungi step' }));
    await user.click(screen.getByRole('button', { name: 'Rimuovi: Step 1' }));
    expect(stepNames()).toEqual(['Step 1']);
    expect(screen.getByText('Step 1 rimosso.')).toBeInTheDocument();
  });

  it('si usa anche solo da tastiera: Tab fino al pulsante e Invio', async () => {
    const { user } = await openNew();
    const add = screen.getByRole('button', { name: 'Aggiungi step' });
    add.focus();
    await user.keyboard('{Enter}');
    expect(stepNames()).toEqual(['Step 1', 'Step 2']);
    await user.keyboard(' ');
    expect(stepNames()).toEqual(['Step 1', 'Step 2', 'Step 3']);
  });
});

describe('ripetizioni annidate', () => {
  it('una ripetizione contiene i suoi step e si annida fino a due livelli, poi «Aggiungi ripetizione» è disattivato', async () => {
    const { user } = await openNew();
    await user.click(screen.getByRole('button', { name: 'Aggiungi ripetizione' }));
    expect(stepNames()).toEqual(['Step 1', 'Ripetizione 2', 'Step 2.1']);

    await user.click(screen.getByRole('button', { name: 'Aggiungi ripetizione a: Ripetizione 2' }));
    expect(stepNames()).toEqual(['Step 1', 'Ripetizione 2', 'Step 2.1', 'Ripetizione 2.2', 'Step 2.2.1']);

    const third = screen.getByRole('button', { name: 'Aggiungi ripetizione a: Ripetizione 2.2' });
    expect(third).toBeDisabled();
    expect(third).toHaveAttribute('title', 'Le ripetizioni si annidano al massimo su due livelli.');
  });

  it('il numero di ripetizioni si modifica e finisce nel documento salvato', async () => {
    const { user, api } = await openNew();
    await user.type(screen.getByLabelText('Nome'), 'Ripetute');
    await user.click(screen.getByRole('button', { name: 'Aggiungi ripetizione' }));
    const repeat = step('Ripetizione 2');
    const field = within(repeat).getByLabelText('Numero di ripetizioni');
    await user.clear(field);
    await user.type(field, '6');
    await user.click(screen.getByRole('button', { name: 'Salva' }));
    await waitFor(() => expect(api.calls.some((c) => c.method === 'POST' && c.path === '/templates')).toBe(true));
    const body = api.calls.find((c) => c.method === 'POST')?.body as { document: { nodes: { type: string; repetitions?: number }[] } };
    expect(body.document.nodes[1]).toMatchObject({ type: 'repeat', repetitions: 6 });
  });
});

describe('durata e target', () => {
  it('la durata a distanza chiede i metri, quella aperta non chiede un valore', async () => {
    const { user } = await openNew();
    const one = step('Step 1');
    expect(within(one).getByLabelText('Tempo (secondi)')).toHaveValue('600');
    expect(within(one).getByText('10:00')).toBeInTheDocument();
    await user.selectOptions(within(one).getByLabelText('Durata dello step'), 'distance');
    expect(within(one).getByLabelText('Distanza (metri)')).toHaveValue('1000');
    expect(within(one).queryByLabelText('Tempo (secondi)')).not.toBeInTheDocument();
    await user.selectOptions(within(one).getByLabelText('Durata dello step'), 'open');
    expect(within(one).queryByLabelText('Distanza (metri)')).not.toBeInTheDocument();
  });

  it('il target relativo è una zona o una percentuale della soglia; le grandezze dipendono dallo sport', async () => {
    const { user } = await openNew();
    const one = step('Step 1');
    await user.selectOptions(within(one).getByLabelText('Target relativo'), 'zone');
    const metric = within(one).getByLabelText('Grandezza');
    expect(within(metric).getAllByRole('option').map((o) => o.textContent)).toEqual(['Frequenza cardiaca', 'Ritmo di corsa']);
    await user.selectOptions(metric, 'run_pace');
    expect(within(within(one).getByLabelText('Zona')).getAllByRole('option')).toHaveLength(5);

    await user.selectOptions(within(one).getByLabelText('Target relativo'), 'percent');
    await user.clear(within(one).getByLabelText('Percentuale minima'));
    await user.type(within(one).getByLabelText('Percentuale minima'), '95');
    expect(within(one).getByLabelText('Percentuale massima')).toHaveValue('100');

    await user.selectOptions(screen.getByLabelText('Sport'), 'ride');
    const rideStep = step('Step 1');
    // Le grandezze valide per la bici sono le prime due; la terza è quella già scelta (ritmo di corsa), tenuta visibile e segnalata come non ammessa.
    expect(within(within(rideStep).getByLabelText('Grandezza')).getAllByRole('option').map((o) => o.textContent)).toEqual([
      'Frequenza cardiaca',
      'Potenza',
      'Ritmo di corsa (non ammessa per questo sport)',
    ]);
  });

  it('il target assoluto ha unità ammesse per lo sport, minimo e massimo', async () => {
    const { user } = await openNew();
    const one = step('Step 1');
    await user.selectOptions(within(one).getByLabelText('Target assoluto'), 'range');
    const unit = within(one).getByLabelText('Unità');
    expect(within(unit).getAllByRole('option').map((o) => (o as HTMLOptionElement).value)).toEqual(['bpm', 's/km', 'm/s']);
    await user.selectOptions(unit, 's/km');
    await user.type(within(one).getByLabelText('Minimo'), '240');
    await user.type(within(one).getByLabelText('Massimo'), '255,5');
    expect(within(one).getByLabelText('Massimo')).toHaveValue('255,5');
    await user.selectOptions(within(one).getByLabelText('Target assoluto'), 'none');
    expect(within(one).queryByLabelText('Minimo')).not.toBeInTheDocument();
  });

  it('un testo che non è un numero lo dice subito e non entra nel documento', async () => {
    const { user, api } = await openNew();
    await user.type(screen.getByLabelText('Nome'), 'Prova');
    const field = within(step('Step 1')).getByLabelText('Tempo (secondi)');
    await user.clear(field);
    await user.type(field, 'abc');
    expect(within(step('Step 1')).getByText('Inserisci un numero.')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Salva' }));
    const body = api.calls.find((c) => c.method === 'POST')?.body as { document: { nodes: { duration: { value?: number } }[] } };
    expect(body.document.nodes[0]?.duration.value).toBeUndefined();
  });
});

describe('multisport', () => {
  it('scegliendo multisport compaiono i segmenti con la loro transizione; si riordinano e si aggiungono', async () => {
    const { user } = await openNew();
    await user.selectOptions(screen.getByLabelText('Sport'), 'multisport');
    expect(stepNames()).toEqual(['Segmento 1: Nuoto', 'Segmento 1, step 1', 'Segmento 2: transizione', 'Segmento 3: Bici', 'Segmento 3, step 1']);
    expect(screen.getByRole('heading', { level: 3, name: 'Segmenti' })).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Aggiungi segmento di sport' }));
    await user.click(screen.getByRole('button', { name: 'Aggiungi transizione' }));
    expect(screen.getAllByRole('region').filter((r) => /^Segmento \d+:/.test(r.getAttribute('aria-label') ?? ''))).toHaveLength(5);

    await user.click(screen.getByRole('button', { name: 'Sposta su: Segmento 3: Bici' }));
    expect(stepNames().filter((name) => /^Segmento \d+:/.test(name))).toEqual([
      'Segmento 1: Nuoto',
      'Segmento 2: Bici',
      'Segmento 3: transizione',
      'Segmento 4: Corsa',
      'Segmento 5: transizione',
    ]);
    expect(screen.getByText('Segmento spostato in posizione 2 di 5.')).toBeInTheDocument();
  });

  it('gli step di un segmento usano le grandezze del suo sport', async () => {
    const { user } = await openNew();
    await user.selectOptions(screen.getByLabelText('Sport'), 'multisport');
    const swim = step('Segmento 1: Nuoto');
    await user.selectOptions(within(within(swim).getByRole('region', { name: 'Segmento 1, step 1' })).getByLabelText('Target relativo'), 'zone');
    const metric = within(swim).getByLabelText('Grandezza');
    expect(within(metric).getAllByRole('option').map((o) => o.textContent)).toEqual(['Frequenza cardiaca', 'Ritmo di nuoto']);
  });
});

describe('salvataggio', () => {
  it('crea il template con nome, sport, descrizione e documento nel formato del servizio', async () => {
    const { user, api } = await openNew();
    await user.type(screen.getByLabelText('Nome'), 'Soglia 5x1000');
    await user.type(screen.getByLabelText('Descrizione (facoltativa)'), 'Sintetico');
    await user.type(within(step('Step 1')).getByLabelText('Nota (facoltativa)'), 'Facile');
    await user.click(screen.getByRole('button', { name: 'Salva' }));
    await waitFor(() => expect(api.calls.some((c) => c.method === 'POST' && c.path === '/templates')).toBe(true));
    const call = api.calls.find((c) => c.method === 'POST' && c.path === '/templates');
    expect(call?.csrf).not.toBeNull();
    expect(call?.body).toEqual({
      name: 'Soglia 5x1000',
      sport: 'run',
      description: 'Sintetico',
      document: { schemaVersion: 1, sport: 'run', nodes: [{ type: 'step', kind: 'work', duration: { kind: 'time', value: 600 }, label: 'Facile' }] },
    });
    expect(await screen.findByText('Template creato.')).toBeInTheDocument();
    // Ora è un template salvato: compaiono le sezioni della versione salvata.
    expect(await screen.findByRole('heading', { level: 2, name: 'Modifica template' })).toBeInTheDocument();
    expect(screen.getByRole('heading', { level: 3, name: 'Pianifica' })).toBeInTheDocument();
  });

  it('modifica un template esistente con If-Match della versione letta', async () => {
    const existing = templateResponse(1, { name: 'Corsa base', sport: 'run', version: 3, document: RUN_DOCUMENT as never });
    const { user, api } = await openExisting('Corsa base', { templates: [existing] });
    expect(stepNames()).toEqual(['Step 1', 'Ripetizione 2', 'Step 2.1', 'Step 2.2', 'Step 3']);
    expect(within(step('Step 1')).getByLabelText('Nota (facoltativa)')).toHaveValue('Facile');
    await user.click(screen.getByRole('button', { name: 'Sposta giù: Step 1' }));
    await user.click(screen.getByRole('button', { name: 'Salva' }));
    await waitFor(() => expect(api.calls.some((c) => c.method === 'PUT')).toBe(true));
    const put = api.calls.find((c) => c.method === 'PUT');
    expect(put?.path).toBe(`/templates/${uuid(1)}`);
    expect(put?.ifMatch).toBe('"3"');
    expect((put?.body as { document: { nodes: { type: string }[] } }).document.nodes.map((n) => n.type)).toEqual(['repeat', 'step', 'step']);
    expect(await screen.findByText('Template salvato.')).toBeInTheDocument();
  });

  it('la ripetizione annidata della bici si legge e si mostra su due livelli', async () => {
    const existing = templateResponse(2, { name: 'Bici', sport: 'ride', document: RIDE_DOCUMENT as never });
    await openExisting('Bici', { templates: [existing] });
    expect(stepNames()).toEqual(['Step 1', 'Ripetizione 2', 'Ripetizione 2.1', 'Step 2.1.1', 'Step 2.1.2', 'Step 2.2']);
    expect(screen.getByRole('button', { name: 'Aggiungi ripetizione a: Ripetizione 2.1' })).toBeDisabled();
  });
});

describe('errori per campo', () => {
  it('traduce i codici in testi per campo, sposta il focus sul primo campo non valido e non mostra mai i testi del server', async () => {
    const { user } = await openNew({
      override: (call) =>
        call.method === 'POST' && call.path === '/templates'
          ? validationProblem(['name', 'required'], ['document.nodes[0].duration.value', 'out-of-range'], ['document.nodes[0].label', 'invalid-type'], ['document.schemaVersion', 'out-of-range'])
          : undefined,
    });
    await user.click(screen.getByRole('button', { name: 'Salva' }));
    const name = screen.getByLabelText('Nome');
    await waitFor(() => expect(name).toHaveAttribute('aria-invalid', 'true'));
    expect(name).toHaveFocus();
    expect(within(name.parentElement as HTMLElement).getByText('Questo campo è obbligatorio.')).toBeInTheDocument();
    const one = step('Step 1');
    expect(within(one).getByLabelText('Tempo (secondi)')).toHaveAttribute('aria-invalid', 'true');
    expect(within(one).getByText('Il valore è fuori dai limiti ammessi.')).toBeInTheDocument();
    expect(within(one).getByText('Il valore non è del tipo giusto.')).toBeInTheDocument();
    expect(screen.getByText(/Il template non è stato salvato: correggi i 4 campi evidenziati\./)).toBeInTheDocument();
    expect(screen.getByText(/Alcuni errori non riguardano un campo/)).toBeInTheDocument();
    expect(document.body.textContent).not.toContain(SERVER_TITLE);
    expect(document.body.textContent).not.toContain(SERVER_DETAIL);
  });

  it('un codice nuovo del server ha un testo generico; il campo si ripulisce modificandolo', async () => {
    const { user } = await openNew({
      override: (call) => (call.method === 'POST' ? validationProblem(['name', 'codice-mai-visto']) : undefined),
    });
    await user.type(screen.getByLabelText('Nome'), 'X');
    await user.click(screen.getByRole('button', { name: 'Salva' }));
    expect(await screen.findByText('Il valore non è valido.')).toBeInTheDocument();
    await user.type(screen.getByLabelText('Nome'), 'Y');
    expect(screen.queryByText('Il valore non è valido.')).not.toBeInTheDocument();
  });

  it('un errore di lista vuota o di troppi step compare sulla lista', async () => {
    const { user } = await openNew({
      override: (call) => (call.method === 'POST' ? validationProblem(['document.nodes', 'too-many-steps']) : undefined),
    });
    await user.type(screen.getByLabelText('Nome'), 'Troppo grande');
    await user.click(screen.getByRole('button', { name: 'Salva' }));
    expect(await screen.findByText('Ci sono troppi step: il massimo è 200 (le ripetizioni non si contano due volte).')).toBeInTheDocument();
  });

  it('i 400 e 428 non sono per l\'utente: testo generico, mai quello del server', async () => {
    const { user } = await openNew({
      override: (call) => (call.method === 'POST' ? problem('precondition-required', 428) : undefined),
    });
    await user.type(screen.getByLabelText('Nome'), 'Z');
    await user.click(screen.getByRole('button', { name: 'Salva' }));
    expect(await screen.findByText('Operazione non riuscita. Riprova.')).toBeInTheDocument();
    expect(document.body.textContent).not.toContain(SERVER_TITLE);
  });
});

describe('cambio di sport (T21, note di revisione)', () => {
  it('«Rimuovi» toglie proprio quello step e porta il focus sulla lista degli step', async () => {
    const { user } = await openNew();
    await user.click(screen.getByRole('button', { name: 'Aggiungi step' }));
    await user.selectOptions(within(step('Step 1')).getByLabelText('Tipo di step'), 'cooldown');
    await user.click(screen.getByRole('button', { name: 'Rimuovi: Step 1' }));
    expect(stepNames()).toEqual(['Step 1']);
    // È rimasto lo step che era il secondo (di tipo «Lavoro»), non quello rimosso.
    expect(within(step('Step 1')).getByLabelText('Tipo di step')).toHaveValue('work');
    await waitFor(() => expect(document.getElementById('list-x')).toHaveFocus());
  });

  it('tra sport singoli gli step restano e il menu della grandezza mostra quella davvero salvata, segnalata come non ammessa', async () => {
    const { user } = await openNew();
    const one = step('Step 1');
    await user.selectOptions(within(one).getByLabelText('Target relativo'), 'zone');
    await user.selectOptions(within(one).getByLabelText('Grandezza'), 'run_pace');
    await user.selectOptions(screen.getByLabelText('Sport'), 'ride');
    expect(screen.queryByRole('group', { name: /Sostituire gli step/ })).not.toBeInTheDocument();
    const metric = within(step('Step 1')).getByLabelText('Grandezza') as HTMLSelectElement;
    // Il valore del menu è quello del documento (non la prima voce valida): coerente con ciò che si salverebbe e che il servizio segnalerebbe.
    expect(metric).toHaveValue('run_pace');
    expect(within(metric).getByRole('option', { name: 'Ritmo di corsa (non ammessa per questo sport)' })).toBeInTheDocument();
    expect(within(metric).getAllByRole('option').slice(0, 2).map((o) => o.textContent)).toEqual(['Frequenza cardiaca', 'Potenza']);
    await user.selectOptions(metric, 'power');
    expect(within(within(step('Step 1')).getByLabelText('Grandezza')).queryByRole('option', { name: /non ammessa/ })).not.toBeInTheDocument();
  });

  it('da sport singolo a multisport con step già scritti chiede conferma: «Mantieni» non cambia nulla e riporta il focus sul menu', async () => {
    const { user } = await openNew();
    await user.click(screen.getByRole('button', { name: 'Aggiungi step' }));
    const sport = screen.getByLabelText('Sport');
    await user.selectOptions(sport, 'multisport');
    const group = await screen.findByRole('group', { name: 'Sostituire gli step?' });
    expect(group).toHaveTextContent(/sostituiti/);
    expect(sport).toHaveValue('run');
    expect(stepNames()).toEqual(['Step 1', 'Step 2']);
    await user.click(within(group).getByRole('button', { name: 'Mantieni gli step' }));
    expect(screen.queryByRole('group', { name: 'Sostituire gli step?' })).not.toBeInTheDocument();
    expect(sport).toHaveValue('run');
    expect(sport).toHaveFocus();
    expect(stepNames()).toEqual(['Step 1', 'Step 2']);
  });

  it('«Sostituisci gli step» passa al multisport con i segmenti di partenza, e Esc annulla la domanda', async () => {
    const { user } = await openNew();
    await user.click(screen.getByRole('button', { name: 'Aggiungi step' }));
    await user.selectOptions(screen.getByLabelText('Sport'), 'multisport');
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('group', { name: 'Sostituire gli step?' })).not.toBeInTheDocument();
    expect(screen.getByLabelText('Sport')).toHaveValue('run');
    await user.selectOptions(screen.getByLabelText('Sport'), 'multisport');
    await user.click(within(await screen.findByRole('group', { name: 'Sostituire gli step?' })).getByRole('button', { name: 'Sostituisci gli step' }));
    expect(screen.getByLabelText('Sport')).toHaveValue('multisport');
    expect(stepNames()).toEqual(['Segmento 1: Nuoto', 'Segmento 1, step 1', 'Segmento 2: transizione', 'Segmento 3: Bici', 'Segmento 3, step 1']);
  });

  it('da multisport a sport singolo chiede conferma allo stesso modo; senza modifiche (documento di partenza) non chiede nulla', async () => {
    const { user } = await openNew();
    await user.selectOptions(screen.getByLabelText('Sport'), 'multisport');
    expect(screen.queryByRole('group', { name: 'Sostituire gli step?' })).not.toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Aggiungi segmento di sport' }));
    await user.selectOptions(screen.getByLabelText('Sport'), 'swim');
    expect(await screen.findByRole('group', { name: 'Sostituire gli step?' })).toBeInTheDocument();
    expect(screen.getByLabelText('Sport')).toHaveValue('multisport');
  });
});

describe('errori del servizio su durata e target (T21, note di revisione)', () => {
  it('un errore su `.duration`, `.relative` e `.absolute` compare sul controllo di quella sezione, nel nostro testo', async () => {
    const { user } = await openNew({
      override: (call) =>
        call.method === 'POST' && call.path === '/templates'
          ? validationProblem(
              ['document.nodes[0].duration', 'required'],
              ['document.nodes[0].relative', 'exclusive-fields'],
              ['document.nodes[0].absolute', 'incompatible-unit'],
            )
          : undefined,
    });
    await user.type(screen.getByLabelText('Nome'), 'Prova');
    await user.click(screen.getByRole('button', { name: 'Salva' }));
    const one = step('Step 1');
    await waitFor(() => expect(within(one).getByLabelText('Durata dello step')).toHaveAttribute('aria-invalid', 'true'));
    expect(within(one).getByText('Questo campo è obbligatorio.')).toBeInTheDocument();
    expect(within(one).getByLabelText('Target relativo')).toHaveAttribute('aria-invalid', 'true');
    expect(within(one).getByText('Questi campi non si possono usare insieme.')).toBeInTheDocument();
    expect(within(one).getByLabelText('Target assoluto')).toHaveAttribute('aria-invalid', 'true');
    expect(within(one).getByText("L'unità o la grandezza non è ammessa per questo sport.")).toBeInTheDocument();
    expect(screen.queryByText(/Alcuni errori non riguardano/)).not.toBeInTheDocument();
    expect(screen.queryByText(SERVER_DETAIL)).not.toBeInTheDocument();
  });

  it('un errore su un percorso che nessun controllo mostra compare nel riepilogo ({{count}} campi, più «alcuni errori non riguardano…»)', async () => {
    const { user } = await openNew({
      override: (call) =>
        call.method === 'POST' && call.path === '/templates'
          ? validationProblem(['document.nodes[0].kind', 'unknown-value'], ['document.nodes[0].fantasma', 'unknown-field'])
          : undefined,
    });
    await user.type(screen.getByLabelText('Nome'), 'Prova');
    await user.click(screen.getByRole('button', { name: 'Salva' }));
    const summary = await screen.findByText(/non è stato salvato: correggi i 2 campi evidenziati/);
    expect(summary).toHaveTextContent('Alcuni errori non riguardano un campo che puoi modificare qui.');
    expect(within(step('Step 1')).getByLabelText('Tipo di step')).toHaveAttribute('aria-invalid', 'true');
  });
});
