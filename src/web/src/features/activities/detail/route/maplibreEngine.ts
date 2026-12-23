// Unico file che importa le librerie di mappe: `RouteMap` lo carica con `import()` solo se c'è un percorso.
// Partenza, arrivo, giri e cursore sono Marker DOM: senza i file della mappa non ci sono glyphs né sprite.
import { layers, namedFlavor } from '@protomaps/basemaps';
import { AttributionControl, Map as MapLibreMap, Marker, NavigationControl, addProtocol, setWorkerUrl, type IControl } from 'maplibre-gl';
import 'maplibre-gl/dist/maplibre-gl.css';
import workerUrl from 'maplibre-gl/dist/maplibre-gl-worker.mjs?worker&url';
import { PMTiles, Protocol } from 'pmtiles';
import { MapUnavailableError, type BasemapProblem, type MapCreateOptions, type MapEngine, type MapHandle } from './mapEngine';
import { absoluteBase, basemapUrl, buildStyle, isRouteCovered, trackBounds } from './mapStyle';
import './routeMap.css';
import { nearestIndex, thinMarkers, type TrackPoint } from './trackModel';

const ATTRIBUTION = '© OpenStreetMap, Protomaps';
const PICK_RADIUS_PX = 24;
/** Distanza minima tra due segni di giro, e da partenza e arrivo. */
const MARK_SPACING_PX = 28;
// A destra stanno i controlli: senza più margine coprirebbero segni ed etichette sul telefono.
const FIT = { padding: { top: 48, bottom: 48, left: 48, right: 88 }, maxZoom: 16 };

let protocol: Protocol | null = null;

/** Worker e protocollo `pmtiles` sono globali di MapLibre: una volta per pagina. */
function setup(): Protocol {
  if (!protocol) {
    setWorkerUrl(workerUrl);
    protocol = new Protocol();
    addProtocol('pmtiles', protocol.tile);
  }
  return protocol;
}

function element(className: string, text = ''): HTMLSpanElement {
  const node = document.createElement('span');
  node.className = className;
  node.textContent = text;
  return node;
}

function mark(kind: string, name: string | null, className: string, ...children: HTMLElement[]): HTMLDivElement {
  const node = document.createElement('div');
  node.dataset.mark = kind;
  node.className = className;
  if (name === null) node.setAttribute('aria-hidden', 'true');
  else {
    node.setAttribute('role', 'img');
    node.setAttribute('aria-label', name);
  }
  node.append(...children);
  return node;
}

const LABEL = 'absolute left-1/2 -translate-x-1/2 rounded bg-surface px-1 text-xs font-semibold whitespace-nowrap text-foreground shadow';

// Forme diverse (cerchio dentro, quadrato fuori) ed etichette sopra e sotto: si riconoscono anche se coincidono.
const startMark = (name: string) =>
  mark('start', name, 'z-10', element('block size-3.5 rounded-full border-2 border-surface bg-foreground'), element(`${LABEL} bottom-full mb-1`, name));
const finishMark = (name: string) =>
  mark('finish', name, '', element('block size-6 border-4 border-foreground ring-2 ring-surface'), element(`${LABEL} top-full mt-1`, name));
const lapMark = (lap: number, name: string) =>
  mark(
    'lap',
    name,
    'flex size-6 items-center justify-center rounded-full border-2 border-foreground bg-surface text-xs font-semibold text-foreground',
    element('', String(lap)),
  );
const cursorMark = () => mark('cursor', null, 'z-20 size-5 rounded-full border-4 border-surface bg-accent ring-2 ring-foreground');

/** Bottone «inquadra tutto», nello stesso stile dei controlli di MapLibre. */
function fitControl(name: string, fit: () => void): IControl {
  const box = document.createElement('div');
  box.className = 'maplibregl-ctrl maplibregl-ctrl-group';
  const button = document.createElement('button');
  button.type = 'button';
  button.className = 'route-map-fit';
  button.setAttribute('aria-label', name);
  button.title = name;
  button.addEventListener('click', fit);
  box.append(button);
  return { onAdd: () => box, onRemove: () => box.remove() };
}

