import { useCallback, useEffect, useRef, useState } from 'react';

export interface NoticeState {
  tone: 'success' | 'error';
  text: string;
}

/**
 * Messaggio di esito di un'azione (salvata, cancellata, non riuscita). Quando compare, il focus va al messaggio: l'elemento che
 * ha avviato l'azione può essere sparito (un valore cancellato, una proposta decisa) e senza questo la tastiera ripartirebbe
 * dall'inizio della pagina. Ogni `show` produce un oggetto nuovo, quindi anche due esiti identici di fila riportano il focus.
 */
export function useNotice() {
  const [notice, setNotice] = useState<NoticeState | null>(null);
  const ref = useRef<HTMLParagraphElement>(null);

  useEffect(() => {
    if (notice) ref.current?.focus();
  }, [notice]);

  const show = useCallback((tone: NoticeState['tone'], text: string) => setNotice({ tone, text }), []);
  const clear = useCallback(() => setNotice(null), []);
  return { notice, ref, show, clear };
}

export type NoticeController = ReturnType<typeof useNotice>;
