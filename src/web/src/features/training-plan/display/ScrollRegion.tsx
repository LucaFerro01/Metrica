import type { ReactNode } from 'react';
import { cn } from '@/shared/ui';

/**
 * Contenitore di una tabella larga: scorre dentro di sé (mai la pagina) e si raggiunge con la tastiera (`tabIndex=0`, con un nome),
 * così le tabelle larghe sono utilizzabili a 375 px senza far scorrere la pagina in orizzontale.
 */
export function ScrollRegion({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div
      role="region"
      aria-label={label}
      tabIndex={0}
      className={cn(
        'relative max-w-full min-w-0 overflow-auto rounded-lg border border-border bg-surface',
        'focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent',
      )}
    >
      {children}
    </div>
  );
}
