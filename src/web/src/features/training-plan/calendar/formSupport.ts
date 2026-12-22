import type { KeyboardEvent } from 'react';

// Stile e tastiera condivisi dai moduli di una voce del calendario (spostare, copiare, modificare, eliminare).

export const panelClass = 'flex min-w-0 flex-col gap-3 rounded-lg border border-border bg-surface p-3';

export function escapeCloses(onCancel: () => void) {
  return (event: KeyboardEvent) => {
    if (event.key === 'Escape') {
      event.stopPropagation();
      onCancel();
    }
  };
}
