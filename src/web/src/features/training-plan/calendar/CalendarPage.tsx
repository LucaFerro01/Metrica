import { keepPreviousData, useQuery, useQueryClient } from '@tanstack/react-query';
import { CalendarPlus, ChevronLeft, ChevronRight } from 'lucide-react';
import { useMemo, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, LoadingStatus, PageHeader, SegmentedControl } from '@/shared/ui';
import { addDays, addMonths, formatUtcDay, isoWeek, monthEnd, monthGridRange, monthStart, todayUtc, weekRange, type DayRange } from '../data/dates';
import { type Failure, fetchCalendar, invalidateMatchQueries, TrainingPlanRequestError, trainingPlanKeys } from '../data/trainingPlanApi';
import { ErrorBox } from '../display/ErrorBox';
import { Notice } from '../display/Notice';
import { useNotice } from '../display/useNotice';
import { AddEntryPanel } from './AddEntryPanel';
import { indexCalendar } from './calendarIndex';
import { EntriesTable } from './EntriesTable';
import { IcsPanel } from './IcsPanel';
import { calendarFailureText } from './messages';
import { MonthView } from './MonthView';
import { WeekTotals } from './WeekTotals';
import { WeekView } from './WeekView';

// Calendario degli allenamenti (REQ-034, REQ-038, AC-025). Giorni UTC e settimane ISO (lunedì-domenica), come il servizio. Due viste:
// settimana (sette sezioni giornaliere) e mese (griglia a sette colonne e giorno scelto sotto). Ogni voce porta stato, aderenza e carico
// pianificato e le azioni Sposta, Copia, Modifica ed Elimina; il carico pianificato è anche per giorno e per settimana, con la
// parzialità sempre dichiarata. Tabella equivalente, esportazione ICS e «Pianifica» da un template completano la pagina.

type View = 'week' | 'month';

function rangeOf(view: View, anchor: string): DayRange {
  return view === 'week' ? weekRange(anchor) : monthGridRange(anchor);
}

function failureOf(error: unknown): Failure {
  if (error instanceof TrainingPlanRequestError && error.kind !== 'network') return { kind: 'problem', status: error.status ?? 0, code: error.code, fields: [] };
  return { kind: 'network' };
}

