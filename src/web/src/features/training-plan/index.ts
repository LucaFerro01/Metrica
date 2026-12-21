// Interfaccia pubblica della feature: il resto della cartella è interno. Da fuori si importa solo da qui
// (`@/features/training-plan`), mai dai file interni (regola di lint). Il guscio `app` la carica a richiesta (`trainingPlanLoader`).
export { DashboardPage } from './pages/PlaceholderPage';
export { PlansPage } from './plans/PlansPage';
export { CalendarPage } from './calendar/CalendarPage';
export { LibraryPage } from './library/LibraryPage';
