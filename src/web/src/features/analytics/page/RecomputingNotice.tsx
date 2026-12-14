import { RefreshCw } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { useRecomputing } from './recomputingContext';

/**
 * Avviso «dati in aggiornamento». La regione `role="status"` c'è sempre (anche vuota): un'area live inserita insieme al suo testo
 * non è annunciata in modo affidabile dagli screen reader.
 */
export function RecomputingNotice() {
  const { t } = useTranslation();
  const recomputing = useRecomputing();
  return (
    <div role="status" aria-live="polite" className="mb-6 min-w-0 empty:hidden">
      {recomputing ? (
        <div className="flex min-w-0 items-start gap-3 rounded-lg border border-border bg-surface p-4">
          <RefreshCw aria-hidden="true" className="mt-0.5 size-5 shrink-0 animate-spin text-accent motion-reduce:animate-none" />
          <p className="min-w-0">{t('analytics.recomputing')}</p>
        </div>
      ) : null}
    </div>
  );
}
