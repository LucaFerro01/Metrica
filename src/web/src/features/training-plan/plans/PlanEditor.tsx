import { useQuery, useQueryClient } from '@tanstack/react-query';
import { ArrowLeft } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, LoadingStatus } from '@/shared/ui';
import { type PlanDocument } from '../data/planDocument';
import { readPlanDocument } from '../data/planDocument';
import { withoutStartDate } from '../data/planOps';
import { fetchPlan, invalidateMatchQueries, type PlanDraft, type PlanWarning, TrainingPlanRequestError, trainingPlanKeys } from '../data/trainingPlanApi';
import { ErrorBox } from '../display/ErrorBox';
import { Notice } from '../display/Notice';
import { useNotice } from '../display/useNotice';
import { ApplyPanel } from './ApplyPanel';
import { ComparisonPanel } from './ComparisonPanel';
import { DeletePanel } from './DeletePanel';
import { DiscardPanel } from './DiscardPanel';
import { DraftIntro } from './DraftIntro';
import { PlanForm } from './PlanForm';

// Editor di un piano (REQ-013..REQ-021): contenitore che legge il piano, gestisce messaggi e conflitto (409) e tiene fuori dal modulo
// (quindi senza rimontarli a ogni nuova versione) l'applicazione al calendario, il confronto e la cancellazione, che usano la
// versione SALVATA del piano.

interface PlanEditorProps {
  /** Piano da modificare; assente per uno nuovo o per una bozza. */
  planId?: string;
  /** Bozza generata dal servizio, non ancora salvata. */
  draft?: PlanDraft;
  draftName?: string;
  onClose: () => void;
  onDeleted: (name: string) => void;
}

