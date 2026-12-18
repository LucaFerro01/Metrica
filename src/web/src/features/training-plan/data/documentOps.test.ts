import { describe, expect, it } from 'vitest';
import { RIDE_DOCUMENT, RUN_DOCUMENT } from '../testing/workoutSamples';
import { appendNode, canNestRepeat, corePath, fieldPath, getNode, moveNode, removeNode, rootFieldPath, updateNode } from './documentOps';
import type { WorkoutNode } from './workoutDocument';

const nodes = RUN_DOCUMENT.nodes as WorkoutNode[];

describe('operazioni sull\'albero degli step', () => {
  it('sposta un nodo su e giù restando nella sua lista, e non fa nulla ai bordi', () => {
    const down = moveNode(nodes, [0], 1);
    expect(down[0]).toBe(nodes[1]);
    expect(down[1]).toBe(nodes[0]);
    expect(moveNode(nodes, [0], -1)).toEqual(nodes);
    expect(moveNode(nodes, [2], 1)).toEqual(nodes);
    // dentro un blocco ripetuto
    const inner = moveNode(nodes, [1, 0], 1);
    expect(getNode(inner, [1, 0])).toBe(getNode(nodes, [1, 1]));
    expect(inner[0]).toBe(nodes[0]);
  });

  it('modifica, aggiunge e rimuove a qualunque profondità senza toccare l\'originale', () => {
    const changed = updateNode(nodes, [1, 1], (node) => (node.type === 'step' ? { ...node, kind: 'other' } : node));
    expect(getNode(changed, [1, 1])).toMatchObject({ kind: 'other' });
    expect(getNode(nodes, [1, 1])).toMatchObject({ kind: 'recovery' });

    const added = appendNode(nodes, [1], { type: 'step', kind: 'work' });
    expect(added[1]).toMatchObject({ type: 'repeat' });
    expect((added[1] as { children: unknown[] }).children).toHaveLength(3);
    expect((nodes[1] as { children: unknown[] }).children).toHaveLength(2);

    expect(removeNode(nodes, [1, 0])[1]).toMatchObject({ children: [expect.objectContaining({ kind: 'recovery' })] });
    expect(removeNode(nodes, [0])).toHaveLength(2);
  });

  it('le ripetizioni si annidano al massimo su due livelli', () => {
    expect(canNestRepeat([])).toBe(true);
    expect(canNestRepeat([0])).toBe(true);
    expect(canNestRepeat([0, 0])).toBe(false);
    expect(getNode(RIDE_DOCUMENT.nodes as WorkoutNode[], [1, 0])).toMatchObject({ type: 'repeat', repetitions: 4 });
  });

  it('i percorsi dei campi sono quelli scritti dal servizio', () => {
    expect(corePath(undefined, [2])).toBe('nodes[2]');
    expect(corePath(undefined, [1, 0, 3])).toBe('nodes[1].children[0].children[3]');
    expect(corePath(2, [0, 1])).toBe('segments[2].nodes[0].children[1]');
    expect(fieldPath(undefined, [1, 0])).toBe('document.nodes[1].children[0]');
    expect(fieldPath(1, [0])).toBe('document.segments[1].nodes[0]');
    expect(rootFieldPath(undefined)).toBe('document.nodes');
    expect(rootFieldPath(0)).toBe('document.segments[0].nodes');
  });
});
