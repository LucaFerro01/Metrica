/**
 * Percorsi dell'app condivisi tra `app` e le feature. Una feature non importa da un'altra (regola di lint): un collegamento verso la
 * pagina di un'altra feature usa la costante da qui, così il percorso ha una sola definizione.
 */

/** Pagine della feature `training-plan` (DEC-018): Dashboard, Libreria allenamenti, Calendario e Piani periodizzati. */
export const DASHBOARD_ROUTE = '/dashboard' as const;
export const LIBRARY_ROUTE = '/libreria' as const;
export const CALENDAR_ROUTE = '/calendario' as const;
export const PLANS_ROUTE = '/piani' as const;
/** Pagina Analisi (profilo, zone, curva di forma, riepiloghi, record, stime e confronto). */
export const ANALYSIS_ROUTE = '/analisi' as const;
