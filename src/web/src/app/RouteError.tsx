import { useRouter, type ErrorComponentProps } from '@tanstack/react-router';
import { useTranslation } from 'react-i18next';
import { Button, PageHeader } from '@/shared/ui';

/**
 * Errore di una rotta, in due forme per non annidare un secondo `<main>` (T13):
 * - `RouteError` (predefinito): per le pagine figlie, già dentro il `<main>` del guscio o delle pagine pubbliche;
 * - `RootRouteError`: per gli errori fuori da ogni guscio (la verifica della sessione prima dell'apertura della pagina,
 *   la radice), con il proprio `<main>`.
 * Il testo è generico (può essere un errore di rete, del server o di disegno della pagina) e mai il testo
 * dell'eccezione: un messaggio tradotto e «Riprova», che riesegue il caricamento della rotta.
 */
export function RouteError({ reset }: ErrorComponentProps) {
  const { t } = useTranslation();
  const router = useRouter();
  return (
    <div className="mx-auto w-full max-w-md min-w-0">
      <PageHeader title={t('errors.route.title')} />
      <p role="alert" className="mb-4 text-muted">
        {t('errors.route.description')}
      </p>
      <Button
        onClick={() => {
          reset();
          void router.invalidate();
        }}
      >
        {t('errors.route.retry')}
      </Button>
    </div>
  );
}

export function RootRouteError(props: ErrorComponentProps) {
  return (
    <main className="mx-auto w-full max-w-md min-w-0 px-4 py-10 md:py-16">
      <RouteError {...props} />
    </main>
  );
}
