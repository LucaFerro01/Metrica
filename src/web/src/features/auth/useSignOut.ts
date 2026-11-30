import { useMutation, useQueryClient } from '@tanstack/react-query';
import { useRouter } from '@tanstack/react-router';
import { signOut } from './authApi';
import { leaveSession } from './leaveSession';

/**
 * Comando «Esci» (DEC-018): uscita del gateway, poi di identity, poi cache vuota e ritorno all'accesso. Se l'uscita
 * di identity fallisce si esce lo stesso, con un avviso nella pagina di accesso. Se fallisce quella del gateway si
 * resta dentro e `failed` è vero (si può riprovare). `signOutAfterPasswordChange` è la stessa uscita dopo il cambio
 * della password (DEC-018): l'avviso della pagina di accesso è «password cambiata».
 */
export function useSignOut() {
  const router = useRouter();
  const queryClient = useQueryClient();
  const mutation = useMutation<Awaited<ReturnType<typeof signOut>>, Error, { passwordChanged: boolean }>({
    mutationFn: () => signOut(),
    onSuccess: ({ identityLogoutFailed }, { passwordChanged }) =>
      leaveSession(
        router,
        queryClient,
        passwordChanged
          ? { notice: 'password-changed' }
          : identityLogoutFailed
            ? { notice: 'identity-logout-failed' }
            : {},
      ),
  });
  return {
    signOut: () => mutation.mutate({ passwordChanged: false }),
    signOutAfterPasswordChange: () => mutation.mutate({ passwordChanged: true }),
    pending: mutation.isPending,
    failed: mutation.isError,
  };
}
