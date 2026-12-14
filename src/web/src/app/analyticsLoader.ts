// Unico punto d'ingresso (dinamico) alla feature `analytics`: un import statico del barrel `@/features/analytics` da qualunque
// altro file dell'app riporterebbe tutta la feature nel chunk iniziale.
export const loadAnalytics = () => import('@/features/analytics');

/** Nome dell'esportazione della pagina Analisi, per `lazyRouteComponent` (un errore di caricamento lo mostra `RouteError`). */
export const analisiPageExport = 'AnalisiPage' as const;
