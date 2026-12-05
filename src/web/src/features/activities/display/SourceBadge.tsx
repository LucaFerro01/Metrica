import { useSourceLabel } from './useSourceLabel';

/** Fonte dell'attività come etichetta testuale (mai solo colore o icona). */
export function SourceBadge({ source }: { source: string }) {
  const label = useSourceLabel();
  return (
    <span className="inline-flex min-w-0 items-center rounded-full border border-border px-2 py-0.5 text-xs font-medium text-muted">
      {label(source)}
    </span>
  );
}
