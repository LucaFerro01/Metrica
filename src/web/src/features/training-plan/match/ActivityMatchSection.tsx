import { useQuery, useQueryClient } from '@tanstack/react-query';
import { type RefObject, useEffect, useId, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, LoadingStatus } from '@/shared/ui';
import { useAdherenceText, useStatusText } from '../calendar/entryText';
import { ratioPercent } from '../calendar/entryStatus';
import { formatDayLong } from '../data/dates';
import { MANUAL_WINDOW_DAYS, MATCH_TOLERANCE_PERCENT } from '../data/matchRules';
import {
  type ActivityMatch,
  deleteEntryMatch,
  type EntryMatch,
  type Failure,
  fetchActivityMatch,
  fetchEntryMatch,
  invalidateMatchQueries,
  putEntryMatch,
  type Result,
  TrainingPlanRequestError,
  trainingPlanKeys,
} from '../data/trainingPlanApi';
import { ErrorBox } from '../display/ErrorBox';
import { Notice } from '../display/Notice';
import { useLoadReasonText } from '../display/useLoadReasonText';
import { useNotice } from '../display/useNotice';
import { ChoosePanel } from './ChoosePanel';
import { DissolvePanel } from './DissolvePanel';
import { matchFailureText, needsReload } from './messages';

// «Allenamento abbinato» nel dettaglio di un'attività (REQ-029, REQ-037; AC-027; DEC-020). Mostra l'abbinamento dell'attività (automatico, a
// mano o nessuno), perché è andata così in parole (regola, punteggio, tolleranze), l'aderenza dell'allenamento e le azioni: Conferma (un
// automatico diventa a mano), Cambia (un altro allenamento dello stesso sport entro 3 giorni UTC) e Sciogli. Ogni scrittura porta `If-Match`
// con la versione della voce letta: un 409 ricarica e dice che le scelte non salvate sono scartate. Mai un testo del server.

type Panel = 'choose' | 'dissolve' | null;