function create(container: HTMLElement, { styleBaseUrl, theme, language, labels, track }: MapCreateOptions): MapHandle {
  const pmtiles = setup();
  const base = absoluteBase(styleBaseUrl, window.location.href);
  const bounds = trackBounds(track);
  let currentTheme = theme;
  let hasBasemap = false;
  let destroyed = false;
  const style = () =>
    buildStyle({
      base,
      theme: currentTheme,
      track,
      basemap: hasBasemap ? layers('protomaps', namedFlavor(currentTheme), { lang: language }) : null,
    });

  let map: MapLibreMap;
  try {
    map = new MapLibreMap({
      container,
      style: style(),
      bounds,
      fitBoundsOptions: FIT,
      attributionControl: false,
      cooperativeGestures: true,
      keyboard: true,
      dragRotate: false,
      pitchWithRotate: false,
      touchPitch: false,
      maxPitch: 0,
      locale: {
        'Map.Title': labels.map,
        'NavigationControl.ZoomIn': labels.zoomIn,
        'NavigationControl.ZoomOut': labels.zoomOut,
        'CooperativeGesturesHandler.WindowsHelpText': labels.gestureCtrl,
        'CooperativeGesturesHandler.MacHelpText': labels.gestureCmd,
        'CooperativeGesturesHandler.MobileHelpText': labels.gestureTouch,
      },
    });
  } catch {
    throw new MapUnavailableError();
  }
  // Senza un ascoltatore MapLibre stampa gli errori, e gli indirizzi dei tile contengono z/x/y (REQ-017).
  map.on('error', () => undefined);
  map.keyboard.disableRotation();
  map.touchZoomRotate.disableRotation();

  const fitTrack = () => void map.fitBounds(bounds, FIT);
  map.addControl(new NavigationControl({ showCompass: false }), 'top-right');
  map.addControl(fitControl(labels.fitTrack, fitTrack), 'top-right');
  map.addControl(new AttributionControl({ compact: false, customAttribution: ATTRIBUTION }), 'bottom-right');

  const position = ({ lon, lat }: TrackPoint): [number, number] => [lon, lat];
  // `project` non riporta le longitudini srotolate (oltre ±180) vicino al centro della vista, che MapLibre tiene entro ±180.
  const project = ({ lon, lat }: TrackPoint) => map.project([lon + 360 * Math.round((map.getCenter().lng - lon) / 360), lat]);
  const addMark = (node: HTMLElement, point: TrackPoint) => new Marker({ element: node }).setLngLat(position(point)).addTo(map);

  const first = track.points[0]!;
  const last = track.points.at(-1)!;
  // L'ordine nel DOM è quello di lettura: partenza, arrivo, giri. La sovrapposizione la decidono le classi `z-*`.
  addMark(startMark(labels.start), first);
  addMark(finishMark(labels.finish), last);
  const laps = track.lapEnds.map(({ lap, index }) => {
    const node = lapMark(lap, labels.lap(lap));
    addMark(node, track.points[index]!);
    return { node, point: track.points[index]! };
  });

  const thinLaps = () => {
    const screen = (point: TrackPoint, node?: HTMLElement) => {
      const { x, y } = project(point);
      return { x, y, node };
    };
    const candidates = laps.map((lap) => screen(lap.point, lap.node));
    const shown = new Set(thinMarkers([screen(first), screen(last)], candidates, MARK_SPACING_PX));
    for (const candidate of candidates) candidate.node!.style.display = shown.has(candidate) ? '' : 'none';
  };
  thinLaps();
  map.on('zoomend', thinLaps);
  map.on('resize', thinLaps);

  let pick: (index: number) => void = () => undefined;
  map.on('click', (event) => {
    const index = nearestIndex(track.points.map(project), event.point, PICK_RADIUS_PX);
    if (index !== null) pick(index);
  });

  let cursor: Marker | null = null;
  let problem: BasemapProblem | null = null;
  let report: (problem: BasemapProblem) => void = () => undefined;
  const fail = (value: BasemapProblem) => {
    problem = value;
    report(value);
  };

  // Lo sfondo si aggiunge solo se l'intestazione si legge: nel frattempo la traccia è già sul fondo neutro.
  const archive = new PMTiles(basemapUrl(base));
  pmtiles.add(archive);
  archive.getHeader().then(
    (header) => {
      if (destroyed) return;
      hasBasemap = true;
      map.setStyle(style(), { diff: false });
      if (!isRouteCovered(track, header)) fail('outside');
    },
    () => {
      if (!destroyed) fail('missing');
    },
  );

  return {
    setCursor(index) {
      const point = index === null ? undefined : track.points[index];
      if (!point) {
        cursor?.remove();
        cursor = null;
      } else if (cursor) cursor.setLngLat(position(point));
      else cursor = addMark(cursorMark(), point);
    },
    setTheme(next) {
      if (next === currentTheme) return;
      currentTheme = next;
      map.setStyle(style(), { diff: false });
    },
    fitTrack,
    onPick(callback) {
      pick = callback;
    },
    onBasemapProblem(callback) {
      report = callback;
      if (problem) callback(problem);
    },
    destroy() {
      destroyed = true;
      map.remove();
    },
  };
}

export const maplibreEngine: MapEngine = { create };
