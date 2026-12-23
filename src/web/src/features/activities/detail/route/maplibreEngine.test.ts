import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { routeDetail } from '@/test/syntheticRoute';
import { MapUnavailableError, type MapCreateOptions } from './mapEngine';
import { maplibreEngine } from './maplibreEngine';
import { buildTrack } from './trackModel';

vi.unmock('@/features/activities/detail/route/maplibreEngine');

// Librerie finte: qui si prova ciò che il motore chiede loro, non il disegno (quello lo guardano gli e2e).
const fake = vi.hoisted(() => ({
  maps: [] as FakeMapInstance[],
  noWebgl: false,
  header: null as null | (() => Promise<unknown>),
  zoom: 10_000,
  centerLng: 20,
  styleDiffs: [] as unknown[],
  protocols: [] as string[],
  workerUrls: [] as string[],
}));

interface FakeMapInstance {
  options: Record<string, unknown> & { container: HTMLElement; style: Style; locale: Record<string, string> };
  style: Style;
  listeners: Record<string, ((event: unknown) => void)[]>;
  removed: boolean;
  fits: unknown[];
  emit: (type: string, event?: unknown) => void;
}
interface Style {
  sources: Record<string, unknown>;
  layers: { id: string; type: string }[];
}

vi.mock('maplibre-gl', () => {
  class Map {
    listeners: FakeMapInstance['listeners'] = {};
    removed = false;
    fits: unknown[] = [];
    style: Style;
    keyboard = { disableRotation: () => undefined };
    touchZoomRotate = { disableRotation: () => undefined };
    options: FakeMapInstance['options'];
    constructor(options: FakeMapInstance['options']) {
      if (fake.noWebgl) throw new Error('Failed to initialize WebGL');
      this.options = options;
      this.style = options.style;
      fake.maps.push(this);
    }
    on(type: string, listener: (event: unknown) => void) {
      (this.listeners[type] ??= []).push(listener);
    }
    emit(type: string, event?: unknown) {
      this.listeners[type]?.forEach((listener) => listener(event));
    }
    setStyle(style: Style, options?: { diff?: boolean }) {
      fake.styleDiffs.push(options?.diff);
      this.style = style;
    }
    addControl(control: { onAdd?: (map: Map) => HTMLElement }) {
      if (control.onAdd) this.options.container.append(control.onAdd(this));
    }
    getCenter() {
      return { lng: fake.centerLng, lat: 10 };
    }
    project([lon, lat]: [number, number]) {
      return { x: (lon - 20) * fake.zoom, y: (lat - 10) * fake.zoom };
    }
    fitBounds(...args: unknown[]) {
      this.fits.push(args);
    }
    remove() {
      this.removed = true;
      this.options.container.replaceChildren();
    }
  }
  class Marker {
    private element: HTMLElement;
    constructor({ element }: { element: HTMLElement }) {
      this.element = element;
    }
    setLngLat(position: [number, number]) {
      this.element.dataset.position = position.join(',');
      return this;
    }
    addTo(map: Map) {
      map.options.container.append(this.element);
      return this;
    }
    remove() {
      this.element.remove();
      return this;
    }
  }
  class Control {}
  return {
    Map,
    Marker,
    NavigationControl: Control,
    AttributionControl: Control,
    addProtocol: (name: string) => fake.protocols.push(name),
    setWorkerUrl: (url: string) => fake.workerUrls.push(url),
  };
});

vi.mock('pmtiles', () => ({
  Protocol: class {
    tile = () => undefined;
    add() {}
  },
  PMTiles: class {
    getHeader() {
      return fake.header!();
    }
  },
}));

const track = buildTrack(
  routeDetail(11, {
    startTime: '2026-11-18T07:30:00.000Z',
    laps: [0, 90, 180].map((offset) => ({
      startTime: new Date(Date.parse('2026-11-18T07:30:00.000Z') + offset * 1000).toISOString(),
      elapsedSeconds: offset === 180 ? 120 : 90,
      distanceMeters: 300,
    })),
  }),
)!;

