import { useQuery } from '@tanstack/react-query';
import { FilePlus2, Pencil, Plus, Wand2 } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, LoadingStatus, PageHeader } from '@/shared/ui';
import { fetchPlans, type PlanDraft, type PlanSummary, trainingPlanKeys } from '../data/trainingPlanApi';
import { ErrorBox } from '../display/ErrorBox';
import { Notice } from '../display/Notice';
import { useNotice } from '../display/useNotice';
import { DraftForm } from './DraftForm';
import { PlanEditor } from './PlanEditor';

// Piani periodizzati (REQ-013..REQ-021, REQ-035, REQ-038): elenco con stato di applicazione, nuovo piano, creazione da una bozza
// (stateless: le ipotesi si mostrano e nulla è salvato finché l'atleta non conferma), modifica, applicazione e confronto.

type View =
  | { mode: 'list' }
  | { mode: 'edit'; id?: string }
  | { mode: 'draft-form' }
  | { mode: 'draft'; draft: PlanDraft; raceName: string };

function PlanRow({ plan, onOpen }: { plan: PlanSummary; onOpen: () => void }) {
  const { t } = useTranslation();
  const goal = [plan.goalName, plan.goalDate].filter((part): part is string => !!part).join(', ');
  return (
    <li className="flex min-w-0 flex-col gap-3 rounded-lg border border-border bg-surface p-4 sm:flex-row sm:items-center sm:justify-between">
      <div className="min-w-0">
        <h3 className="text-base font-semibold break-words">{plan.name}</h3>
        <p className="text-sm text-muted">
          {t(`trainingPlan.library.sports.${plan.sport}`, { defaultValue: plan.sport })}
          {' · '}
          {t('trainingPlan.plans.list.weeks', { count: plan.weeks })}
          {' · '}
          {goal ? t('trainingPlan.plans.list.goal', { goal }) : t('trainingPlan.plans.list.noGoal')}
          {' · '}
          {plan.startDate ? t('trainingPlan.plans.list.applied', { date: plan.startDate }) : t('trainingPlan.plans.list.notApplied')}
        </p>
      </div>
      <Button variant="secondary" className="shrink-0 self-start sm:self-center" aria-label={t('trainingPlan.plans.list.open', { name: plan.name })} onClick={onOpen}>
        <Pencil aria-hidden="true" className="size-4" />
        {t('trainingPlan.plans.list.openShort')}
      </Button>
    </li>
  );
}

export function PlansPage() {
  const { t } = useTranslation();
  const [view, setView] = useState<View>({ mode: 'list' });
  const notice = useNotice();
  const newButton = useRef<HTMLButtonElement>(null);
  const returned = useRef(false);

  // Tornando all'elenco dal pulsante «Torna all'elenco» il focus va a «Nuovo piano»: il pulsante «Apri» usato non c'è più.
  useEffect(() => {
    if (view.mode === 'list' && returned.current) {
      returned.current = false;
      newButton.current?.focus();
    }
  }, [view]);

  const query = useQuery({
    queryKey: trainingPlanKeys.plans(),
    queryFn: ({ signal }) => fetchPlans(signal),
    retry: false,
    enabled: view.mode === 'list',
  });

  const backToList = () => {
    returned.current = true;
    notice.clear();
    setView({ mode: 'list' });
  };

  // Dopo la cancellazione si torna all'elenco e l'esito è annunciato (il focus va al messaggio).
  const deleted = (name: string) => {
    setView({ mode: 'list' });
    notice.show('success', t('trainingPlan.plans.delete.done', { name }));
  };

  return (
    <div className="min-w-0">
      <PageHeader title={t('trainingPlan.plans.title')} description={t('trainingPlan.plans.description')} />
      {view.mode === 'edit' ? (
        <PlanEditor key={view.id ?? 'new'} planId={view.id} onClose={backToList} onDeleted={deleted} />
      ) : view.mode === 'draft-form' ? (
        <DraftForm onClose={backToList} onDraft={(draft, raceName) => setView({ mode: 'draft', draft, raceName })} />
      ) : view.mode === 'draft' ? (
        <PlanEditor
          key="draft"
          draft={view.draft}
          draftName={view.raceName}
          onClose={backToList}
          onDeleted={deleted}
        />
      ) : (
        <div className="flex min-w-0 flex-col gap-4">
          <Notice controller={notice} />
          <div className="flex min-w-0 flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
            {query.data ? (
              <p className="text-sm text-muted">{t('trainingPlan.plans.list.count', { count: query.data.items.length, limit: query.data.limit })}</p>
            ) : (
              <span />
            )}
            <div className="flex flex-wrap gap-3">
              <Button ref={newButton} onClick={() => setView({ mode: 'edit' })}>
                <Plus aria-hidden="true" className="size-4" />
                {t('trainingPlan.plans.list.new')}
              </Button>
              <Button variant="secondary" onClick={() => setView({ mode: 'draft-form' })}>
                <Wand2 aria-hidden="true" className="size-4" />
                {t('trainingPlan.plans.list.newDraft')}
              </Button>
            </div>
          </div>
          {query.data ? (
            query.data.items.length === 0 ? (
              <p className="flex items-start gap-2 text-muted">
                <FilePlus2 aria-hidden="true" className="mt-0.5 size-5 shrink-0" />
                <span>{t('trainingPlan.plans.list.empty')}</span>
              </p>
            ) : (
              <ul aria-label={t('trainingPlan.plans.list.label')} className="m-0 flex min-w-0 list-none flex-col gap-3 p-0">
                {query.data.items.map((plan) => (
                  <PlanRow key={plan.id} plan={plan} onOpen={() => { notice.clear(); setView({ mode: 'edit', id: plan.id }); }} />
                ))}
              </ul>
            )
          ) : query.isError ? (
            <ErrorBox actionLabel={t('trainingPlan.plans.errors.retry')} onAction={() => void query.refetch()} actionDisabled={query.isFetching}>
              <p>{t('trainingPlan.plans.errors.load')}</p>
            </ErrorBox>
          ) : (
            <LoadingStatus label={t('trainingPlan.plans.list.loading')} />
          )}
        </div>
      )}
    </div>
  );
}
