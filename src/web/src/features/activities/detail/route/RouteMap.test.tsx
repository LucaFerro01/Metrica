import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import { i18n, initI18n } from '@/shared/i18n';
import { setThemePreference } from '@/shared/lib/theme';
import { makeDetail } from '@/test/fakeActivitiesApi';
import { storedText } from '@/test/storedText';
import { routeDetail } from '@/test/syntheticRoute';
import { fakeMaps } from './fakeMapEngine';
import { MapUnavailableError } from './mapEngine';
import { RouteSection } from './RouteSection';

const NBSP = '\u00a0';

/** Tre giri da un minuto e mezzo sulla traccia sintetica (un punto ogni 30 s). */
function lapsDetail() {
  const start = '2026-11-18T07:30:00.000Z';
  return routeDetail(11, {
    startTime: start,
    laps: [0, 90, 180].map((offset) => ({
      startTime: new Date(Date.parse(start) + offset * 1000).toISOString(),
      elapsedSeconds: offset === 180 ? 120 : 90,
      distanceMeters: 300,
    })),
  });
}

const mapCreated = () => waitFor(() => expect(fakeMaps.created).toHaveLength(1));
const slider = () => screen.getByRole<HTMLInputElement>('slider');

beforeAll(async () => {
  await initI18n();
  await i18n.changeLanguage('it');
});

beforeEach(() => fakeMaps.reset());

afterEach(async () => {
  await i18n.changeLanguage('it');
  setThemePreference('light');
});

