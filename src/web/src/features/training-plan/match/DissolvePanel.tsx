import { useEffect, useRef, type KeyboardEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';

// «Sciogli»: conferma in linea. Sciogliere toglie lo stato di svolto all'allenamento e la coppia non viene più riproposta in automatico (può
// sempre essere abbinata di nuovo a mano), quindi si chiede conferma. Il focus parte da «Annulla» (la scelta più prudente); Esc annulla.

interface DissolvePanelProps {
  title: string;
  busy: boolean;
  /** Errore dell'ultima richiesta (già tradotto), mostrato dentro la conferma. */
  error: string | undefined;
  onConfirm: () => void;
  onCancel: () => void;
}

export function DissolvePanel({ title, busy, error, onConfirm, onCancel }: DissolvePanelProps) {
  const { t } = useTranslation();
  const cancel = useRef<HTMLButtonElement>(null);
  useEffect(() => {
    cancel.current?.focus();
  }, []);
  const onKeyDown = (event: KeyboardEvent) => {
    if (event.key === 'Escape') {
      event.stopPropagation();
      onCancel();
    }
  };
  return (
    <div role="group" aria-label={t('trainingPlan.match.actions.dissolve')} onKeyDown={onKeyDown} className="flex min-w-0 flex-col gap-3 rounded-lg border border-border bg-surface p-3">
      <p>{t('trainingPlan.match.dissolve.question', { title })}</p>
      {error ? (
        <p role="alert" className="text-sm text-danger">
          {error}
        </p>
      ) : null}
      <div className="flex flex-wrap gap-2">
        <Button variant="secondary" ref={cancel} onClick={onCancel}>
          {t('trainingPlan.match.cancel')}
        </Button>
        <Button onClick={onConfirm} disabled={busy} aria-busy={busy}>
          {t('trainingPlan.match.dissolve.confirm')}
        </Button>
      </div>
    </div>
  );
}
