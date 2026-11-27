import { useMutation, useQueryClient } from '@tanstack/react-query';
import { useRouter } from '@tanstack/react-router';
import { signOut } from './authApi';
import { leaveSession } from './leaveSession';

/**
 * Comando «Esci» (DEC-018): uscita del gateway, poi di identity, poi cache vuota e ritorno all'accesso. Se l'uscita
 * di identity fallisce si esce lo stesso, con un avviso nella pagina di accesso. Se fallisce quella del gateway si
 * resta dentro e `failed` è vero (si può riprovare).
 */
export function useSignOut() {
  const router = useRouter();
  const queryClient = useQueryClient();
  const mutation = useMutation({
    mutationFn: () => signOut(),
    onSuccess: ({ identityLogoutFailed }) =>
      leaveSession(router, queryClient, identityLogoutFailed ? { notice: 'identity-logout-failed' } : {}),
  });
  return { signOut: () => mutation.mutate(), pending: mutation.isPending, failed: mutation.isError };
}
