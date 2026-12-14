import type { ReactNode } from 'react';
import { cn } from '@/shared/ui';

interface ScrollRegionProps {
  /** Nome accessibile (già tradotto): di solito quello della tabella. */
  label: string;
  /** Altezza massima con scorrimento verticale (per le tabelle lunghe). */
  tall?: boolean;
  children: ReactNode;
}

/**
 * Contenitore di una tabella larga o lunga: scorre DENTRO di sé (mai la pagina) e si raggiunge con la tastiera (`tabIndex=0`, con
 * un nome), così le tabelle larghe sono utilizzabili a 375 px senza far scorrere la pagina in orizzontale. È `relative` perché i testi
 * `sr-only` (posizionati in modo assoluto) delle celle restino contenuti: altrimenti allargherebbero la pagina.
 */
export function ScrollRegion({ label, tall = false, children }: ScrollRegionProps) {
  return (
    <div
      role="region"
      aria-label={label}
      tabIndex={0}
      className={cn(
        'relative max-w-full min-w-0 overflow-auto rounded-lg border border-border bg-surface',
        'focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent',
        tall && 'max-h-96',
      )}
    >
      {children}
    </div>
  );
}
