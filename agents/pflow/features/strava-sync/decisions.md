---
schema_version: 1
updated_at: 2026-11-30
---

# Technical Decisions: Sincronizzazione Strava: webhook, recupero storico, stream e segmenti

### DEC-001: Autenticazione servizio-a-servizio con client_credentials di OpenIddict

**Decision:** Abilitare il flusso `client_credentials` in `identity` e registrare il client riservato `metrica-ingestion`, con lo scope `identity-internal` e risorsa/audience `metrica-identity`; gli endpoint interni di `identity` accettano solo quel JWT, validato con uno schema separato da quello degli utenti.
**Rationale:** È lo stesso meccanismo (JWT firmati da `identity`, validati con chiavi dal JWKS) già usato per gli utenti; è standard, ha scadenza, audience e ruotabilità del segreto e non introduce un meccanismo nostro. `AddServiceAuthentication` oggi respinge ogni token il cui `sub` non è un UUID utente: serve quindi uno schema dedicato (`ServiceCaller`) che richiede il client atteso e l'audience `metrica-identity` e respinge i token utente.
**Alternatives considered:** Segreto condiviso/HMAC tra i servizi: più rapido ma senza scadenza né audience, meccanismo da mantenere in contrasto con il resto del progetto. mTLS: sproporzionato per un servizio su loopback.
**Consequences:** `ApiAudiences.Identity` nuova; client e segreto in configurazione (valore `dev_only_*` solo negli `appsettings.Development.json`, segreto vero in user-secrets/ambiente); `TestTokenIssuer` deve emettere token di servizio; `ingestion` mette in cache il suo token fino a poco prima della scadenza. Il resto del flusso utente resta invariato.

### DEC-002: Emendamento a REQ-012 di `identity`: eccezione dell'endpoint interno

**Decision:** I token Strava restano cifrati e mai restituiti da API pubbliche; l'unica eccezione è l'endpoint interno `POST /internal/strava/tokens` (DEC-001) che restituisce l'access token in chiaro al solo chiamante di servizio autorizzato.
**Rationale:** Il connettore deve chiamare l'API di Strava con il token dell'utente; custodia e rinnovo restano in `identity`, che è l'unico a conoscere refresh token e segreto dell'applicazione. L'alternativa di far chiamare Strava a `identity` per conto di `ingestion` sposterebbe l'intero client e i limiti di richieste in `identity`.
**Alternatives considered:** `identity` come proxy delle chiamate a Strava (nessun token fuori da `identity`, ma accoppia i due servizi e centralizza il traffico verso Strava in `identity`); copia dei token in `ingestion` (due servizi custodiscono segreti).
**Consequences:** L'access token viaggia sul canale interno (loopback; fuori da Development solo https o rete interna, come DEC-022 di identity); non è mai nei log, negli eventi, nelle risposte d'errore o nelle metriche; l'access token dura 6 ore e si rinnova prima della scadenza; `ingestion` non conserva i token oltre la chiamata. Il requisito va annotato in `ARCHITECTURE/06-security.md` e nell'ADR 0010.

### DEC-003: Rotta pubblica del webhook fuori da `/api`

**Decision:** Il gateway espone `/webhooks/strava/{segreto}` (GET di verifica, POST di evento) come rotta YARP anonima verso `ingestion` con lo stesso percorso, con limite di corpo ridotto (64 KiB) e un limite di frequenza propri; `CsrfMiddleware` resta invariato.
**Rationale:** Strava non può inviare `X-Metrica-Csrf`; mettere la rotta fuori da `/api` lascia il middleware che chiude il CSRF identico e testato, e rende l'eccezione una rotta separata e ispezionabile invece di una condizione dentro il confine di sicurezza.
**Alternatives considered:** Rotta sotto `/api` con eccezione nel middleware CSRF: mantiene «tutto sotto `/api`» ma allarga il punto più critico del gateway con rischio di estenderla per errore.
**Consequences:** Eccezione documentata a DEC-012 dell'ADR 0009 (tutte le rotte sotto `/api`); `identity` interno bloccato esplicitamente nel gateway (`/api/identity/internal/**` e ogni `/internal/**` → 404) come difesa a strati; il tunnel in sviluppo punta al gateway (porta 5080), non a Vite; la rotta non usa sessione, cookie né intestazioni del client (`CredentialBoundary` le scarta come oggi).

