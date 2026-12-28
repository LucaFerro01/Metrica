import { useEffect, useId, useMemo, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { MAPS_BASE_URL } from '@/shared/api/config';
import { useFormatters } from '@/shared/i18n/useFormatters';
import { ChunkLoadError } from './ChunkBoundary';
import type { BasemapProblem, MapEngine, MapHandle, MapLabels } from './mapEngine';
import type { Track } from './trackModel';

interface RouteMapProps {
  track: Track;
  /** Indice in `track.points` del punto scelto. */
  cursor: number | null;
  onCursor: (index: number) => void;
  /** Giri elencati nella tabella sotto. */
  lapCount: number;
}

/** La mappa del percorso, con il suo riepilogo testuale. Se non si può disegnare, il resto del dettaglio resta intatto. */
export function RouteMap(props: RouteMapProps) {
  const { t, i18n } = useTranslation();
  const { distance } = useFormatters();
  const summaryId = useId();
  const language = i18n.resolvedLanguage === 'en' ? 'en' : 'it';
  const length = distance(props.track.points.at(-1)?.distance) ?? t('common.unavailable');

  return (
    <div role="group" aria-label={t('activities.detail.route.map.label')} aria-describedby={summaryId} className="flex min-w-0 flex-col gap-2">
      {/* I testi dentro la mappa sono fissati alla creazione: al cambio di lingua se ne fa una nuova. */}
      <MapCanvas key={language} language={language} {...props} />
      <p id={summaryId} className="text-sm break-words text-muted">
        {props.lapCount > 0
          ? t('activities.detail.route.map.summaryLaps', { distance: length, laps: props.lapCount })
          : t('activities.detail.route.map.summary', { distance: length })}
      </p>
    </div>
  );
}

const currentTheme = () => (document.documentElement.classList.contains('dark') ? 'dark' : 'light');

/** Il motore si scarica solo qui: senza percorso `RouteMap` non è montato. */
async function loadEngine(): Promise<MapEngine> {
  return (await import('./maplibreEngine')).maplibreEngine;
}

function MapCanvas({ track, cursor, onCursor, language }: RouteMapProps & { language: 'it' | 'en' }) {
  const { t } = useTranslation();
  const container = useRef<HTMLDivElement>(null);
  const handle = useRef<MapHandle | null>(null);
  const cursorRef = useRef(cursor);
  const [failure, setFailure] = useState<'chunk' | 'unavailable' | null>(null);
  const [problem, setProblem] = useState<BasemapProblem | null>(null);

  const labels = useMemo<MapLabels>(
    () => ({
      map: t('activities.detail.route.map.label'),
      zoomIn: t('activities.detail.route.map.zoomIn'),
      zoomOut: t('activities.detail.route.map.zoomOut'),
      fitTrack: t('activities.detail.route.map.fitTrack'),
      start: t('activities.detail.route.map.start'),
      finish: t('activities.detail.route.map.finish'),
      lap: (number) => t('activities.detail.route.map.lap', { number }),
      gestureCtrl: t('activities.detail.route.map.gestureCtrl'),
      gestureCmd: t('activities.detail.route.map.gestureCmd'),
      gestureTouch: t('activities.detail.route.map.gestureTouch'),
    }),
    [t],
  );

  useEffect(() => {
    let cancelled = false;
    let themes: MutationObserver | undefined;

    const start = (engine: MapEngine) => {
      const node = container.current;
      if (cancelled || !node) return;
      try {
        const map = engine.create(node, { styleBaseUrl: MAPS_BASE_URL, theme: currentTheme(), language, labels, track });
        handle.current = map;
        map.onPick(onCursor);
        map.onBasemapProblem(setProblem);
        map.setCursor(cursorRef.current);
        // La classe su <html> cambia sia con la scelta dell'utente sia con il tema di sistema.
        themes = new MutationObserver(() => map.setTheme(currentTheme()));
        themes.observe(document.documentElement, { attributes: true, attributeFilter: ['class'] });
      } catch {
        // Nessun messaggio dell'errore: potrebbe riportare indirizzi o coordinate (REQ-017).
        setFailure('unavailable');
      }
    };

    loadEngine().then(start, () => {
      if (!cancelled) setFailure('chunk');
    });

    return () => {
      cancelled = true;
      themes?.disconnect();
      handle.current?.destroy();
      handle.current = null;
    };
  }, [track, language, labels, onCursor]);

  useEffect(() => {
    cursorRef.current = cursor;
    handle.current?.setCursor(cursor);
  }, [cursor]);

  if (failure === 'chunk') return <ChunkLoadError message={t('activities.detail.route.map.loadError')} />;
  if (failure === 'unavailable') return <p className="text-muted">{t('activities.detail.route.map.unavailable')}</p>;

  return (
    <>
      {/* `isolate`: gli strati di MapLibre non passano sopra la barra di navigazione. */}
      <div ref={container} className="route-map isolate h-72 w-full min-w-0 overflow-hidden rounded-xl border border-border md:h-96" />
      {problem ? (
        <p role="status" className="text-sm break-words">
          {t(`activities.detail.route.map.${problem}`)}
        </p>
      ) : null}
    </>
  );
}
