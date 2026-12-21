import { Bar, BarChart, CartesianGrid, Cell, ResponsiveContainer, XAxis, YAxis } from 'recharts';
import type { LoadPoint } from '../data/planOps';

// Grafico del carico obiettivo per settimana (barre; le settimane di scarico hanno un altro colore). Si carica a richiesta insieme a
// Recharts. Una settimana senza il valore resta vuota (mai uno zero inventato).

const TICK = { fill: 'var(--muted)', fontSize: 12 } as const;
const MARGIN = { top: 8, right: 12, bottom: 4, left: 0 } as const;
const INITIAL_SIZE = { width: 640, height: 288 } as const;

interface LoadChartProps {
  points: readonly LoadPoint[];
  labels: { x: string; y: string };
  tick: (value: number) => string;
}

export default function LoadChart({ points, labels, tick }: LoadChartProps) {
  return (
    <ResponsiveContainer width="100%" height="100%" initialDimension={INITIAL_SIZE}>
      <BarChart data={points as LoadPoint[]} margin={MARGIN} accessibilityLayer={false}>
        <CartesianGrid stroke="var(--border)" strokeDasharray="3 3" vertical={false} />
        <XAxis
          dataKey="week"
          tick={TICK}
          stroke="var(--border)"
          height={44}
          label={{ value: labels.x, position: 'insideBottom', offset: 0, fill: 'var(--muted)', fontSize: 12 }}
        />
        <YAxis
          domain={[0, 'auto']}
          tick={TICK}
          stroke="var(--border)"
          width={48}
          tickFormatter={tick}
          label={{ value: labels.y, angle: -90, position: 'insideLeft', fill: 'var(--muted)', fontSize: 12, style: { textAnchor: 'middle' } }}
        />
        <Bar dataKey="value" isAnimationActive={false}>
          {points.map((point) => (
            <Cell key={point.week} fill={point.recovery ? 'var(--chart-2)' : 'var(--chart-1)'} />
          ))}
        </Bar>
      </BarChart>
    </ResponsiveContainer>
  );
}
