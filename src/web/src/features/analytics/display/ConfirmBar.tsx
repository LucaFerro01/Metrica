import { useEffect, useId, useRef } from 'react';
import { Button } from '@/shared/ui';

interface ConfirmBarProps {
  text: string;
  confirmLabel: string;
  cancelLabel: string;
  onConfirm: () => void;
  onCancel: () => void;
  /** Un'operazione è in corso: i pulsanti si disabilitano. */
  busy?: boolean;
}

/**
 * Conferma in linea di un'azione che ricalcola i dati (cancellare un valore, ripristinare le zone). Il focus parte da «Annulla», la
 * scelta sicura; il testo dà il nome al gruppo, quindi chi usa uno screen reader sa a cosa risponde.
 */
export function ConfirmBar({ text, confirmLabel, cancelLabel, onConfirm, onCancel, busy = false }: ConfirmBarProps) {
  const textId = useId();
  const cancelRef = useRef<HTMLButtonElement>(null);
  useEffect(() => {
    cancelRef.current?.focus();
  }, []);
  return (
    <div role="group" aria-labelledby={textId} className="flex min-w-0 flex-col gap-2 rounded-lg border border-border bg-background p-3">
      <p id={textId} className="text-sm">
        {text}
      </p>
      <div className="flex flex-wrap gap-2">
        <Button ref={cancelRef} variant="secondary" onClick={onCancel} disabled={busy}>
          {cancelLabel}
        </Button>
        <Button onClick={onConfirm} disabled={busy}>
          {confirmLabel}
        </Button>
      </div>
    </div>
  );
}
