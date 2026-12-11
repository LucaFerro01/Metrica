import { Info } from 'lucide-react';
import { useId, useRef, useState, type KeyboardEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { cn } from '@/shared/ui';
import { describeData, describeLimit, describeParameter, knownMethod, type ExplanationParameter } from './explainCodes';
import { useAnalyticsFormat } from './useAnalyticsFormat';

export type { ExplanationParameter } from './explainCodes';

interface ExplanationProps {
  /** Nome già tradotto del numero (o dei numeri) spiegato: dà il nome al pulsante e alla regione. */
  subject: string;
  /** Codice del metodo dell'API; se è nuovo si mostra un testo generico. */
  method: string;
  /** `dataUsed` dell'API (`chiave=valore` o `gruppo:nome`). */
  dataUsed?: readonly string[];
  /** `limits` dell'API (codici). */
  limits?: readonly string[];
  /** Parametri che la sezione conosce da altri campi della risposta (costanti di carico, partenza delle medie, periodo). */
  parameters?: readonly ExplanationParameter[];
  algorithmVersion: number;
}

/**
 * Spiegazione consultabile di un numero (REQ-027): metodo, fonte, dati usati, limiti e versione dell'algoritmo. Si apre con un
 * pulsante (`aria-expanded`, tastiera: Invio, Spazio; Esc chiude e riporta il focus). Il contenuto è costruito SOLO dai codici
 * e dai parametri dell'API tramite le traduzioni: mai testo libero del server, mai il codice grezzo; un codice sconosciuto dà un
 * testo generico. Non mostra nessun valore del profilo (i codici dicono quali dati si usano, non il loro valore).
 */
export function Explanation({ subject, method, dataUsed = [], limits = [], parameters = [], algorithmVersion }: ExplanationProps) {
  const { t } = useTranslation();
  const format = useAnalyticsFormat();
  const [open, setOpen] = useState(false);
  const panelId = useId();
  const buttonRef = useRef<HTMLButtonElement>(null);

  const known = knownMethod(method);
  const dataLines = [
    ...(known ? [t(`analytics.explain.methods.${known}.data`)] : []),
    ...parameters.map((parameter) => describeParameter(parameter, t, format)).filter((line): line is string => line !== null),
    ...dataUsed.map((code) => describeData(code, t, format)),
  ];
  const limitLines = [...(known ? [t(`analytics.explain.methods.${known}.limit`)] : []), ...limits.map((code) => describeLimit(code, t))];

  function onKeyDown(event: KeyboardEvent) {
    if (event.key === 'Escape' && open) {
      event.stopPropagation();
      setOpen(false);
      buttonRef.current?.focus();
    }
  }

  return (
    <div className="min-w-0" onKeyDown={onKeyDown}>
      <button
        ref={buttonRef}
        type="button"
        aria-expanded={open}
        aria-controls={open ? panelId : undefined}
        onClick={() => setOpen((current) => !current)}
        className={cn(
          'inline-flex min-h-11 max-w-full items-center gap-2 rounded-lg px-2 text-left text-sm font-medium text-accent underline-offset-4 hover:underline',
          'focus-visible:outline-2 focus-visible:outline-offset-1 focus-visible:outline-accent',
        )}
      >
        <Info aria-hidden="true" className="size-4 shrink-0" />
        <span className="min-w-0">{t('analytics.explain.button', { subject })}</span>
      </button>
      {open ? (
        <div id={panelId} role="region" aria-label={t('analytics.explain.region', { subject })} className="mt-2 min-w-0 rounded-lg border border-border bg-background p-3 text-sm">
          <dl className="flex min-w-0 flex-col gap-3">
            <div className="min-w-0">
              <dt className="font-medium">{t('analytics.explain.method')}</dt>
              <dd className="mt-1 flex min-w-0 flex-col gap-1 break-words">
                <p className="font-medium">{known ? t(`analytics.explain.methods.${known}.name`) : t('analytics.explain.methods.unknown.name')}</p>
                <p>{known ? t(`analytics.explain.methods.${known}.how`) : t('analytics.explain.methods.unknown.how')}</p>
              </dd>
            </div>
            {known ? (
              <div className="min-w-0">
                <dt className="font-medium">{t('analytics.explain.source')}</dt>
                <dd className="mt-1 break-words">{t(`analytics.explain.methods.${known}.source`)}</dd>
              </div>
            ) : null}
            {dataLines.length > 0 ? (
              <div className="min-w-0">
                <dt className="font-medium">{t('analytics.explain.data')}</dt>
                <dd className="mt-1">
                  <ul className="list-disc space-y-1 pl-5 break-words">
                    {dataLines.map((line, index) => (
                      <li key={index}>{line}</li>
                    ))}
                  </ul>
                </dd>
              </div>
            ) : null}
            {limitLines.length > 0 ? (
              <div className="min-w-0">
                <dt className="font-medium">{t('analytics.explain.limits')}</dt>
                <dd className="mt-1">
                  <ul className="list-disc space-y-1 pl-5 break-words">
                    {limitLines.map((line, index) => (
                      <li key={index}>{line}</li>
                    ))}
                  </ul>
                </dd>
              </div>
            ) : null}
          </dl>
          <p className="mt-3 text-muted">{t('analytics.explain.version', { version: algorithmVersion })}</p>
        </div>
      ) : null}
    </div>
  );
}
