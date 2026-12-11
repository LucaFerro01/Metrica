import { useId, useState, type ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';

/**
 * Pulsante che mostra o nasconde la tabella dei valori (l'alternativa testuale di un grafico). La tabella non è nel DOM finché
 * non si apre: con migliaia di righe (1830 giorni) la pagina resta leggera.
 */
export function TableDisclosure({ children }: { children: ReactNode }) {
  const { t } = useTranslation();
  const [open, setOpen] = useState(false);
  const panelId = useId();
  return (
    <div className="min-w-0">
      <Button variant="secondary" aria-expanded={open} aria-controls={open ? panelId : undefined} onClick={() => setOpen((current) => !current)}>
        {open ? t('analytics.chart.hideTable') : t('analytics.chart.showTable')}
      </Button>
      {open ? (
        <div id={panelId} className="mt-3 min-w-0">
          {children}
        </div>
      ) : null}
    </div>
  );
}
