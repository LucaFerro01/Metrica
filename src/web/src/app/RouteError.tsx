import { useRouter, type ErrorComponentProps } from '@tanstack/react-router';
import { useTranslation } from 'react-i18next';
import { Button, PageHeader } from '@/shared/ui';

/**
 * Errore di una rotta (es. la sessione non si è potuta verificare: rete o server). Mai il testo dell'eccezione:
 * un messaggio tradotto e «Riprova», che riesegue il caricamento della rotta.
 */
export function RouteError({ reset }: ErrorComponentProps) {
  const { t } = useTranslation();
  const router = useRouter();
  return (
    <main className="mx-auto w-full max-w-md min-w-0 px-4 py-10 md:py-16">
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
    </main>
  );
}
