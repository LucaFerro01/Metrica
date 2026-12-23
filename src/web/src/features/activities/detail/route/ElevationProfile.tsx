import { lazy, memo, useCallback, useMemo } from 'react';
import { useTranslation } from 'react-i18next';
import { useFormatters } from '@/shared/i18n/useFormatters';
import { ChartFigure, TableDisclosure } from '@/shared/ui';
import { ActivityValue } from '../../display/ActivityValue';
import { ChunkBoundary, ChunkLoadError } from './ChunkBoundary';
import { sampleEvery, type Track } from './trackModel';

const ElevationChart = lazy(() => import('./ElevationChart'));

const MAX_CHART_POINTS = 1000;
const MAX_TABLE_ROWS = 100;

interface ElevationProfileProps {
  track: Track;
  /** Indice in `track.points` del punto scelto. */
  cursor: number | null;
  onCursor: (index: number) => void;
}

/** Profilo altimetrico (quota sulla distanza) con il punto scelto e la tabella equivalente, un campione dichiarato. */
export function ElevationProfile({ track, cursor, onCursor }: ElevationProfileProps) {
  const { t } = useTranslation();
  const { distance, elevation } = useFormatters();
  const data = useMemo(
    () =>
      sampleEvery(track.points, MAX_CHART_POINTS).map((index) => {
        const point = track.points[index]!;
        return { index, distance: point.distance, altitude: point.altitude };
      }),
    [track],
  );
  // Stesse etichette e funzioni a ogni movimento del cursore: il grafico non ricalcola serie e assi.
  const labels = useMemo(
    () => ({ x: t('activities.detail.route.columns.distance'), y: t('activities.detail.route.columns.altitude') }),
    [t],
  );
  const formatDistance = useCallback((meters: number) => distance(meters) ?? '', [distance]);
  const formatAltitude = useCallback((meters: number) => elevation(meters) ?? '', [elevation]);

  return (
    <div className="flex min-w-0 flex-col gap-3">
      <ChunkBoundary fallback={<ChunkLoadError message={t('activities.detail.route.chartError')} />}>
        <ChartFigure label={t('activities.detail.route.profile')} description={t('common.chart.tableHint')}>
          <ElevationChart
            data={data}
            cursorDistance={cursor === null ? null : (track.points[cursor]?.distance ?? null)}
            onPick={onCursor}
            labels={labels}
            distance={formatDistance}
            altitude={formatAltitude}
          />
        </ChartFigure>
      </ChunkBoundary>
      <TableDisclosure>
        <SampleTable track={track} />
      </TableDisclosure>
    </div>
  );
}

// La tabella non dipende dal cursore: `memo` evita di ridisegnarla a ogni movimento.
const SampleTable = memo(function SampleTable({ track }: { track: Track }) {
  const { t } = useTranslation();
  const { distance, duration, elevation } = useFormatters();
  const rows = sampleEvery(track.points, MAX_TABLE_ROWS);
  const cell = 'px-3 py-2 text-right md:px-4';
  return (
    <div className="min-w-0 overflow-hidden rounded-xl border border-border bg-surface">
      <table className="w-full text-sm">
        <caption className="border-b border-border px-3 py-2 text-left text-muted md:px-4">
          {t('activities.detail.route.sample', { shown: rows.length, total: track.points.length })}
        </caption>
        <thead className="border-b border-border text-muted">
          <tr>
            {(['distance', 'time', 'altitude'] as const).map((column) => (
              <th key={column} scope="col" className={`${cell} font-medium`}>
                {t(`activities.detail.route.columns.${column}`)}
              </th>
            ))}
          </tr>
        </thead>
        <tbody className="divide-y divide-border">
          {rows.map((index) => {
            const point = track.points[index]!;
            return (
              <tr key={index}>
                <td className={cell}>
                  <ActivityValue value={distance(point.distance)} />
                </td>
                <td className={cell}>
                  <ActivityValue value={duration(point.time)} />
                </td>
                <td className={cell}>
                  <ActivityValue value={elevation(point.altitude)} />
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
});
