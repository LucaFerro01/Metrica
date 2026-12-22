import { useQueryClient } from '@tanstack/react-query';
import type { TFunction } from 'i18next';
import { Link } from '@tanstack/react-router';
import { CalendarPlus } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { CALENDAR_ROUTE } from '@/shared/lib/routes';
import { Button, buttonClassName } from '@/shared/ui';
import { DayField } from '../calendar/DayField';
import { addDays, todayUtc, weekStart } from '../data/dates';
import type { PlanDocument } from '../data/planDocument';
import { planStart } from '../data/planOps';
import { applyPlan, invalidateMatchQueries, type PlanApplyResult, type PlanDetail, trainingPlanKeys } from '../data/trainingPlanApi';
import { ErrorBox } from '../display/ErrorBox';
import { failureText, fieldErrorText, isVersionConflict } from './messages';

// Applicazione e riapplicazione del piano al calendario (REQ-017, REQ-018, DEC-007): usa la versione SALVATA del piano, quindi con
// modifiche non salvate è disabilitata. La riapplicazione chiede conferma e riporta quante voci ha sostituito e quante ha preservato.

interface ApplyPanelProps {
  detail: PlanDetail;
  /** Documento salvato (già validato nella forma). */
  document: PlanDocument;
  dirty: boolean;
  /** Data di inizio scelta per la bozza da cui nasce il piano: è la proposta dell'applicazione (il piano non la porta finché non lo si applica). */
  suggestedDay?: string;
  onConflict: () => void;
}

/** Il lunedì della settimana successiva a oggi (UTC), o oggi se è lunedì: una proposta, che l'atleta può cambiare. */
function nextMonday(): string {
  const today = todayUtc();
  const monday = weekStart(today);
  return monday >= today ? monday : addDays(monday, 7);
}

const REASONS = ['past', 'matched', 'modified'] as const;

function preservedText(t: TFunction, result: PlanApplyResult): string {
  const counts = new Map<string, number>();
  for (const entry of result.preservedEntries) {
    const key = REASONS.find((reason) => reason === entry.reason) ?? 'unknown';
    counts.set(key, (counts.get(key) ?? 0) + 1);
  }
  const listed = result.preservedEntries.length;
  if (result.preserved > listed) counts.set('unknown', (counts.get('unknown') ?? 0) + result.preserved - listed);
  const parts = [...REASONS, 'unknown' as const].filter((key) => counts.has(key)).map((key) => t(`trainingPlan.plans.apply.reasons.${key}`, { count: counts.get(key) }));
  return parts.length === 0
    ? t('trainingPlan.plans.apply.preserved', { count: result.preserved })
    : t('trainingPlan.plans.apply.preservedWithReasons', { count: result.preserved, reasons: parts.join(', ') });
}