export function ActivityMatchSection({ activityId }: { activityId: string }) {
  const { t } = useTranslation();
  const headingId = useId();
  const queryClient = useQueryClient();
  const notice = useNotice();
  const statusText = useStatusText();
  const [panel, setPanel] = useState<Panel>(null);
  const [panelError, setPanelError] = useState<string | undefined>();
  const [busy, setBusy] = useState(false);
  const triggers = useRef<Partial<Record<'choose' | 'dissolve', HTMLButtonElement | null>>>({});
  const refocus = useRef<'choose' | 'dissolve' | null>(null);

  const match = useQuery({
    queryKey: trainingPlanKeys.activityMatch(activityId),
    queryFn: ({ signal }) => fetchActivityMatch(activityId, signal),
    retry: false,
  });
  const current = match.data?.match ?? null;
  const entry = useQuery({
    queryKey: trainingPlanKeys.entryMatch(current?.entryId ?? ''),
    queryFn: ({ signal }) => fetchEntryMatch(current?.entryId ?? '', signal),
    enabled: current !== null,
    retry: false,
  });

  // Annullando, il focus torna al pulsante che aveva aperto il pannello.
  useEffect(() => {
    if (panel === null && refocus.current) {
      triggers.current[refocus.current]?.focus();
      refocus.current = null;
    }
  }, [panel]);

  const open = (next: Exclude<Panel, null>) => {
    notice.clear();
    setPanelError(undefined);
    setPanel(panel === next ? null : next);
    refocus.current = panel === next ? next : null;
  };
  const cancel = () => {
    refocus.current = panel;
    setPanelError(undefined);
    setPanel(null);
  };

  const title = (entryId: string | undefined): string => match.data?.candidates.find((candidate) => candidate.entryId === entryId)?.title ?? t('trainingPlan.match.unknownEntry');

  /** Esito di una scrittura: a successo rilegge ciò che ne dipende e annuncia; a errore dice in parole cosa fare (un 409 ricarica e scarta le scelte). */
  async function run(send: () => Promise<Result<EntryMatch>>, done: (data: EntryMatch) => string, inPanel: boolean) {
    setBusy(true);
    setPanelError(undefined);
    notice.clear();
    const result = await send();
    if (result.ok) {
      queryClient.setQueryData(trainingPlanKeys.entryMatch(result.data.entryId), result.data);
      await invalidateMatchQueries(queryClient);
      setPanel(null);
      setBusy(false);
      notice.show('success', done(result.data));
      return;
    }
    await failed(result.failure, inPanel);
    setBusy(false);
  }

  async function failed(failure: Failure, inPanel: boolean) {
    const text = matchFailureText(t, failure);
    if (needsReload(failure)) {
      await invalidateMatchQueries(queryClient);
      setPanel(null);
      notice.show('error', text);
    } else if (inPanel) {
      setPanelError(text);
    } else {
      notice.show('error', text);
    }
  }

  const confirm = () => {
    if (!current) return;
    void run(
      () => putEntryMatch(current.entryId, current.version, activityId),
      () => t('trainingPlan.match.done.confirmed'),
      false,
    );
  };
  const change = (candidate: ActivityMatch['candidates'][number]) => {
    const previous = current ? title(current.entryId) : undefined;
    void run(
      () => putEntryMatch(candidate.entryId, candidate.version, activityId),
      () => (previous ? t('trainingPlan.match.done.changed', { title: candidate.title, previous }) : t('trainingPlan.match.done.created', { title: candidate.title })),
      true,
    );
  };
  const dissolve = () => {
    if (!current) return;
    const name = title(current.entryId);
    void run(
      () => deleteEntryMatch(current.entryId, current.version),
      () => t('trainingPlan.match.done.dissolved', { title: name }),
      true,
    );
  };

  const reload = () => {
    void match.refetch();
    if (current) void entry.refetch();
  };
  const loading = match.isPending || (current !== null && entry.isPending);
  const failedRead = match.isError || (current !== null && entry.isError);
  // 404 su un'attività vista in precedenza (dopo una scrittura, per esempio) vuol dire che non c'è più: non «elaborazione in corso».
  const [seen, setSeen] = useState(false);
  if (match.data && !seen) setSeen(true);
  const missing = match.error instanceof TrainingPlanRequestError && match.error.kind === 'not-found';
  const gone = missing && seen;
  const notReady = missing && !seen;

  return (
    <section aria-labelledby={headingId} className="mt-8 min-w-0">
      <h2 id={headingId} className="text-lg font-semibold tracking-tight">
        {t('trainingPlan.match.title')}
      </h2>
      <div className="mt-3 flex min-w-0 flex-col gap-4">
        <Notice controller={notice} />
        {failedRead ? (
          <ErrorBox
            label={t('trainingPlan.match.errorLabel')}
            actionLabel={t('trainingPlan.match.retry')}
            onAction={reload}
            actionDisabled={match.isFetching || entry.isFetching}
          >
            <p>{gone ? t('trainingPlan.match.notFound') : notReady ? t('trainingPlan.match.notReady') : t('trainingPlan.match.error')}</p>
          </ErrorBox>
        ) : loading || !match.data ? (
          <LoadingStatus label={t('trainingPlan.match.loading')} />
        ) : (
          <MatchBody
            data={match.data}
            entryMatch={entry.data}
            title={title}
            statusText={statusText}
            panel={panel}
            panelError={panelError}
            busy={busy}
            triggers={triggers}
            onOpen={open}
            onCancel={cancel}
            onConfirm={confirm}
            onChange={change}
            onDissolve={dissolve}
          />
        )}
      </div>
    </section>
  );
}

interface MatchBodyProps {
  data: ActivityMatch;
  entryMatch: EntryMatch | undefined;
  title: (entryId: string | undefined) => string;
  statusText: ReturnType<typeof useStatusText>;
  panel: Panel;
  panelError: string | undefined;
  busy: boolean;
  triggers: RefObject<Partial<Record<'choose' | 'dissolve', HTMLButtonElement | null>>>;
  onOpen: (panel: Exclude<Panel, null>) => void;
  onCancel: () => void;
  onConfirm: () => void;
  onChange: (candidate: ActivityMatch['candidates'][number]) => void;
  onDissolve: () => void;
}

