/**
 * Percorsi dell'app condivisi tra `app` e le feature. Una feature non importa da un'altra (regola di lint): un collegamento verso la
 * pagina di un'altra feature usa la costante da qui, così il percorso ha una sola definizione.
 */

/** Pagina Analisi (profilo, zone, curva di forma, riepiloghi, record, stime e confronto). */
export const ANALYSIS_ROUTE = '/analisi' as const;
