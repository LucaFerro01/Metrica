// Aspetto comune dei grafici: colori dal tema (variabili CSS, chiaro e scuro), nessuna animazione (1830 punti restano fluidi).

export const TICK = { fill: 'var(--muted)', fontSize: 12 } as const;
export const AXIS_LINE = 'var(--border)';
export const GRID = 'var(--border)';
export const MARGIN = { top: 8, right: 12, bottom: 4, left: 0 } as const;
/** Dimensione usata finché il contenitore non è stato misurato (e dove non c'è layout, come nei test). */
export const INITIAL_SIZE = { width: 640, height: 288 } as const;

export function yAxisLabel(value: string) {
  return { value, angle: -90, position: 'insideLeft', fill: 'var(--muted)', fontSize: 12, style: { textAnchor: 'middle' } } as const;
}

export function xAxisLabel(value: string) {
  return { value, position: 'insideBottom', offset: 0, fill: 'var(--muted)', fontSize: 12 } as const;
}
