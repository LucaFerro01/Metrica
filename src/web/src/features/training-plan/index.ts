// Interfaccia pubblica della feature: il resto della cartella è interno. Da fuori si importa solo da qui
// (`@/features/training-plan`), mai dai file interni (regola di lint). Il guscio `app` la carica a richiesta (`trainingPlanLoader`).
export { DashboardPage } from './dashboard/DashboardPage';
// Sezione «Allenamento abbinato» del dettaglio attività: la composizione in `app` la passa al dettaglio (nessun import tra feature).
export { ActivityMatchSection } from './match/ActivityMatchSection';
export { PlansPage } from './plans/PlansPage';
export { CalendarPage } from './calendar/CalendarPage';
export { LibraryPage } from './library/LibraryPage';