describe('RouteMap', () => {
  it('senza percorso il motore non viene nemmeno chiesto', async () => {
    render(<RouteSection activity={makeDetail(7)} />);
    await act(() => new Promise((resolve) => setTimeout(resolve, 20)));
    expect(fakeMaps.requests).toBe(0);
    expect(fakeMaps.created).toHaveLength(0);
  });

  it('crea la mappa sopra il cursore con traccia, giri, tema, lingua, testi tradotti e la base predefinita', async () => {
    render(<RouteSection activity={lapsDetail()} />);
    await mapCreated();
    const { options, container } = fakeMaps.last();
    expect(options.track.points).toHaveLength(11);
    expect(options.track.lapEnds.map((lap) => lap.lap)).toEqual([1, 2, 3]);
    expect(options.styleBaseUrl).toBe('/api/maps');
    expect(options.theme).toBe('light');
    expect(options.language).toBe('it');
    expect(options.labels).toMatchObject({
      map: 'Mappa del percorso',
      zoomIn: 'Ingrandisci',
      zoomOut: 'Riduci',
      fitTrack: 'Inquadra tutto il percorso',
      start: 'Partenza',
      finish: 'Arrivo',
    });
    expect(options.labels.lap(2)).toBe('Fine del giro 2');
    expect(options.labels.gestureCtrl).not.toBe('');
    expect(options.labels.gestureCmd).not.toBe('');
    expect(options.labels.gestureTouch).not.toBe('');
    expect(container.compareDocumentPosition(slider()) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it('ha un nome accessibile, il riepilogo del percorso e il rimando alla tabella dei giri', async () => {
    render(<RouteSection activity={lapsDetail()} />);
    const group = screen.getByRole('group', { name: 'Mappa del percorso' });
    expect(group).toHaveAccessibleDescription(`Percorso di 1,00${NBSP}km. Giri: 3, elencati nella tabella dei giri.`);
    await mapCreated();
  });

  it('senza giri il riepilogo non rimanda alla tabella', () => {
    render(<RouteSection activity={routeDetail()} />);
    expect(screen.getByRole('group', { name: 'Mappa del percorso' })).toHaveAccessibleDescription(
      `Percorso di 1,00${NBSP}km, senza giri.`,
    );
  });

  it('il cursore passa alla mappa e il punto scelto sulla mappa torna al cursore', async () => {
    render(<RouteSection activity={routeDetail()} />);
    await mapCreated();
    fireEvent.change(slider(), { target: { value: '4' } });
    expect(fakeMaps.last().cursors.at(-1)).toBe(4);
    act(() => fakeMaps.last().pick(7));
    expect(slider()).toHaveValue('7');
    expect(fakeMaps.last().cursors.at(-1)).toBe(7);
  });

  it('segue il tema', async () => {
    render(<RouteSection activity={routeDetail()} />);
    await mapCreated();
    act(() => setThemePreference('dark'));
    await waitFor(() => expect(fakeMaps.last().themes.at(-1)).toBe('dark'));
    act(() => setThemePreference('light'));
    await waitFor(() => expect(fakeMaps.last().themes.at(-1)).toBe('light'));
  });

  it('al cambio di lingua distrugge e ricrea la mappa conservando il cursore', async () => {
    render(<RouteSection activity={routeDetail()} />);
    await mapCreated();
    fireEvent.change(slider(), { target: { value: '6' } });
    await act(() => i18n.changeLanguage('en'));
    await waitFor(() => expect(fakeMaps.created).toHaveLength(2));
    expect(fakeMaps.created[0]!.destroyed).toBe(true);
    expect(fakeMaps.last().destroyed).toBe(false);
    expect(fakeMaps.last().options.language).toBe('en');
    expect(fakeMaps.last().options.labels.start).toBe('Start');
    expect(fakeMaps.last().cursors.at(-1)).toBe(6);
    expect(slider()).toHaveValue('6');
  });

  it('allo smontaggio distrugge la mappa', async () => {
    const view = render(<RouteSection activity={routeDetail()} />);
    await mapCreated();
    view.unmount();
    expect(fakeMaps.last().destroyed).toBe(true);
  });

  it.each([
    ['missing', 'it', 'Lo sfondo della mappa non è disponibile: si vede solo il percorso.'],
    ['outside', 'it', 'Il percorso esce dalla zona coperta dallo sfondo della mappa.'],
    ['missing', 'en', 'The map background is not available: only the route is shown.'],
    ['outside', 'en', 'The route leaves the area covered by the map background.'],
  ] as const)('avviso %s (%s)', async (problem, language, message) => {
    await i18n.changeLanguage(language);
    render(<RouteSection activity={routeDetail()} />);
    await mapCreated();
    expect(screen.queryByText(message)).not.toBeInTheDocument();
    act(() => fakeMaps.last().problem(problem));
    expect(screen.getByText(message)).toBeInTheDocument();
  });

  it('senza WebGL mostra un messaggio al posto della mappa e il resto resta usabile', async () => {
    fakeMaps.createError = new MapUnavailableError();
    render(<RouteSection activity={routeDetail()} />);
    expect(await screen.findByText('La mappa non è disponibile su questo dispositivo o browser.')).toBeInTheDocument();
    expect(await screen.findByRole('img', { name: 'Profilo altimetrico' })).toBeInTheDocument();
    fireEvent.change(slider(), { target: { value: '2' } });
    expect(slider()).toHaveValue('2');
  });

  it('se il chunk della mappa non arriva lo dice e offre di ricaricare', async () => {
    fakeMaps.loadError = true;
    render(<RouteSection activity={routeDetail()} />);
    expect(await screen.findByText('Non è stato possibile caricare la mappa.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Ricarica la pagina' })).toBeInTheDocument();
    expect(slider()).toBeInTheDocument();
  });

  it('non scrive nulla in console né nello storage, anche quando qualcosa fallisce', async () => {
    const spies = (['log', 'info', 'warn', 'error', 'debug'] as const).map((method) => vi.spyOn(console, method));
    const before = storedText();
    const view = render(<RouteSection activity={routeDetail()} />);
    await mapCreated();
    act(() => fakeMaps.last().problem('missing'));
    act(() => fakeMaps.last().pick(3));
    view.unmount();
    fakeMaps.createError = new Error('10.123456,20.654321');
    render(<RouteSection activity={routeDetail()} />);
    await screen.findByText('La mappa non è disponibile su questo dispositivo o browser.');
    expect(spies.flatMap((spy) => spy.mock.calls)).toEqual([]);
    expect(storedText()).toBe(before);
  });
});
