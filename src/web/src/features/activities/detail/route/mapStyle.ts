// Stile della mappa e geometria della traccia: funzioni pure. Gli strati di Protomaps li passa chi importa la libreria.
import type { LayerSpecification, StyleSpecification } from 'maplibre-gl';
import type { ResolvedTheme } from '@/shared/lib/theme';
import type { Track } from './trackModel';

/** Colori della mappa: MapLibre non legge le variabili CSS. La traccia è di tinta unica (DEC-003) con un bordo di contrasto. */
const COLORS = {
  light: { background: '#e9e9ec', route: '#c2410c', casing: '#ffffff' },
  dark: { background: '#1d1d21', route: '#fb923c', casing: '#0b0b0d' },
} as const;

export interface GeoBounds {
  minLon: number;
  minLat: number;
  maxLon: number;
  maxLat: number;
}

/** La base resa assoluta rispetto alla pagina (MapLibre e il suo worker la vogliono così), senza barra finale. */
export function absoluteBase(base: string, pageUrl: string): string {
  return new URL(base, pageUrl).href.replace(/\/+$/, '');
}

export function basemapUrl(base: string): string {
  return `${base}/basemap.pmtiles`;
}

function routeData(track: Track) {
  return {
    type: 'Feature' as const,
    properties: {},
    geometry: {
      type: 'MultiLineString' as const,
      // Una linea ha almeno due punti: un segmento di un punto solo non si disegna.
      coordinates: track.segments
        .filter(([start, end]) => end > start)
        .map(([start, end]) => track.points.slice(start, end + 1).map((point) => [point.lon, point.lat])),
    },
  };
}

interface StyleOptions {
  /** Base assoluta (`absoluteBase`): ogni indirizzo dello stile sta sotto di essa. */
  base: string;
  theme: ResolvedTheme;
  track: Track;
  /** Strati dello sfondo sulla sorgente `protomaps`, o `null` se non si può leggere: restano fondo neutro e traccia. */
  basemap: LayerSpecification[] | null;
}

export function buildStyle({ base, theme, track, basemap }: StyleOptions): StyleSpecification {
  const colors = COLORS[theme];
  const line = (id: string, color: string, width: number): LayerSpecification => ({
    id,
    type: 'line',
    source: 'route',
    layout: { 'line-cap': 'round', 'line-join': 'round' },
    paint: { 'line-color': color, 'line-width': width },
  });
  return {
    version: 8,
    ...(basemap ? { glyphs: `${base}/fonts/{fontstack}/{range}.pbf`, sprite: `${base}/sprites/v4/${theme}` } : {}),
    sources: {
      ...(basemap ? { protomaps: { type: 'vector' as const, url: `pmtiles://${basemapUrl(base)}` } } : {}),
      route: { type: 'geojson', data: routeData(track) },
    },
    layers: [
      { id: 'neutral', type: 'background', paint: { 'background-color': colors.background } },
      ...(basemap ?? []),
      line('route-casing', colors.casing, 7),
      line('route-line', colors.route, 4),
    ],
  };
}

/** `[[ovest, sud], [est, nord]]`; le longitudini restano srotolate, così un percorso sull'antimeridiano non gira il mondo. */
export function trackBounds(track: Track): [[number, number], [number, number]] {
  let west = Infinity;
  let south = Infinity;
  let east = -Infinity;
  let north = -Infinity;
  for (const { lat, lon } of track.points) {
    west = Math.min(west, lon);
    south = Math.min(south, lat);
    east = Math.max(east, lon);
    north = Math.max(north, lat);
  }
  return [
    [west, south],
    [east, north],
  ];
}

/** `false` se anche un solo punto cade fuori dal riquadro dello sfondo. */
export function isRouteCovered(track: Track, bounds: GeoBounds): boolean {
  return track.points.every(({ lat, lon }) => {
    const wrapped = ((((lon + 180) % 360) + 360) % 360) - 180;
    return lat >= bounds.minLat && lat <= bounds.maxLat && wrapped >= bounds.minLon && wrapped <= bounds.maxLon;
  });
}
