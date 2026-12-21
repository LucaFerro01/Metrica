import type { QueryClient } from '@tanstack/react-query';
import {
  createRootRouteWithContext,
  createRoute,
  createRouter,
  lazyRouteComponent,
  Outlet,
  redirect,
  type RouterHistory,
} from '@tanstack/react-router';
import { ActivityDetailPage, ActivityListPage, parseActivitiesSearch, UploadPage } from '@/features/activities';
import { LoginPage, parseLoginSearch, parseProfileSearch, ProfilePage, RegisterPage, sessionGuard } from '@/features/auth';
import { AppShell } from './layout/AppShell';
import { analisiPageExport, loadAnalytics } from './analyticsLoader';
import { ActivityMetricsSectionLazy, AnalisiPageFallback } from './lazyAnalytics';
import { loadDashboardPage } from './dashboardLoader';
import { ActivityMatchSectionLazy, TrainingPlanPageFallback } from './lazyTrainingPlan';
import { PublicShell } from './layout/PublicShell';
import { NotFoundPage } from './NotFoundPage';
import { RootRouteError, RouteError } from './RouteError';
import { loadTrainingPlan, trainingPlanPageExports } from './trainingPlanLoader';

// Instradamento a codice, servito dalla radice (nessun basepath: serve anche al guscio nativo, DEC-015).
//
// Due gruppi sotto la radice: le pagine pubbliche `/accedi` e `/registrati` (guscio `PublicShell`, senza navigazione
// dell'app e fuori dalla guardia) e una rotta di layout senza percorso (`_app`) che
// avvolge TUTTE le pagine dell'app: la sua `beforeLoad` è la guardia della sessione (REQ-023) e il suo componente è
// il guscio con la navigazione. Un percorso sconosciuto cade nella rotta `$` dello stesso layout (guardia e guscio
// compresi, quindi anche «Pagina non trovata» richiede la sessione).

export interface RouterContext {
  queryClient: QueryClient;
}

const rootRoute = createRootRouteWithContext<RouterContext>()({
  component: Outlet,
  notFoundComponent: NotFoundPage,
  errorComponent: RootRouteError,
});

const publicRoute = createRoute({
  getParentRoute: () => rootRoute,
  id: '_public',
  component: PublicShell,
});

const loginRoute = createRoute({
  getParentRoute: () => publicRoute,
  path: 'accedi',
  // `?next=` e `?returnUrl=` (solo percorsi locali validi), `?notice=` e `?error=` (valori fissi): il resto si scarta.
  validateSearch: parseLoginSearch,
  component: function LoginRoute() {
    return <LoginPage {...loginRoute.useSearch()} />;
  },
});

const registerRoute = createRoute({
  getParentRoute: () => publicRoute,
  path: 'registrati',
  validateSearch: parseLoginSearch,
  component: function RegisterRoute() {
    return <RegisterPage {...registerRoute.useSearch()} />;
  },
});

// Un errore della guardia (sessione non verificabile) si mostra fuori dal guscio, con il proprio <main>; quello di una
// pagina figlia resta dentro il guscio (`RouteError` predefinito, senza <main>).
const appRoute = createRoute({
  getParentRoute: () => rootRoute,
  id: '_app',
  beforeLoad: sessionGuard,
  component: AppShell,
  errorComponent: RootRouteError,
});

const indexRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '/',
  beforeLoad: () => {
    throw redirect({ to: '/activities', replace: true });
  },
});

const activitiesRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'activities',
  // `?sport=` (run|ride|swim|other), `?source=` (file|strava) e `?page=` (intero >= 2): un valore non valido si scarta, vale il predefinito.
  validateSearch: parseActivitiesSearch,
  component: function ActivitiesRoute() {
    const { sport, source, page } = activitiesRoute.useSearch();
    return <ActivityListPage sport={sport} source={source} page={page} />;
  },
});

const activityDetailRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'activities/$activityId',
  // Filtro e pagina dell'elenco di provenienza, per il link «Torna all'elenco».
  validateSearch: parseActivitiesSearch,
  component: function ActivityDetailRoute() {
    const { activityId } = activityDetailRoute.useParams();
    const backSearch = activityDetailRoute.useSearch();
    // Zone e carico vengono da `analytics`: la composizione le passa al dettaglio (caricata a richiesta), che non importa dalla loro feature.
    // L'abbinamento all'allenamento viene da `training-plan`: stessa composizione, caricata a richiesta.
    return <ActivityDetailPage activityId={activityId} backSearch={backSearch} metricsSection={ActivityMetricsSectionLazy} matchSection={ActivityMatchSectionLazy} />;
  },
});

const uploadRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'upload',
  component: UploadPage,
});

const analisiRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'analisi',
  // Caricata a richiesta (il codice della feature non entra nel chunk iniziale); se il chunk non arriva, `RouteError` con «Riprova».
  component: lazyRouteComponent(loadAnalytics, analisiPageExport),
  pendingComponent: AnalisiPageFallback,
});

// Dashboard, Libreria, Calendario e Piani (feature `training-plan`, DEC-018): caricate a richiesta come Analisi; se il chunk non arriva, `RouteError` con «Riprova».
function trainingPlanRoute<const Path extends string>(path: Path, page: keyof typeof trainingPlanPageExports) {
  return createRoute({
    getParentRoute: () => appRoute,
    path,
    component: lazyRouteComponent(loadTrainingPlan, trainingPlanPageExports[page]),
    pendingComponent: TrainingPlanPageFallback,
  });
}

// La Dashboard riceve la curva di forma di `analytics` come proprietà (composizione qui, nessun import tra feature, DEC-022).
const dashboardRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'dashboard',
  component: lazyRouteComponent(loadDashboardPage, 'DashboardPage'),
  pendingComponent: TrainingPlanPageFallback,
});
const libraryRoute = trainingPlanRoute('libreria', 'library');
const calendarRoute = trainingPlanRoute('calendario', 'calendar');
const plansRoute = trainingPlanRoute('piani', 'plans');

const profileRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'profilo',
  // `?error=` (collegamento Strava non riuscito, valori fissi): il resto si scarta.
  validateSearch: parseProfileSearch,
  component: function ProfileRoute() {
    return <ProfilePage {...profileRoute.useSearch()} />;
  },
});

const notFoundRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '$',
  component: NotFoundPage,
});

const routeTree = rootRoute.addChildren([
  publicRoute.addChildren([loginRoute, registerRoute]),
  appRoute.addChildren([
    indexRoute,
    dashboardRoute,
    libraryRoute,
    calendarRoute,
    plansRoute,
    activitiesRoute,
    activityDetailRoute,
    uploadRoute,
    analisiRoute,
    profileRoute,
    notFoundRoute,
  ]),
]);

/** `queryClient` è lo stesso dei provider: la guardia legge e scrive la sessione nella sua cache. */
export function createAppRouter(history: RouterHistory | undefined, queryClient: QueryClient) {
  return createRouter({ routeTree, history, context: { queryClient }, defaultErrorComponent: RouteError });
}

declare module '@tanstack/react-router' {
  interface Register {
    router: ReturnType<typeof createAppRouter>;
  }
}
