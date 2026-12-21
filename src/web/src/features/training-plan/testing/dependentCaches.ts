import type { QueryClient } from '@tanstack/react-query';
import { trainingPlanKeys } from '../data/trainingPlanApi';

const uuid = (n: number) => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;

// Cache che dipendono da una scrittura di calendario o di piano (T24, nota di revisione): Dashboard, abbinamento di una voce, abbinamento di
// un'attività, confronto di un piano. I test le riempiono con un valore finto prima dell'azione e poi verificano che risultino da rileggere.

const keys = (entryId: string, planId: string) => [
  trainingPlanKeys.dashboard(),
  trainingPlanKeys.entryMatch(entryId),
  trainingPlanKeys.activityMatch(uuid(7)),
  trainingPlanKeys.planComparison(planId),
];

/** `planId`: il piano del confronto finto; se la pagina ha quel piano aperto, se ne usi un altro (il valore finto non è un confronto valido). */
export function seedDependentCaches(queryClient: QueryClient, entryId = uuid(501), planId = uuid(901)) {
  for (const key of keys(entryId, planId)) queryClient.setQueryData(key, { seeded: true });
}

/** Le chiavi che, dopo l'azione, non sono segnate da rileggere (vuoto = tutto invalidato). */
export function notInvalidated(queryClient: QueryClient, entryId = uuid(501), planId = uuid(901)): string[] {
  return keys(entryId, planId)
    .filter((key) => queryClient.getQueryState(key)?.isInvalidated !== true)
    .map((key) => key.slice(1).join('/'));
}
