import { Trash2 } from 'lucide-react';
import { useEffect, useId, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';
import { deleteTemplate, type TemplateDetail } from '../data/trainingPlanApi';
import { failureText } from './messages';

// Cancellazione di un template con conferma (REQ-033): le voci di calendario già create sono copie (snapshot) e restano. Il focus parte su
// «Annulla» (l'azione sicura) e, annullando o con Esc, torna a «Elimina il template». Si cancella con `If-Match` della versione salvata.

interface DeletePanelProps {
  detail: TemplateDetail;
  /** Versione superata (409): il template è cambiato altrove. */
  onConflict: () => void;
  /** Altro esito negativo, già in parole. */
  onFailure: (text: string) => void;
  onDeleted: () => void;
}

export function DeletePanel({ detail, onConflict, onFailure, onDeleted }: DeletePanelProps) {
  const { t } = useTranslation();
  const [confirming, setConfirming] = useState(false);
  const [busy, setBusy] = useState(false);
  const cancelRef = useRef<HTMLButtonElement>(null);
  const openRef = useRef<HTMLButtonElement>(null);
  const restoreFocus = useRef(false);
  const titleId = useId();

  useEffect(() => {
    if (confirming) cancelRef.current?.focus();
    else if (restoreFocus.current) {
      restoreFocus.current = false;
      openRef.current?.focus();
    }
  }, [confirming]);

  const cancel = () => {
    restoreFocus.current = true;
    setConfirming(false);
  };

  const remove = async () => {
    if (busy) return;
    setBusy(true);
    const result = await deleteTemplate(detail.id, detail.version);
    setBusy(false);
    if (result.ok) {
      onDeleted();
      return;
    }
    setConfirming(false);
    const { failure } = result;
    if (failure.kind === 'problem' && failure.status === 409 && failure.code === 'version-conflict') {
      onConflict();
      return;
    }
    onFailure(failureText(t, failure, 'save'));
  };

  return (
    <section className="flex min-w-0 flex-col gap-3 border-t border-border pt-6">
      {confirming ? (
        <div
          role="group"
          aria-labelledby={titleId}
          onKeyDown={(event) => {
            if (event.key === 'Escape') {
              event.stopPropagation();
              cancel();
            }
          }}
          className="flex min-w-0 flex-col gap-3"
        >
          <p id={titleId} className="font-medium">
            {t('trainingPlan.library.delete.title')}
          </p>
          <p className="break-words">{t('trainingPlan.library.delete.prompt', { name: detail.name })}</p>
          <div className="flex flex-wrap gap-3">
            <Button variant="primary" onClick={() => void remove()} disabled={busy} aria-busy={busy}>
              <Trash2 aria-hidden="true" className="size-4" />
              {t('trainingPlan.library.delete.confirm')}
            </Button>
            <Button ref={cancelRef} variant="secondary" onClick={cancel}>
              {t('trainingPlan.library.delete.cancel')}
            </Button>
          </div>
        </div>
      ) : (
        <div>
          <Button ref={openRef} variant="secondary" onClick={() => setConfirming(true)}>
            <Trash2 aria-hidden="true" className="size-4" />
            {t('trainingPlan.library.delete.action')}
          </Button>
        </div>
      )}
    </section>
  );
}