export function PlanEditor({ planId, draft, draftName, onClose, onDeleted }: PlanEditorProps) {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const notice = useNotice();
  const [currentId, setCurrentId] = useState(planId);
  const [conflict, setConflict] = useState(false);
  const [reloads, setReloads] = useState(0);
  const [dirty, setDirty] = useState(false);
  const [discarding, setDiscarding] = useState(false);
  const backRef = useRef<HTMLButtonElement>(null);
  const restoreBack = useRef(false);
  // All'apertura dell'editor il focus va al titolo (una sola volta: i ricaricamenti dopo un salvataggio non lo rubano al messaggio).
  const focusTitleRef = useRef(true);

  const query = useQuery({
    queryKey: trainingPlanKeys.plan(currentId ?? 'new'),
    queryFn: ({ signal }) => fetchPlan(currentId ?? '', signal),
    enabled: currentId !== undefined,
    retry: false,
    // Il piano non si riscrive sotto le mani dell'atleta: si rilegge solo su sua richiesta («Ricarica») o dopo un'applicazione.
    staleTime: Infinity,
    refetchOnWindowFocus: false,
  });
  const detail = query.data;
  const savedDocument = detail ? readPlanDocument(detail.document) : undefined;

  // Si esce subito, tranne quando si scarterebbe qualcosa che non è salvato: una bozza non ancora confermata o modifiche non salvate.
  const unsavedDraft = !detail && draft !== undefined;
  const needsConfirm = unsavedDraft || dirty;
  useEffect(() => {
    if (!discarding && restoreBack.current) {
      restoreBack.current = false;
      backRef.current?.focus();
    }
  }, [discarding]);
  const back = (
    <Button ref={backRef} variant="ghost" onClick={needsConfirm ? () => setDiscarding(true) : onClose} className="self-start">
      <ArrowLeft aria-hidden="true" className="size-4" />
      {t('trainingPlan.plans.back')}
    </Button>
  );

  // Il confronto e la dashboard dipendono dal documento del piano: dopo un salvataggio o una ricarica si rileggono.
  const refreshDerived = (id: string | undefined) => {
    // Il piano cambia confronto, Dashboard (piano attivo) e, se tocca le voci, calendario e abbinamenti.
    void invalidateMatchQueries(queryClient);
    if (id !== undefined) void queryClient.invalidateQueries({ queryKey: trainingPlanKeys.planComparison(id) });
  };

  const reload = async () => {
    setConflict(false);
    notice.clear();
    await queryClient.invalidateQueries({ queryKey: trainingPlanKeys.plan(currentId ?? 'new') });
    refreshDerived(currentId);
    setReloads((count) => count + 1);
    notice.show('success', t('trainingPlan.plans.editor.reloaded'));
  };

  if (currentId !== undefined && detail === undefined) {
    if (query.isError) {
      const notFound = query.error instanceof TrainingPlanRequestError && query.error.kind === 'not-found';
      return (
        <div className="flex min-w-0 flex-col gap-4">
          {back}
          <ErrorBox actionLabel={notFound ? undefined : t('trainingPlan.plans.errors.retry')} onAction={() => void query.refetch()} actionDisabled={query.isFetching}>
            <p>{t(notFound ? 'trainingPlan.plans.errors.notFound' : 'trainingPlan.plans.errors.loadPlan')}</p>
          </ErrorBox>
        </div>
      );
    }
    return (
      <div className="flex min-w-0 flex-col gap-4">
        <Notice controller={notice} />
        <LoadingStatus label={t('trainingPlan.plans.editor.loading')} />
      </div>
    );
  }

  if (detail && !savedDocument) {
    return (
      <div className="flex min-w-0 flex-col gap-4">
        {back}
        <ErrorBox>
          <p>{t('trainingPlan.plans.errors.format')}</p>
        </ErrorBox>
      </div>
    );
  }

  // La data di inizio la scrive solo l'applicazione (e apre la finestra del piano, DEC-021): una bozza non la porta nel piano che crea, ma la
  // propone all'applicazione.
  const rawDraft: PlanDocument | undefined = draft ? readPlanDocument(draft.plan) : undefined;
  const draftDocument: PlanDocument | undefined = rawDraft ? withoutStartDate(rawDraft) : undefined;
  const suggestedStart = rawDraft?.startDate;
  if (!detail && draft && !draftDocument) {
    return (
      <div className="flex min-w-0 flex-col gap-4">
        {back}
        <ErrorBox>
          <p>{t('trainingPlan.plans.errors.format')}</p>
        </ErrorBox>
      </div>
    );
  }
  const draftWarnings: PlanWarning[] | undefined = !detail && draft ? draft.warnings : undefined;

  return (
    <div className="flex min-w-0 flex-col gap-6">
      {back}
      {discarding ? (
        <DiscardPanel
          kind={unsavedDraft ? 'draft' : 'changes'}
          onDiscard={onClose}
          onKeep={() => {
            restoreBack.current = true;
            setDiscarding(false);
          }}
        />
      ) : null}
      <Notice controller={notice} />
      {conflict ? (
        <ErrorBox actionLabel={t('trainingPlan.plans.editor.reload')} onAction={() => void reload()}>
          <p>{t('trainingPlan.plans.editor.conflict')}</p>
        </ErrorBox>
      ) : null}
      {!detail && draft ? <DraftIntro assumptions={draft.assumptions} /> : null}
      <PlanForm
        key={`${detail?.id ?? 'new'}:${detail?.version ?? 0}:${reloads}`}
        detail={detail}
        savedDocument={savedDocument}
        draftDocument={draftDocument}
        draftName={draftName}
        draftWarnings={draftWarnings}
        draftStart={suggestedStart}
        isDraft={!detail && !!draft}
        focusTitleRef={focusTitleRef}
        onDirtyChange={setDirty}
        onConflict={() => {
          notice.clear();
          setConflict(true);
        }}
        onSaved={(saved, created) => {
          setConflict(false);
          setCurrentId(saved.id);
          queryClient.setQueryData(trainingPlanKeys.plan(saved.id), saved);
          void queryClient.invalidateQueries({ queryKey: trainingPlanKeys.plans() });
          refreshDerived(saved.id);
          notice.show('success', t(created ? 'trainingPlan.plans.editor.created' : 'trainingPlan.plans.editor.saved'));
        }}
        onFailure={(text) => notice.show('error', text)}
      />
      {detail && savedDocument ? (
        <>
          <ApplyPanel
            detail={detail}
            document={savedDocument}
            dirty={dirty}
            suggestedDay={suggestedStart}
            onConflict={() => {
              notice.clear();
              setConflict(true);
            }}
          />
          <ComparisonPanel planId={detail.id} applied={savedDocument.startDate !== undefined} />
          <DeletePanel
            detail={detail}
            onConflict={() => {
              notice.clear();
              setConflict(true);
            }}
            onFailure={(text) => notice.show('error', text)}
            onDeleted={() => {
              void queryClient.invalidateQueries({ queryKey: trainingPlanKeys.plans() });
              // Le voci del piano restano nel calendario, ma finestra del piano attivo, Dashboard e abbinamenti cambiano.
              void invalidateMatchQueries(queryClient);
              queryClient.removeQueries({ queryKey: trainingPlanKeys.plan(detail.id) });
              queryClient.removeQueries({ queryKey: trainingPlanKeys.planComparison(detail.id) });
              onDeleted(detail.name);
            }}
          />
        </>
      ) : null}
    </div>
  );
}
