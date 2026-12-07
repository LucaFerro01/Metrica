import { useQueryClient } from '@tanstack/react-query';
import { useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { useFormatters } from '@/shared/i18n/useFormatters';
import { Button } from '@/shared/ui';
import { startSync, type StravaSync, type SyncFailure } from '../stravaSyncApi';
import { ReauthNotice } from './ReauthNotice';
import { accountQueryKey } from './useAccount';
import { syncQueryKey, useStravaSync } from './useStravaSync';

type ActionError = 'alreadyRunning' | 'notLinked' | 'unavailable' | 'failed';

/** Esito di «Sincronizza ora» che non è un avvio: 409 e 404 hanno un testo proprio, il resto è generico. */
function actionErrorFor(failure: SyncFailure): ActionError {
  if (failure.kind === 'network') return 'failed';
  if (failure.status === 409 || failure.code === 'sync-in-progress') return 'alreadyRunning';
  if (failure.status === 404 || failure.code === 'not-linked') return 'notLinked';
  if (failure.status === 503 || failure.code === 'service-unavailable') return 'unavailable';
  return 'failed';
}

/**
 * Stato della sincronizzazione Strava e «Sincronizza ora» (REQ-013, REQ-014, REQ-023, AC-013). Dello stato si usano
 * solo `status` e i codici (`errorCode`, `type` dei problemi): ogni testo è tradotto, nessun testo del server.
 * Il polling (`useStravaSync`) vive nella query: si ferma da solo allo smontaggio e quando lo stato non è `running`.
 */
export function StravaSyncPanel() {
  const { t } = useTranslation();
  const queryClient = useQueryClient();
  const query = useStravaSync(true);
  const submitting = useRef(false);
  const [starting, setStarting] = useState(false);
  const [actionError, setActionError] = useState<ActionError>();
  const sync = query.data;

  async function onSyncNow() {
    if (submitting.current) return;
    submitting.current = true;
    setStarting(true);
    setActionError(undefined);
    const result = await startSync();
    submitting.current = false;
    setStarting(false);
    if (result.ok) {
      queryClient.setQueryData(syncQueryKey, result.data);
      return;
    }
    const error = actionErrorFor(result.failure);
    setActionError(error);
    if (error === 'alreadyRunning') {
      // Un'altra sincronizzazione è già partita: si rilegge lo stato per mostrarla (e far partire il polling).
      void queryClient.invalidateQueries({ queryKey: syncQueryKey });
    } else if (error === 'notLinked') {
      // Il collegamento non risulta più: si rilegge anche il profilo, che decide cosa mostrare.
      void queryClient.invalidateQueries({ queryKey: accountQueryKey });
      void queryClient.invalidateQueries({ queryKey: syncQueryKey });
    }
  }

  if (!sync) {
    if (query.isError) {
      return (
        <div className="flex flex-col items-start gap-3" data-testid="strava-sync">
          <p role="alert" className="text-sm text-danger">
            {t('auth.profile.strava.sync.loadError')}
          </p>
          <Button variant="secondary" onClick={() => void query.refetch()} disabled={query.isFetching}>
            {t('auth.profile.strava.sync.retry')}
          </Button>
        </div>
      );
    }
    return (
      <p role="status" className="text-sm text-muted" data-testid="strava-sync">
        {t('auth.profile.strava.sync.loading')}
      </p>
    );
  }

  // Collegamento da rifare: revocato (anche da Strava) o rinnovo rifiutato. «Ricollega Strava» al posto di «Sincronizza ora».
  if (sync.status === 'revoked' || (sync.status === 'error' && sync.errorCode === 'reauth-required')) {
    return (
      <div data-testid="strava-sync">
        <ReauthNotice />
      </div>
    );
  }

  const running = sync.status === 'running';
  return (
    <div className="flex min-w-0 flex-col gap-3" data-testid="strava-sync">
      <h3 className="text-base font-semibold">{t('auth.profile.strava.sync.title')}</h3>
      <SyncStatusText sync={sync} />
      {query.isError ? (
        // Una rilettura fallita (polling) non cancella l'ultimo stato noto: si dice solo che non è aggiornato.
        <p role="alert" className="text-sm text-danger">
          {t('auth.profile.strava.sync.loadError')}
        </p>
      ) : null}
      {actionError ? (
        <p role="alert" className="text-sm text-danger">
          {t(`auth.profile.strava.sync.action.${actionError}`)}
        </p>
      ) : null}
      <Button onClick={() => void onSyncNow()} disabled={running || starting} className="self-start">
        {starting ? t('auth.profile.strava.sync.starting') : t('auth.profile.strava.sync.now')}
      </Button>
      <p className="text-xs text-muted">{t('auth.profile.strava.sync.hint')}</p>
    </div>
  );
}

/** Il testo dello stato in una regione `status` (annuncio educato): un solo punto che cambia mentre si sincronizza. */
function SyncStatusText({ sync }: { sync: StravaSync }) {
  const { t } = useTranslation();
  const { dateTime } = useFormatters();
  const lastSynced = sync.lastSyncedAt ? dateTime(sync.lastSyncedAt) : null;
  const paused = sync.pausedUntil ? dateTime(sync.pausedUntil) : null;

  return (
    <div role="status" className="flex min-w-0 flex-col gap-1 text-sm">
      {sync.status === 'not_started' ? <p>{t('auth.profile.strava.sync.notStarted')}</p> : null}

      {sync.status === 'running' ? (
        <>
          <p className="font-medium">{t('auth.profile.strava.sync.running')}</p>
          {paused ? <p>{t('auth.profile.strava.sync.paused', { date: paused })}</p> : null}
          <p>{t('auth.profile.strava.sync.progress', { found: sync.foundCount, imported: sync.importedCount })}</p>
          <p className="text-xs text-muted">{t('auth.profile.strava.sync.progressNote')}</p>
        </>
      ) : null}

      {sync.status === 'completed' ? (
        <>
          <p>
            {lastSynced
              ? t('auth.profile.strava.sync.completed', { date: lastSynced })
              : t('auth.profile.strava.sync.completedNoDate')}
          </p>
          <p>{t('auth.profile.strava.sync.progress', { found: sync.foundCount, imported: sync.importedCount })}</p>
          <p className="text-xs text-muted">{t('auth.profile.strava.sync.progressNote')}</p>
        </>
      ) : null}

      {sync.status === 'error' ? (
        <p className="text-danger">
          {sync.errorCode === 'missing-scope'
            ? t('auth.profile.strava.sync.missingScope')
            : sync.errorCode === 'backfill-failed'
              ? t('auth.profile.strava.sync.backfillFailed')
              : t('auth.profile.strava.sync.genericError')}
        </p>
      ) : null}

      {sync.failedCount > 0 ? <p>{t('auth.profile.strava.sync.failedCount', { count: sync.failedCount })}</p> : null}
      {sync.status !== 'completed' && lastSynced ? (
        <p className="text-muted">{t('auth.profile.strava.sync.lastCompleted', { date: lastSynced })}</p>
      ) : null}
    </div>
  );
}
