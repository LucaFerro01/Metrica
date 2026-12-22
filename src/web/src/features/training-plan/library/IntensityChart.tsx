import { Area, AreaChart, CartesianGrid, ResponsiveContainer, XAxis, YAxis } from 'recharts';
import type { ProfilePoint } from './profile';

// Grafico del profilo di intensità (area a gradini sul tempo). Si carica a richiesta insieme a Recharts (non entra nel chunk della pagina).

const TICK = { fill: 'var(--muted)', fontSize: 12 } as const;
const MARGIN = { top: 8, right: 12, bottom: 4, left: 0 } as const;
const INITIAL_SIZE = { width: 640, height: 288 } as const;

interface IntensityChartProps {
  points: readonly ProfilePoint[];
  labels: { x: string; y: string };
  tick: (value: number) => string;
}

export default function IntensityChart({ points, labels, tick }: IntensityChartProps) {
  return (
    <ResponsiveContainer width="100%" height="100%" initialDimension={INITIAL_SIZE}>
      <AreaChart data={points as ProfilePoint[]} margin={MARGIN} accessibilityLayer={false}>
        <CartesianGrid stroke="var(--border)" strokeDasharray="3 3" vertical={false} />
        <XAxis
          type="number"
          dataKey="t"
          domain={[0, 'dataMax']}
          tick={TICK}
          stroke="var(--border)"
          tickFormatter={tick}
          height={44}
          label={{ value: labels.x, position: 'insideBottom', offset: 0, fill: 'var(--muted)', fontSize: 12 }}
        />
        <YAxis
          domain={[0, 'auto']}
          tick={TICK}
          stroke="var(--border)"
          width={48}
          label={{ value: labels.y, angle: -90, position: 'insideLeft', fill: 'var(--muted)', fontSize: 12, style: { textAnchor: 'middle' } }}
        />
        <Area dataKey="v" type="linear" stroke="var(--chart-1)" strokeWidth={2} fill="var(--chart-1)" fillOpacity={0.25} connectNulls={false} isAnimationActive={false} />
      </AreaChart>
    </ResponsiveContainer>
  );
}
