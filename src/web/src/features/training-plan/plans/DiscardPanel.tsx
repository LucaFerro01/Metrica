import { useEffect, useId, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';

// Conferma prima di lasciare l'editor di un piano scartando ciò che non è salvato: una bozza non ancora confermata o modifiche non salvate.
// Il focus parte su «Continua a modificare» (l'azione sicura) e Esc equivale a continuare.

interface DiscardPanelProps {
  /** `draft`: bozza mai salvata; `changes`: modifiche non salvate di un piano. */
  kind: 'draft' | 'changes';
  onDiscard: () => void;
  onKeep: () => void;
}

export function DiscardPanel({ kind, onDiscard, onKeep }: DiscardPanelProps) {
  const { t } = useTranslation();
  const keep = useRef<HTMLButtonElement>(null);
  const titleId = useId();

  useEffect(() => {
    keep.current?.focus();
  }, []);

  return (
    <div
      role="group"
      aria-labelledby={titleId}
      onKeyDown={(event) => {
        if (event.key === 'Escape') {
          event.stopPropagation();
          onKeep();
        }
      }}
      className="flex min-w-0 flex-col gap-2 rounded-lg border border-border bg-surface p-3"
    >
      <p id={titleId} className="text-sm font-medium">
        {t(`trainingPlan.plans.discard.${kind}.title`)}
      </p>
      <p className="text-sm">{t(`trainingPlan.plans.discard.${kind}.message`)}</p>
      <div className="flex flex-wrap gap-2">
        <Button variant="secondary" onClick={onDiscard}>
          {t(`trainingPlan.plans.discard.${kind}.confirm`)}
        </Button>
        <Button ref={keep} variant="secondary" onClick={onKeep}>
          {t('trainingPlan.plans.discard.keep')}
        </Button>
      </div>
    </div>
  );
}
