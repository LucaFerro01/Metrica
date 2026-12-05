import { useTranslation } from 'react-i18next';
import { isSource } from '../data/sources';

/** Etichetta tradotta della fonte (File, Strava); una fonte sconosciuta (nuova del server) si mostra come «Altra fonte». */
export function useSourceLabel(): (source: string) => string {
  const { t } = useTranslation();
  return (source) => (isSource(source) ? t(`activities.source.${source}`) : t('activities.source.unknown'));
}