### DEC-004: L'atleta si risolve in utente chiedendo a `identity` al momento dell'elaborazione

**Decision:** L'endpoint POST del webhook salva l'evento ricevuto e risponde subito; un lavoro in background chiede a `identity` (`GET /internal/strava/athletes/{athleteId}`, DEC-001) a quale utente appartiene l'atleta e, se nessuno lo ha collegato, scarta l'evento.
**Rationale:** Nessuna copia del dato in `ingestion`, nessun evento da estendere né utenti già collegati da riallineare; un ricollegamento ha effetto immediato. La risposta entro 2 secondi non dipende da `identity`.
**Alternatives considered:** Proiezione locale atleta→utente alimentata da `ConnectionLinked` esteso con `athleteId`: più autonoma se `identity` è giù ma duplica un dato, richiede un backfill delle proiezioni e una migrazione in più.
**Consequences:** Un'interruzione di `identity` ritarda l'elaborazione (i lavori ritentano con backoff) ma non perde eventi; l'endpoint athlete→utente restituisce solo l'id utente e non espone altro; gli eventi per atleti non collegati si scartano dopo la prima risoluzione negativa.

### DEC-005: Evoluzione del contratto con campi opzionali in v1, upsert e nuovi eventi di cancellazione

**Decision:** `ActivityImported` (v1) guadagna i campi opzionali `SourceUpdatedAt` (data dell'ultimo aggiornamento alla fonte) e `Segments` (sforzi sui segmenti); `activities` passa da «ignora se esiste» a «aggiorna se il messaggio è più recente di `source_updated_at`»; si aggiungono gli eventi `ActivityDeleted` (`ingestion.activity.deleted`) e `ActivitySourceRevoked` (`ingestion.activity-source.revoked`); una tabella di lapidi (`activity_tombstones`) in `activities` rende commutativi `delete` e `create` fuori ordine.
**Rationale:** I campi aggiuntivi sono ignorati dai consumatori e dai file esistenti (`System.Text.Json` ignora i campi sconosciuti; i produttori FIT/GPX non li scrivono, quindi arrivano `null`); evita una versione 2 e un meccanismo di coesistenza che oggi non esiste.
**Alternatives considered:** `ActivityImported` v2 con coesistenza: richiede di cambiare il consumatore e i produttori e un meccanismo di coesistenza inesistente; eventi separati per i segmenti (`ActivitySegmentsImported`): due messaggi da correlare e ordinare invece di uno atomico.
**Consequences:** Un messaggio v1 senza `SourceUpdatedAt` si comporta come oggi (inserisce se assente, altrimenti ignora); con `SourceUpdatedAt` più recente sostituisce riepilogo, giri, stream e segmenti nella stessa transazione. Il consumatore resta con la sola versione 1. Un `delete` ricevuto prima della `create` registra la lapide e una `create` con `SourceUpdatedAt` anteriore o uguale alla lapide è ignorata.

### DEC-006: Coda dei lavori in tabella del database con servizio in background

**Decision:** `ingestion` implementa la coda in una tabella `sync_jobs` con prenotazione a scadenza (`locked_until`, `FOR UPDATE SKIP LOCKED`), tentativi con backoff, priorità (webhook sopra il recupero storico) e chiave di deduplica; un `BackgroundService` la consuma. Lo stato di sincronizzazione per utente sta in `strava_sync_state`.
**Rationale:** Nessuna nuova dipendenza, transazionale con lo stato e con l'outbox, sopravvive ai riavvii, fa pause e annullamenti per utente con una semplice UPDATE.
**Alternatives considered:** Hangfire/Quartz (altra dipendenza con proprio schema e modello); coda JetStream (priorità, pause per i limiti e annullamento per utente scomodi, stato comunque da salvare nel DB).
**Consequences:** Una migrazione in `ingestion` (approvazione); il servizio è singolo per istanza (più istanze funzionerebbero grazie a `SKIP LOCKED` ma non è provato); non c'è ancora uno strumento di reinvio dei lavori falliti (residuo dichiarato).

### DEC-007: Stato «da ricollegare» come colonna in `identity`

**Decision:** Aggiungere `status` (`active` | `reauth_required`) a `identity.strava_connections`; il rifiuto definitivo del rinnovo (400/401 di Strava) lo imposta a `reauth_required` e i token non vengono più rinnovati finché l'utente non ricollega; il ricollegamento riporta `active` e, se prima era `reauth_required`, pubblica di nuovo `ConnectionLinked` per riavviare la sincronizzazione.
**Rationale:** `identity` è il proprietario del collegamento e del rinnovo: sa quando è rotto, non ritenta a ogni chiamata e può mostrarlo nel profilo.
**Alternatives considered:** Stato solo in `ingestion`: `identity` continuerebbe a tentare il rinnovo a ogni richiesta e il ricollegamento dello stesso atleta non produce oggi alcun evento che riavvii la sincronizzazione.
**Consequences:** Una migrazione in `identity` (approvazione); l'endpoint dei token risponde con un errore definito `reauth-required`; `GET /account/me` espone lo stato del collegamento.

### DEC-008: Limitatore di richieste basato sulle intestazioni di Strava, con valori di ripiego configurabili

**Decision:** Ogni risposta di Strava aggiorna un limitatore condiviso (`strava_rate_usage`) con le intestazioni `X-RateLimit-Limit` e `X-RateLimit-Usage`; in assenza di intestazioni valgono i valori di ripiego configurabili (100 richieste ogni 15 minuti, 1000 al giorno: da verificare); a limite raggiunto o su 429 il lavoro si sospende fino al prossimo reset senza consumare tentativi; i lavori di priorità alta passano davanti al recupero storico.
**Rationale:** I valori reali dipendono dall'app e cambiano; leggere ciò che Strava dichiara evita numeri sbagliati nel codice. I limiti sono per applicazione, quindi lo stato è globale e non per utente.
**Alternatives considered:** Solo valori fissi (fragile se Strava li cambia o l'app viene approvata); un limitatore in memoria (si perde al riavvio e non è condiviso tra istanze).
**Consequences:** Una tabella in più nella migrazione di `ingestion`; il recupero storico di 12 mesi è lento per costruzione (circa 2-3 richieste per attività): lo stato lo dichiara.

### DEC-009: Identificativo di messaggio deterministico per attività (formula sostituita da DEC-017)

**Decision:** L'`Id` dell'envelope di `ActivityImported` per Strava è un GUID derivato con SHA-256 dalla chiave di dominio e dallo stato dell'attività; analogo per `ActivityDeleted` (con una costante di tipo). La formula esatta è in DEC-017, che sostituisce quella originale (istante di aggiornamento).
**Rationale:** La deduplica di JetStream dura un'ora; con un identificativo deterministico lo stesso stato non produce messaggi distinti anche se rinviato dopo ore, e `activities` deduplica per `message_id` nell'inbox.
**Alternatives considered:** `Guid.NewGuid()` per messaggio (ogni riesecuzione crea un evento nuovo, scartato solo dalla chiave di dominio a valle).
**Consequences:** Un aggiornamento reale su Strava cambia `sourceUpdatedAt` e quindi l'id (arriva come messaggio distinto); la funzione sta in `Metrica.Contracts` con test di stabilità.

### DEC-010: Riduzione deterministica degli stream oltre il tetto

**Decision:** Se uno stream supera `StreamLimits.MaxPoints` (100.000) lo si riduce con un passo uniforme (indice di campionamento fisso, primo e ultimo punto sempre inclusi, arrotondamenti come per i file); il riepilogo dell'attività resta quello calcolato da Strava.
**Rationale:** Nessuna attività viene persa; il risultato è riproducibile e testabile; la riduzione sostituisce la scelta alternativa del rifiuto, che per i file è corretta ma per una fonte automatica farebbe sparire attività.
**Alternatives considered:** Rifiuto dell'attività (perdita di dati), troncamento (perde la fine del percorso).
**Consequences:** La regola è documentata in `ARCHITECTURE/07-integrations.md`; un evento resta sotto gli 8 MB dato il tetto di punti.

### DEC-011: Client HTTP verso Strava e identity senza `IHttpClientFactory` e senza log di URL

**Decision:** Il connettore usa `HttpClient` costruiti a mano con `SocketsHttpHandler` (come il gateway e `ServiceDefaults`), non `IHttpClientFactory`; i percorsi dei client di Strava e di `identity` non finiscono nei log né nelle tracce (la strumentazione OpenTelemetry HTTP non registra URL con query o intestazioni).
**Rationale:** Il repository evita `IHttpClientFactory` perché registra gli URL (REQ-034 dello scheletro); le richieste a Strava hanno parametri e `Authorization`.
**Alternatives considered:** `IHttpClientFactory` con filtri di log (più codice di configurazione da non dimenticare e da testare in ogni client).
**Consequences:** Un test di privacy a livello Trace cattura i log dei client e verifica l'assenza di token, URL con query e intestazioni; `AddHttpClientInstrumentation` va verificata o filtrata.

### DEC-012: Difese del webhook: segreto nel percorso, token di verifica, id di sottoscrizione, corpo non fidato

**Decision:** Il percorso contiene un segreto (`Strava:Webhook:PathSecret`, casuale, ≥ 32 caratteri, confronto a tempo costante); la sfida GET richiede il token di verifica (`Strava:Webhook:VerifyToken`); i POST sono accettati solo se `subscription_id` coincide con quello configurato; del corpo si usano solo identificativi; l'evento è salvato in `webhook_events` con una chiave di deduplica `(object_type, object_id, aspect_type, event_time)` e solo poi elaborato.
**Rationale:** Strava non firma i POST; l'unica difesa è non fidarsi del corpo, non essere indovinabili e dedurre.
**Alternatives considered:** Nessun segreto nel percorso (basta il `subscription_id`, ma è meno robusto contro scansioni); firma HMAC (Strava non la fornisce).
**Consequences:** Valori di configurazione solo in user-secrets/ambiente (`PathSecret`, `VerifyToken`, `SubscriptionId`, più quelli di DEC-001); il segreto nel percorso non compare nemmeno nelle tracce (`url.path` degli span di ASP.NET Core è mascherato per `/webhooks/strava/*` in `ServiceDefaults`); risposta 404 uniforme per percorso errato; mai log del segreto, del token di verifica o del corpo.

### DEC-013: Sequenza delle chiamate a Strava per il recupero e per un evento

**Decision:** Il recupero storico pagina `GET /athlete/activities` (`per_page=100`, cursore `before` discendente fino alla data limite di 12 mesi) e per ogni attività accoda un lavoro `activity_fetch`; il lavoro `activity_fetch` chiede il dettaglio (`GET /activities/{id}?include_all_efforts=true`, per i segmenti) e gli stream (`GET /activities/{id}/streams` con `key_by_type=true`), traduce nel modello comune e pubblica `ActivityImported`; gli eventi `update` rieseguono `activity_fetch`; `delete` pubblica `ActivityDeleted`.
**Rationale:** Un'unica forma di lavoro per backfill ed eventi; il cursore discendente soddisfa «dalla più recente»; l'elenco restituisce solo il riepilogo, il dettaglio contiene i segmenti.
**Alternatives considered:** Importare dal solo riepilogo dell'elenco (niente stream né segmenti); richiedere i segmenti con una chiamata separata per segmento (troppo costoso).
**Consequences:** 2-3 richieste per attività (dettaglio, stream, eventuale errore): 300 attività sono circa 900 richieste, cioè diverse finestre da 15 minuti; formati e parametri vanno confermati con la prova reale (AC-020); un'attività senza stream (404 o vuoto) è importata con il solo riepilogo.

### DEC-014: Revoca come cancellazione per fonte

**Decision:** Su `ConnectionRevoked` (scollegamento) e su webhook `athlete update` con `authorized=false`, `ingestion` annulla i lavori dell'utente, imposta lo stato di sincronizzazione a «revocato» e pubblica `ActivitySourceRevoked(source=strava)`; `activities` cancella le attività dell'utente con quella fonte il cui `source_updated_at` è nullo o ≤ `revoked_at` (con giri, stream e segmenti: un import più recente della revoca, cioè dopo un ricollegamento, non viene toccato anche se la purga arriva in ritardo) e registra un marcatore di revoca `(user_id, source, revoked_at = OccurredAt dell'envelope)`: da quel momento ignora ogni import con `SourceUpdatedAt` ≤ `revoked_at` (chiude la corsa con un backlog di `ActivityImported` ancora da consumare); un nuovo recupero dopo il ricollegamento ha `SourceUpdatedAt` successivo ed è accettato.
**Rationale:** Un solo evento idempotente chiude il ciclo; `activities` è l'unico proprietario dei propri dati.
**Alternatives considered:** `activities` che consuma direttamente `identity.connection.revoked` (accoppia `activities` a un evento di `identity` e non copre la revoca dal webhook).
**Consequences:** La cancellazione degli stream (ipertabella senza chiave primaria) visita tutti i chunk dell'utente: limite noto e dichiarato; un ricollegamento dopo la revoca riparte con un nuovo recupero storico; `activities` ha una tabella in più (`activity_source_revocations`); `ingestion` cancella lo stato per attività (`strava_activity_state`, DEC-017) alla revoca.

### DEC-015: API di stato e risincronizzazione nel perimetro `/api/ingestion`

**Decision:** `ingestion` espone `GET /strava/sync` (stato) e `POST /strava/sync` (risincronizzazione) per l'utente della sessione, raggiungibili dal web come `/api/ingestion/strava/sync`; le risposte e gli errori usano `ProblemDetails` con `type` `urn:metrica:problem:<codice>`; lo stato non contiene token né testo del server.
**Rationale:** Riusa la rotta esistente con sessione e CSRF; lo stato appartiene a `ingestion`.
**Alternatives considered:** Un endpoint in `identity` (non possiede lo stato di sincronizzazione).
**Consequences:** OpenAPI di `ingestion` rigenerata e tipi nel web; l'API non espone `athleteId` né scope.

### DEC-016: Il gateway blocca i percorsi interni e gli endpoint OIDC non destinati al browser

**Decision:** Un middleware del gateway, dopo `CsrfMiddleware` e prima di YARP, risponde 404 per ogni richiesta il cui percorso **normalizzato** (decodificato, senza distinzione di maiuscole, con barre duplicate e segmenti `.`/`..` risolti, e con il prefisso di rotta rimosso) cade sotto `/internal/` oppure è `/connect/token`, `/connect/revocation` o `/connect/introspect` (con o senza slash finale), per le richieste verso `identity`; il resto delle rotte resta invariato. La rotta `strava-webhook` è «pubblica» in `CredentialBoundary`: scarta `Authorization` e tutti i cookie del client, non aggiunge Bearer e non richiede sessione.
**Rationale:** La rotta `identity` è anonima e inoltra qualunque percorso: senza blocco il client `client_credentials` sarebbe richiedibile da Internet e gli endpoint interni raggiungibili; il gateway tratta oggi ogni rotta diversa da `identity` come «con sessione» e produrrebbe 401 sul webhook.
**Alternatives considered:** Allowlist dei soli percorsi per il browser (più sicura ma rischia di rompere flussi esistenti non elencati); blocco solo di `/internal/` (lascia `/connect/token` pubblico, protetto dal solo segreto del client).
**Consequences:** `CredentialBoundary` cambia (nuova modalità) con test; il canale di back-channel del gateway verso `identity` usa l'indirizzo interno e non è influenzato; il limite di frequenza per `client_credentials` in `identity` resta come seconda difesa.

### DEC-017: Istante di recupero come versione, id per revisione, stato per attività, nessuna riga duplicata nell'outbox

**Decision:** `SourceUpdatedAt` di una attività Strava è l'istante UTC in cui `ingestion` inizia a recuperarla (preso prima della prima chiamata HTTP del lavoro; un solo orologio, quello di `ingestion`). `ingestion` tiene per attività l'ultimo contenuto pubblicato in `strava_activity_state(user_id, external_id, content_hash, published_at)`; `activity_fetch` calcola lo SHA-256 dei campi normalizzati (riepilogo, giri, stream, segmenti) e **pubblica solo se manca la riga o l'hash è diverso**. L'`Id` dell'envelope è `EnvelopeIds.ForActivity(userId, source, externalId, sourceUpdatedAt)` (GUID derivato con SHA-256), quindi ogni pubblicazione ha un id proprio e un ritorno a un contenuto precedente (A→B→A) o un nuovo recupero dopo la revoca non collidono con messaggi già visti dall'outbox (la cui chiave primaria è l'id) né dall'inbox di `activities`; `AddIfAbsent` resta come protezione contro lo stesso id. `ActivityDeleted` usa `EnvelopeIds.ForDeletion(userId, source, externalId, occurredAt)` e cancella la riga di `strava_activity_state`; la lapide in `activities` ha `deleted_at` = `OccurredAt` dell'envelope; `ActivitySourceRevoked` usa `EnvelopeIds.ForRevocation(userId, source, triggerId)` dove `triggerId` è l'id dell'envelope di `ConnectionRevoked` o l'id dell'evento del webhook. Un import con `SourceUpdatedAt` ≤ `deleted_at` della lapide o ≤ `revoked_at` del marcatore (DEC-014) è ignorato.
**Rationale:** Strava non espone un «ultimo aggiornamento» dell'attività; un solo orologio rende ordinabili aggiornamenti, cancellazioni e revoche; lo stato per attività rende idempotenti risincronizzazioni ed eventi ripetuti senza far perdere stati reali; la PK dell'outbox e la PK `(consumer, message_id)` dell'inbox rendono pericoloso un id che dipenda solo dal contenuto.
**Alternatives considered:** Id derivato solo da (chiave, contenuto): perde A→B→A e il ricollegamento dopo la revoca (stessi hash, stessi id già visti); id con l'istante senza stato per attività: ogni risincronizzazione ripubblica e ricarica tutti gli stream; `event_time` del webhook come versione (assente nel recupero storico).
**Consequences:** Una tabella in più in `ingestion` (migrazione di T07); un contenuto invariato non ripubblica; ogni pubblicazione ha un id nuovo e un `SourceUpdatedAt` più recente dell'ultimo; un recupero avviato prima di una cancellazione o di una revoca e pubblicato dopo ha `SourceUpdatedAt` precedente alla lapide o al marcatore ed è ignorato; `strava_activity_state` si cancella alla revoca e alla cancellazione dell'attività; se un evento pubblicato viene scartato o finisce in DLQ in `activities`, lo stato per attività resta con l'hash e una risincronizzazione non lo ripubblica (residuo dichiarato, da risolvere con la riconciliazione futura).

### DEC-018: Semantica dello stato di sincronizzazione e ordine degli eventi di collegamento

**Decision:** `strava_sync_state` ha `status` ∈ `not_started | running | completed | error | revoked`, `error_code`, `found_count`, `imported_count`, `failed_count`, `next_page`, `window_start`, `window_end`, `last_connection_event_at`, `last_synced_at`, `updated_at`. `completed` significa: paginazione finita **e** nessun `activity_fetch` della sincronizzazione ancora `queued` o `running`; i lavori finiti in `failed` aumentano `failed_count` (mostrato all'utente) senza impedire `completed`. «In pausa» non è uno stato salvato: è calcolato in lettura quando il limitatore globale ha `paused_until` nel futuro e l'utente ha lavori in coda. Ogni sincronizzazione ha un `sync_id` (colonna in `strava_sync_state` e in `sync_jobs`): i lavori di recupero lo portano, quelli del webhook no e non entrano nei conteggi; `JobWorker` chiama un hook di fine lavoro (`IJobLifecycle.OnFinishedAsync(job, outcome)`, fissato in T07) e T10 lo usa per `imported_count`, `failed_count` e per la transizione a `completed`, escludendo il lavoro corrente. `ConnectionLinked` e `ConnectionRevoked` si applicano solo se più recenti di `last_connection_event_at` (si usa `OccurredAt` dell'envelope). Il lavoro `activity_fetch` ricontrolla lo stato dell'utente con un lock di riga su `strava_sync_state` nella stessa transazione dell'inserimento in outbox: se `revoked` o il lavoro è annullato, non pubblica.
**Rationale:** Rende `completed` onesto rispetto a AC-001, ordina scollega/ricollega fra consumatori separati, e chiude la corsa tra una purga e un import in volo senza far conoscere la revoca a `activities`.
**Alternatives considered:** Colonna `paused` per utente (da aggiornare a ogni pausa globale); stato `completed` alla fine della paginazione (mostra «completata» con attività ancora da scaricare).
**Consequences:** La migrazione di `ingestion` ha queste colonne e non `athlete_id`; `POST /strava/sync` risponde 404 `not-linked` se lo stato è `not_started` o `revoked` e 409 `sync-in-progress` se `running`; il web mostra «da collegare/ricollegare» per `revoked`. Un `ConnectionRevoked` senza riga di stato la crea come `revoked` con `last_connection_event_at` valorizzato (così un `ConnectionLinked` precedente arrivato dopo viene ignorato); un evento del webhook per un utente senza riga crea la riga `not_started` e il recupero del singolo evento è consentito. Il recupero storico pagina con `before` fisso (`window_end`) e `page=N` crescente, così lo spostamento del cursore non salta attività con lo stesso secondo.

### DEC-019: La revoca notificata dal webhook segna il collegamento «da ricollegare» in `identity`

**Decision:** Quando riceve `athlete` con `updates.authorized=false`, `ingestion` (oltre a revocare la sincronizzazione, DEC-014) chiede a `identity` di marcare la connessione `reauth_required` con `POST /internal/strava/deauthorized` (`{ athleteId }`, stesso canale interno e stessa autenticazione di DEC-001); `identity` cancella i token cifrati di quella connessione e un successivo ricollegamento pubblica `ConnectionLinked` (DEC-007).
**Rationale:** Senza questo passo `identity` ignora la revoca fatta dall'app Strava, la riga resta `active` e un nuovo collegamento dello stesso atleta non produce alcun evento: la sincronizzazione non ripartirebbe.
**Alternatives considered:** Pubblicare `ConnectionLinked` a ogni ricollegamento anche senza cambio di stato (cambia semantica di identity e genera eventi ripetuti); lasciare l'utente a premere «Sincronizza ora» (ma da `revoked` la risincronizzazione è rifiutata).
**Consequences:** Un endpoint interno in più in T03; il profilo mostra «da ricollegare» anche dopo una revoca fatta su Strava.
