import { useId } from 'react';
import { useTranslation } from 'react-i18next';
import { useFormatters } from '@/shared/i18n/useFormatters';
import type { ActivityDetail, ActivitySegment } from '../data/activitiesApi';
import { ActivityValue } from '../display/ActivityValue';

interface SegmentsSectionProps {
  segments: ActivityDetail['segments'] | undefined;
  /** Fonte dell'attività: decide il testo dello stato vuoto (solo Strava ha segmenti). */
  source: string;
}

/** Posizione valida (intero >= 1): un valore assente o fuori forma non è un piazzamento. */
function validRank(rank: number | null | undefined): rank is number {
  return typeof rank === 'number' && Number.isInteger(rank) && rank >= 1;
}

/**
 * Sforzi dell'atleta sui segmenti (REQ-024, AC-012): nome, distanza, tempo e piazzamenti PR/KOM. Solo i dati
 * dell'atleta: nessuna classifica. La sezione c'è sempre, con un titolo, e senza segmenti dice perché è vuota.
 * Il nome del segmento viene da Strava: si mostra come testo (React ne fa l'escape).
 */
export function SegmentsSection({ segments, source }: SegmentsSectionProps) {
  const { t } = useTranslation();
  const { distance, duration } = useFormatters();
  const headingId = useId();
  const list: readonly ActivitySegment[] = Array.isArray(segments) ? segments : [];

  const header = 'px-3 py-3 text-left font-medium md:px-4';
  const headerNumber = 'px-3 py-3 text-right font-medium md:px-4';
  const cell = 'px-3 py-3 md:px-4';
  return (
    <section aria-labelledby={headingId} className="mt-8 min-w-0">
      <h2 id={headingId} className="mb-3 text-lg font-semibold tracking-tight">
        {t('activities.detail.segments.title')}
      </h2>
      {list.length === 0 ? (
        <p className="text-muted">
          {source === 'strava' ? t('activities.detail.segments.emptyStrava') : t('activities.detail.segments.emptyFile')}
        </p>
      ) : (
        <div className="min-w-0 overflow-hidden rounded-xl border border-border bg-surface">
          <table aria-labelledby={headingId} className="w-full text-sm">
            <thead className="border-b border-border text-muted">
              <tr>
                <th scope="col" className={header}>
                  {t('activities.detail.segments.columns.segment')}
                </th>
                <th scope="col" className={headerNumber}>
                  {t('activities.detail.segments.columns.distance')}
                </th>
                <th scope="col" className={headerNumber}>
                  {t('activities.detail.segments.columns.time')}
                </th>
              </tr>
            </thead>
            <tbody className="divide-y divide-border">
              {list.map((segment, index) => (
                <tr key={`${segment.externalSegmentId}-${segment.startOffsetSeconds}-${index}`}>
                  <th scope="row" className={`${cell} min-w-0 text-left font-medium break-words`}>
                    <span className="block break-words">{segment.name}</span>
                    <Placements pr={segment.prRank} kom={segment.komRank} />
                  </th>
                  <td className={`${cell} text-right break-words`}>
                    <ActivityValue value={distance(segment.distanceMeters)} />
                  </td>
                  <td className={`${cell} text-right break-words`}>
                    <ActivityValue value={duration(segment.elapsedSeconds)} />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </section>
  );
}

/** Piazzamenti PR e KOM: testo (con la versione estesa per gli screen reader), mai solo colore. Assenti = nessuno. */
function Placements({ pr, kom }: { pr: number | null | undefined; kom: number | null | undefined }) {
  const { t } = useTranslation();
  const hasPr = validRank(pr);
  const hasKom = validRank(kom);
  if (!hasPr && !hasKom) return <span className="sr-only">{t('activities.detail.segments.noPlacement')}</span>;
  const badge = 'inline-flex items-center rounded-full border border-border px-2 py-0.5 text-xs font-medium';
  return (
    <span className="mt-1 flex flex-wrap gap-1.5 font-normal">
      {hasPr ? (
        <span className={badge}>
          <span aria-hidden="true">
            {pr === 1 ? t('activities.detail.segments.pr') : t('activities.detail.segments.prRank', { rank: pr })}
          </span>
          <span className="sr-only">
            {pr === 1 ? t('activities.detail.segments.prLong') : t('activities.detail.segments.prRankLong', { rank: pr })}
          </span>
        </span>
      ) : null}
      {hasKom ? (
        <span className={badge}>
          <span aria-hidden="true">
            {kom === 1 ? t('activities.detail.segments.kom') : t('activities.detail.segments.komRank', { rank: kom })}
          </span>
          <span className="sr-only">
            {kom === 1 ? t('activities.detail.segments.komLong') : t('activities.detail.segments.komRankLong', { rank: kom })}
          </span>
        </span>
      ) : null}
    </span>
  );
}
