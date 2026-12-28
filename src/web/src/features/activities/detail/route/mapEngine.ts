// Contratto tra `RouteMap` e la libreria di mappe: qui nessuna libreria, così i test possono usare un motore finto.
import type { Language } from '@/shared/i18n';
import type { ResolvedTheme } from '@/shared/lib/theme';
import type { Track } from './trackModel';

/** Testi già tradotti mostrati dentro la mappa. */
export interface MapLabels {
  map: string;
  zoomIn: string;
  zoomOut: string;
  fitTrack: string;
  start: string;
  finish: string;
  lap: (lap: number) => string;
  gestureCtrl: string;
  gestureCmd: string;
  gestureTouch: string;
}

/** `missing`: sfondo assente o illeggibile; `outside`: il percorso esce dalla zona coperta. */
export type BasemapProblem = 'missing' | 'outside';

export interface MapCreateOptions {
  /** Base dei file della mappa (`VITE_MAPS_BASE_URL`), relativa alla pagina o assoluta. */
  styleBaseUrl: string;
  theme: ResolvedTheme;
  language: Language;
  labels: MapLabels;
  track: Track;
}

export interface MapHandle {
  setCursor(index: number | null): void;
  setTheme(theme: ResolvedTheme): void;
  fitTrack(): void;
  /** Un punto della traccia scelto con clic o tocco. */
  onPick(callback: (index: number) => void): void;
  onBasemapProblem(callback: (problem: BasemapProblem) => void): void;
  destroy(): void;
}

export interface MapEngine {
  /** Lancia `MapUnavailableError` se la mappa non si può disegnare (WebGL assente). */
  create(container: HTMLElement, options: MapCreateOptions): MapHandle;
}

export class MapUnavailableError extends Error {
  constructor() {
    super('map-unavailable');
    this.name = 'MapUnavailableError';
  }
}
