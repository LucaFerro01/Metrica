import { useTranslation } from 'react-i18next';
import { PageHeader } from '@/shared/ui';

type PageKey = 'dashboard' | 'library' | 'calendar' | 'plans';

/**
 * Pagina segnaposto delle fondamenta (T20): titolo e descrizione della sezione e il dichiarato «in preparazione». Le pagine vere
 * (Dashboard, Libreria, Calendario, Piani) la sostituiscono nei task successivi, senza cambiare rotte né navigazione.
 */
function PlaceholderPage({ page }: { page: PageKey }) {
  const { t } = useTranslation();
  return (
    <div className="min-w-0">
      <PageHeader title={t(`trainingPlan.${page}.title`)} description={t(`trainingPlan.${page}.description`)} />
      <p className="text-muted">
        {t('trainingPlan.placeholder')}
      </p>
    </div>
  );
}

export const DashboardPage = () => <PlaceholderPage page="dashboard" />;
export const LibraryPage = () => <PlaceholderPage page="library" />;
export const CalendarPage = () => <PlaceholderPage page="calendar" />;
export const PlansPage = () => <PlaceholderPage page="plans" />;
