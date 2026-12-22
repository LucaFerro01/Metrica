import { Bar, BarChart, CartesianGrid, ResponsiveContainer, XAxis, YAxis } from 'recharts';

// Grafico del confronto settimanale: barre affiancate di pianificato e svolto. Si carica a richiesta insieme a Recharts (non entra nel
// chunk della pagina). Le settimane senza un valore restano vuote (mai uno zero inventato).

const TICK = { fill: 'var(--muted)', fontSize: 12 } as const;
const MARGIN = { top: 8, right: 12, bottom: 4, left: 0 } as const;
const INITIAL_SIZE = { width: 640, height: 288 } as const;

export interface ComparisonPoint {
  week: number;
  planned: number | null;
  performed: number | null;
}

interface ComparisonChartProps {
  points: readonly ComparisonPoint[];
  labels: { x: string; y: string };
  tick: (value: number) => string;
}

export default function ComparisonChart({ points, labels, tick }: ComparisonChartProps) {
  return (
    <ResponsiveContainer width="100%" height="100%" initialDimension={INITIAL_SIZE}>
      <BarChart data={points as ComparisonPoint[]} margin={MARGIN} accessibilityLayer={false}>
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
        <Bar dataKey="planned" fill="var(--chart-1)" isAnimationActive={false} />
        <Bar dataKey="performed" fill="var(--chart-2)" isAnimationActive={false} />
      </BarChart>
    </ResponsiveContainer>
  );
}
