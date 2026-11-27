import type { QueryClient } from '@tanstack/react-query';
import {
  createRootRouteWithContext,
  createRoute,
  createRouter,
  Outlet,
  redirect,
  type RouterHistory,
} from '@tanstack/react-router';
import { ActivityDetailPage, ActivityListPage, parseActivitiesSearch, UploadPage } from '@/features/activities';
import { LoginPage, parseLoginSearch, sessionGuard } from '@/features/auth';
import { AppShell } from './layout/AppShell';
import { NotFoundPage } from './NotFoundPage';
import { RouteError } from './RouteError';

// Instradamento a codice, servito dalla radice (nessun basepath: serve anche al guscio nativo, DEC-015).
//
// Due gruppi sotto la radice: `/accedi` (pubblica, senza guscio) e una rotta di layout senza percorso (`_app`) che
// avvolge TUTTE le pagine dell'app: la sua `beforeLoad` è la guardia della sessione (REQ-023) e il suo componente è
// il guscio con la navigazione. Un percorso sconosciuto cade nella rotta `$` dello stesso layout (guardia e guscio
// compresi, quindi anche «Pagina non trovata» richiede la sessione).

export interface RouterContext {
  queryClient: QueryClient;
}

const rootRoute = createRootRouteWithContext<RouterContext>()({
  component: Outlet,
  notFoundComponent: NotFoundPage,
});

const loginRoute = createRoute({
  getParentRoute: () => rootRoute,
  path: 'accedi',
  // `?next=` (solo percorso locale) e `?notice=`: un valore non valido si scarta.
  validateSearch: parseLoginSearch,
  component: function LoginRoute() {
    const { notice } = loginRoute.useSearch();
    return <LoginPage notice={notice} />;
  },
});

const appRoute = createRoute({
  getParentRoute: () => rootRoute,
  id: '_app',
  beforeLoad: sessionGuard,
  component: AppShell,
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
  // `?sport=` (run|ride|swim|other) e `?page=` (intero >= 2): un valore non valido si scarta, vale il predefinito.
  validateSearch: parseActivitiesSearch,
  component: function ActivitiesRoute() {
    const { sport, page } = activitiesRoute.useSearch();
    return <ActivityListPage sport={sport} page={page} />;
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
    return <ActivityDetailPage activityId={activityId} backSearch={backSearch} />;
  },
});

const uploadRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'upload',
  component: UploadPage,
});

const notFoundRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '$',
  component: NotFoundPage,
});

const routeTree = rootRoute.addChildren([
  loginRoute,
  appRoute.addChildren([indexRoute, activitiesRoute, activityDetailRoute, uploadRoute, notFoundRoute]),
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
