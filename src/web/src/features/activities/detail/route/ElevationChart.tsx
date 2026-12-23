import { CartesianGrid, Line, LineChart, ReferenceLine, ResponsiveContainer, XAxis, YAxis, type MouseHandlerDataParam } from 'recharts';

// Solo caricamento a richiesta (`lazy` in `ElevationProfile`): è l'unico file di questa cartella che importa Recharts.

export interface ElevationDatum {
  /** Indice del punto in `track.points`. */
  index: number;
  distance: number;
  altitude: number | null;
}

interface ElevationChartProps {
  data: ElevationDatum[];
  /** Distanza del punto scelto, o `null` se non ce n'è uno. */
  cursorDistance: number | null;
  onPick: (index: number) => void;
  labels: { x: string; y: string };
  distance: (meters: number) => string;
  altitude: (meters: number) => string;
}

const TICK = { fill: 'var(--muted)', fontSize: 12 } as const;
const AXIS_LABEL = { fill: 'var(--muted)', fontSize: 12 } as const;
/** Dimensione usata finché il contenitore non è stato misurato (e dove non c'è layout, come nei test). */
const INITIAL_SIZE = { width: 640, height: 288 } as const;

export default function ElevationChart({ data, cursorDistance, onPick, labels, distance, altitude }: ElevationChartProps) {
  // Mouse, tocco trascinato e clic arrivano allo stesso modo: Recharts indica la posizione nella serie disegnata.
  const pick = ({ activeIndex }: MouseHandlerDataParam) => {
    const datum = activeIndex == null ? undefined : data[Number(activeIndex)];
    if (datum) onPick(datum.index);
  };

  return (
    // `touch-pan-y`: trascinando in orizzontale si muove il cursore, in verticale la pagina scorre.
    <div className="h-full w-full touch-pan-y">
      <ResponsiveContainer width="100%" height="100%" initialDimension={INITIAL_SIZE}>
        <LineChart
          data={data}
          margin={{ top: 8, right: 12, bottom: 4, left: 0 }}
          accessibilityLayer={false}
          onMouseMove={pick}
          onTouchMove={pick}
          onClick={pick}
        >
          <CartesianGrid stroke="var(--border)" strokeDasharray="3 3" />
          <XAxis
            dataKey="distance"
            type="number"
            domain={[0, 'dataMax']}
            tickFormatter={distance}
            tick={TICK}
            stroke="var(--border)"
            minTickGap={24}
            height={44}
            label={{ ...AXIS_LABEL, value: labels.x, position: 'insideBottom', offset: 0 }}
          />
          <YAxis
            domain={['auto', 'auto']}
            tickFormatter={altitude}
            tick={TICK}
            stroke="var(--border)"
            width={72}
            label={{ ...AXIS_LABEL, value: labels.y, angle: -90, position: 'insideLeft', style: { textAnchor: 'middle' } }}
          />
          <Line type="linear" dataKey="altitude" stroke="var(--chart-1)" strokeWidth={2} dot={false} activeDot={false} isAnimationActive={false} />
          {cursorDistance === null ? null : <ReferenceLine x={cursorDistance} stroke="var(--foreground)" strokeWidth={2} />}
        </LineChart>
      </ResponsiveContainer>
    </div>
  );
}
