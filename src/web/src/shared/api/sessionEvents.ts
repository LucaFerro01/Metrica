// Eventi di sessione condivisi tra l'API, la feature di accesso e gli store per utente. `shared` non può importare
// dalle feature: i moduli che sanno di una sessione scaduta (client HTTP, upload) la SEGNALANO qui e chi sa cosa
// farne (la guardia in `features/auth`) si iscrive.

type Listener = () => void;

function createEvent() {
  const listeners = new Set<Listener>();
  return {
    subscribe(listener: Listener): () => void {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
    emit(): void {
      for (const listener of [...listeners]) listener();
    },
  };
}

const unauthorized = createEvent();
const sessionEnded = createEvent();

/** Un servizio protetto (`/api/activities`, `/api/ingestion`) ha risposto 401: la sessione non è più valida. */
export const onUnauthorized = unauthorized.subscribe;
export const notifyUnauthorized = unauthorized.emit;

/**
 * La sessione è finita (uscita o 401): chi tiene dati dell'utente fuori dalla cache delle query (es. gli upload in
 * sospeso) li azzera, perché non li veda l'utente successivo.
 */
export const onSessionEnded = sessionEnded.subscribe;
export const notifySessionEnded = sessionEnded.emit;
