# 01 · Servizi

Ogni servizio è un progetto .NET indipendente, con proprio schema di database (e ruolo dedicato) e propria suite di test. Le API sono HTTP/JSON con descrizione OpenAPI; gli eventi sono descritti in [`src/shared/contracts`](../src/shared/contracts/README.md). In sviluppo i servizi girano dal terminale; in produzione ognuno ha la propria immagine di contenitore, costruita da `deploy/docker/service.Dockerfile` (vedi [05-infrastructure.md](05-infrastructure.md)).

> I confini sono un'**[Ipotesi]** di partenza. Si verificano scrivendo i primi casi d'uso: se due servizi si chiamano continuamente per ogni richiesta, il confine è sbagliato. Lo scheletro del sistema (import di file GPX/FIT) ha messo alla prova solo `ingestion` → `activities` (un evento, nessuna chiamata sincrona tra i due), senza ragioni per spostare il confine.

## Riepilogo

La colonna *Stato* dice che cosa esiste nel repository (vocabolario *Implementato*, *Previsto*, **[Ipotesi]** in [README](README.md#come-si-usa-questa-cartella)); le altre descrivono il disegno completo (ciò che non è implementato resta **previsto**).

| Servizio | Stato | Possiede | Pubblica | Consuma |
|---|---|---|---|---|
| `gateway` | **Implementato** (YARP; instradamento di `identity`, `ingestion`, `activities`, `analytics` e `training-plan`; BFF con sessione in memoria, token ai servizi, intestazione anti-CSRF; rotta pubblica del webhook di Strava, blocco dei percorsi interni di `identity`; file della mappa sotto `/api/maps`) | Nulla (nessun dato; le sessioni sono in memoria) | — | — |
| `identity` | **Implementato in parte**: registrazione, accesso, profilo e cambio password con email e password; accesso e collegamento con Strava; server OAuth/OIDC (OpenIddict); rinnovo dei token Strava e endpoint interni per `ingestion`; mancano ruolo allenatore, verifica email, reset, cancellazione dell'account e 2FA | Utenti, credenziali, autorizzazioni e token OIDC, collegamenti Strava (token cifrati, stato `active` / `reauth_required`) in `identity`, `outbox` | `UserRegistered`, `ConnectionLinked`, `ConnectionRevoked` (implementati); `UserDeleted` (previsto) | — |
| `ingestion` | **Implementato in parte**: upload e parsing di file GPX/FIT; connettore Strava (webhook, coda di lavoro in tabella, recupero storico di 12 mesi, limitatore di richieste, stato di sincronizzazione), **spento di default** (`Sync:Enabled=false`); manca il connettore Zepp | Registro dei caricamenti (`uploads`), `outbox`, `inbox`, coda `sync_jobs`, stato `strava_sync_state` e `strava_activity_state`, `webhook_events`, `strava_rate_usage`; i file grezzi **non** sono conservati | `ActivityImported`, `ActivityDeleted`, `ActivitySourceRevoked` (implementati) | `ConnectionLinked`, `ConnectionRevoked` (implementati, attivi con la sincronizzazione accesa); `UserDeleted` (previsto, non implementato) |
| `activities` | **Implementato in parte**: consumo di `ActivityImported` (inserimento e aggiornamento), `ActivityDeleted` e `ActivitySourceRevoked`; API di lettura con fonte e segmenti; **pubblicazione degli eventi sulle proprie attività** con outbox e ripubblicazione dello storico; mancano correzioni manuali | Attività, giri, segmenti, stream (hypertable), lapidi e marcatori di revoca in `activities`, `inbox`, `outbox`, `event_clock`, `republish_state` | `ActivityStored`, `ActivityUpdated`, `ActivityRemoved` (implementati, [ADR 0011](adr/0011-analisi-e-metriche.md)) | `ActivityImported`, `ActivityDeleted` e `ActivitySourceRevoked` di `ingestion` (implementati); `UserDeleted` (previsto) |
| `analytics` | **Implementato** ([ADR 0011](adr/0011-analisi-e-metriche.md)): consumo idempotente degli eventi di `activities`, profilo fisiologico con storico, zone, metriche per attività, record, carico e CTL/ATL/TSB, riepiloghi, confronto, stime di VO2max, FTP e TDEE, proposte di soglia, ricalcolo in background e API dietro il gateway; manca la gestione di `UserDeleted` | Profilo fisiologico con storico, zone e costanti di carico, copia compatta delle attività (stream a colonne), metriche e record per attività, proposte di soglia, lavori di ricalcolo, lapidi, `inbox` in `analytics` | Nessun evento (`MetricsUpdated` e `ThresholdsChanged` non esistono) | `ActivityStored`, `ActivityUpdated`, `ActivityRemoved` di `activities`; `UserDeleted` (previsto, non implementato) |
| `training-plan` | **Implementato** ([ADR 0012](adr/0012-programmazione-e-matching.md)): template e allenamenti a step con target relativi e assoluti, calendario (snapshot dei template), piani periodizzati con bozza generata, abbinamento automatico e manuale con aderenza, Dashboard, esportazione FIT workout e ICS, API dietro il gateway; mancano ruolo allenatore, matching dei multisport e gestione di `UserDeleted`; FIT non provato su dispositivo | Template, voci del calendario (snapshot), piani (documenti JSONB), fatti sulle attività, esiti del matching, `inbox` in `training_plan` | Nessun evento (`WorkoutMatched` e `PlanChanged` non esistono, DEC-008) | `ActivityStored`, `ActivityUpdated`, `ActivityRemoved` di `activities`; soglie, zone e TSS svolto **non** per evento ma dalle API di `analytics` con il token dell'utente; `UserDeleted` (previsto, non implementato) |

## Progetti nel repository

Ogni servizio è **un solo progetto** `Metrica.<Servizio>` in `src/services/<servizio>/src/`, con i test in `src/services/<servizio>/tests/Metrica.<Servizio>.Tests/` (DEC-004). Tutti hanno target `net10.0` e stanno nella solution `Metrica.slnx` alla radice, con versioni dei pacchetti centralizzate in `Directory.Packages.props`. `training-plan` ha due progetti: `Metrica.TrainingPlan` (host su `127.0.0.1:5085`, migrazione `InitialTrainingPlanSchema`) e la libreria di dominio pura `Metrica.TrainingPlan.Core` (solo la libreria di base e `Metrica.Analytics.Formulas`, DEC-005 della feature `training-plan`), ciascuno con la propria suite di test; lo script di init del database ne crea il ruolo `training_plan_svc` e lo schema `training_plan` e `EVENTS` ne riserva il prefisso dei subject (senza messaggi: il servizio non pubblica eventi). `analytics` ha due progetti: `Metrica.Analytics` (host su `127.0.0.1:5084`, migrazione `InitialAnalyticsSchema`) e la libreria di formule pure `Metrica.Analytics.Formulas` (solo la libreria di base, nessun riferimento a progetti o pacchetti, DEC-008 della feature `analytics`), ciascuna con la propria suite di test. `identity` ha il progetto `Metrica.Identity` (host su `127.0.0.1:5083`) e le migrazioni `InitialIdentitySchema` e `AddStravaConnectionStatus`; `ingestion` ha `InitialIngestionSchema` e `AddStravaSyncSchema`; `activities` ha la migrazione iniziale, `AddActivityUpdateAndSegments` e `AddOutboxAndRepublishState`.

Progetti **condivisi** (DEC-001, DEC-004), gli unici codici che più servizi possono usare:

| Progetto | Cartella | Contenuto | Dipende da |
|---|---|---|---|
| `Metrica.Contracts` | `src/shared/contracts/` | Solo definizioni: busta `EventEnvelope<T>`, `ActivityImported` (v1, con i campi opzionali `SourceUpdatedAt` e `Segments`), `ActivityDeleted` e `ActivitySourceRevoked`, gli eventi di `activities` (`ActivitySnapshot`, payload di `ActivityStored` e `ActivityUpdated`, e `ActivityRemoved`), `EnvelopeIds` (id deterministici, anche quelli degli eventi di `activities`) e `ActivityContentHash`, eventi di `identity` (`UserRegistered`, `ConnectionLinked`, `ConnectionRevoked`), `ApiAudiences` (comprese `Identity`, `Analytics` e `TrainingPlan`), `StreamColumns`, `Sport`, nomi di eventi, subject e stream (`EventNames`), `StreamLimits`, `ContractJson.Options` | niente |
| `Metrica.ServiceDefaults` | `src/shared/ServiceDefaults/` | `/health/live` e `/health/ready`, logging JSON con `correlationId`, OpenTelemetry (esportazione OTLP solo con un endpoint configurato), `AddServiceAuthentication` (validazione dei JWT di `identity` con `AuthOptions` e `JwksConfigurationManager`; identità fissa `Dev:UserId` solo se esplicita in `Development`) e `GetUserId` rigido | niente di interno |
| `Metrica.Messaging` | `src/shared/Messaging/` | Solo infrastruttura (nessuna logica di dominio): client e stream NATS, outbox con relay e `AddIfAbsentAsync` (aggiunta all'outbox solo se l'id non c'è già), inbox e consumatore con retry e DLQ, `ConsumerSettings` (opzioni dei consumatori, uguali per tutti i servizi) (vedi [02-communication.md](02-communication.md)) | `contracts` (nessuna dipendenza da un servizio né da `ServiceDefaults`) |

`gateway` dipende solo da `ServiceDefaults` (e da `Yarp.ReverseProxy` e dal client OpenID Connect di ASP.NET Core: nessun database, nessun NATS, nessun EF); `ingestion`, `activities`, `identity` e `analytics` da tutti e tre (`analytics` anche dalla libreria `Metrica.Analytics.Formulas`). Test condivisi in `tests/`: `Metrica.TestInfrastructure` (fixture Testcontainers per TimescaleDB e NATS, DEC-013; `TestTokenIssuer`, `TestJwksServer`, `TestStravaServer` e `ManualTimeProvider` per i test di autenticazione), i suoi test e `Metrica.IntegrationTests` (i cinque servizi veri in processo con contenitori reali, un browser simulato con cookie e un finto Strava esteso: elenco, dettaglio con segmenti, stream, rinnovo del token, 429 ed eventi del webhook; più un finto `identity` per i test di `ingestion`; `analytics` si avvia solo negli scenari che lo richiedono).

## gateway

Stato: **implementato** (YARP 2.3.0, [README](../src/services/gateway/README.md)).

- Reverse proxy **YARP**: instrada `/api/identity/{...}` verso `identity` (senza sessione, prefisso tolto), `/api/ingestion/{...}` verso `ingestion`, `/api/activities/{...}` verso `activities` e `/api/analytics/{...}` verso `analytics` (una rotta per servizio, prefisso tolto, ogni altro percorso è 404 dal gateway).
- **BFF** ([ADR 0009](adr/0009-autenticazione-identity-openiddict.md)): è il client OIDC riservato `metrica-gateway` di `identity`. Endpoint `/api/bff/login`, `/signin-oidc`, `/logout`, `/session`; tiene access e refresh token in una cache **in memoria** indicizzata da un id casuale e al browser dà solo il cookie `metrica.session` (`HttpOnly`, `SameSite=Lax`). Un riavvio disconnette gli utenti.
- **Rotte protette:** `ingestion`, `activities` e `analytics` richiedono la sessione (401 a corpo vuoto senza) e ricevono `Authorization: Bearer` dalla sessione; `Authorization` e cookie del client non arrivano mai ai servizi (`CredentialBoundary`). Verso `identity` passano solo i cookie ammessi.
- **CSRF chiuso:** ogni metodo non sicuro verso `/api/*` senza `X-Metrica-Csrf: 1` riceve 403, prima di ogni altro controllo (DEC-011).
- Confine di sicurezza sull'identità: toglie le intestazioni di identità (`X-User-Id` e simili) e il parametro `userId` dal client; non aggiunge mai identità se non il Bearer della sessione (REQ-021).
- Limite del corpo delle richieste (32 MiB più 1 MiB di overhead multipart) con corpo in streaming.
- **Rotta pubblica del webhook di Strava** ([ADR 0010](adr/0010-sincronizzazione-strava.md), DEC-003): `/webhooks/strava/{**remainder}`, fuori da `/api`, anonima, inoltrata a `ingestion` con lo stesso percorso; scarta `Authorization` e cookie (`CredentialBoundary` in modalità pubblica), non richiede sessione né intestazione anti-CSRF (`CsrfMiddleware` invariato), ha un limite di corpo (64 KiB) e di frequenza (300 richieste al minuto per indirizzo) propri (`WebhookMiddleware`). `InternalPathBlockMiddleware` risponde 404 ai percorsi normalizzati `/internal/**`, `/connect/token`, `/connect/revocation` e `/connect/introspect` verso `identity` (DEC-016).
- **File della mappa** ([ADR 0013](adr/0013-mappe.md)): `GET|HEAD /api/maps/{**path}` è servita dal gateway stesso, non da un backend: solo con sessione, con richieste a intervalli, `ETag` e `Cache-Control: private`, solo le estensioni `.pmtiles`, `.pbf`, `.json`, `.png` e solo dentro la cartella `Gateway:Maps:Directory` (in `Development` predefinita nei dati locali dell'utente; altrove, se manca, 404).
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
- **Pubblica** `ActivityStored` (attività nuova), `ActivityUpdated` (versione più recente) e `ActivityRemoved` (cancellazione, anche per purga: uno per attività; non è l'`ActivityDeleted` di `ingestion` che questo servizio consuma) con **outbox e relay** nella stessa transazione della modifica ([ADR 0011](adr/0011-analisi-e-metriche.md), DEC-001…DEC-004). Il payload di `ActivityStored` e `ActivityUpdated` è `ActivitySnapshot` (con lo stream a colonne, fino a 100.000 punti); `OccurredAt` è l'orologio di `activities`, reso strettamente crescente per `(utente, fonte)` dalla tabella `event_clock`; gli id di busta sono propri e deterministici. Un servizio in background, **spento di default** (`Republish:Enabled`), ripubblica lo storico già salvato per dare ad `analytics` le attività precedenti.
- Correzioni manuali (sport, titolo, esclusione dalle statistiche) pubblicheranno `ActivityUpdated`: *previsto, non implementato*; non è implementato nemmeno il consumo di `UserDeleted`.

## analytics

Stato: **implementato** ([README](../src/services/analytics/README.md), [ADR 0011](adr/0011-analisi-e-metriche.md), formule in [08-analytics.md](08-analytics.md)).

- **Consuma** `ActivityStored`, `ActivityUpdated` e `ActivityRemoved` di `activities` (consumatori durevoli `analytics-activity-stored`, `analytics-activity-updated`, `analytics-activity-deleted`, inbox e DLQ) in modo idempotente e commutativo: un evento si applica solo se è strettamente più recente dell'ultimo applicato per `(utente, fonte, id esterno)`, a parità vince la cancellazione. Non ascolta `ingestion`, non chiama `activities`, non gestisce `UserDeleted` (non esiste: limite dichiarato nell'ADR).
- **Conserva** una **copia locale compatta** di ciascuna attività (riepilogo, giri e stream come array `double precision[]`) e il **profilo fisiologico con storico** (FC massima e a riposo, FTP, soglia di ritmo in corsa, CSS, peso, altezza, data di nascita, sesso), i limiti di zona personalizzati e le costanti di carico.
- **Calcola** con funzioni pure e versionate (`Metrica.Analytics.Formulas`) zone, carico (TSS di potenza, ritmo, nuoto o da FC), NP, IF, ritmo per 100 m, record, campioni per le stime; in lettura carico giornaliero, CTL/ATL/TSB, riepiloghi settimanali e mensili, confronto tra due periodi e stime di VO2max, FTP e TDEE, ciascuna con metodo, dati usati, confidenza e limiti. Le proposte di soglia (FTP, FC massima osservata) diventano soglie solo se l'atleta le conferma.
- **Ricalcola in background** (`RecomputeWorker`, lavori in tabella `recompute_jobs`) quando cambiano profilo o zone e quando sale la versione dell'algoritmo; durante il ricalcolo le letture indicano `recomputing` (`GET /status`).
- **API** dietro `/api/analytics` (sessione e CSRF del gateway, audience `metrica-analytics`, scope `analytics`): profilo e proposte, zone, costanti di carico, metriche di un'attività, carico, riepiloghi, record, stime, confronto, stato del ricalcolo; mai dati di altri utenti. Elenco in [README](../src/services/analytics/README.md).
- Non pubblica eventi. Formule, fonti e convenzioni in [ADR 0011](adr/0011-analisi-e-metriche.md) e in [08-analytics.md](08-analytics.md); una **copia dello stream** esiste quindi in due servizi (vedi [02-communication.md](02-communication.md)).

## training-plan

Stato: **implementato** ([README](../src/services/training-plan/README.md), [ADR 0012](adr/0012-programmazione-e-matching.md)).

- **Template** di allenamento (corsa, bici, nuoto, multisport) con **step**, ripetizioni annidate fino a 2 livelli e target di intensità **relativi** (zona o percentuale di una soglia dell'atleta) e **assoluti**; durata, distanza e carico pianificato (TSS) calcolati con le soglie di `analytics`, ciascuno con il metodo, o il motivo per cui non è calcolabile (totale parziale).
- **Calendario**: l'allenamento in calendario è una **copia (snapshot)** del template; pianificare, modificare, spostare, copiare e cancellare, più voci nello stesso giorno, lettura per intervallo (al più 366 giorni) con stato (`planned`, `matched`, `missed`, `notMatchable`) e totali per giorno e settimana (giorno UTC).
- **Piani periodizzati** (macrociclo → mesocicli → microcicli, catalogo di fasi, taper, carico obiettivo per settimana), validazione di coerenza che blocca il salvataggio, avvisi non bloccanti dichiarati come convenzioni, **bozza generata** deterministica dai soli dati inseriti, applicazione e riapplicazione al calendario, confronto settimanale pianificato/svolto.
- **Matching:** consuma `ActivityStored`, `ActivityUpdated` e `ActivityRemoved` (consumatori durevoli `training-plan-activity-stored`, `-updated`, `-deleted`) con le regole di ordine di `analytics` e abbina un'attività a un allenamento a sport singolo dello stesso sport e giorno UTC con durata o distanza entro ±30%; l'atleta può confermare, cambiare (attività dello stesso sport entro ±3 giorni) o sciogliere; l'**aderenza** riporta volume e, se `analytics` risponde e le soglie esistono, carico. I multisport non si abbinano. Algoritmo scritto da zero (il PoC `matching.ts` non è nel repository).
- **Esportazione:** FIT workout (un file per allenamento a sport singolo o per segmento di un multisport, target relativi convertiti con le soglie del momento) e ICS del calendario. Il FIT **non è stato provato su un dispositivo reale**.
- **Dashboard** (`GET /dashboard`): settimana UTC corrente, carico pianificato e svolto, aderenza, prossimi allenamenti e piano attivo.
- Legge **soglie, zone e TSS svolto da `analytics`** con il token dell'utente inoltrato (nessuna seconda implementazione dei calcoli; `GET /activities/load` per più attività); se `analytics` non risponde i valori degradano al solo volume o al solo pianificato con il motivo. **Non pubblica eventi** e non ascolta `ThresholdsChanged` (non esiste); non gestisce `UserDeleted`.

## Struttura interna di un servizio

Struttura minima e uniforme **[Ipotesi]**. Oggi i sei servizi implementati sono **un solo progetto ciascuno** (DEC-004, vedi *Progetti nel repository*; `analytics` e `training-plan` hanno in più una libreria pura, separata per garantire la purezza dal compilatore): la divisione in quattro progetti non è stata adottata perché la logica di dominio è ancora poca. Il disegno seguente resta l'obiettivo per quando ce ne sarà abbastanza:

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
└── README.md
```

Il Dockerfile è uno solo per tutti i servizi, `deploy/docker/service.Dockerfile` ([ADR 0014](adr/0014-deploy-casalingo.md)).

Servizi semplici (`gateway`, `identity`) possono restare in un unico progetto; la divisione in quattro progetti si adotta dove c'è logica di dominio vera (`ingestion`, `activities`, `analytics`, `training-plan`).
