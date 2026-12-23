import { layers, namedFlavor } from '@protomaps/basemaps';
import { describe, expect, it } from 'vitest';
import { routeDetail } from '@/test/syntheticRoute';
import { absoluteBase, buildStyle, isRouteCovered, trackBounds } from './mapStyle';
import { buildTrack, type Track } from './trackModel';

const track = buildTrack(routeDetail())!;
const BASE = 'http://app.example.test/api/maps';
const basemap = () => layers('protomaps', namedFlavor('light'), { lang: 'it' });
const point = (lon: number, lat: number) => ({ lat, lon, distance: 0, time: 0, altitude: null });

/** Ogni stringa dello stile che sembra un indirizzo. */
function urls(value: unknown): string[] {
  if (typeof value === 'string') return /:\/\//.test(value) ? [value] : [];
  if (value && typeof value === 'object') return Object.values(value).flatMap(urls);
  return [];
}

describe('absoluteBase', () => {
  it('il percorso predefinito diventa della stessa origine, senza barra finale', () => {
    expect(absoluteBase('/api/maps/', 'http://app.example.test/activities/1')).toBe(BASE);
  });

  it('un indirizzo assoluto resta quello', () => {
    expect(absoluteBase('https://maps.example.test/x', 'http://app.example.test/')).toBe('https://maps.example.test/x');
  });
});

describe('buildStyle', () => {
  it('con lo sfondo: tile, glyphs e sprite tutti sotto la base, nessun dominio terzo', () => {
    const style = buildStyle({ base: BASE, theme: 'dark', track, basemap: basemap() });
    expect(style.glyphs).toBe(`${BASE}/fonts/{fontstack}/{range}.pbf`);
    expect(style.sprite).toBe(`${BASE}/sprites/v4/dark`);
    expect(style.sources.protomaps).toEqual({ type: 'vector', url: `pmtiles://${BASE}/basemap.pmtiles` });
    expect(urls(style).length).toBeGreaterThanOrEqual(3);
    for (const url of urls(style)) expect(url.replace('pmtiles://', '').startsWith(`${BASE}/`)).toBe(true);
    expect(style.layers.length).toBeGreaterThan(basemap().length);
    expect(style.layers.slice(-2).map((layer) => layer.id)).toEqual(['route-casing', 'route-line']);
  });

  it('senza sfondo: solo fondo neutro e traccia; nessun indirizzo, glyphs, sprite o strato di testo', () => {
    const style = buildStyle({ base: BASE, theme: 'light', track, basemap: null });
    expect(style.glyphs).toBeUndefined();
    expect(style.sprite).toBeUndefined();
    expect(Object.keys(style.sources)).toEqual(['route']);
    expect(urls(style)).toEqual([]);
    expect(style.layers.map((layer) => layer.type)).toEqual(['background', 'line', 'line']);
  });

  it('la traccia ha una linea per segmento e salta i segmenti di un solo punto', () => {
    const split: Track = { ...track, segments: [[0, 2], [3, 3], [4, 10]] };
    const source = buildStyle({ base: BASE, theme: 'light', track: split, basemap: null }).sources.route as unknown as {
      data: { geometry: { type: string; coordinates: number[][] } };
    };
    expect(source.data.geometry.type).toBe('MultiLineString');
    const lines = source.data.geometry.coordinates as unknown as number[][][];
    expect(lines.map((line) => line.length)).toEqual([3, 7]);
    expect(lines[0]![0]).toEqual([track.points[0]!.lon, track.points[0]!.lat]);
  });

  it('chiaro e scuro hanno colori diversi per fondo e traccia', () => {
    const paint = (theme: 'light' | 'dark') =>
      JSON.stringify(buildStyle({ base: BASE, theme, track, basemap: null }).layers.map((layer) => ('paint' in layer ? layer.paint : null)));
    expect(paint('light')).not.toBe(paint('dark'));
  });
});

describe('copertura', () => {
  const bounds = { minLon: 20, minLat: 10, maxLon: 21, maxLat: 11 };

  it('riquadro della traccia', () => {
    expect(trackBounds(track)).toEqual([
      [track.points[0]!.lon, track.points[0]!.lat],
      [track.points[10]!.lon, track.points[10]!.lat],
    ]);
  });

  it('dentro il riquadro dello sfondo, fuori anche solo in parte', () => {
    expect(isRouteCovered(track, bounds)).toBe(true);
    expect(isRouteCovered({ ...track, points: [...track.points, point(21.5, 10.5)] }, bounds)).toBe(false);
    expect(isRouteCovered({ ...track, points: [...track.points, point(20.5, 9)] }, bounds)).toBe(false);
  });

  it('le longitudini srotolate oltre 180 si riportano nel giro', () => {
    const east = { ...track, points: [point(179.5, 1), point(180.5, 1)] };
    expect(isRouteCovered(east, { minLon: -180, minLat: 0, maxLon: 180, maxLat: 2 })).toBe(true);
    expect(isRouteCovered(east, { minLon: 179, minLat: 0, maxLon: 180, maxLat: 2 })).toBe(false);
  });
});
