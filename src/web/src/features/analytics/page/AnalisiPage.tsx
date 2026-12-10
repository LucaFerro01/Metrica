import { useTranslation } from 'react-i18next';
import { PageHeader } from '@/shared/ui';
import { RecomputingNotice } from './RecomputingNotice';
import { RecomputingProvider } from './RecomputingProvider';
import { analysisSections } from './sections';

/**
 * Pagina Analisi (REQ-027, REQ-029): intestazione, avviso «dati in aggiornamento» (uno solo per tutta la pagina) e le sezioni di
 * `analysisSections`, ciascuna con i propri stati di caricamento, vuoto ed errore (un errore di una sezione non toglie le altre).
 */
export function AnalisiPage() {
  const { t } = useTranslation();
  return (
    <RecomputingProvider>
      <div className="min-w-0">
        <PageHeader title={t('analytics.title')} description={t('analytics.description')} />
        <RecomputingNotice />
        {analysisSections.map(({ id, Component }) => (
          <Component key={id} />
        ))}
      </div>
    </RecomputingProvider>
  );
}
