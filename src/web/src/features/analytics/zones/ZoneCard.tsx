import type { TFunction } from 'i18next';
import { useId, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';
import { analyticsKeys, resetZones, type ZoneBandEntry, type ZoneSet } from '../data/analyticsApi';
import { ZONE_RULES, zoneCount, type ZoneMetric } from '../data/zoneRules';
import { formatPace } from '../data/units';
import { useRefreshAfterChange } from '../data/useAnalyticsStatus';
import { ConfirmBar } from '../display/ConfirmBar';
import { Notice } from '../display/Notice';
import { useAnalyticsFormat } from '../display/useAnalyticsFormat';
import { useNotice } from '../display/useNotice';
import { ZoneLimitsForm } from './ZoneLimitsForm';

const KNOWN_METHODS = ['hr-karvonen-5', 'power-coggan-7', 'run-pace-friel-5', 'swim-pace-css-5', 'custom'] as const;
const KNOWN_OMISSIONS = ['missing-threshold', 'invalid-threshold', 'invalid-limits'] as const;
const KNOWN_SPORTS = ['run', 'ride', 'swim', 'other'] as const;

/** Il limite di una zona con la sua unità; `null` = nessun limite (zona aperta). */
function useBoundText(metric: ZoneMetric) {
  const { t } = useTranslation();
  const format = useAnalyticsFormat();
  const rule = ZONE_RULES[metric];
  return (bound: number | null | undefined): string => {
    if (typeof bound !== 'number' || !Number.isFinite(bound)) return t('analytics.zones.table.open');
    // Spazio normale (non NBSP): nelle colonne strette della tabella l'unità può andare a capo.
    return rule.pace ? `${formatPace(bound) ?? ''} ${rule.unit}` : `${format.number(bound, 1)} ${rule.unit}`;
  };
}

interface ZoneCardProps {
  metric: ZoneMetric;
  set: ZoneSet;
}

/** Scheda di una metrica di zona: origine, metodo, tabella delle zone (o il motivo per cui mancano), modifica e ripristino. */
export function ZoneCard({ metric, set }: ZoneCardProps) {
  const { t } = useTranslation();
  const refresh = useRefreshAfterChange();
  const headingId = useId();
  const notice = useNotice();
  const editRef = useRef<HTMLButtonElement>(null);
  const boundText = useBoundText(metric);

  const [editing, setEditing] = useState(false);
  const [confirmingReset, setConfirmingReset] = useState(false);
  const [resetting, setResetting] = useState(false);
  const resetRef = useRef<HTMLButtonElement>(null);

  const label = t(`analytics.zones.metrics.${metric}`);
  const custom = set.source === 'custom';
  const method = KNOWN_METHODS.find((known) => known === set.method);
  const omission = KNOWN_OMISSIONS.find((known) => known === set.omittedReason);
  const sports = KNOWN_SPORTS.filter((sport) => set.sports.includes(sport)).map((sport) => t(`activities.sport.${sport}`));
  const bands: readonly ZoneBandEntry[] | null = set.zones && set.zones.length === zoneCount(metric) ? set.zones : null;

  async function reset() {
    setResetting(true);
    const result = await resetZones(metric);
    setResetting(false);
    setConfirmingReset(false);
    if (result.ok) {
      refresh(analyticsKeys.zones());
      notice.show('success', t('analytics.zones.notices.resetDone'));
    } else {
      notice.show('error', t('analytics.zones.notices.resetFailed'));
    }
  }

  return (
    <article aria-labelledby={headingId} className="flex min-w-0 flex-col gap-3 rounded-xl border border-border bg-surface p-4">
      <div className="min-w-0">
        <h3 id={headingId} className="text-base font-semibold">
          {label}
        </h3>
        {sports.length > 0 ? <p className="text-sm text-muted">{t('analytics.zones.sports', { sports: sports.join(', ') })}</p> : null}
        <p className="text-sm text-muted">{custom ? t('analytics.zones.source.custom') : t('analytics.zones.source.default')}</p>
        {bands ? (
          <p className="text-sm text-muted">{t(method ? `analytics.zones.methods.${method}` : 'analytics.zones.methods.unknown')}</p>
        ) : null}
      </div>

      {bands ? (
        <table aria-label={t('analytics.zones.table.label', { metric: label })} className="w-full min-w-0 table-fixed border-collapse text-sm">
          <thead>
            <tr className="text-left text-muted">
              <th scope="col" className="w-[45%] py-1.5 pr-2 font-medium">
                {t('analytics.zones.table.zone')}
              </th>
              <th scope="col" className="py-1.5 pr-2 font-medium">
                {t('analytics.zones.table.from')}
              </th>
              <th scope="col" className="py-1.5 font-medium">
                {t('analytics.zones.table.to')}
              </th>
            </tr>
          </thead>
          <tbody>
            {bands.map((band) => (
              <tr key={band.number} className="border-t border-border align-top">
                <th scope="row" className="py-1.5 pr-2 text-left font-normal break-words">
                  {band.number} {zoneName(metric, band.number, t)}
                </th>
                <td className="py-1.5 pr-2 break-words">{boundText(band.lowerBound)}</td>
                <td className="py-1.5 break-words">{boundText(band.upperBound)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      ) : (
        <p className="text-muted">{t(omission ? `analytics.zones.omitted.${omission}` : 'analytics.zones.omitted.unknown')}</p>
      )}

      <Notice controller={notice} />

      {editing ? (
        <ZoneLimitsForm
          metric={metric}
          metricLabel={label}
          bands={bands}
          onSaved={() => {
            setEditing(false);
            notice.show('success', t('analytics.zones.notices.saved'));
          }}
          onCancel={() => {
            setEditing(false);
            editRef.current?.focus();
          }}
        />
      ) : null}

      <div className="flex flex-wrap gap-2">
        <Button
          ref={editRef}
          variant="secondary"
          aria-label={t('analytics.zones.editLabel', { metric: label })}
          onClick={() => {
            notice.clear();
            setConfirmingReset(false);
            setEditing(true);
          }}
        >
          {t('analytics.zones.edit')}
        </Button>
        {custom ? (
          <Button
            ref={resetRef}
            variant="ghost"
            aria-label={t('analytics.zones.resetLabel', { metric: label })}
            aria-expanded={confirmingReset}
            onClick={() => {
              notice.clear();
              setConfirmingReset(true);
            }}
          >
            {t('analytics.zones.reset')}
          </Button>
        ) : null}
      </div>

      {confirmingReset ? (
        <ConfirmBar
          text={t('analytics.zones.confirmReset')}
          confirmLabel={t('analytics.zones.confirmResetYes')}
          cancelLabel={t('analytics.zones.cancel')}
          busy={resetting}
          onConfirm={() => void reset()}
          onCancel={() => {
            setConfirmingReset(false);
            resetRef.current?.focus();
          }}
        />
      ) : null}
    </article>
  );
}

function zoneName(metric: ZoneMetric, number: number, t: TFunction): string {
  const names: Record<ZoneMetric, Record<number, string>> = {
    hr: {
      1: t('analytics.zones.names.hr.1'),
      2: t('analytics.zones.names.hr.2'),
      3: t('analytics.zones.names.hr.3'),
      4: t('analytics.zones.names.hr.4'),
      5: t('analytics.zones.names.hr.5'),
    },
    power: {
      1: t('analytics.zones.names.power.1'),
      2: t('analytics.zones.names.power.2'),
      3: t('analytics.zones.names.power.3'),
      4: t('analytics.zones.names.power.4'),
      5: t('analytics.zones.names.power.5'),
      6: t('analytics.zones.names.power.6'),
      7: t('analytics.zones.names.power.7'),
    },
    run_pace: {
      1: t('analytics.zones.names.run_pace.1'),
      2: t('analytics.zones.names.run_pace.2'),
      3: t('analytics.zones.names.run_pace.3'),
      4: t('analytics.zones.names.run_pace.4'),
      5: t('analytics.zones.names.run_pace.5'),
    },
    swim_pace: {
      1: t('analytics.zones.names.swim_pace.1'),
      2: t('analytics.zones.names.swim_pace.2'),
      3: t('analytics.zones.names.swim_pace.3'),
      4: t('analytics.zones.names.swim_pace.4'),
      5: t('analytics.zones.names.swim_pace.5'),
    },
  };
  return names[metric][number] ?? '';
}
