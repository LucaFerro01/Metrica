import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { i18n, initI18n } from '@/shared/i18n';
import { makeDetail } from '@/test/fakeActivitiesApi';
import { storedText } from '@/test/storedText';
import { routeDetail } from '@/test/syntheticRoute';
import { RouteSection } from './RouteSection';

const NBSP = '\u00a0';
/** Testo del punto `i` di `routeDetail` (vedi là i valori). */
const pointText = (distance: string, time: string, altitude: string) => `Distanza ${distance}, tempo ${time}, quota ${altitude}`;

beforeAll(async () => {
  await initI18n();
  await i18n.changeLanguage('it');
});

afterEach(async () => {
  await i18n.changeLanguage('it');
});

const slider = () => screen.getByRole<HTMLInputElement>('slider', { name: 'Punto del percorso' });
const moveTo = (index: number) => fireEvent.change(screen.getByRole('slider'), { target: { value: String(index) } });
/** La figura con il grafico già disegnato: la prima volta Recharts si compila a freddo, sotto carico oltre i 5 s predefiniti. */
async function chart() {
  const image = await screen.findByRole('img', { name: 'Profilo altimetrico' });
  await waitFor(() => expect(image.querySelector('.recharts-line')).not.toBeNull(), { timeout: 15_000 });
  return image;
}

describe('senza percorso', () => {
  it('mostra solo la riga «nessun percorso GPS»: né grafico né cursore né tabella', () => {
    const { container } = render(<RouteSection activity={makeDetail(7)} />);
    expect(container.textContent).toBe('Questa attività non ha un percorso GPS.');
    expect(container.querySelector('svg, input, table, button')).toBeNull();
    expect(screen.queryByRole('heading')).not.toBeInTheDocument();
  });
});

describe('cursore', () => {
  it('è un range etichettato, alto 44 px, con lo stesso testo per gli screen reader e a schermo', () => {
    render(<RouteSection activity={routeDetail()} />);
    expect(screen.getByRole('heading', { level: 2, name: 'Percorso' })).toBeInTheDocument();
    expect(slider()).toHaveAttribute('type', 'range');
    expect(slider()).toHaveAttribute('min', '0');
    expect(slider()).toHaveAttribute('max', '10');
    expect(slider()).toHaveClass('h-11');
    const start = pointText(`0${NBSP}m`, '0:00', `100${NBSP}m`);
    expect(slider()).toHaveAttribute('aria-valuetext', start);
    expect(screen.getByTestId('cursor-text').textContent).toBe(start);
  });

  it('mettendoci il fuoco sceglie la partenza: la linea compare senza spostarlo', async () => {
    render(<RouteSection activity={routeDetail()} />);
    const view = await chart();
    expect(view.querySelector('.recharts-reference-line-line')).toBeNull();

    fireEvent.focus(slider());

    await waitFor(() => expect(view.querySelector('.recharts-reference-line-line')).not.toBeNull());
    expect(slider()).toHaveValue('0');
  });

  it('spostandolo aggiorna il testo', () => {
    render(<RouteSection activity={routeDetail()} />);
    moveTo(3);
    const text = pointText(`300${NBSP}m`, '1:30', `130${NBSP}m`);
    expect(slider()).toHaveValue('3');
    expect(slider()).toHaveAttribute('aria-valuetext', text);
    expect(screen.getByTestId('cursor-text').textContent).toBe(text);
  });

  it('un punto senza quota dice «non disponibile»', () => {
    const activity = routeDetail();
    activity.stream.altitudeMeters![2] = null;
    render(<RouteSection activity={activity} />);
    moveTo(2);
    expect(slider()).toHaveAttribute('aria-valuetext', pointText(`200${NBSP}m`, '1:00', 'non disponibile'));
  });

  it('senza quota c\'è il cursore (testo senza quota) ma non il profilo né la tabella', () => {
    const { container } = render(<RouteSection activity={routeDetail(11, {}, { altitude: false })} />);
    moveTo(10);
    expect(slider()).toHaveAttribute('aria-valuetext', `Distanza 1,00${NBSP}km, tempo 5:00`);
    expect(screen.queryByRole('img')).not.toBeInTheDocument();
    expect(screen.queryByRole('button')).not.toBeInTheDocument();
    expect(container.querySelector('svg')).toBeNull();
  });

  it('in inglese', async () => {
    await i18n.changeLanguage('en');
    render(<RouteSection activity={routeDetail()} />);
    expect(screen.getByRole('heading', { level: 2, name: 'Route' })).toBeInTheDocument();
    moveTo(1);
    expect(screen.getByRole('slider', { name: 'Point on the route' })).toHaveAttribute(
      'aria-valuetext',
      `Distance 100${NBSP}m, time 0:30, altitude 110${NBSP}m`,
    );
    expect(await screen.findByRole('img', { name: 'Elevation profile' })).toBeInTheDocument();
  });

  it('senza percorso in inglese', async () => {
    await i18n.changeLanguage('en');
    render(<RouteSection activity={makeDetail(7)} />);
    expect(screen.getByText('This activity has no GPS route.')).toBeInTheDocument();
  });
});

