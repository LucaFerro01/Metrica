import { useQuery } from '@tanstack/react-query';
import { fetchAccount } from '../accountApi';
import { IdentityRequestError } from '../problem';

export const accountQueryKey = ['identity', 'account'] as const;

/** Profilo dell'utente (`GET /account/me`). Un errore è un `IdentityRequestError` (con 401 `unauthenticated` incluso). */
export function useAccount() {
  return useQuery({
    queryKey: accountQueryKey,
    queryFn: async () => {
      const result = await fetchAccount();
      if (!result.ok) throw new IdentityRequestError(result.failure);
      return result.data;
    },
    retry: false,
  });
}