export function CalendarPage() {
  const { t, i18n } = useTranslation();
  const locale = i18n.resolvedLanguage ?? 'it';
  const queryClient = useQueryClient();
  const notice = useNotice();
  const [view, setView] = useState<View>('week');
  const [anchor, setAnchor] = useState(() => todayUtc());
  const [selected, setSelected] = useState(anchor);
  // L'ultimo giorno scelto «a mano» (clic, «Oggi», cambio vista): lo scorrimento per mesi ne tiene il giorno del mese (31 gen → 28 feb → 31 mar).
  const [origin, setOrigin] = useState(anchor);
  const [adding, setAdding] = useState<{ day: string } | null>(null);
  const addTrigger = useRef<HTMLElement | null>(null);

  const range = rangeOf(view, anchor);
  const query = useQuery({
    queryKey: trainingPlanKeys.calendar(range),
    queryFn: ({ signal }) => fetchCalendar(range, signal),
    retry: false,
    // Cambiando periodo o vista si tengono i dati di prima (attenuati, con «Aggiornamento in corso…») finché arrivano i nuovi: niente sfarfallio.
    placeholderData: keepPreviousData,
  });
  // Cosa si disegna: il periodo dei dati che si hanno (con i segnaposto, quello di prima), non quello appena richiesto.
  const [shown, setShown] = useState({ view, anchor, selected });
  if (!query.isPlaceholderData && query.data && (shown.view !== view || shown.anchor !== anchor || shown.selected !== selected)) setShown({ view, anchor, selected });
  const refreshing = query.isPlaceholderData;
  const shownRange = rangeOf(shown.view, shown.anchor);
  const index = useMemo(() => (query.data ? indexCalendar(query.data) : undefined), [query.data]);
  // «Oggi» è quello del servizio (autorevole) quando c'è, altrimenti il giorno UTC dell'orologio.
  const today = query.data?.today ?? todayUtc();

  const goTo = (day: string) => {
    setAnchor(day);
    setSelected(day);
    setOrigin(day);
  };
  /** Mese precedente o successivo: il giorno del mese è quello scelto per ultimo (limitato alla fine del mese), non quello a cui l'ultimo passo ha ripiegato. */
  const stepMonth = (direction: 1 | -1) => {
    const first = addMonths(monthStart(anchor), direction);
    const day = `${first.slice(0, 8)}${String(Math.min(Number(origin.slice(8, 10)), Number(monthEnd(first).slice(8, 10)))).padStart(2, '0')}`;
    setAnchor(day);
    setSelected(day);
  };
  const step = (direction: 1 | -1) => (view === 'week' ? goTo(addDays(anchor, 7 * direction)) : stepMonth(direction));
  const selectDay = (day: string) => {
    setSelected(day);
    setOrigin(day);
  };
  const refresh = () => invalidateMatchQueries(queryClient);

  const closeAdd = () => {
    setAdding(null);
    const trigger = addTrigger.current;
    addTrigger.current = null;
    // Il pulsante che ha aperto il modulo c'è ancora (non è cambiata la pagina): il focus ci torna.
    setTimeout(() => {
      if (trigger?.isConnected) trigger.focus();
    }, 0);
  };
  const openAdd = (day: string, trigger: HTMLElement) => {
    addTrigger.current = trigger;
    setAdding({ day });
  };

  /** Esito positivo di un'azione: messaggio (che prende il focus) e, se la voce è finita fuori dall'intervallo, ci si porta lì. */
  const saved = (text: string, day?: string) => {
    notice.show('success', text);
    if (adding) {
      setAdding(null);
      addTrigger.current = null;
    }
    if (day === undefined) return;
    const visible = rangeOf(view, anchor);
    if (day < visible.from || day > visible.to) goTo(day);
    else if (view === 'month') setSelected(day);
  };

  const reload = () => {
    void refresh().then(() => notice.show('success', t('trainingPlan.calendar.errors.reloaded')));
  };

  // Cambiando vista l'ancora è il giorno scelto (nel mese può non essere quello da cui si era partiti), così la settimana è la sua.
  const switchView = (next: View) => {
    setView(next);
    setAnchor(selected);
    setOrigin(selected);
  };

  const rangeLabel =
    view === 'week'
      ? t('trainingPlan.calendar.range.week', {
          week: isoWeek(range.from).week,
          from: formatUtcDay(range.from, locale, { day: 'numeric', month: 'short' }),
          to: formatUtcDay(range.to, locale, { day: 'numeric', month: 'short', year: 'numeric' }),
        })
      : formatUtcDay(anchor, locale, { month: 'long', year: 'numeric' });

  return (
    <div className="min-w-0">
      <PageHeader title={t('trainingPlan.calendar.title')} description={t('trainingPlan.calendar.description')} />
      <div className="flex min-w-0 flex-col gap-4">
        <div role="toolbar" aria-label={t('trainingPlan.calendar.nav.label')} className="flex min-w-0 flex-wrap items-center gap-2">
          <SegmentedControl
            label={t('trainingPlan.calendar.view.label')}
            value={view}
            onChange={switchView}
            options={[
              { value: 'week', label: t('trainingPlan.calendar.view.week'), content: t('trainingPlan.calendar.view.week') },
              { value: 'month', label: t('trainingPlan.calendar.view.month'), content: t('trainingPlan.calendar.view.month') },
            ]}
          />
          <Button variant="secondary" aria-label={t('trainingPlan.calendar.nav.previous')} onClick={() => step(-1)}>
            <ChevronLeft aria-hidden="true" className="size-4" />
          </Button>
          <Button variant="secondary" onClick={() => goTo(todayUtc())}>
            {t('trainingPlan.calendar.nav.today')}
          </Button>
          <Button variant="secondary" aria-label={t('trainingPlan.calendar.nav.next')} onClick={() => step(1)}>
            <ChevronRight aria-hidden="true" className="size-4" />
          </Button>
          <Button className="sm:ml-auto" onClick={(event) => openAdd(selected, event.currentTarget)}>
            <CalendarPlus aria-hidden="true" className="size-4" />
            {t('trainingPlan.calendar.add.open')}
          </Button>
        </div>
        <h2 aria-live="polite" className="text-xl font-semibold">
          {rangeLabel}
        </h2>
        <p className="text-sm text-muted">{t('trainingPlan.calendar.utc.note', { day: today })}</p>
        <Notice controller={notice} />
        {adding ? <AddEntryPanel key={adding.day} initialDay={adding.day} onCancel={closeAdd} onSaved={saved} /> : null}
        {refreshing ? (
          <p role="status" className="text-sm text-muted">
            {t('trainingPlan.calendar.refreshing')}
          </p>
        ) : null}
        {query.isError ? (
          <ErrorBox actionLabel={t('trainingPlan.calendar.errors.retry')} onAction={() => void query.refetch()} actionDisabled={query.isFetching}>
            <p>{calendarFailureText(t, failureOf(query.error))}</p>
          </ErrorBox>
        ) : !query.data || !index ? (
          <LoadingStatus label={t('trainingPlan.calendar.loading')} />
        ) : (
          <div aria-busy={refreshing} className={refreshing ? 'flex min-w-0 flex-col gap-4 opacity-60 transition-opacity' : 'flex min-w-0 flex-col gap-4'}>
            {query.data.entries.length === 0 ? <p className="text-muted">{t('trainingPlan.calendar.empty')}</p> : null}
            {shown.view === 'week' ? (
              <WeekView anchor={shown.anchor} today={today} index={index} locale={locale} onAdd={openAdd} onSaved={saved} onReload={reload} />
            ) : (
              <MonthView
                anchor={shown.anchor}
                selected={shown.selected}
                today={today}
                index={index}
                locale={locale}
                onSelect={selectDay}
                onStepMonth={stepMonth}
                onAdd={openAdd}
                onSaved={saved}
                onReload={reload}
              />
            )}
            <WeekTotals range={shownRange} index={index} locale={locale} />
            <EntriesTable range={shownRange} entries={query.data.entries} index={index} locale={locale} />
          </div>
        )}
        <IcsPanel range={range} />
      </div>
    </div>
  );
}
