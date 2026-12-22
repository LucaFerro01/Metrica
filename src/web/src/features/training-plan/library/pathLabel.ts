import type { TFunction } from 'i18next';

/**
 * Nome leggibile del percorso di uno step come lo scrive il Core: `nodes[1].children[0]` → «Step 2.1»; nel multisport
 * `segments[2].nodes[0]` → «Segmento 3, step 1»; `segments[1]` (una transizione) → «Segmento 2».
 */
export function pathLabel(t: TFunction, path: string): string {
  const segment = /^segments\[(\d+)\]/.exec(path);
  const indices = [...path.replace(/^segments\[\d+\]/, '').matchAll(/\[(\d+)\]/g)].map((match) => Number(match[1]) + 1);
  const segmentNumber = segment ? Number(segment[1]) + 1 : undefined;
  if (indices.length === 0) {
    return segmentNumber === undefined ? path : t('trainingPlan.library.segment.name', { number: segmentNumber });
  }
  const step = t('trainingPlan.library.step.name', { number: indices.join('.') });
  return segmentNumber === undefined ? step : t('trainingPlan.library.segment.scoped', { segment: segmentNumber, name: step.toLowerCase() });
}
