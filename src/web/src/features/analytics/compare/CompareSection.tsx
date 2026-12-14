import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { ArrowDown, ArrowUp, Minus } from 'lucide-react';
import { useId, useState, type FormEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';
import { analyticsKeys, fetchCompare, type CompareResponse, type MetricComparison, type TotalsComparison } from '../data/analyticsApi';
import { todayIso } from '../data/dates';
import { checkRange, lastAndPrevious, MAX_RANGE_DAYS, type DateRangeValue, type RangeCheck } from '../data/ranges';
import { DateRangeFields } from '../display/DateRangeFields';
import { Explanation } from '../display/Explanation';
import { QueryBody } from '../display/QueryBody';
import { ScrollRegion } from '../display/ScrollRegion';
import { useFocusInvalid } from '../display/useFocusInvalid';
import { directionOf, useReadFormat, type ReadFormat } from '../display/useReadFormat';
import { AnalysisSection } from '../page/AnalysisSection';
import { useReportRecomputing } from '../page/recomputingContext';

const PRESETS = [
  { key: 'weeks4', days: 28 },
  { key: 'days30', days: 30 },
  { key: 'weeks12', days: 84 },
] as const;
const DEFAULT_PRESET_DAYS = 28;

/**
 * Sezione Confronto tra due periodi (REQ-017, AC-016): il periodo A è la base, B è l'altro; per ogni grandezza (distanza, tempo in
 * movimento, dislivello, carico), totale e per sport, valore A, valore B, differenza B − A e variazione percentuale rispetto ad A.
 * Gli intervalli si scelgono con date (validate come dal servizio) o con confronti rapidi (es. ultime 4 settimane contro le 4 precedenti).
 */
export function CompareSection() {
  const { t } = useTranslation();
  const [applied, setApplied] = useState(() => lastAndPrevious(DEFAULT_PRESET_DAYS, todayIso()));
  const [a, setA] = useState<DateRangeValue>(applied.a);
  const [b, setB] = useState<DateRangeValue>(applied.b);
  const [checkA, setCheckA] = useState<RangeCheck | null>(null);
  const [checkB, setCheckB] = useState<RangeCheck | null>(null);
  const { ref, focusFirstInvalid } = useFocusInvalid<HTMLFormElement>();

  const query = useQuery({
    queryKey: analyticsKeys.compare(applied.a, applied.b),
    queryFn: ({ signal }) => fetchCompare(applied.a, applied.b, signal),
    retry: false,
    placeholderData: keepPreviousData,
  });
  useReportRecomputing('compare', query.data?.recomputing === true);

  function applyPreset(days: number) {
    const next = lastAndPrevious(days, todayIso());
    setA(next.a);
    setB(next.b);
    setCheckA(null);
    setCheckB(null);
    setApplied(next);
  }

  function submit(event: FormEvent) {
    event.preventDefault();
    const today = todayIso();
    const foundA = checkRange(a.from, a.to, today);
    const foundB = checkRange(b.from, b.to, today);
    setCheckA(foundA);
    setCheckB(foundB);
    if (foundA || foundB) {
      focusFirstInvalid();
      return;
    }
    setApplied({ a, b });
  }

  const today = todayIso();
  const hint = t('analytics.range.hint', { max: MAX_RANGE_DAYS });
  return (
    <AnalysisSection id="compare" title={t('analytics.sections.compare')} description={t('analytics.compare.description')}>
      <div className="flex min-w-0 flex-col gap-4">
        <div role="group" aria-label={t('analytics.compare.presets')} className="flex min-w-0 flex-wrap gap-2">
          {PRESETS.map((preset) => (
            <Button key={preset.key} variant="secondary" onClick={() => applyPreset(preset.days)}>
              {t(`analytics.compare.preset.${preset.key}`)}
            </Button>
          ))}
        </div>
        <form ref={ref} noValidate onSubmit={submit} className="flex min-w-0 flex-col gap-4">
          <div className="grid min-w-0 gap-4 md:grid-cols-2">
            <DateRangeFields
              legend={t('analytics.compare.legendA')}
              fromLabel={t('analytics.compare.fromA')}
              toLabel={t('analytics.compare.toA')}
              from={a.from}
              to={a.to}
              onFromChange={(from) => setA({ ...a, from })}
              onToChange={(to) => setA({ ...a, to })}
              check={checkA}
              today={today}
              period="A"
            />
            <DateRangeFields
              legend={t('analytics.compare.legendB')}
              fromLabel={t('analytics.compare.fromB')}
              toLabel={t('analytics.compare.toB')}
              from={b.from}
              to={b.to}
              onFromChange={(from) => setB({ ...b, from })}
              onToChange={(to) => setB({ ...b, to })}
              check={checkB}
              today={today}
              period="B"
            />
          </div>
          <p className="text-sm text-muted">{hint}</p>
          <Button type="submit" className="self-start">
            {t('analytics.compare.submit')}
          </Button>
        </form>
        <QueryBody query={query} loadingLabel={t('analytics.compare.loading')} scope="compare">
          {(data) => <CompareResult data={data} />}
        </QueryBody>
      </div>
    </AnalysisSection>
  );
}

const MEASURES = [
  { key: 'distance', unit: 'distance' },
  { key: 'movingTime', unit: 'duration' },
  { key: 'elevation', unit: 'elevation' },
  { key: 'tss', unit: 'load' },
] as const;

function isEmptyComparison(total: TotalsComparison): boolean {
  return MEASURES.every(({ key }) => total[key].a === 0 && total[key].b === 0);
}

function CompareResult({ data }: { data: CompareResponse }) {
  const { t } = useTranslation();
  const format = useReadFormat();
  if (isEmptyComparison(data.total)) {
    return (
      <p role="status" className="text-muted">
        {t('analytics.compare.empty')}
      </p>
    );
  }
  const scopes = [
    { key: 'total', title: t('analytics.compare.total'), comparison: data.total },
    ...data.bySport.map((entry) => ({ key: entry.sport, title: t(`activities.sport.${entry.sport}`), comparison: entry.comparison })),
  ];
  const showNote = scopes.some(({ comparison }) => MEASURES.some(({ key }) => comparison[key].percentChange === null));
  const range = (value: { from: string; to: string }) => t('analytics.compare.periodRange', { from: format.date(value.from), to: format.date(value.to) });
  return (
    <div className="flex min-w-0 flex-col gap-5">
      <p role="status" aria-live="polite" className="text-sm text-muted">
        {t('analytics.compare.ranges', { a: range(data.a), b: range(data.b) })}
      </p>
      {scopes.map((scope) => (
        <ScopeTable key={scope.key} title={scope.title} comparison={scope.comparison} format={format} />
      ))}
      {showNote ? <p className="text-sm text-muted">{t('analytics.compare.notComputableNote')}</p> : null}
      <Explanation subject={t('analytics.compare.explainSubject')} method={data.method} algorithmVersion={data.algorithmVersion} />
    </div>
  );
}

function ScopeTable({ title, comparison, format }: { title: string; comparison: TotalsComparison; format: ReadFormat }) {
  const { t } = useTranslation();
  const headingId = useId();
  const label = t('analytics.compare.tableLabel', { scope: title });
  const render = (unit: (typeof MEASURES)[number]['unit']) => (value: number): string => {
    switch (unit) {
      case 'distance':
        return format.distance(value);
      case 'duration':
        return format.duration(value);
      case 'elevation':
        return format.elevation(value);
      case 'load':
        return format.load(value);
    }
  };
  return (
    <div className="flex min-w-0 flex-col gap-2">
      <h3 id={headingId} className="text-base font-semibold">
        {title}
      </h3>
      <ScrollRegion label={label}>
        <table aria-label={label} className="w-full min-w-max border-collapse text-sm">
          <thead>
            <tr className="text-left text-muted">
              <th scope="col" className="px-3 py-2 font-medium">
                {t('analytics.compare.columns.measure')}
              </th>
              <th scope="col" className="px-3 py-2 text-right font-medium">
                {t('analytics.compare.columns.a')}
              </th>
              <th scope="col" className="px-3 py-2 text-right font-medium">
                {t('analytics.compare.columns.b')}
              </th>
              <th scope="col" className="px-3 py-2 text-right font-medium">
                {t('analytics.compare.columns.difference')}
              </th>
              <th scope="col" className="px-3 py-2 text-right font-medium">
                {t('analytics.compare.columns.change')}
              </th>
            </tr>
          </thead>
          <tbody>
            {MEASURES.map(({ key, unit }) => {
              const entry: MetricComparison = comparison[key];
              const text = render(unit);
              return (
                <tr key={key} className="border-t border-border">
                  <th scope="row" className="px-3 py-2 text-left font-normal whitespace-nowrap">
                    {t(`analytics.compare.measures.${key}`)}
                  </th>
                  <td className="px-3 py-2 text-right whitespace-nowrap">{text(entry.a)}</td>
                  <td className="px-3 py-2 text-right whitespace-nowrap">{text(entry.b)}</td>
                  <td className="px-3 py-2 text-right whitespace-nowrap">
                    <Difference value={entry.difference} text={format.signed(entry.difference, text)} />
                  </td>
                  <td className="px-3 py-2 text-right whitespace-nowrap">
                    <Change value={entry.percentChange} format={format} />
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

const ICONS = { up: ArrowUp, down: ArrowDown, flat: Minus } as const;

/** Differenza assoluta: segno, freccia (decorativa) e parola per gli screen reader: il significato non dipende dal colore. */
function Difference({ value, text }: { value: number; text: string }) {
  const { t } = useTranslation();
  const direction = directionOf(value);
  const Icon = ICONS[direction];
  return (
    <span data-direction={direction} className="inline-flex items-center justify-end gap-1">
      <Icon aria-hidden="true" className="size-4 shrink-0" />
      <span className="sr-only">{t(`analytics.compare.direction.${direction}`)}: </span>
      <span>{text}</span>
    </span>
  );
}

/** Variazione percentuale; assente (A vale zero) è «—» con testo accessibile, mai 0 o un numero inventato. */
function Change({ value, format }: { value: number | null; format: ReadFormat }) {
  const { t } = useTranslation();
  if (value === null || !Number.isFinite(value)) {
    return (
      <>
        <span aria-hidden="true">—</span>
        <span className="sr-only">{t('analytics.compare.notComputable')}</span>
      </>
    );
  }
  return <span>{format.percent(value)}</span>;
}
