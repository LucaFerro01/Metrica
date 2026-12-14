import type { ReactNode } from 'react';

interface AnalysisSectionProps {
  /** Identificativo stabile della sezione (anche per gli id degli elementi). */
  id: string;
  /** Titolo già tradotto. */
  title: string;
  description?: ReactNode;
  children: ReactNode;
}

/**
 * Contenitore di una sezione della pagina Analisi: una regione con il suo `h2` come nome. Ogni sezione (profilo, zone, costanti di
 * carico e, in seguito, forma, riepiloghi, record, stime, confronto) lo usa, quindi titoli, spaziature e struttura sono gli stessi.
 */
export function AnalysisSection({ id, title, description, children }: AnalysisSectionProps) {
  const titleId = `analisi-${id}-title`;
  return (
    <section aria-labelledby={titleId} className="mb-10 min-w-0">
      <h2 id={titleId} className="text-xl font-semibold tracking-tight">
        {title}
      </h2>
      {description ? <p className="mt-2 mb-4 text-muted">{description}</p> : <div className="mb-4" />}
      {children}
    </section>
  );
}
