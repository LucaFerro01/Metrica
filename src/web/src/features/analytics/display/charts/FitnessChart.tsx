import { CartesianGrid, Line, LineChart, ReferenceLine, ResponsiveContainer, Tooltip, XAxis, YAxis } from 'recharts';
import type { LoadDayEntry } from '../../data/analyticsApi';
import { AXIS_LINE, GRID, INITIAL_SIZE, MARGIN, TICK, xAxisLabel, yAxisLabel } from './chartStyle';
import { TooltipBox } from './TooltipBox';

interface FitnessChartProps {
  days: readonly LoadDayEntry[];
  labels: { ctl: string; atl: string; tsb: string; x: string; y: string };
  /** Giorno come etichetta breve dell'asse. */
  tick: (iso: string) => string;
  /** Giorno per esteso (riquadro dei valori). */
  fullDate: (iso: string) => string;
  value: (n: number) => string;
}

/**
 * Curva CTL (linea piena), ATL (tratteggio lungo) e TSB (puntini). Nessun elemento per punto: tre tracciati e basta, senza punti né
 * animazioni, anche con 1830 giorni; solo il punto sotto il cursore o selezionato con la tastiera della tabella equivalente.
 */
export default function FitnessChart({ days, labels, tick, fullDate, value }: FitnessChartProps) {
  return (
    <ResponsiveContainer width="100%" height="100%" initialDimension={INITIAL_SIZE}>
      <LineChart data={days as LoadDayEntry[]} margin={MARGIN} accessibilityLayer={false}>
        <CartesianGrid stroke={GRID} strokeDasharray="3 3" />
        <XAxis dataKey="day" tickFormatter={tick} tick={TICK} stroke={AXIS_LINE} minTickGap={40} height={44} label={xAxisLabel(labels.x)} />
        <YAxis tick={TICK} stroke={AXIS_LINE} width={56} tickFormatter={value} label={yAxisLabel(labels.y)} />
        <ReferenceLine y={0} stroke="var(--muted)" />
        <Tooltip
          isAnimationActive={false}
          content={({ active, payload, label }) =>
            active && payload.length > 0 ? (
              <TooltipBox
                title={fullDate(String(label))}
                rows={[
                  { name: labels.ctl, value: value(payload.find((p) => p.dataKey === 'ctl')?.value as number), color: 'var(--chart-1)' },
                  { name: labels.atl, value: value(payload.find((p) => p.dataKey === 'atl')?.value as number), color: 'var(--chart-2)' },
                  { name: labels.tsb, value: value(payload.find((p) => p.dataKey === 'tsb')?.value as number), color: 'var(--chart-3)' },
                ]}
              />
            ) : null
          }
        />
        <Line type="linear" dataKey="ctl" stroke="var(--chart-1)" strokeWidth={2} dot={false} isAnimationActive={false} />
        <Line type="linear" dataKey="atl" stroke="var(--chart-2)" strokeWidth={2} strokeDasharray="8 4" dot={false} isAnimationActive={false} />
        <Line type="linear" dataKey="tsb" stroke="var(--chart-3)" strokeWidth={2} strokeDasharray="2 3" dot={false} isAnimationActive={false} />
      </LineChart>
    </ResponsiveContainer>
  );
}
