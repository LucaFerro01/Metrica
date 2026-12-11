import { Suspense, useId, type ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import { LoadingStatus } from './LoadingStatus';

export interface LegendItem {
  label: string;
  /** Variabile CSS del colore (`var(--chart-1)`). */
  color: string;
  /** Tratteggio della linea (`6 3`): il tratto distingue le serie anche senza il colore. */
  dash?: string;
  /** `bar` disegna un quadrato pieno invece di una linea. */
  shape?: 'line' | 'bar' | 'dot';
}

function Swatch({ item }: { item: LegendItem }) {
  if (item.shape === 'bar') return <svg aria-hidden="true" viewBox="0 0 24 10" className="h-2.5 w-6 shrink-0"><rect width="24" height="10" rx="2" fill={item.color} /></svg>;
  if (item.shape === 'dot') return <svg aria-hidden="true" viewBox="0 0 24 10" className="h-2.5 w-6 shrink-0"><circle cx="12" cy="5" r="4" fill={item.color} /></svg>;
  return (
    <svg aria-hidden="true" viewBox="0 0 24 10" className="h-2.5 w-6 shrink-0">
      <line x1="0" y1="5" x2="24" y2="5" stroke={item.color} strokeWidth="3" strokeDasharray={item.dash} />
    </svg>
  );
}

interface ChartFigureProps {
  /** Nome accessibile del grafico (già tradotto): cosa mostra e per quale intervallo. */
  label: string;
  /** Descrizione accessibile: dove stanno gli stessi valori in forma di testo. */
  description: string;
  legend?: readonly LegendItem[];
  /** Il grafico (caricato a richiesta): ha l'altezza del contenitore. */
  children: ReactNode;
}

/**
 * Cornice di un grafico accessibile: `figure` con il grafico come immagine (`role="img"`, nome e descrizione; gli elementi interni
 * non sono esposti agli screen reader perché lo stesso contenuto sta nella tabella equivalente) e una legenda di TESTO con tratti
 * diversi per ogni serie. Il grafico è caricato a richiesta: finché arriva si vede un messaggio di caricamento.
 */
export function ChartFigure({ label, description, legend, children }: ChartFigureProps) {
  const { t } = useTranslation();
  const descriptionId = useId();
  return (
    <figure className="m-0 flex min-w-0 flex-col gap-3">
      <div role="img" aria-label={label} aria-describedby={descriptionId} className="h-72 w-full min-w-0 sm:h-80">
        <Suspense fallback={<LoadingStatus label={t('analytics.chart.loading')} />}>{children}</Suspense>
      </div>
      <span id={descriptionId} className="sr-only">
        {description}
      </span>
      {legend && legend.length > 0 ? (
        <figcaption>
          <ul aria-label={t('analytics.chart.legend')} className="flex min-w-0 flex-wrap gap-x-5 gap-y-1 text-sm">
            {legend.map((item) => (
              <li key={item.label} className="flex items-center gap-2">
                <Swatch item={item} />
                <span>{item.label}</span>
              </li>
            ))}
          </ul>
        </figcaption>
      ) : null}
    </figure>
  );
}