function MatchBody({ data, entryMatch, title, statusText, panel, panelError, busy, triggers, onOpen, onCancel, onConfirm, onChange, onDissolve }: MatchBodyProps) {
  const { t, i18n } = useTranslation();
  const locale = i18n.resolvedLanguage ?? 'it';
  const panelId = useId();
  const adherenceText = useAdherenceText();
  const reasonText = useLoadReasonText();
  const current = data.match;
  const currentCandidate = data.candidates.find((candidate) => candidate.isCurrent);
  const options = data.candidates.filter((candidate) => !candidate.isCurrent);
  const tss = (value: number) => new Intl.NumberFormat(locale, { maximumFractionDigits: 1 }).format(value);

  const setTrigger = (name: 'choose' | 'dissolve') => (element: HTMLButtonElement | null) => {
    if (triggers.current) triggers.current[name] = element;
  };

  const explanation = entryMatch?.explanation;
  let explanationText: string | null = null;
  if (current && explanation) {
    if (current.state === 'automatic') {
      // Solo i valori del servizio: il criterio che ha deciso e la SUA tolleranza. Senza criterio (o senza tolleranza) non si afferma nessuna percentuale.
      const criterion = explanation.criterion === 'duration' || explanation.criterion === 'distance' ? explanation.criterion : undefined;
      const tolerance = criterion ? ratioPercent(criterion === 'distance' ? explanation.distanceTolerance : explanation.durationTolerance, locale) : null;
      const base =
        criterion && tolerance
          ? t('trainingPlan.match.explanation.automatic', { criterion: t(`trainingPlan.match.explanation.criteria.${criterion}`), tolerance })
          : t('trainingPlan.match.explanation.automaticBare');
      explanationText =
        explanation.score === null
          ? base
          : `${base} ${t('trainingPlan.match.explanation.score', { score: new Intl.NumberFormat(locale, { minimumFractionDigits: 2, maximumFractionDigits: 2 }).format(explanation.score) })}`;
    } else {
      explanationText = t('trainingPlan.match.explanation.manual', { days: explanation.windowDays });
    }
  }

  const adherence = entryMatch?.adherence ?? null;
  const volume = adherenceText(adherence);
  const load = adherence?.load ?? null;
  const loadRatio = load ? ratioPercent(load.ratio, locale) : null;

  return (
    <>
      {current ? (
        <div className="flex min-w-0 flex-col gap-2 rounded-lg border border-border bg-surface p-4">
          <p className="font-semibold break-words">{title(current.entryId)}</p>
          {currentCandidate ? <p className="text-sm text-muted">{formatDayLong(currentCandidate.day, locale)}</p> : null}
          <p className="text-sm font-medium">{statusText({ state: 'matched', matchState: current.state, dissolvedReason: null }).primaryText}</p>
          {explanationText ? <p>{explanationText}</p> : null}
          {adherence ? (
            <>
              <p>{volume ? t('trainingPlan.calendar.adherence.line', { value: volume }) : t('trainingPlan.calendar.adherence.unavailable')}</p>
              <p>
                {load
                  ? loadRatio
                    ? t('trainingPlan.match.load.value', { performed: tss(load.performedTss), planned: tss(load.plannedTss), ratio: loadRatio })
                    : t('trainingPlan.match.load.valueNoRatio', { performed: tss(load.performedTss), planned: tss(load.plannedTss) })
                  : t('trainingPlan.match.load.unavailable', { reason: reasonText(adherence.loadUnavailableReason) })}
              </p>
            </>
          ) : null}
        </div>
      ) : (
        <div className="flex min-w-0 flex-col gap-2">
          <p>{t('trainingPlan.match.none')}</p>
          <p className="text-sm text-muted">{t('trainingPlan.match.rules', { percent: MATCH_TOLERANCE_PERCENT, days: MANUAL_WINDOW_DAYS })}</p>
          {options.length === 0 ? <p className="text-sm">{t('trainingPlan.match.noCandidates', { days: MANUAL_WINDOW_DAYS })}</p> : null}
        </div>
      )}

      {current || options.length > 0 ? (
        <div className="flex min-w-0 flex-wrap gap-2">
          {current?.state === 'automatic' ? (
            <Button variant="secondary" onClick={onConfirm} disabled={busy} aria-busy={busy}>
              {t('trainingPlan.match.actions.confirm')}
            </Button>
          ) : null}
          {options.length > 0 ? (
            <Button variant="secondary" ref={setTrigger('choose')} aria-expanded={panel === 'choose'} aria-controls={panel === 'choose' ? panelId : undefined} onClick={() => onOpen('choose')}>
              {current ? t('trainingPlan.match.actions.change') : t('trainingPlan.match.actions.choose')}
            </Button>
          ) : null}
          {current ? (
            <Button variant="secondary" ref={setTrigger('dissolve')} aria-expanded={panel === 'dissolve'} aria-controls={panel === 'dissolve' ? panelId : undefined} onClick={() => onOpen('dissolve')}>
              {t('trainingPlan.match.actions.dissolve')}
            </Button>
          ) : null}
        </div>
      ) : null}

      {panel === 'choose' || (panel === 'dissolve' && current) ? (
        <div id={panelId} className="contents">
          {panel === 'choose' ? <ChoosePanel candidates={options} busy={busy} error={panelError} onChoose={onChange} onCancel={onCancel} /> : null}
          {panel === 'dissolve' && current ? <DissolvePanel title={title(current.entryId)} busy={busy} error={panelError} onConfirm={onDissolve} onCancel={onCancel} /> : null}
        </div>
      ) : null}
    </>
  );
}
