// Interfaccia pubblica della feature: il resto della cartella è interno. Da fuori si importa solo da qui
// (`@/features/analytics`), mai dai file interni (regola di lint).
export { AnalisiPage } from './page/AnalisiPage';
// Sezione «Zone e carico» del dettaglio attività: la composizione in `app` la passa al dettaglio (nessun import tra feature).
export { ActivityMetricsSection } from './activity/ActivityMetricsSection';
