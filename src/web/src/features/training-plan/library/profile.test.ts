import { describe, expect, it } from 'vitest';
import { resolvedStep, resolvedTemplate } from '@/test/fakeTrainingPlanApi';
import { TRIATHLON_DOCUMENT } from '../testing/workoutSamples';
import type { WorkoutDocument } from '../data/workoutDocument';
import { buildProfile, MAX_EXPANDED_STEPS } from './profile';

// Profilo di intensità per l'anteprima: ripetizioni espanse nell'ordine del documento, vuoti dove l'intensità manca, niente invenzioni.

const document: WorkoutDocument = {
  schemaVersion: 1,
  sport: 'run',
  nodes: [
    { type: 'step', kind: 'warmup', duration: { kind: 'time', value: 600 } },
    {
      type: 'repeat',
      repetitions: 2,
      children: [
        { type: 'step', kind: 'work', duration: { kind: 'time', value: 300 } },
        { type: 'step', kind: 'recovery', duration: { kind: 'time', value: 60 } },
      ],
    },
    { type: 'step', kind: 'cooldown', duration: { kind: 'open' } },
  ],
};

const load = (intensityFactor: number | null) => ({ tss: 1, totalTss: 1, intensityFactor, method: 'm', omissionReason: null, primaryOmittedReason: null });

describe('buildProfile', () => {
  const resolved = resolvedTemplate([
    resolvedStep('nodes[0]', { durationSeconds: 600, load: load(0.6) }),
    resolvedStep('nodes[1].children[0]', { durationSeconds: 300, load: load(1) }),
    resolvedStep('nodes[1].children[1]', { durationSeconds: 60, load: load(null) }),
    resolvedStep('nodes[2]', { durationSeconds: null, durationKind: 'open', load: null }),
  ]);

  it('espande le ripetizioni nell\'ordine del documento, con il tempo in minuti', () => {
    const profile = buildProfile(document, resolved);
    // warmup 0-10, work 10-15, recovery 15-16, work 16-21, recovery 21-22
    expect(profile.points.map((p) => [p.t, p.v])).toEqual([
      [0, 0.6], [10, 0.6],
      [10, 1], [15, 1],
      [15, null], [16, null],
      [16, 1], [21, 1],
      [21, null], [22, null],
    ]);
    expect(profile.hasIntensity).toBe(true);
    expect(profile.collapsed).toBe(false);
  });

  it('non disegna gli step senza durata nota e conta i vuoti', () => {
    const profile = buildProfile(document, resolved);
    expect(profile.hiddenSteps).toBe(1);
    expect(profile.gapSteps).toBe(2);
  });

  it('senza alcuna intensità non c\'è nulla da disegnare', () => {
    const none = resolvedTemplate([resolvedStep('nodes[0]', { load: null })]);
    const profile = buildProfile({ schemaVersion: 1, sport: 'run', nodes: [{ type: 'step', kind: 'work', duration: { kind: 'time', value: 600 } }] }, none);
    expect(profile.hasIntensity).toBe(false);
    expect(profile.gapSteps).toBe(1);
  });

  it('oltre il limite non espande le ripetizioni e lo dichiara', () => {
    const big: WorkoutDocument = {
      schemaVersion: 1,
      sport: 'run',
      nodes: [{ type: 'repeat', repetitions: MAX_EXPANDED_STEPS, children: [{ type: 'step', kind: 'work', duration: { kind: 'time', value: 60 } }, { type: 'step', kind: 'recovery', duration: { kind: 'time', value: 60 } }] }],
    };
    const profile = buildProfile(big, resolvedTemplate([resolvedStep('nodes[0].children[0]', { durationSeconds: 60 }), resolvedStep('nodes[0].children[1]', { durationSeconds: 60 })]));
    expect(profile.collapsed).toBe(true);
    expect(profile.points).toHaveLength(4);
  });

  it('nel multisport segue i segmenti e disegna le transizioni come vuoti', () => {
    const resolvedTri = {
      segments: [
        { path: 'segments[0].nodes', sport: 'swim', transitionSeconds: null, steps: [resolvedStep('segments[0].nodes[0]', { durationSeconds: 600, load: load(0.8) })] },
        { path: 'segments[1]', sport: null, transitionSeconds: 120, steps: [] },
        { path: 'segments[2].nodes', sport: 'ride', transitionSeconds: null, steps: [resolvedStep('segments[2].nodes[0]', { durationSeconds: 3600, load: load(0.7) })] },
        { path: 'segments[3]', sport: null, transitionSeconds: 90, steps: [] },
        { path: 'segments[4].nodes', sport: 'run', transitionSeconds: null, steps: [resolvedStep('segments[4].nodes[0]', { durationSeconds: 1500, load: load(null) })] },
      ],
      totals: resolvedTemplate().totals,
    };
    const profile = buildProfile(TRIATHLON_DOCUMENT, resolvedTri);
    expect(profile.points.map((p) => p.v)).toEqual([0.8, 0.8, null, null, 0.7, 0.7, null, null, null, null]);
    expect(profile.points.at(-1)?.t).toBeCloseTo((600 + 120 + 3600 + 90 + 1500) / 60);
  });
});
