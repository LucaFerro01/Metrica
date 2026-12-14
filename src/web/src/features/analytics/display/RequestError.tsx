import { CircleAlert } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';
import { AnalyticsRequestError, type RequestErrorKind } from '../data/analyticsApi';
import type { ProblemCode } from '../data/problems';

const MESSAGE_KEYS = {
  network: 'analytics.errors.network',
  server: 'analytics.errors.server',
  'bad-request': 'analytics.errors.badRequest',
  'not-found': 'analytics.errors.unexpected',
  unexpected: 'analytics.errors.unexpected',
} as const satisfies Record<RequestErrorKind, string>;

/** Errori di intervallo delle letture: hanno un testo proprio (e non serve ritentare con lo stesso intervallo). */
const RANGE_CODES = ['range-too-large', 'invalid-range', 'invalid-query'] as const satisfies readonly ProblemCode[];

function rangeCode(error: unknown): (typeof RANGE_CODES)[number] | undefined {
  return error instanceof AnalyticsRequestError ? RANGE_CODES.find((code) => code === error.code) : undefined;
}

interface RequestErrorProps {
  error: unknown;
  onRetry: () => void;
  /** Un nuovo tentativo è in corso: il pulsante si disabilita (niente richieste doppie). */
  retrying?: boolean;
  /** Presente solo per le letture con intervallo scelto dall'utente; `compare`: due intervalli, i testi lo dicono. Assente: errore generico. */
  scope?: 'range' | 'compare';
}

/**
 * Errore di caricamento con «Riprova». Il testo dipende solo dal tipo di errore o dal codice del problema (intervallo non valido o
 * troppo ampio), mai dal server. Per gli errori di intervallo non c'è «Riprova»: lo stesso intervallo darebbe lo stesso errore.
 */
export function RequestError({ error, onRetry, retrying = false, scope }: RequestErrorProps) {
  const { t } = useTranslation();
  const kind = error instanceof AnalyticsRequestError ? error.kind : 'unexpected';
  const code = scope ? rangeCode(error) : undefined;
  if (code && scope) {
    return (
      <div role="alert" className="flex min-w-0 items-start gap-3 rounded-lg border border-danger bg-surface p-4">
        <CircleAlert aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-danger" />
        <p className="min-w-0">{t(scope === 'compare' ? `analytics.errors.compareCodes.${code}` : `analytics.errors.codes.${code}`)}</p>
      </div>
    );
  }
  return (
    <div role="alert" className="flex min-w-0 flex-col items-start gap-3 rounded-lg border border-danger bg-surface p-4">
      <div className="flex min-w-0 items-start gap-3">
        <CircleAlert aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-danger" />
        <p className="min-w-0">{t(MESSAGE_KEYS[kind])}</p>
      </div>
      <Button variant="secondary" onClick={onRetry} disabled={retrying}>
        {t('analytics.errors.retry')}
      </Button>
    </div>
  );
}