export function ApplyPanel({ detail, document, dirty, suggestedDay, onConflict }: ApplyPanelProps) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const applied = document.startDate !== undefined;
  const [day, setDay] = useState(() => (document.startDate ? planStart(document)?.day : undefined) ?? suggestedDay ?? planStart(document)?.day ?? nextMonday());
  const [dayError, setDayError] = useState<string | undefined>();
  const [confirming, setConfirming] = useState(false);
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);
  const [result, setResult] = useState<PlanApplyResult | null>(null);
  const resultRef = useRef<HTMLElement>(null);
  const cancelRef = useRef<HTMLButtonElement>(null);
  const applyRef = useRef<HTMLButtonElement>(null);
  const restoreFocus = useRef(false);

  useEffect(() => {
    if (result) resultRef.current?.focus();
  }, [result]);
  useEffect(() => {
    if (confirming) cancelRef.current?.focus();
    else if (restoreFocus.current) {
      restoreFocus.current = false;
      applyRef.current?.focus();
    }
  }, [confirming]);

  const run = async () => {
    if (busy) return;
    if (day === '') {
      setDayError(fieldErrorText(t, 'required'));
      return;
    }
    setBusy(true);
    setFailure(null);
    setConfirming(false);
    const outcome = await applyPlan(detail.id, detail.version, day);
    setBusy(false);
    if (outcome.ok) {
      const applied_ = outcome.data;
      // Il piano ha ora la data di inizio e una versione nuova: si aggiorna subito la cache (poi si rilegge dal servizio).
      queryClient.setQueryData<PlanDetail>(trainingPlanKeys.plan(detail.id), (old) =>
        old ? { ...old, startDate: applied_.startDate, version: applied_.version, document: { ...old.document, startDate: applied_.startDate } as unknown as PlanDetail['document'] } : old,
      );
      void queryClient.invalidateQueries({ queryKey: trainingPlanKeys.plan(detail.id) });
      void queryClient.invalidateQueries({ queryKey: trainingPlanKeys.plans() });
      // Le voci generate cambiano calendario, Dashboard, confronto del piano e abbinamenti delle attività.
      void invalidateMatchQueries(queryClient);
      setResult(applied_);
      return;
    }
    if (isVersionConflict(outcome.failure)) {
      onConflict();
      return;
    }
    setFailure(failureText(t, outcome.failure, 'apply'));
  };

  const start = () => {
    if (applied && !confirming) {
      if (day === '') {
        setDayError(fieldErrorText(t, 'required'));
        return;
      }
      setConfirming(true);
      return;
    }
    void run();
  };

  return (
    <section aria-labelledby="plans-apply" className="flex min-w-0 flex-col gap-3 border-t border-border pt-6">
      <h3 id="plans-apply" className="text-lg font-semibold">
        {t('trainingPlan.plans.apply.title')}
      </h3>
      <p className="text-sm text-muted">{t('trainingPlan.plans.apply.intro')}</p>
      <div className="sm:w-72">
        <DayField
          label={t('trainingPlan.plans.apply.day')}
          hint={t('trainingPlan.plans.apply.dayHint')}
          value={day}
          error={dayError}
          onChange={(value) => {
            setDay(value);
            setDayError(undefined);
          }}
        />
      </div>
      {dirty ? <p className="text-sm text-muted">{t('trainingPlan.plans.apply.dirty')}</p> : null}
      {confirming ? (
        <div className="flex min-w-0 flex-col gap-3 rounded-lg border border-border bg-surface p-3">
          <p>{t('trainingPlan.plans.apply.reapplyWarning')}</p>
          <div className="flex flex-wrap gap-3">
            <Button onClick={() => void run()} disabled={busy}>
              {t('trainingPlan.plans.apply.confirm')}
            </Button>
            <Button
              ref={cancelRef}
              variant="secondary"
              onClick={() => {
                restoreFocus.current = true;
                setConfirming(false);
              }}
            >
              {t('trainingPlan.plans.apply.cancel')}
            </Button>
          </div>
        </div>
      ) : (
        <div>
          <Button ref={applyRef} onClick={start} disabled={dirty || busy} aria-busy={busy}>
            <CalendarPlus aria-hidden="true" className="size-4" />
            {t(applied ? 'trainingPlan.plans.apply.reapply' : 'trainingPlan.plans.apply.action')}
          </Button>
        </div>
      )}
      {failure ? (
        <ErrorBox>
          <p>{failure}</p>
        </ErrorBox>
      ) : null}
      {result ? (
        <section
          ref={resultRef}
          tabIndex={-1}
          aria-label={t('trainingPlan.plans.apply.resultTitle')}
          className="flex min-w-0 flex-col gap-2 rounded-lg border border-border bg-surface p-3 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent"
        >
          <ul className="m-0 flex list-none flex-col gap-1 p-0">
            <li>{t('trainingPlan.plans.apply.replaced', { count: result.replaced })}</li>
            <li>{t('trainingPlan.plans.apply.added', { count: result.added })}</li>
            <li>{t('trainingPlan.plans.apply.unchanged', { count: result.unchanged })}</li>
            <li>{preservedText(t, result)}</li>
          </ul>
          <Link to={CALENDAR_ROUTE} className={buttonClassName('secondary', 'self-start')}>
            {t('trainingPlan.plans.apply.goToCalendar')}
          </Link>
        </section>
      ) : null}
    </section>
  );
}
