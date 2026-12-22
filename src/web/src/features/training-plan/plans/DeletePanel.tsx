import { Trash2 } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';
import { deletePlan, type PlanDetail } from '../data/trainingPlanApi';
import { failureText, isVersionConflict } from './messages';

interface DeletePanelProps {
  detail: PlanDetail;
  onConflict: () => void;
  onFailure: (text: string) => void;
  onDeleted: () => void;
}

/** Cancellazione di un piano con conferma (REQ-020): le voci di calendario già generate restano, senza piano né fase. */
export function DeletePanel({ detail, onConflict, onFailure, onDeleted }: DeletePanelProps) {
  const { t } = useTranslation();
  const [confirming, setConfirming] = useState(false);
  const [busy, setBusy] = useState(false);
  const cancelRef = useRef<HTMLButtonElement>(null);
  const openRef = useRef<HTMLButtonElement>(null);
  const restoreFocus = useRef(false);

  useEffect(() => {
    if (confirming) cancelRef.current?.focus();
    else if (restoreFocus.current) {
      restoreFocus.current = false;
      openRef.current?.focus();
    }
  }, [confirming]);

  const remove = async () => {
    if (busy) return;
    setBusy(true);
    const result = await deletePlan(detail.id, detail.version);
    setBusy(false);
    if (result.ok) {
      onDeleted();
      return;
    }
    setConfirming(false);
    if (isVersionConflict(result.failure)) {
      onConflict();
      return;
    }
    onFailure(failureText(t, result.failure, 'delete'));
  };

  return (
    <section className="flex min-w-0 flex-col gap-3 border-t border-border pt-6">
      {confirming ? (
        <>
          <p className="break-words">{t('trainingPlan.plans.delete.prompt', { name: detail.name })}</p>
          <div className="flex flex-wrap gap-3">
            <Button variant="primary" onClick={() => void remove()} disabled={busy} aria-busy={busy}>
              <Trash2 aria-hidden="true" className="size-4" />
              {t('trainingPlan.plans.delete.confirm')}
            </Button>
            <Button
              ref={cancelRef}
              variant="secondary"
              onClick={() => {
                restoreFocus.current = true;
                setConfirming(false);
              }}
            >
              {t('trainingPlan.plans.delete.cancel')}
            </Button>
          </div>
        </>
      ) : (
        <div>
          <Button ref={openRef} variant="secondary" onClick={() => setConfirming(true)}>
            <Trash2 aria-hidden="true" className="size-4" />
            {t('trainingPlan.plans.delete.action')}
          </Button>
        </div>
      )}
    </section>
  );
}
