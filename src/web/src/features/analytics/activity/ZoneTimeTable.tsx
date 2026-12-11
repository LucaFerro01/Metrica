import { useTranslation } from 'react-i18next';
import { formatPace } from '../data/units';
import { ZONE_RULES } from '../data/zoneRules';
import { ScrollRegion } from '../display/ScrollRegion';
import { useReadFormat } from '../display/useReadFormat';
import { knownZoneMethod, zoneName } from '../zones/zoneNames';
import type { ZoneTableModel } from './activityModel';

/**
 * Tempo nelle zone di una metrica (REQ-010, REQ-028): una tabella con il nome della zona (dalle traduzioni, per metrica e numero),
 * i limiti, il tempo e la quota sul totale. La barra accanto alla quota è solo un aiuto visivo (`aria-hidden`): ogni valore è anche
 * scritto, quindi nulla dipende dal colore. La tabella sta in una regione che scorre al proprio interno se a 375 px non entra.
 */
export function ZoneTimeTable({ table }: { table: ZoneTableModel }) {
  const { t } = useTranslation();
  const format = useReadFormat();
  const rule = ZONE_RULES[table.metric];
  const metricLabel = t(`analytics.zones.metrics.${table.metric}`);
  const title = t('analytics.activity.zones.title', { metric: metricLabel });
  const method = knownZoneMethod(table.method);

  /** Un limite con la sua unità; «senza limite» per una zona aperta. Per i ritmi i secondi diventano `m:ss`. */
  const bound = (value: number | null): string => {
    if (value === null) return t('analytics.zones.table.open');
    if (!Number.isFinite(value)) return t('common.unavailable');
    return rule.pace ? `${formatPace(value) ?? ''} ${rule.unit}` : `${format.number(value, 1)} ${rule.unit}`;
  };

  return (
    <div className="min-w-0">
      <h3 className="text-base font-semibold">{title}</h3>
      <p className="text-sm text-muted">{t(method ? `analytics.zones.methods.${method}` : 'analytics.zones.methods.unknown')}</p>
      <p className="mb-2 text-sm text-muted">{t('analytics.activity.zones.total', { time: format.duration(table.totalSeconds) })}</p>
      <ScrollRegion label={title}>
        <table aria-label={title} className="w-full table-fixed border-collapse text-xs min-[460px]:text-sm">
          <thead>
            <tr className="text-left text-muted">
              <th scope="col" className="w-[34%] px-2 py-2 font-medium">
                {t('analytics.zones.table.zone')}
              </th>
              <th scope="col" className="w-[17%] px-2 py-2 font-medium">
                {t('analytics.zones.table.from')}
              </th>
              <th scope="col" className="w-[17%] px-2 py-2 font-medium">
                {t('analytics.zones.table.to')}
              </th>
              <th scope="col" className="w-[14%] px-2 py-2 font-medium">
                {t('analytics.activity.zones.time')}
              </th>
              <th scope="col" className="w-[18%] px-2 py-2 font-medium">
                {t('analytics.activity.zones.share')}
              </th>
            </tr>
          </thead>
          <tbody>
            {table.rows.map((row) => {
              const name = zoneName(table.metric, row.number, t);
              return (
                <tr key={row.number} className="border-t border-border align-top">
                  <th scope="row" className="px-2 py-2 text-left font-normal break-words">
                    {name ? `${row.number} ${name}` : t('analytics.activity.zones.unnamed', { number: row.number })}
                  </th>
                  <td className="px-2 py-2 break-words">{bound(row.from)}</td>
                  <td className="px-2 py-2 break-words">{bound(row.to)}</td>
                  <td className="px-2 py-2 break-words">{format.duration(row.seconds)}</td>
                  <td className="px-2 py-2">
                    <span className="block break-words">{format.fixed(row.percent, 1)}%</span>
                    <span data-zone-bar aria-hidden="true" className="mt-1 block h-1.5 w-full overflow-hidden rounded-full bg-border">
                      <span className="block h-full rounded-full" style={{ width: `${row.percent}%`, backgroundColor: 'var(--chart-1)' }} />
                    </span>
                  </td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </ScrollRegion>
    </div>
  );
}