const options: MapCreateOptions = {
  styleBaseUrl: '/api/maps',
  theme: 'light',
  language: 'it',
  track,
  labels: {
    map: 'Mappa',
    zoomIn: 'Più',
    zoomOut: 'Meno',
    fitTrack: 'Tutto',
    start: 'Partenza',
    finish: 'Arrivo',
    lap: (n) => `Giro ${n}`,
    gestureCtrl: 'ctrl',
    gestureCmd: 'cmd',
    gestureTouch: 'due dita',
  },
};

const world = { minLon: -180, minLat: -85, maxLon: 180, maxLat: 85 };
const create = () => {
  const container = document.createElement('div');
  const handle = maplibreEngine.create(container, options);
  return { container, handle, map: fake.maps.at(-1)! };
};
const marks = (container: HTMLElement) =>
  [...container.querySelectorAll<HTMLElement>('[data-mark]')].filter((mark) => mark.style.display !== 'none');
const names = (container: HTMLElement) => marks(container).map((mark) => mark.getAttribute('aria-label'));
const settle = () => new Promise((resolve) => setTimeout(resolve, 0));
const basemapShown = (map: FakeMapInstance) => 'protomaps' in map.style.sources;

beforeEach(() => {
  fake.centerLng = 20;
  fake.styleDiffs = [];
  fake.maps = [];
  fake.noWebgl = false;
  fake.zoom = 100_000;
  fake.header = () => Promise.resolve(world);
});

afterEach(() => document.documentElement.classList.remove('dark'));

