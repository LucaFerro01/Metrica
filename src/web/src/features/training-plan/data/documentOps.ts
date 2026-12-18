import type { SingleSport, WorkoutDocument, WorkoutNode, WorkoutSegment } from './workoutDocument';
import { LIMITS } from './workoutDocument';

// Operazioni immutabili sull'albero degli step. Un nodo si indica con un percorso di indici: tutti tranne l'ultimo scendono in un blocco
// ripetuto (`children`). Nel multisport si indica anche il segmento (`segment`), che ha la sua lista di nodi.

export type NodePath = readonly number[];

type NodeList = WorkoutNode[];

function mapList(nodes: NodeList, parent: NodePath, change: (list: NodeList) => NodeList): NodeList {
  const [head, ...rest] = parent;
  if (head === undefined) return change(nodes);
  return nodes.map((node, index) => (index === head && node.type === 'repeat' ? { ...node, children: mapList(node.children, rest, change) } : node));
}

export function getNode(nodes: NodeList, path: NodePath): WorkoutNode | undefined {
  const [head, ...rest] = path;
  const node = head === undefined ? undefined : nodes[head];
  if (!node || rest.length === 0) return node;
  return node.type === 'repeat' ? getNode(node.children, rest) : undefined;
}

export function updateNode(nodes: NodeList, path: NodePath, change: (node: WorkoutNode) => WorkoutNode): NodeList {
  const parent = path.slice(0, -1);
  const index = path.at(-1);
  return mapList(nodes, parent, (list) => list.map((node, i) => (i === index ? change(node) : node)));
}

export function appendNode(nodes: NodeList, parent: NodePath, node: WorkoutNode): NodeList {
  return mapList(nodes, parent, (list) => [...list, node]);
}

export function removeNode(nodes: NodeList, path: NodePath): NodeList {
  const index = path.at(-1);
  return mapList(nodes, path.slice(0, -1), (list) => list.filter((_, i) => i !== index));
}

/** Sposta un nodo di una posizione (`-1` su, `+1` giù) restando nella sua lista; ai bordi non cambia nulla. */
export function moveNode(nodes: NodeList, path: NodePath, delta: -1 | 1): NodeList {
  const index = path.at(-1);
  if (index === undefined) return nodes;
  return mapList(nodes, path.slice(0, -1), (list) => swap(list, index, index + delta));
}

export function swap<T>(list: readonly T[], from: number, to: number): T[] {
  if (to < 0 || to >= list.length || from < 0 || from >= list.length) return [...list];
  const copy = [...list];
  const moved = copy[from] as T;
  copy[from] = copy[to] as T;
  copy[to] = moved;
  return copy;
}

/** Quanti blocchi ripetuti contengono la lista indicata dal percorso del genitore (la lista radice ne ha 0). */
export function repeatLevel(parent: NodePath): number {
  return parent.length;
}

export const canNestRepeat = (parent: NodePath): boolean => repeatLevel(parent) < LIMITS.maxRepeatLevels;

// ---------------------------------------------------------------- Documento

/** Nodi radice: quelli del documento o, nel multisport, quelli del segmento di sport `segment`. */
export function rootNodes(document: WorkoutDocument, segment?: number): NodeList {
  if (segment === undefined) return document.nodes ?? [];
  const found = document.segments?.[segment];
  return found?.type === 'sport' ? found.nodes : [];
}

export function withRootNodes(document: WorkoutDocument, segment: number | undefined, nodes: NodeList): WorkoutDocument {
  if (segment === undefined) return { ...document, nodes };
  return { ...document, segments: (document.segments ?? []).map((item, index) => (index === segment && item.type === 'sport' ? { ...item, nodes } : item)) };
}

export function editNodes(document: WorkoutDocument, segment: number | undefined, change: (nodes: NodeList) => NodeList): WorkoutDocument {
  return withRootNodes(document, segment, change(rootNodes(document, segment)));
}

export function editSegments(document: WorkoutDocument, change: (segments: WorkoutSegment[]) => WorkoutSegment[]): WorkoutDocument {
  return { ...document, segments: change(document.segments ?? []) };
}

/** Sport con cui valutare le unità e le grandezze ammesse di un nodo: quello del documento o del segmento. */
export function sportOf(document: WorkoutDocument, segment: number | undefined): SingleSport {
  if (segment !== undefined) {
    const found = document.segments?.[segment];
    return found?.type === 'sport' ? found.sport : 'run';
  }
  return document.sport === 'multisport' ? 'run' : document.sport;
}

// ---------------------------------------------------------------- Percorsi dei campi (come li scrive il servizio)

/** Percorso di un nodo nel documento come lo scrive il Core (`nodes[2].children[0]`, `segments[1].nodes[0]`): lo stesso delle risposte risolte. */
export function corePath(segment: number | undefined, path: NodePath): string {
  const base = segment === undefined ? 'nodes' : `segments[${segment}].nodes`;
  return path.reduce<string>((text, index, k) => (k === 0 ? `${text}[${index}]` : `${text}.children[${index}]`), base);
}

/** Come `corePath` ma per un errore di un template: il servizio antepone `document.` ai percorsi del documento. */
export function fieldPath(segment: number | undefined, path: NodePath): string {
  return `document.${corePath(segment, path)}`;
}

/** Percorso (nello stesso formato) della lista dei nodi radice, per gli errori di lista vuota. */
export function rootFieldPath(segment: number | undefined): string {
  return segment === undefined ? 'document.nodes' : `document.segments[${segment}].nodes`;
}
