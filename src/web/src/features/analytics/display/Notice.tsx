import { cn } from '@/shared/ui';
import type { NoticeController } from './useNotice';

/**
 * Messaggio di esito di `useNotice`. La regione `role="status"` (`aria-live="polite"`) c'è sempre, anche vuota, perché un'area live
 * inserita insieme al testo non è annunciata in modo affidabile; gli errori sono `role="alert"`. Il paragrafo si può
 * focalizzare da codice (`tabIndex={-1}`), non da tastiera.
 */
export function Notice({ controller }: { controller: NoticeController }) {
  const { notice, ref } = controller;
  const isError = notice?.tone === 'error';
  return (
    <div role="status" aria-live="polite" className="min-w-0 empty:hidden">
      {notice && !isError ? (
        <p ref={ref} tabIndex={-1} className="rounded-lg text-sm text-foreground focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent">
          {notice.text}
        </p>
      ) : null}
      {notice && isError ? (
        <p
          ref={ref}
          role="alert"
          tabIndex={-1}
          className={cn('rounded-lg text-sm text-danger', 'focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent')}
        >
          {notice.text}
        </p>
      ) : null}
    </div>
  );
}
