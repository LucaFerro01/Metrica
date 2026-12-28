import { useMemo, useState } from 'react';
import { useTranslation } from 'react-i18next';
import type { ActivityDetail } from '../../data/activitiesApi';
import { CursorSlider } from './CursorSlider';
import { ElevationProfile } from './ElevationProfile';
import { RouteMap } from './RouteMap';
import { buildTrack } from './trackModel';

/**
 * Il percorso dell'attività: mappa, cursore condiviso e, se c'è la quota, il profilo altimetrico. Il punto scelto vive solo qui:
 * chi monta la sezione dà una `key` per attività, così non passa dall'una all'altra.
 */
export function RouteSection({ activity }: { activity: ActivityDetail }) {
  const { t } = useTranslation();
  const track = useMemo(() => buildTrack(activity), [activity]);
  const [selected, setCursor] = useState<number | null>(null);

  if (!track) return <p className="mt-8 text-muted">{t('activities.detail.route.noGps')}</p>;

  // Un aggiornamento dei dati può accorciare la traccia: un indice rimasto fuori non vale più.
  const cursor = selected !== null && selected < track.points.length ? selected : null;

  return (
    <section className="mt-8 flex min-w-0 flex-col gap-4">
      <h2 className="text-lg font-semibold tracking-tight">{t('activities.detail.route.title')}</h2>
      <RouteMap
        track={track}
        cursor={cursor}
        onCursor={setCursor}
        lapCount={Array.isArray(activity.laps) ? activity.laps.length : 0}
      />
      <CursorSlider track={track} cursor={cursor} onCursor={setCursor} />
      {track.hasAltitude ? <ElevationProfile track={track} cursor={cursor} onCursor={setCursor} /> : null}
    </section>
  );
}
