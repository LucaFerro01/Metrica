import { useId } from 'react';
import { useTranslation } from 'react-i18next';
import { useFormatters } from '@/shared/i18n/useFormatters';
import type { Track } from './trackModel';

interface CursorSliderProps {
  track: Track;
  cursor: number | null;
  onCursor: (index: number) => void;
}

/**
 * Il cursore da tastiera e tocco: un `range` sugli indici della traccia, con il punto descritto in testo (lo stesso per gli
 * screen reader e a schermo). Senza un punto scelto descrive la partenza.
 */
export function CursorSlider({ track, cursor, onCursor }: CursorSliderProps) {
  const { t } = useTranslation();
  const { distance, duration, elevation } = useFormatters();
  const id = useId();
  const index = cursor ?? 0;
  const point = track.points[index];
  const unavailable = t('common.unavailable');
  const values = {
    distance: distance(point?.distance) ?? unavailable,
    time: duration(point?.time) ?? unavailable,
  };
  const text = track.hasAltitude
    ? t('activities.detail.route.point', { ...values, altitude: elevation(point?.altitude) ?? unavailable })
    : t('activities.detail.route.pointNoAltitude', values);

  return (
    <div className="min-w-0">
      <label htmlFor={id} className="text-sm font-medium">
        {t('activities.detail.route.cursor')}
      </label>
      <input
        id={id}
        type="range"
        min={0}
        max={track.points.length - 1}
        step={1}
        value={index}
        aria-valuetext={text}
        onChange={(event) => onCursor(Number(event.target.value))}
        // La partenza è già il valore 0: senza questo si potrebbe sceglierla solo spostandosi e tornando indietro.
        onFocus={() => {
          if (cursor === null) onCursor(0);
        }}
        className="block h-11 w-full min-w-0 cursor-pointer accent-accent"
      />
      <p data-testid="cursor-text" className="text-sm break-words text-muted">
        {text}
      </p>
    </div>
  );
}
