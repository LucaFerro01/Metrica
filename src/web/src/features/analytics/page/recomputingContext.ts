import { createContext, useContext, useEffect } from 'react';

// «Dati in aggiornamento» (REQ-021, REQ-029): la pagina sa che i risultati si stanno ricalcolando da DUE fonti, `GET /status` (che
// legge il provider della pagina) e il campo `recomputing` di ogni risposta di lettura (che la sezione segnala con
// `useReportRecomputing`). Basta una delle due per mostrare l'avviso, che è uno solo per tutta la pagina.

export interface RecomputingValue {
  /** `true` se almeno una fonte dice che i dati sono in aggiornamento. */
  recomputing: boolean;
  /** Una sezione segnala (o ritira) lo stato `recomputing` di una propria risposta; `source` identifica la sezione. */
  report: (source: string, recomputing: boolean) => void;
}

export const RecomputingContext = createContext<RecomputingValue>({ recomputing: false, report: () => undefined });

export function useRecomputing(): boolean {
  return useContext(RecomputingContext).recomputing;
}

/**
 * Per le sezioni che leggono dati con un campo `recomputing` (curva, riepiloghi, record, stime, confronto, metriche di un'attività):
 * `useReportRecomputing('forma', response?.recomputing === true)`. Il segnale si ritira da solo allo smontaggio.
 */
export function useReportRecomputing(source: string, recomputing: boolean): void {
  const { report } = useContext(RecomputingContext);
  useEffect(() => {
    report(source, recomputing);
    return () => report(source, false);
  }, [report, source, recomputing]);
}
