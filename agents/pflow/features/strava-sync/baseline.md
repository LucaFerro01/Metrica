# Baseline: stato del sistema prima di «Sincronizzazione Strava»

Fonte: esplorazione del repository al 2026-11-30 (HEAD 9c1d492 di `master`), verificata sul codice. I numeri di riga sono indicativi.

## Contratti e messaggistica

- `ActivityImported` (v1): `Source`, `ExternalId` (stringhe libere, ≤256), `Sport` (enum `run|ride|swim|other`), `StartTime`, `ElapsedSeconds`, `MovingSeconds`, `DistanceMeters`, `ElevationGainMeters?`, `Summary` (FC media/max, potenza media, cadenza media), `Laps`, `Stream`. Nessun campo per segmenti, nome, gear, calorie, `UpdatedAt`.
- Stream colonnare (`StreamColumns`): `TimeOffsetSeconds` più colonne opzionali `Latitude`, `Longitude`, `AltitudeMeters`, `HeartRate`, `PowerWatts`, `Cadence`, `SpeedMetersPerSecond`; arrotondamenti obbligatori per il produttore; massimo 100.000 punti; evento < 8 MB (limite NATS). Mancano distanza cumulata, pendenza, temperatura, flag «in movimento».
- Versioning: solo `EventEnvelope<T>.Version`; il consumatore di `activities` accetta **solo** la versione 1 (altrimenti DLQ). Campi opzionali in v1 sono l'unica evoluzione compatibile senza toccare il consumatore.
- Outbox transazionale in ogni servizio; `OutboxRelay` pubblica con `Nats-Msg-Id` = id dell'envelope; la deduplica di JetStream dura **1 ora**: per idempotenza duratura servono id deterministici o la chiave di dominio.
- Eventi di `identity`: `UserRegistered(Method)`, `ConnectionLinked(Provider)`, `ConnectionRevoked(Provider)`; l'utente è in `EventEnvelope.UserId`; **nessun `athleteId` né scope** nel payload.
- Stream `EVENTS` con subject `identity.>`, `ingestion.>`, `activities.>`…; ogni nuovo subject `ingestion.*` è già coperto.

## ingestion

- Solo `OutboxRelay` come servizio in background; nessuna coda di lavoro, nessun consumatore di eventi (`ConnectionLinked/Revoked` «previsti, non implementati»), nessuno stato di sincronizzazione. Una sola migrazione (`outbox`, `uploads`).
- Pipeline dei file (`IActivityFileParser`, `ActivityAssembler`, `Rounding`, `Plausibility`) non adatta tale e quale a JSON di Strava; `ParsedActivity` e la costruzione dell'envelope (`UploadEndpoint`) sono riusabili.
- Nessun uso di `IHttpClientFactory` nel repository (loggerebbe gli URL: REQ-034 dello scheletro); `AddHttpClientInstrumentation` di OpenTelemetry è da verificare.
- Deduplicazione solo per `source=file` (SHA-256); quella cross-fonte è prevista ma non realizzata.

## activities

- Consumatore `ActivityImportedConsumer` con `INSERT … ON CONFLICT (user_id, source, external_id) DO NOTHING`: **nessun upsert, nessun aggiornamento, nessuna cancellazione**; nessun `updated_at`, nome o segmenti; nessun endpoint PUT/PATCH/DELETE.
- Schema: `activities`, `activity_laps` (FK a cascata), `activity_stream` (hypertable senza chiave primaria, indice `(activity_id, time)`), `inbox`.
- Le API non espongono `source`; filtri solo `sport`, `page`, `pageSize`, `externalId`.
- Nessun consumo di `ConnectionRevoked` né di `UserDeleted`.

## identity

- `strava_connections`: `user_id`, `athlete_id` (unico), token cifrati (AES-256-GCM, `TokenProtector`), `key_id`, `expires_at`, `scope`, `linked_at`. Provato con Strava vera (2026-11-30): `scope` = `activity:read_all read`, `expires_at` = collegamento + 6 ore.
- **Nessun rinnovo dei token, nessun endpoint che li restituisca, nessuna revoca presso Strava allo scollegamento.** REQ-012 di `identity`: i token non sono mai restituiti da alcuna API né loggati.
- Nessuna autenticazione servizio-a-servizio: OpenIddict abilita solo codice di autorizzazione e refresh; un solo client (`metrica-gateway`); `ApiAudiences` ha solo ingestion e activities; il controllo di `sub` in `AddServiceAuthentication` respinge token senza utente (UUID).
- Segreti Strava solo in user-secrets/variabili (`Strava:ClientId`, `Strava:ClientSecret`); lo scope richiesto è fisso.

## gateway

- Tutte le rotte sono sotto `/api` (DEC-012 dell'ADR 0009): `identity` anonymous, `ingestion` e `activities` con sessione. `CsrfMiddleware` blocca con 403 ogni metodo non sicuro su `/api/*` senza `X-Metrica-Csrf: 1`: un webhook POST di Strava vi sarebbe respinto.
- La rotta `identity` inoltra qualunque percorso sotto `/api/identity/`: un eventuale endpoint interno non deve essere raggiungibile da lì.
- Nessun rate limiting; limite del corpo globale di 32 MiB; Yarp registra a Warning per non loggare URL/query.
- Il dev server Vite inoltra solo `/api`: un tunnel pubblico deve puntare al gateway (porta 5080), non a Vite.

## web

- Profilo → Strava: solo «collegato / non collegato» più Collega/Scollega. Nessuno stato di sincronizzazione. La lista e il dettaglio delle attività non mostrano la fonte né segmenti.

## Infrastruttura e vincoli

- Porte: gateway 5080, ingestion 5081, activities 5082, identity 5083, web 5173, NATS 4222, PostgreSQL 5432. Nessun tunnel, nessuna sottoscrizione webhook, nessuna configurazione `Webhook:*`.
- Isolamento (REQ-023 dello scheletro): un ruolo e uno schema per servizio, nessun GRANT incrociato; ingestion non può leggere `identity.*` né `activities.*`.
- Migrazioni: `migrations: approval`, ogni migrazione richiede l'approvazione dell'utente.
- `TestStravaServer` (TestInfrastructure) copre solo l'autorizzazione e lo scambio del codice.
- Limiti Strava non verificati nel repository: valori dei limiti di richieste (da verificare), app non approvata utilizzabile in pratica solo dal proprietario.
