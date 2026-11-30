import { useQuery } from '@tanstack/react-query';
import { fetchStravaAvailable } from './accountApi';

export const providersQueryKey = ['identity', 'providers'] as const;

/**
 * `GET /api/identity/external/providers`: `data` è `true` solo se Strava è configurato; finché non si sa, o se la
 * chiamata fallisce, non vale `true` (il pulsante di Strava non compare). Nessun nuovo tentativo.
 */
export function useStravaAvailable() {
  return useQuery({ queryKey: providersQueryKey, queryFn: fetchStravaAvailable, retry: false, staleTime: 60_000 });
}
