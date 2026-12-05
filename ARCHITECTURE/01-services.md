# 01 · Servizi

Ogni servizio è un progetto .NET indipendente, con proprio schema di database (e ruolo dedicato) e propria suite di test. Le API sono HTTP/JSON con descrizione OpenAPI; gli eventi sono descritti in [`src/shared/contracts`](../src/shared/contracts/README.md). L'immagine di contenitore per servizio è prevista ma non esiste ancora (nessun Dockerfile): oggi i servizi girano dal terminale (vedi [05-infrastructure.md](05-infrastructure.md)).

> I confini sono un'**[Ipotesi]** di partenza. Si verificano scrivendo i primi casi d'uso: se due servizi si chiamano continuamente per ogni richiesta, il confine è sbagliato. Lo scheletro del sistema (import di file GPX/FIT) ha messo alla prova solo `ingestion` → `activities` (un evento, nessuna chiamata sincrona tra i due), senza ragioni per spostare il confine.

## Riepilogo

La colonna *Stato* dice che cosa esiste nel repository (vocabolario *Implementato*, *Previsto*, **[Ipotesi]** in [README](README.md#come-si-usa-questa-cartella)); le altre descrivono il disegno completo (ciò che non è implementato resta **previsto**).

| Servizio | Stato | Possiede | Pubblica | Consuma |
|---|---|---|---|---|
| `gateway` | **Implementato** (YARP; instradamento di `identity`, `ingestion` e `activities`; BFF con sessione in memoria, token ai servizi, intestazione anti-CSRF; rotta pubblica del webhook di Strava, blocco dei percorsi interni di `identity`) | Nulla (nessun dato; le sessioni sono in memoria) | — | — |
| `identity` | **Implementato in parte**: registrazione, accesso, profilo e cambio password con email e password; accesso e collegamento con Strava; server OAuth/OIDC (OpenIddict); rinnovo dei token Strava e endpoint interni per `ingestion`; mancano ruolo allenatore, verifica email, reset, cancellazione dell'account e 2FA | Utenti, credenziali, autorizzazioni e token OIDC, collegamenti Strava (token cifrati, stato `active` / `reauth_required`) in `identity`, `outbox` | `UserRegistered`, `ConnectionLinked`, `ConnectionRevoked` (implementati); `UserDeleted` (previsto) | — |
| `ingestion` | **Implementato in parte**: upload e parsing di file GPX/FIT; connettore Strava (webhook, coda di lavoro in tabella, recupero storico di 12 mesi, limitatore di richieste, stato di sincronizzazione), **spento di default** (`Sync:Enabled=false`); manca il connettore Zepp | Registro dei caricamenti (`uploads`), `outbox`, `inbox`, coda `sync_jobs`, stato `strava_sync_state` e `strava_activity_state`, `webhook_events`, `strava_rate_usage`; i file grezzi **non** sono conservati | `ActivityImported`, `ActivityDeleted`, `ActivitySourceRevoked` (implementati) | `ConnectionLinked`, `ConnectionRevoked` (implementati, attivi con la sincronizzazione accesa); `UserDeleted` (previsto, non implementato) |
| `activities` | **Implementato in parte**: consumo di `ActivityImported` (inserimento e aggiornamento), `ActivityDeleted` e `ActivitySourceRevoked`; API di lettura con fonte e segmenti; mancano correzioni manuali e pubblicazione di eventi | Attività, giri, segmenti, stream (hypertable), lapidi e marcatori di revoca in `activities`, `inbox` | `ActivityStored`, `ActivityUpdated`, `ActivityDeleted` di `activities` (previsti, non implementati) | `ActivityImported`, `ActivityDeleted` e `ActivitySourceRevoked` di `ingestion` (implementati); `UserDeleted` (previsto) |
| `analytics` | Previsto (solo README) | Profilo fisiologico, zone, metriche derivate, riepiloghi | `MetricsUpdated`, `ThresholdsChanged` | `ActivityStored`, `ActivityUpdated`, `ActivityDeleted`, `UserDeleted` |
| `training-plan` | Previsto (solo README) | Template, allenamenti a step, calendario, piani, esiti del matching | `WorkoutMatched`, `PlanChanged` | `ActivityStored`, `ThresholdsChanged`, `UserDeleted` |

## Progetti nel repository

Ogni servizio è **un solo progetto** `Metrica.<Servizio>` in `src/services/<servizio>/src/`, con i test in `src/services/<servizio>/tests/Metrica.<Servizio>.Tests/` (DEC-004). Tutti hanno target `net10.0` e stanno nella solution `Metrica.slnx` alla radice, con versioni dei pacchetti centralizzate in `Directory.Packages.props`. I servizi `analytics` e `training-plan` hanno per ora solo la cartella con il README (nessun progetto .NET né migrazione); lo script di init del database ne crea già ruolo e schema e `EVENTS` ne riserva il prefisso dei subject. `identity` ha il progetto `Metrica.Identity` (host su `127.0.0.1:5083`) e le migrazioni `InitialIdentitySchema` e `AddStravaConnectionStatus`; `ingestion` ha `InitialIngestionSchema` e `AddStravaSyncSchema`; `activities` ha la migrazione iniziale e `AddActivityUpdateAndSegments`.

Progetti **condivisi** (DEC-001, DEC-004), gli unici codici che più servizi possono usare:

| Progetto | Cartella | Contenuto | Dipende da |
|---|---|---|---|
| `Metrica.Contracts` | `src/shared/contracts/` | Solo definizioni: busta `EventEnvelope<T>`, `ActivityImported` (v1, con i campi opzionali `SourceUpdatedAt` e `Segments`), `ActivityDeleted` e `ActivitySourceRevoked`, `EnvelopeIds` (id deterministici) e `ActivityContentHash`, eventi di `identity` (`UserRegistered`, `ConnectionLinked`, `ConnectionRevoked`), `ApiAudiences` (compresa `Identity`), `StreamColumns`, `Sport`, nomi di eventi, subject e stream (`EventNames`), `StreamLimits`, `ContractJson.Options` | niente |
| `Metrica.ServiceDefaults` | `src/shared/ServiceDefaults/` | `/health/live` e `/health/ready`, logging JSON con `correlationId`, OpenTelemetry (esportazione OTLP solo con un endpoint configurato), `AddServiceAuthentication` (validazione dei JWT di `identity` con `AuthOptions` e `JwksConfigurationManager`; identità fissa `Dev:UserId` solo se esplicita in `Development`) e `GetUserId` rigido | niente di interno |
| `Metrica.Messaging` | `src/shared/Messaging/` | Solo infrastruttura (nessuna logica di dominio): client e stream NATS, outbox con relay, inbox e consumatore con retry e DLQ (vedi [02-communication.md](02-communication.md)) | `contracts` (nessuna dipendenza da un servizio né da `ServiceDefaults`) |

`gateway` dipende solo da `ServiceDefaults` (e da `Yarp.ReverseProxy` e dal client OpenID Connect di ASP.NET Core: nessun database, nessun NATS, nessun EF); `ingestion`, `activities` e `identity` da tutti e tre. Test condivisi in `tests/`: `Metrica.TestInfrastructure` (fixture Testcontainers per TimescaleDB e NATS, DEC-013; `TestTokenIssuer`, `TestJwksServer`, `TestStravaServer` e `ManualTimeProvider` per i test di autenticazione), i suoi test e `Metrica.IntegrationTests` (i quattro servizi veri in processo con contenitori reali, un browser simulato con cookie e un finto Strava esteso: elenco, dettaglio con segmenti, stream, rinnovo del token, 429 ed eventi del webhook; più un finto `identity` per i test di `ingestion`).

## gateway

Stato: **implementato** (YARP 2.3.0, [README](../src/services/gateway/README.md)).

- Reverse proxy **YARP**: instrada `/api/identity/{...}` verso `identity` (senza sessione, prefisso tolto), `/api/ingestion/{...}` verso `ingestion` e `/api/activities/{...}` verso `activities` (una rotta per servizio, ogni altro percorso è 404 dal gateway).
- **BFF** ([ADR 0009](adr/0009-autenticazione-identity-openiddict.md)): è il client OIDC riservato `metrica-gateway` di `identity`. Endpoint `/api/bff/login`, `/signin-oidc`, `/logout`, `/session`; tiene access e refresh token in una cache **in memoria** indicizzata da un id casuale e al browser dà solo il cookie `metrica.session` (`HttpOnly`, `SameSite=Lax`). Un riavvio disconnette gli utenti.
- **Rotte protette:** `ingestion` e `activities` richiedono la sessione (401 a corpo vuoto senza) e ricevono `Authorization: Bearer` dalla sessione; `Authorization` e cookie del client non arrivano mai ai servizi (`CredentialBoundary`). Verso `identity` passano solo i cookie ammessi.
- **CSRF chiuso:** ogni metodo non sicuro verso `/api/*` senza `X-Metrica-Csrf: 1` riceve 403, prima di ogni altro controllo (DEC-011).
- Confine di sicurezza sull'identità: toglie le intestazioni di identità (`X-User-Id` e simili) e il parametro `userId` dal client; non aggiunge mai identità se non il Bearer della sessione (REQ-021).
- Limite del corpo delle richieste (32 MiB più 1 MiB di overhead multipart) con corpo in streaming.
- **Rotta pubblica del webhook di Strava** ([ADR 0010](adr/0010-sincronizzazione-strava.md), DEC-003): `/webhooks/strava/{**remainder}`, fuori da `/api`, anonima, inoltrata a `ingestion` con lo stesso percorso; scarta `Authorization` e cookie (`CredentialBoundary` in modalità pubblica), non richiede sessione né intestazione anti-CSRF (`CsrfMiddleware` invariato), ha un limite di corpo (64 KiB) e di frequenza (300 richieste al minuto per indirizzo) propri (`WebhookMiddleware`). `InternalPathBlockMiddleware` risponde 404 ai percorsi normalizzati `/internal/**`, `/connect/token`, `/connect/revocation` e `/connect/introspect` verso `identity` (DEC-016).
- **Previsti, non implementati:** rate limiting generale (oggi solo quello del webhook), CORS (necessario per il guscio nativo, ADR 0008), store di sessione condiviso per più istanze.
- Non contiene logica di business né database.

## identity

Stato: **implementato in parte** (ASP.NET Core Identity + OpenIddict 7.9, [README](../src/services/identity/README.md), [ADR 0009](adr/0009-autenticazione-identity-openiddict.md)).

- Registrazione e accesso con **email e password** (`/account/*`) e con **Strava** (`/external/strava/*`, account creato al primo accesso, senza email né password). Cambio password, profilo base (nome visualizzato), aggiunta di email e password a un account nato da Strava, collegamento e scollegamento di Strava.
- **Server OAuth/OIDC** (`/connect/*`, `/.well-known/*`): codice con PKCE `S256`, access token JWT RS256 da 10 minuti e refresh token da 14 giorni con rotazione e revoca al riuso. L'unico client è `metrica-gateway`. Le chiavi pubbliche si leggono da `/.well-known/jwks`.
- Conserva, **cifrati** con AES-256-GCM, i token OAuth di Strava (`strava_connections`) e **li rinnova** prima della scadenza (rotazione del refresh token, un solo rinnovo per utente, rifiuto definitivo → `reauth_required`). Zepp non esiste.
- **Endpoint interni** (solo per il chiamante di servizio `metrica-ingestion`, `client_credentials`, schema `ServiceCaller`; non raggiungibili dal gateway): `POST /internal/strava/tokens` (access token **in chiaro**, atleta e scope), `GET /internal/strava/athletes/{id}` (atleta → utente) e `POST /internal/strava/deauthorized` (marca `reauth_required` e cancella i token cifrati). Emendamento a REQ-012 di `identity`: [ADR 0010](adr/0010-sincronizzazione-strava.md), DEC-001, DEC-002.
- Pubblica con outbox `UserRegistered` (`method` = `password` o `strava`), `ConnectionLinked` (anche al ricollegamento da `reauth_required`) e `ConnectionRevoked`; li consuma `ingestion` (gli ultimi due).
- Blocco dopo 5 tentativi falliti per 15 minuti, limite di richieste per indirizzo e per endpoint.
- **Non realizzati:** esportazione e cancellazione dei dati (`UserDeleted`), ruolo allenatore, verifica dell'email, reset della password, 2FA.
- Dettagli in [06-security.md](06-security.md) e [03-data.md](03-data.md).

## ingestion

Stato: **implementato in parte** ([README](../src/services/ingestion/README.md)).

- **Connettori** isolati per fonte: `Strava`, `Zepp`, `FitGpx`. Ognuno traduce nel modello comune. *Realizzati:* i file (`IActivityFileParser` con `GpxParser` e `FitParser`, DEC-002, `Garmin.FIT.Sdk` per il FIT) e **Strava** (cartella `Strava/`, [ADR 0010](adr/0010-sincronizzazione-strava.md)); Zepp è previsto.
- **Webhook di Strava** *(implementato)*: `GET /webhooks/strava/{segreto}` (sfida) e `POST` (eventi) su `127.0.0.1:5081`, raggiunti dal gateway; salva l'evento in `webhook_events` e accoda il lavoro `webhook_event` nella stessa transazione, risponde 200 senza chiamare nessuno; un lavoro in background risolve l'atleta con `identity` e smista (`activity_fetch`, `activity_delete`, revoca). Attivo solo con `Strava:Webhook:{PathSecret,VerifyToken}` (e `SubscriptionId` per gli eventi), altrimenti 404.
- **Coda e recupero storico** *(implementati)*: coda `sync_jobs` in tabella con `JobWorker` (concorrenza 1, priorità webhook > recupero storico, backoff, nessun reinvio dei `failed`); recupero delle attività degli ultimi 12 mesi a pagine (`backfill_page`); `GET`/`POST /strava/sync` per stato e risincronizzazione. **Spenti di default** (`Sync:Enabled=false`).
- **Limiti di richieste di Strava** *(implementati)*: limitatore globale (`strava_rate_usage`) alimentato dalle intestazioni `X-RateLimit-*`, con valori di ripiego configurabili; 429 o limite raggiunto sospendono il lavoro fino al reset senza consumare tentativi.
- Realizzato per i file: `POST /uploads` (multipart, un file `.gpx`/`.fit`, limite 32 MiB, parsing con tempo massimo, tetto di 100.000 punti), che risponde 202 e lascia la pubblicazione al relay dell'outbox.
- Parsing di file FIT e GPX caricati dall'utente. *Implementato*, con i file letti in streaming e tenuti in memoria (circa 3 volte la dimensione per richiesta, senza limite di concorrenza: limite noto del README del servizio).
- Pubblica `ActivityImported` con attività e stream già normalizzati (stream a colonne arrotondato, DEC-012; per Strava anche segmenti e `SourceUpdatedAt`), `ActivityDeleted` (cancellazione di un'attività) e `ActivitySourceRevoked` (revoca per fonte). Non sa nulla di analisi. *Implementato* con outbox e relay.
- Consuma `ConnectionLinked` (avvia il recupero storico) e `ConnectionRevoked` (revoca) di `identity` con consumatori durevoli, inbox e DLQ, attivi solo con la sincronizzazione accesa.
- Chiede i token a `identity` (client di servizio `metrica-ingestion`, `client_credentials`) e non conserva mai il token Strava oltre la chiamata; non legge lo schema di `identity` né di `activities` (nessun GRANT incrociato, provato).
- Conserva chiavi di deduplicazione per l'idempotenza: per i file `(utente, fonte, id esterno)` con fonte `file` e id esterno uguale allo SHA-256 del contenuto (REQ-011), `uploads` registra anche nome del file e dimensione, mai il contenuto; per Strava `strava_activity_state` (hash dell'ultimo contenuto pubblicato per attività), `webhook_events` (chiave `(object_type, object_id, aspect_type, event_time)`) e la chiave di deduplica dei lavori in coda.

## activities

Stato: **implementato in parte** ([README](../src/services/activities/README.md)).

- Archivio canonico delle attività dell'utente.
- Modello: attività (sport, inizio, durata, distanza, dislivello, riepiloghi), giri e **stream** (tempo, posizione, quota, FC, potenza, cadenza, velocità) nella hypertable `activity_stream`. Lo stream arriva già campionato dal file (nessun ricampionamento a passo regolare).
- Consuma `ActivityImported` con un consumatore durevole (`activities-activity-imported`), inbox e `INSERT ... ON CONFLICT DO NOTHING` sulla chiave di deduplicazione: lo stesso evento consegnato due volte produce una sola attività (REQ-014, REQ-015). Con `SourceUpdatedAt` più recente di quello memorizzato **aggiorna** l'attività sostituendo in modo atomico riepilogo, giri, stream e segmenti; un messaggio più vecchio non fa regredire lo stato.
- Consuma `ActivityDeleted` (`activities-activity-deleted`) e `ActivitySourceRevoked` (`activities-activity-source-revoked`): cancellano l'attività, oppure tutte quelle di una fonte per un utente, con giri, stream e segmenti, e scrivono lapidi (`activity_tombstones`) e marcatori di revoca (`activity_source_revocations`) che rendono commutativi cancellazione, import e revoca; la cancellazione per fonte visita tutti i chunk degli stream dell'utente (limite noto).
- API di lettura *(implementata)*: `GET /activities` (elenco paginato, filtri `sport`, `source` e `externalId`; ogni elemento ha `source`) e `GET /activities/{id}?maxPoints=` (dettaglio con `source`, giri, **segmenti** (gli sforzi dell'atleta: nessuna classifica né dati di altri atleti) e stream ridotto, DEC-017, DEC-018), con OpenAPI; ogni query è filtrata per l'utente del principal.
- Correzioni manuali (sport, titolo, esclusione dalle statistiche) pubblicano `ActivityUpdated`. *Previsto, non implementato*; non sono implementati nemmeno `ActivityStored` e un `ActivityDeleted` pubblicato da `activities` (da non confondere con quello di `ingestion` che consuma), né il consumo di `UserDeleted`.

## analytics

- Profilo fisiologico dell'atleta con storico: FC massima, FTP, soglie, peso.
- Calcola per ogni attività carico (TSS e varianti), tempo nelle zone e record, e a livello atleta CTL/ATL/TSB, VO2max stimato, FTP stimato, TDEE.
- Mantiene i riepiloghi settimanali e mensili.
- Si basa su una **copia locale** dei dati di attività strettamente necessari (riassunti e stream ridotti) per non chiamare `activities` a ogni calcolo; vedi [02-communication.md](02-communication.md).
- Formule e ipotesi in [08-analytics.md](08-analytics.md).

## training-plan

- **Template** di allenamento riutilizzabili e **allenamenti a step** con target (ritmo, potenza, FC, RPE).
- **Calendario** degli allenamenti pianificati e, in seguito, **piani** a più settimane.
- **Matching:** associa un'attività svolta a un allenamento pianificato (stesso giorno, sport e durata/distanza compatibili) e calcola l'aderenza. Algoritmo portato dal PoC (`matching.ts`), riscritto in C# lato server per poterlo testare e riusare.
- Usa le soglie dell'atleta (da `ThresholdsChanged`) per tradurre target relativi (es. "90% FTP") in valori assoluti.

## Struttura interna di un servizio

Struttura minima e uniforme **[Ipotesi]**. Oggi i quattro servizi implementati sono **un solo progetto ciascuno** (DEC-004, vedi *Progetti nel repository*): la divisione in quattro progetti non è stata adottata perché la logica di dominio è ancora poca. Il disegno seguente resta l'obiettivo per quando ce ne sarà abbastanza:

```text
<servizio>/
├── src/
│   ├── <Servizio>.Api/           Endpoint, configurazione, composizione
│   ├── <Servizio>.Application/   Casi d'uso, comandi, query
│   ├── <Servizio>.Domain/        Entità e regole (senza dipendenze esterne)
│   └── <Servizio>.Infrastructure/ Database, messaggistica, client esterni
├── tests/
│   ├── <Servizio>.UnitTests/
│   └── <Servizio>.IntegrationTests/
├── Dockerfile
└── README.md
```

Servizi semplici (`gateway`, `identity`) possono restare in un unico progetto; la divisione in quattro progetti si adotta dove c'è logica di dominio vera (`ingestion`, `activities`, `analytics`, `training-plan`).