describe('maplibreEngine', () => {
  it('imposta il worker, registra il protocollo una volta sola e inquadra la traccia senza rotazione né inclinazione', () => {
    const { map } = create();
    create();
    expect(fake.protocols).toEqual(['pmtiles']);
    expect(fake.workerUrls.length).toBeGreaterThanOrEqual(1);
    expect(map.options).toMatchObject({
      cooperativeGestures: true,
      dragRotate: false,
      pitchWithRotate: false,
      touchPitch: false,
      maxPitch: 0,
      keyboard: true,
      attributionControl: false,
    });
    expect(map.options.bounds).toBeDefined();
    // A destra ci sono i controlli (44 px sul telefono): l'inquadratura lascia posto a segni ed etichette.
    expect(map.options.fitBoundsOptions).toMatchObject({ padding: { top: 48, bottom: 48, left: 48, right: 88 } });
    expect(map.options.locale).toMatchObject({
      'Map.Title': 'Mappa',
      'NavigationControl.ZoomIn': 'Più',
      'NavigationControl.ZoomOut': 'Meno',
      'CooperativeGesturesHandler.WindowsHelpText': 'ctrl',
      'CooperativeGesturesHandler.MacHelpText': 'cmd',
      'CooperativeGesturesHandler.MobileHelpText': 'due dita',
    });
  });

  it('partenza, arrivo e giri sono Marker DOM presenti anche senza alcun file della mappa', async () => {
    fake.header = () => Promise.reject(new Error('404'));
    const { container, handle, map } = create();
    const problems: string[] = [];
    handle.onBasemapProblem((problem) => problems.push(problem));
    await settle();
    expect(problems).toEqual(['missing']);
    expect(basemapShown(map)).toBe(false);
    expect(names(container)).toEqual(['Partenza', 'Arrivo', 'Giro 1', 'Giro 2']);
    expect(map.style.layers.some((layer) => layer.type === 'symbol')).toBe(false);
  });

  it('partenza e arrivo hanno forme diverse ed etichette visibili', () => {
    const { container } = create();
    const [start, finish] = marks(container);
    expect(start!.dataset.mark).toBe('start');
    expect(finish!.dataset.mark).toBe('finish');
    expect(start!.textContent).toBe('Partenza');
    expect(finish!.textContent).toBe('Arrivo');
    expect(start!.firstElementChild!.className).toContain('rounded-full');
    expect(finish!.firstElementChild!.className).not.toContain('rounded-full');
  });

  it('il terzo giro finisce sull\'arrivo: non si ripete; i segni fitti si diradano a ogni fine zoom', () => {
    const { container, map } = create();
    expect(names(container)).not.toContain('Giro 3');
    fake.zoom = 100;
    map.emit('zoomend');
    expect(names(container)).toEqual(['Partenza', 'Arrivo']);
    fake.zoom = 100_000;
    map.emit('zoomend');
    expect(names(container)).toEqual(['Partenza', 'Arrivo', 'Giro 1', 'Giro 2']);
  });

  it('con lo sfondo leggibile lo aggiunge, senza avvisi; il tema lo ridisegna', async () => {
    const { handle, map } = create();
    const problems: string[] = [];
    handle.onBasemapProblem((problem) => problems.push(problem));
    await settle();
    expect(basemapShown(map)).toBe(true);
    expect(problems).toEqual([]);
    const light = JSON.stringify(map.style);
    handle.setTheme('dark');
    expect(basemapShown(map)).toBe(true);
    expect(JSON.stringify(map.style)).not.toBe(light);
  });

  it('percorso fuori dai limiti: avviso «outside», anche se ci si iscrive dopo', async () => {
    fake.header = () => Promise.resolve({ minLon: 0, minLat: 0, maxLon: 1, maxLat: 1 });
    const { handle, map } = create();
    await settle();
    const problems: string[] = [];
    handle.onBasemapProblem((problem) => problems.push(problem));
    expect(problems).toEqual(['outside']);
    expect(basemapShown(map)).toBe(true);
  });

  it('un clic entro 24 px dalla traccia sceglie il punto più vicino', () => {
    const { handle, map } = create();
    const picked: number[] = [];
    handle.onPick((index) => picked.push(index));
    const at = map as unknown as { project: (p: [number, number]) => { x: number; y: number } };
    const target = at.project([track.points[4]!.lon, track.points[4]!.lat]);
    map.emit('click', { point: { x: target.x + 20, y: target.y } });
    map.emit('click', { point: { x: target.x + 30, y: target.y } });
    expect(picked).toEqual([4]);
  });

  it('oltre l\'antimeridiano il clic sceglie il punto anche con il centro riportato entro ±180', () => {
    const across = buildTrack(
      routeDetail(4, {
        stream: { ...routeDetail(4).stream, latitude: [10, 10, 10, 10], longitude: [179.999, -179.999, -179.997, -179.995] },
      }),
    )!;
    const handle = maplibreEngine.create(document.createElement('div'), { ...options, track: across });
    const map = fake.maps.at(-1)!;
    fake.centerLng = -179.997;
    const picked: number[] = [];
    handle.onPick((index) => picked.push(index));
    // Sullo schermo il punto 2 sta alla longitudine riportata vicino al centro (-179.997), non a 180.003.
    map.emit('click', { point: { x: (-179.997 - 20) * fake.zoom, y: 0 } });
    expect(picked).toEqual([2]);
  });

  it('cambia stile senza confronto: nessun avviso di MapLibre se il primo non è ancora caricato', async () => {
    const { handle } = create();
    await settle();
    handle.setTheme('dark');
    expect(fake.styleDiffs).toEqual([false, false]);
  });

  it('il cursore è un Marker che si sposta e sparisce', () => {
    const { container, handle } = create();
    const cursor = () => container.querySelector<HTMLElement>('[data-mark="cursor"]');
    expect(cursor()).toBeNull();
    handle.setCursor(5);
    expect(cursor()!.dataset.position).toBe(`${track.points[5]!.lon},${track.points[5]!.lat}`);
    handle.setCursor(null);
    expect(cursor()).toBeNull();
  });

  it('«inquadra tutto» è un bottone con nome che ripete l\'inquadratura', () => {
    const { container, map } = create();
    container.querySelector<HTMLButtonElement>('button[aria-label="Tutto"]')!.click();
    expect(map.fits).toHaveLength(1);
  });

  it('gli errori della libreria non si stampano', () => {
    const spies = (['log', 'info', 'warn', 'error', 'debug'] as const).map((method) => vi.spyOn(console, method));
    const { map } = create();
    expect(map.listeners.error).toHaveLength(1);
    map.emit('error', { error: new Error('tile 14/9000/7000') });
    expect(spies.flatMap((spy) => spy.mock.calls)).toEqual([]);
  });

  it('senza WebGL lancia MapUnavailableError', () => {
    fake.noWebgl = true;
    expect(() => create()).toThrow(MapUnavailableError);
  });

  it('destroy rimuove la mappa e uno sfondo che arriva dopo non la tocca', async () => {
    const { handle, map } = create();
    handle.destroy();
    await settle();
    expect(map.removed).toBe(true);
    expect(basemapShown(map)).toBe(false);
  });
});
