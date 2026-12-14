import type { ComponentType } from 'react';
import { CompareSection } from '../compare/CompareSection';
import { EstimatesSection } from '../estimates/EstimatesSection';
import { FitnessSection } from '../fitness/FitnessSection';
import { LoadSettingsSection } from '../load/LoadSettingsSection';
import { ProfileSection } from '../profile/ProfileSection';
import { RecordsSection } from '../records/RecordsSection';
import { SummariesSection } from '../summaries/SummariesSection';
import { ZonesSection } from '../zones/ZonesSection';

/** Una sezione della pagina Analisi: un componente senza proprietà che mostra una regione (`AnalysisSection`). */
export interface AnalysisSectionDefinition {
  /** Identificativo stabile (chiave React e base degli id). */
  id: string;
  Component: ComponentType;
}

/**
 * PUNTO DI ESTENSIONE della pagina Analisi: le sezioni nell'ordine in cui compaiono. Per aggiungerne una si scrive un componente
 * che usa `AnalysisSection` (e, se legge dati con il campo `recomputing`, `useReportRecomputing`) e si aggiunge qui una riga: la
 * pagina, l'avviso «dati in aggiornamento» e la navigazione non cambiano. Le sezioni di lettura (curva di forma, riepiloghi,
 * record, stime, confronto) vanno prima del profilo; le impostazioni (profilo, zone, costanti) restano in fondo.
 */
export const analysisSections: readonly AnalysisSectionDefinition[] = [
  { id: 'fitness', Component: FitnessSection },
  { id: 'summaries', Component: SummariesSection },
  { id: 'records', Component: RecordsSection },
  { id: 'estimates', Component: EstimatesSection },
  { id: 'compare', Component: CompareSection },
  { id: 'profile', Component: ProfileSection },
  { id: 'zones', Component: ZonesSection },
  { id: 'load', Component: LoadSettingsSection },
];
