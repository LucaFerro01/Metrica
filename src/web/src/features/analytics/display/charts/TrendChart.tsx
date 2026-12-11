import { CartesianGrid, Line, LineChart, ResponsiveContainer, Tooltip, XAxis, YAxis } from 'recharts';
import { AXIS_LINE, GRID, INITIAL_SIZE, MARGIN, TICK, xAxisLabel, yAxisLabel } from './chartStyle';
import { TooltipBox } from './TooltipBox';

export interface TrendDatum {
  /** Posizione del punto nella serie (più campioni possono cadere nello stesso giorno). */
  index: number;
  day: string;
  value: number;
  smoothed: number;
}

interface TrendChartProps {
  data: readonly TrendDatum[];
  labels: { x: string; y: string; sample: string; smoothed: string };
  tick: (iso: string) => string;
  fullDate: (iso: string) => string;
  value: (n: number) => string;
}

/** Andamento del VO2max: i campioni di ogni attività come punti e il valore della finestra a 28 giorni (media in corsa, massimo in bici) come linea. */
export default function TrendChart({ data, labels, tick, fullDate, value }: TrendChartProps) {
  const days = data.map((point) => point.day);
  return (
    <ResponsiveContainer width="100%" height="100%" initialDimension={INITIAL_SIZE}>
      <LineChart data={data as TrendDatum[]} margin={MARGIN} accessibilityLayer={false}>
        <CartesianGrid stroke={GRID} strokeDasharray="3 3" />
        <XAxis
          dataKey="index"
          type="number"
          domain={[0, Math.max(data.length - 1, 1)]}
          allowDecimals={false}
          tickFormatter={(index: number) => tick(days[index] ?? '')}
          tick={TICK}
          stroke={AXIS_LINE}
          minTickGap={40}
          height={44}
          label={xAxisLabel(labels.x)}
        />
        <YAxis
          tick={TICK}
          stroke={AXIS_LINE}
          width={56}
          tickFormatter={value}
          domain={([min, max]: readonly [number, number]) => [Math.floor(min - 2), Math.ceil(max + 2)]}
          label={yAxisLabel(labels.y)}
        />
        <Tooltip
          isAnimationActive={false}
          content={({ active, payload }) => {
            const point = payload[0]?.payload as TrendDatum | undefined;
            return active && point ? (
              <TooltipBox
                title={fullDate(point.day)}
                rows={[
                  { name: labels.sample, value: value(point.value), color: 'var(--chart-2)' },
                  { name: labels.smoothed, value: value(point.smoothed), color: 'var(--chart-1)' },
                ]}
              />
            ) : null;
          }}
        />
        <Line type="linear" dataKey="smoothed" stroke="var(--chart-1)" strokeWidth={2} dot={false} activeDot={{ r: 4 }} isAnimationActive={false} />
        <Line type="linear" dataKey="value" stroke="none" dot={{ r: 3, fill: 'var(--chart-2)', stroke: 'var(--chart-2)' }} activeDot={{ r: 5 }} isAnimationActive={false} legendType="none" />
      </LineChart>
    </ResponsiveContainer>
  );
}
