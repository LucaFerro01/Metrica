// Motore di mappa finto: jsdom non ha WebGL. `setup.ts` lo mette al posto di `route/maplibreEngine` in tutti i test.
import type { MapCreateOptions, MapEngine, MapHandle } from './mapEngine';

export interface FakeMap {
  container: HTMLElement;
  options: MapCreateOptions;
  cursors: (number | null)[];
  themes: string[];
  destroyed: boolean;
  pick: (index: number) => void;
  problem: (problem: 'missing' | 'outside') => void;
}

export const fakeMaps = {
  /** Quante volte il codice dell'app ha chiesto il motore (cioè ha importato il modulo). */
  requests: 0,
  created: [] as FakeMap[],
  /** Errore lanciato da `create` (es. WebGL assente). */
  createError: null as Error | null,
  /** Simula il chunk del motore che non arriva. */
  loadError: false,
  reset() {
    this.requests = 0;
    this.created = [];
    this.createError = null;
    this.loadError = false;
  },
  last(): FakeMap {
    const map = this.created.at(-1);
    if (!map) throw new Error('nessuna mappa creata');
    return map;
  },
};

const engine: MapEngine = {
  create(container, options) {
    if (fakeMaps.createError) throw fakeMaps.createError;
    let onPick: (index: number) => void = () => undefined;
    let onProblem: (problem: 'missing' | 'outside') => void = () => undefined;
    const map: FakeMap = {
      container,
      options,
      cursors: [],
      themes: [],
      destroyed: false,
      pick: (index) => onPick(index),
      problem: (problem) => onProblem(problem),
    };
    fakeMaps.created.push(map);
    const handle: MapHandle = {
      setCursor: (index) => void map.cursors.push(index),
      setTheme: (theme) => void map.themes.push(theme),
      fitTrack: () => undefined,
      onPick: (callback) => {
        onPick = callback;
      },
      onBasemapProblem: (callback) => {
        onProblem = callback;
      },
      destroy: () => {
        map.destroyed = true;
      },
    };
    return handle;
  },
};

export const fakeMapEngineModule = {
  get maplibreEngine(): MapEngine {
    fakeMaps.requests += 1;
    if (fakeMaps.loadError) throw new Error('chunk non caricato');
    return engine;
  },
};
