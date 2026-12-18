// Unico punto d'ingresso (dinamico) alla feature `training-plan`: un import statico del barrel `@/features/training-plan` da qualunque
// altro file dell'app riporterebbe tutta la feature nel chunk iniziale (DEC-018).
export const loadTrainingPlan = () => import('@/features/training-plan');

/** Nomi delle esportazioni delle pagine, per `lazyRouteComponent` (un errore di caricamento lo mostra `RouteError`). */
export const trainingPlanPageExports = {
  dashboard: 'DashboardPage',
  library: 'LibraryPage',
  calendar: 'CalendarPage',
  plans: 'PlansPage',
} as const;
