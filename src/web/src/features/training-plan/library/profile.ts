import { corePath } from '../data/documentOps';
import type { TemplateDetail } from '../data/trainingPlanApi';
import type { WorkoutDocument, WorkoutNode } from '../data/workoutDocument';

// Profilo di intensità per l'anteprima: la sequenza degli step con le ripetizioni espanse, ciascuno con la sua durata e il suo fattore
// di intensità (1 = soglia) come li ha risolti il servizio. Uno step senza durata nota non si disegna (ha larghezza zero) e uno senza
// intensità lascia un vuoto: il grafico non inventa valori, e la tabella equivalente li riporta tutti.

type ResolvedStep = TemplateDetail['resolved']['segments'][number]['steps'][number];

export interface ProfilePoint {
  /** Minuti dall'inizio. */
  t: number;
  /** Fattore di intensità (1 = soglia), `null` se non disponibile (un vuoto nel grafico). */
  v: number | null;
}

export interface Profile {
  points: ProfilePoint[];
  /** Step senza durata nota, non disegnati. */
  hiddenSteps: number;
  /** Step disegnati con intensità non disponibile (vuoti). */
  gapSteps: number;
  /** Ripetizioni non espanse (troppi step): ogni blocco compare una volta sola. */
  collapsed: boolean;
  hasIntensity: boolean;
}

/** Oltre questo numero di step espansi il grafico mostra ogni blocco una volta sola. */
export const MAX_EXPANDED_STEPS = 600;

function expandedCount(nodes: readonly WorkoutNode[]): number {
  return nodes.reduce((total, node) => total + (node.type === 'step' ? 1 : node.repetitions * expandedCount(node.children)), 0);
}

export function buildProfile(document: WorkoutDocument, resolved: TemplateDetail['resolved']): Profile {
  const steps = new Map<string, ResolvedStep>();
  for (const segment of resolved.segments) for (const step of segment.steps) steps.set(step.path, step);

  const lists: { path: string; nodes: readonly WorkoutNode[] | undefined; transition?: number }[] =
    document.sport === 'multisport'
      ? (document.segments ?? []).map((segment, index) =>
          segment.type === 'sport'
            ? { path: corePath(index, []), nodes: segment.nodes }
            : { path: `segments[${index}]`, nodes: undefined, transition: segment.durationSeconds },
        )
      : [{ path: 'nodes', nodes: document.nodes }];

  const total = lists.reduce((sum, list) => sum + (list.nodes ? expandedCount(list.nodes) : 0), 0);
  const collapsed = total > MAX_EXPANDED_STEPS;
  const points: ProfilePoint[] = [];
  let clock = 0;
  let hiddenSteps = 0;
  let gapSteps = 0;
  let hasIntensity = false;

  const emit = (seconds: number, intensity: number | null) => {
    points.push({ t: clock / 60, v: intensity }, { t: (clock + seconds) / 60, v: intensity });
    clock += seconds;
    if (intensity === null) gapSteps += 1;
    else hasIntensity = true;
  };

  const walk = (nodes: readonly WorkoutNode[], path: string) => {
    nodes.forEach((node, index) => {
      const here = `${path}[${index}]`;
      if (node.type === 'step') {
        const step = steps.get(here);
        const seconds = step?.durationSeconds;
        if (seconds === null || seconds === undefined || !(seconds > 0)) hiddenSteps += 1;
        else emit(seconds, step?.load?.intensityFactor ?? null);
        return;
      }
      const repetitions = collapsed ? 1 : node.repetitions;
      for (let repetition = 0; repetition < repetitions; repetition += 1) walk(node.children, `${here}.children`);
    });
  };

  for (const list of lists) {
    if (list.transition !== undefined) {
      if (list.transition > 0) emit(list.transition, null);
    } else if (list.nodes) walk(list.nodes, list.path);
  }
  return { points, hiddenSteps, gapSteps, collapsed, hasIntensity };
}
