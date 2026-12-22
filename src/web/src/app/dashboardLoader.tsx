import type { ComponentType } from 'react';
import { FitnessCurveSectionLazy } from './lazyAnalytics';
import { loadTrainingPlan } from './trainingPlanLoader';

// Composizione della Dashboard (DEC-022): `training-plan` non importa da `analytics`, quindi la curva di forma di `analytics` (caricata a
// richiesta) si collega qui, come proprietà della pagina. Il barrel di `training-plan` si importa solo dal loader, in modo dinamico.

let dashboardPage: ComponentType | undefined;

/**
 * Importatore (per `lazyRouteComponent`) della Dashboard con la curva di forma di `analytics` già collegata: `training-plan` non importa
 * da `analytics`, la composizione sta qui (DEC-022). Il componente è creato una volta sola, così la rotta non si rimonta.
 */
export async function loadDashboardPage(): Promise<{ DashboardPage: ComponentType }> {
  const feature = await loadTrainingPlan();
  dashboardPage ??= function DashboardWithFitnessCurve() {
    return <feature.DashboardPage fitnessCurve={FitnessCurveSectionLazy} />;
  };
  return { DashboardPage: dashboardPage };
}
