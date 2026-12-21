import { Component, lazy, Suspense, type ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import { LoaderCircle } from 'lucide-react';
import { loadAnalytics } from './analyticsLoader';

// Il codice della feature `analytics` (tranne i grafici, già a parte) resta fuori dal grafo iniziale: si scarica quando
// serve, dalla pagina Analisi o dal dettaglio di un'attività. Il barrel `@/features/analytics` si importa SOLO in `analyticsLoader.ts` e in modo
// dinamico: un import statico da qualunque altro punto riporterebbe tutta la feature nel chunk indice.

const LazyActivityMetricsSection = lazy(() => loadAnalytics().then((m) => ({ default: m.ActivityMetricsSection })));
const LazyFitnessCurveSection = lazy(() => loadAnalytics().then((m) => ({ default: m.FitnessCurveSection })));

/** Stato di caricamento annunciato agli screen reader, nello stesso stile degli altri stati di caricamento. */
function LoadingFallback({ labelKey }: { labelKey: 'analytics.pageLoading' | 'analytics.activity.loading' | 'analytics.fitness.loading' }) {
  const { t } = useTranslation();
  return (
    <div role="status" aria-live="polite" className="flex items-center gap-3 py-8 text-muted">
      <LoaderCircle aria-hidden="true" className="size-5 shrink-0 animate-spin motion-reduce:animate-none" />
      <span>{t(labelKey)}</span>
    </div>
  );
}

export function AnalisiPageFallback() {
  return <LoadingFallback labelKey="analytics.pageLoading" />;
}

/**
 * Se il chunk non si carica, la sezione (opzionale) mostra un avviso al suo posto e il resto del dettaglio resta intatto.
 * Si azzera al cambio di `resetKey` (l'attività mostrata): un errore di una attività non resta appiccicato alla successiva.
 */
export class SectionBoundary extends Component<
  { children: ReactNode; fallback: ReactNode; resetKey: string },
  { failed: boolean; resetKey: string }
> {
  state = { failed: false, resetKey: this.props.resetKey };
  static getDerivedStateFromError() {
    return { failed: true };
  }
  static getDerivedStateFromProps(props: { resetKey: string }, state: { failed: boolean; resetKey: string }) {
    return props.resetKey === state.resetKey ? null : { failed: false, resetKey: props.resetKey };
  }
  render() {
    return this.state.failed ? this.props.fallback : this.props.children;
  }
}

/** `React.lazy` conserva il rifiuto del primo caricamento: solo una pagina nuova riprova a scaricare il chunk. */
export function SectionLoadError() {
  const { t } = useTranslation();
  return (
    <div role="alert" className="mt-8 flex flex-wrap items-center gap-3 text-muted">
      <p>{t('errors.route.description')}</p>
      <button
        type="button"
        onClick={() => window.location.reload()}
        className="rounded-lg border border-border px-3 py-1.5 text-sm text-foreground hover:bg-surface"
      >
        {t('analytics.activity.reload')}
      </button>
    </div>
  );
}

/** «Zone e carico» caricata a richiesta: stessa firma di `ActivityMetricsSection`, da passare come `metricsSection`. */
export function ActivityMetricsSectionLazy({ activityId }: { activityId: string }) {
  return (
    <SectionBoundary resetKey={activityId} fallback={<SectionLoadError />}>
      <Suspense fallback={<LoadingFallback labelKey="analytics.activity.loading" />}>
        <LazyActivityMetricsSection activityId={activityId} />
      </Suspense>
    </SectionBoundary>
  );
}

/**
 * Curva CTL/ATL/TSB di `analytics` caricata a richiesta, da passare come `fitnessCurve` alla Dashboard di `training-plan` (DEC-022): stessa
 * firma di `FitnessCurveSection`. Se il chunk non si carica, la sezione mostra un avviso e il resto della Dashboard resta intatto.
 */
export function FitnessCurveSectionLazy({ interval }: { interval: { from: string; to: string } }) {
  return (
    <SectionBoundary resetKey={`${interval.from}/${interval.to}`} fallback={<SectionLoadError />}>
      <Suspense fallback={<LoadingFallback labelKey="analytics.fitness.loading" />}>
        <LazyFitnessCurveSection interval={interval} />
      </Suspense>
    </SectionBoundary>
  );
}
