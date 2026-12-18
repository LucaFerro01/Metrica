// Interfaccia pubblica della feature: il resto della cartella è interno. Da fuori si importa solo da qui
// (`@/features/training-plan`), mai dai file interni (regola di lint). Il guscio `app` la carica a richiesta (`trainingPlanLoader`).
export { CalendarPage, DashboardPage, LibraryPage, PlansPage } from './pages/PlaceholderPage';
