import { Bar, BarChart, CartesianGrid, ResponsiveContainer, Tooltip, XAxis, YAxis } from 'recharts';
import { AXIS_LINE, GRID, INITIAL_SIZE, MARGIN, TICK, xAxisLabel, yAxisLabel } from './chartStyle';
import { TooltipBox } from './TooltipBox';

export interface BarDatum {
  /** Primo giorno del periodo (`yyyy-MM-dd`). */
  start: string;
  value: number;
}

interface BarsChartProps {
  data: readonly BarDatum[];
  labels: { x: string; y: string; series: string };
  tick: (iso: string) => string;
  /** Periodo per esteso (riquadro dei valori). */
  title: (iso: string) => string;
  value: (n: number) => string;
}

/** Grafico a barre di una grandezza per periodo (carico o distanza): una barra per periodo, senza animazioni. */
export default function BarsChart({ data, labels, tick, title, value }: BarsChartProps) {
  return (
    <ResponsiveContainer width="100%" height="100%" initialDimension={INITIAL_SIZE}>
      <BarChart data={data as BarDatum[]} margin={MARGIN} accessibilityLayer={false}>
        <CartesianGrid stroke={GRID} strokeDasharray="3 3" vertical={false} />
        <XAxis dataKey="start" tickFormatter={tick} tick={TICK} stroke={AXIS_LINE} minTickGap={24} height={44} label={xAxisLabel(labels.x)} />
        <YAxis tick={TICK} stroke={AXIS_LINE} width={56} tickFormatter={value} label={yAxisLabel(labels.y)} />
        <Tooltip
          isAnimationActive={false}
          cursor={{ fill: 'var(--border)', opacity: 0.4 }}
          content={({ active, payload, label }) =>
            active && payload.length > 0 ? (
              <TooltipBox title={title(String(label))} rows={[{ name: labels.series, value: value(payload[0]?.value as number), color: 'var(--chart-1)' }]} />
            ) : null
          }
        />
        <Bar dataKey="value" fill="var(--chart-1)" isAnimationActive={false} maxBarSize={32} radius={[3, 3, 0, 0]} />
      </BarChart>
    </ResponsiveContainer>
  );
}