describe('profilo altimetrico', () => {
  it('segna il punto del cursore con una linea, solo dopo che un punto è scelto', async () => {
    render(<RouteSection activity={routeDetail()} />);
    const image = await chart();
    expect(image.querySelector('.recharts-reference-line-line')).toBeNull();
    moveTo(5);
    await waitFor(() => expect(image.querySelector('.recharts-reference-line-line')).not.toBeNull());
  });

  it.each([
    ['movimento del mouse', (node: Element, clientX: number) => fireEvent.mouseMove(node, { clientX, clientY: 100 })],
    ['tocco trascinato', (node: Element, clientX: number) => fireEvent.touchMove(node, { touches: [{ clientX, clientY: 100 }] })],
  ])('%s sul grafico sposta il cursore', async (_name, act) => {
    render(<RouteSection activity={routeDetail()} />);
    const image = await chart();
    // Senza layout il grafico è largo 640: il bordo destro cade sull'ultimo punto.
    act(image.querySelector('.recharts-wrapper')!, 625);
    await waitFor(() => expect(slider()).toHaveValue('10'));
  });

  it('la tabella equivalente è chiusa all\'apertura e riporta distanza, tempo e quota', async () => {
    render(<RouteSection activity={routeDetail()} />);
    expect(screen.queryByRole('table')).not.toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Mostra la tabella dei valori' }));
    const table = screen.getByRole('table', { name: /Campione di 11 punti su 11/ });
    expect(within(table).getAllByRole('columnheader').map((cell) => cell.textContent)).toEqual(['Distanza', 'Tempo', 'Quota']);
    const rows = within(table).getAllByRole('row').slice(1);
    expect(rows).toHaveLength(11);
    expect([...rows[1]!.children].map((cell) => cell.textContent)).toEqual([`100${NBSP}m`, '0:30', `110${NBSP}m`]);
  });

  it('con molti punti la tabella è un campione dichiarato di al più 100 righe', async () => {
    render(<RouteSection activity={routeDetail(501)} />);
    await userEvent.click(screen.getByRole('button', { name: 'Mostra la tabella dei valori' }));
    const rows = within(screen.getByRole('table')).getAllByRole('row').slice(1);
    expect(rows.length).toBeLessThanOrEqual(100);
    expect(rows.length).toBeGreaterThan(90);
    expect(screen.getByRole('table', { name: new RegExp(`Campione di ${rows.length} punti su 501`) })).toBeInTheDocument();
    expect(rows.at(-1)?.textContent).toContain(`50,00${NBSP}km`);
  });
});

describe('privacy', () => {
  it('nessuna coordinata nel DOM, in console, nello storage o nell\'indirizzo', async () => {
    const spies = (['log', 'info', 'warn', 'error', 'debug'] as const).map((method) => vi.spyOn(console, method));
    const { container } = render(<RouteSection activity={routeDetail()} />);
    await chart();
    moveTo(4);
    await userEvent.click(screen.getByRole('button', { name: 'Mostra la tabella dei valori' }));
    const coordinates = /10[.,]12|20[.,]65/;
    expect(container.innerHTML).not.toMatch(coordinates);
    expect(JSON.stringify(spies.map((spy) => spy.mock.calls))).not.toMatch(coordinates);
    expect(storedText()).not.toMatch(coordinates);
    expect(window.location.href).not.toMatch(coordinates);
  });
});
