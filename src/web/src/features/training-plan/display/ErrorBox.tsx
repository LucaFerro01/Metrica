import { CircleAlert } from 'lucide-react';
import type { ReactNode } from 'react';
import { Button } from '@/shared/ui';

interface ErrorBoxProps {
  children: ReactNode;
  /** Etichetta di un'azione (già tradotta), ad esempio «Riprova» o «Ricarica». */
  actionLabel?: string;
  onAction?: () => void;
  actionDisabled?: boolean;
  /** Nome accessibile dell'avviso, se serve distinguerlo (già tradotto). */
  label?: string;
}

/** Errore con eventuale azione: `role="alert"`, testo sempre nostro e tradotto (mai quello del server). */
export function ErrorBox({ children, actionLabel, onAction, actionDisabled, label }: ErrorBoxProps) {
  return (
    <div role="alert" aria-label={label} className="flex min-w-0 flex-col items-start gap-3 rounded-lg border border-danger bg-surface p-4">
      <div className="flex min-w-0 items-start gap-3">
        <CircleAlert aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-danger" />
        <div className="min-w-0">{children}</div>
      </div>
      {actionLabel && onAction ? (
        <Button variant="secondary" onClick={onAction} disabled={actionDisabled}>
          {actionLabel}
        </Button>
      ) : null}
    </div>
  );
}
