---
schema_version: 1
status: ready
tracking_ref: null
updated_at: 2026-11-30
---

# Implementation Plan: Sincronizzazione Strava: webhook, recupero storico, stream e segmenti

## Goal

Un utente con Strava collegato vede nel modello comune di `activities` le attività degli ultimi 12 mesi e quelle nuove (create, modificate, cancellate su Strava), con stream e segmenti. `identity` custodisce e rinnova i token e li consegna solo a `ingestion` su un canale interno autenticato; il webhook entra da una rotta pubblica del gateway fuori da `/api`.

## Global constraints

- Decisioni vincolanti: `decisions.md` (DEC-001…DEC-019). Sistema esistente: `baseline.md`.
- `commit_policy: manual`: ogni task chiude con una proposta di commit; l'utente ha autorizzato i commit fatti dal controller con `git commit` (messaggio conventional in italiano, un commit per task, nessuna riga `Co-Authored-By`); **nessun push** senza richiesta esplicita.
- `migrations: approval`: tre migrazioni (T02 identity, T05 activities, T07 ingestion). **Ogni migrazione richiede l'approvazione dell'utente in chat prima di essere scritta e applicata**; vale solo per le operazioni elencate in «Schema changes» del task; ogni operazione in più blocca il task. Nessuna migrazione applicata a mano.
- `dotnet build Metrica.slnx -warnaserror` a 0 warning; SDK 11.0.100, target `net10.0`; versioni centralizzate in `Directory.Packages.props`; nessuna nuova dipendenza prevista (DEC-006, DEC-011): una nuova dipendenza blocca il task.
- Nessun segreto nel repository (valori `dev_only_*` solo negli `appsettings.Development.json`); nei log e nelle tracce mai token Strava, token di verifica, segreto del percorso, `Authorization`, URL con query, coordinate, frequenze, nomi di attività o di file, email.
- Isolamento (REQ-025): `ingestion` non legge `identity.*` né `activities.*`; nessun GRANT incrociato; scambi solo con eventi o chiamate HTTP interne.
- Interfaccia e documentazione in italiano; web usabile a 375 px e a 1280 px; origine pubblica `http://localhost:5173` invariata; nessun CORS.
- Tutte le rotte pubbliche restano sotto `/api` con CSRF; l'unica eccezione è `/webhooks/strava/*` (DEC-003, DEC-016).
- Le suite esistenti restano verdi a ogni task, comprese quelle di integrazione dove un task tocca il gateway o il server OIDC (T03, T04 adeguano esplicitamente le asserzioni elencate); nessun intervallo rosso dichiarato. I nuovi `BackgroundService` e consumatori di `ingestion` si disattivano negli host dei test esistenti con `Sync:Enabled=false` (T07).
- Flake noti e preesistenti: `UploadKestrelTests.RealKestrel_OversizedBody_Returns413_AndTheServiceStaysAlive(chunked: False)` e un fallimento non identificato dell'integrazione: se compaiono, rilanciare il singolo test e riportarlo senza «sistemarlo» di iniziativa.
- Un solo implementatore alla volta (le build condivise collidono); i revisori sono in sola lettura.
- Azioni umane: approvare le tre migrazioni; segreti locali di Strava già presenti; un tunnel pubblico verso il gateway e la sottoscrizione per la prova con Strava vera (T17).

## Requirements coverage

| Requirement | Acceptance | Tasks | Verification |
|---|---|---|---|
| REQ-001 endpoint interno dei token | AC-007, AC-008 | T02, T03 | `dotnet test src/services/identity/tests/Metrica.Identity.Tests --filter "Category=Internal\|Category=StravaTokens"`; T14 |
| REQ-002 rinnovo atomico e stato «da ricollegare» | AC-007 | T02, T03 | identity `Category=StravaTokens`; T14 |
| REQ-003 confine dell'endpoint interno | AC-008 | T03, T04 | identity `Category=Internal`; gateway `Category=Webhook`; T14 |
| REQ-004 emendamento REQ-012 di identity | AC-008, AC-015 | T03, T15, T17 | test di privacy; ADR 0010 |
| REQ-005 atleta→utente senza leggere identity | AC-002 | T03, T12 | ingestion `Category=Webhook`; T14 |
| REQ-006 rotta pubblica del webhook | AC-005 | T04, T12 | gateway e ingestion `Category=Webhook`; T14 |
| REQ-007 risposta entro 2 s, accodamento, idempotenza | AC-002, AC-006 | T12 | ingestion `Category=Webhook`; T14 |
| REQ-008 corpo non fidato, difese | AC-006 | T04, T12 | gateway e ingestion `Category=Webhook`; T14 |
| REQ-009 create/update/delete | AC-002, AC-003, AC-004 | T09, T12 | ingestion `Category=Sync`; T14 |
| REQ-010 script della sottoscrizione | AC-017 | T13, T17 | prova diretta con il finto Strava (T13); Strava vera (T17) |
| REQ-011 recupero storico dei 12 mesi | AC-001, AC-010 | T10, T11 | ingestion `Category=Backfill`; T14 |
| REQ-012 limiti di richieste e priorità | AC-009 | T07, T10 | ingestion `Category=RateLimit`; T14 |
| REQ-013 stato di sincronizzazione | AC-013 | T10, T16 | ingestion `Category=Backfill`; Vitest e Playwright (T16) |
| REQ-014 risincronizzazione manuale | AC-013 | T10, T16 | ingestion `Category=Backfill`; Vitest (T16) |
| REQ-015 importazione di riepilogo e stream | AC-001, AC-018 | T09 | ingestion `Category=Sync`; T14 |
| REQ-016 id di messaggio deterministico | AC-003, AC-014 | T01, T09 | `dotnet test src/shared/contracts/tests/Metrica.Contracts.Tests`; ingestion `Category=Sync` |
| REQ-017 segmenti | AC-012 | T01, T05, T09 | contratti; activities `Category=Segments`; ingestion `Category=Sync`; T14 |
| REQ-018 contratto compatibile | AC-014 | T01, T05 | contratti; activities `Category=Compatibility`; T14 |
| REQ-019 aggiornamento atomico e ordine | AC-003 | T05 | `dotnet test src/services/activities/tests/Metrica.Activities.Tests --filter Category=Upsert` |
| REQ-020 revoca e cancellazione per fonte | AC-011 | T05, T11, T12 | activities `Category=Purge`; ingestion `Category=Backfill`; T14 |
| REQ-021 eventi fuori ordine | AC-004 | T05 | activities `Category=Tombstones` |
| REQ-022 fonte e segmenti nell'API | AC-012, AC-019 | T06 | activities `Category=Api` |
| REQ-023 stato nel Profilo | AC-013 | T16 | `pnpm -C src/web test; test:e2e` |
| REQ-024 segmenti e fonte nel web | AC-012, AC-019 | T16 | `pnpm -C src/web test; test:e2e` |
| REQ-025 isolamento e migrazioni | AC-016 | T02, T05, T07, T15 | test dei ruoli (T15); approvazioni registrate in `context.md` |
| REQ-026 privacy dei log | AC-015 | T03, T04, T08, T09, T12, T15 | integrazione `Category=Privacy` (T15) |
| REQ-027 nessun segreto nel repo | AC-015 | T03, T08, T12, T17 | test di configurazione; controllo finale |
| REQ-028 finto Strava e integrazione | AC-001…AC-011 | T02, T08, T14 | `dotnet test tests/Metrica.IntegrationTests --filter Category=StravaSync` |
| REQ-029 documentazione | AC-017, AC-020 | T17 | revisione dei documenti; prova con Strava vera |
| (AC-014, AC-019 integrazione) | | T14 | `--filter Category=StravaSync` |

## Technical decisions

Registrate in `decisions.md` (DEC-001…DEC-019); i task citano gli identificativi vincolanti.

## Implementation structure

### Files

- `src/shared/contracts/Metrica.Contracts/` (T01): `ActivityImported.cs` (campi opzionali), nuovi `SegmentEffortData`, `ActivityDeleted`, `ActivitySourceRevoked`, `EventNames.cs`, `EnvelopeIds.cs`, test in `Metrica.Contracts.Tests`.
- `src/services/identity/src/Metrica.Identity/` (T02, T03): `StravaConnection` + migrazione `AddStravaConnectionStatus`, `StravaTokenService`, `StravaInternalEndpoints`, client `metrica-ingestion` in `OidcServiceCollectionExtensions`/`OidcEndpoints`, schema `ServiceCaller`, `ApiAudiences.Identity`.
- `tests/Metrica.TestInfrastructure/` (T02, T03, T08): `TestStravaServer` (rinnovo in T02; API in T08), `TestTokenIssuer` (token di servizio, T03), nuovo `TestIdentityServer` (T08).
- `src/services/gateway/src/Metrica.Gateway/` (T04): `appsettings.json` (rotta del webhook), `CredentialBoundary.cs` (modalità pubblica), nuovo middleware di blocco e di limite del webhook, `GatewayOptions`; `src/shared/ServiceDefaults/` (mascheramento di `url.path` negli span).
- `src/services/activities/src/Metrica.Activities/` (T05, T06): migrazione `AddActivityUpdateAndSegments`, handler di aggiornamento, cancellazione e purga, tabelle `activity_segment_efforts` e `activity_tombstones`, API di lettura.
- `src/services/ingestion/src/Metrica.Ingestion/` (T07…T12): `Jobs/` (coda e limitatore), `Strava/` (client, mapper, handler dei lavori, webhook, stato), migrazione `AddStravaSyncSchema`, `GET/POST /strava/sync`, `UserSecretsId` nel csproj.
- `tests/Metrica.IntegrationTests/` (T14, T15); `src/web/` (T16); `scripts/` (T13: `strava-webhook.ps1` e `.sh`); `docs/`, `ARCHITECTURE/` (T17).

### Interfaces

- Existing: `ActivityImported`, `EventEnvelope<T>`, `IOutbox`, `AddServiceAuthentication`, `TestTokenIssuer`, `TestStravaServer`, `StravaConnection`, `TokenProtector`.
- Produced (nomi indicativi, i dettagli li fissa T01): `ActivityImported.SourceUpdatedAt`, `ActivityImported.Segments : IReadOnlyList<SegmentEffortData>?`; `ActivityDeleted(Source, ExternalId)`; `ActivitySourceRevoked(Source)`; `EnvelopeIds.ForActivity(userId, source, externalId, sourceUpdatedAt)`, `ForDeletion(...)`, `ForRevocation(...)`; identity: `POST /internal/strava/tokens` → `{ accessToken, athleteId, scope, expiresAt }`, `GET /internal/strava/athletes/{athleteId}` → `{ userId }`, `POST /internal/strava/deauthorized`; ingestion: `GET/POST /strava/sync`, `GET/POST /webhooks/strava/{segreto}`.

## Tasks

### T01: Contratti: segmenti, aggiornamento, cancellazione e id deterministico

**Status:** pending
**Covers:** REQ-016, REQ-017, REQ-018; AC-014; DEC-005, DEC-009, DEC-017
**Depends on:** none
**Tier:** strong — contratto pubblico condiviso da tre servizi e compatibilità con i consumatori esistenti.

**Action:**
- `ActivityImported`: aggiungere i campi **opzionali** `SourceUpdatedAt` (DateTimeOffset?) e `Segments` (`IReadOnlyList<SegmentEffortData>?`); `SegmentEffortData(ExternalSegmentId, Name, DistanceMeters, ElapsedSeconds, StartOffsetSeconds, EndOffsetSeconds, PrRank?, KomRank?)` con i limiti come costanti pubbliche (id esterno ≤ 64, nome ≤ 200, massimo di segmenti per attività). Nessuna modifica obbligatoria: `Version` resta 1; la **validazione** di `activities` (`ActivityImportedValidation`) si estende in T05.
- Nuovi eventi `ActivityDeleted(Source, ExternalId)` (`ingestion.activity.deleted`) e `ActivitySourceRevoked(Source)` (`ingestion.activity-source.revoked`) con i nomi in `EventNames`; `Outbox` accetta già il prefisso `ingestion.`.
- `EnvelopeIds.ForActivity(userId, source, externalId, sourceUpdatedAt)`, `ForDeletion(userId, source, externalId, occurredAt)` e `ForRevocation(userId, source, triggerId)` (DEC-017): GUID derivati con SHA-256, stabili per gli stessi argomenti; `ContentHash` helper che normalizza e calcola lo SHA-256 dei campi (riepilogo, giri, stream, segmenti) in modo deterministico (usato da `ingestion` per lo stato per attività).

**Test cycle:**
1. Test che falliscono: round trip con e senza i nuovi campi; un JSON v1 senza i campi nuovi si deserializza; un JSON con campi sconosciuti non fa errore; costanti dei limiti; stabilità degli id per gli stessi argomenti e differenza al variare di uno solo; stabilità dell'hash al variare dell'ordine di proprietà e sensibilità a un cambiamento di dato.
2. `dotnet test src/shared/contracts/tests/Metrica.Contracts.Tests`; atteso rosso.
3. Implementare; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/shared/contracts/tests/Metrica.Contracts.Tests`
- Expected: 0 warning, test verdi; i test esistenti di activities e ingestion restano verdi.

**Done when:**
- I nuovi tipi esistono con test, i messaggi esistenti sono compatibili e gli id sono deterministici.

**Suggested commit:**
`feat(contracts): aggiunge segmenti, cancellazione e id deterministico degli eventi di attività`

### T02: identity: stato del collegamento, rinnovo dei token Strava e migrazione

**Status:** pending
**Covers:** REQ-001, REQ-002, REQ-025, REQ-028; AC-007; DEC-002, DEC-007
**Depends on:** none
**Tier:** strong — migrazione, concorrenza, segreti e rifiuti del provider esterno.

**Action:**
- **Gate di migrazione:** mostrare all'utente l'elenco delle operazioni generate e ottenere l'approvazione prima di applicare.
- `StravaConnection.Status` (`active` | `reauth_required`, default `active`) e migrazione `AddStravaConnectionStatus`.
- `StravaTokenService.GetValidAccessTokenAsync(userId)`: legge la connessione, se `expires_at` è entro `Strava:TokenRefreshMarginSeconds` (default 300) rinnova presso `TokenEndpoint` con `grant_type=refresh_token`, salva **in un'unica transazione** entrambi i token cifrati (Strava ruota il refresh token), `expires_at` e, se restituito, lo scope; serializza per utente con un lock consultivo come già fa `AccountLocks`; due chiamate concorrenti producono un solo rinnovo presso Strava (la seconda rilegge la riga aggiornata).
- Rifiuto definitivo (400/401 di Strava) → `Status = reauth_required` e nessun ulteriore tentativo finché l'utente non ricollega; 429/5xx/rete → errore temporaneo senza cambiare stato, con timeout e tetto di 1 MiB sulla risposta (come DEC-020 di identity).
- Il ricollegamento riporta `active` e, se prima era `reauth_required`, pubblica `ConnectionLinked` nell'outbox nella stessa transazione: `ApplyTokens` è chiamato sia da `LinkAsync` sia da `UpsertConnectionAsync` (usato da `SignInOrRegisterAsync`), quindi la pubblicazione copre **entrambi** i percorsi (serve passare l'accesso a `AddEvent` o spostare la logica nel chiamante).
- `GET /account/me` espone lo stato del collegamento (`stravaStatus`: `none` | `active` | `reauth_required`) senza altri dati.
- `TestStravaServer`: gestire `grant_type=refresh_token` con rotazione del refresh token, contatore delle richieste di rinnovo e modalità di errore (400, 429, 5xx) impostabili dal test; `TestStravaServer` resta compatibile con gli usi esistenti.
- Nessun log di token, risposte di Strava o URL; opzione `Strava:TokenRefreshMarginSeconds` validata.
- Adeguare le asserzioni esistenti: `SchemaTests` di identity (~321, colonne esatte di `strava_connections`: aggiungere `status`).

**Schema changes:**
- Migration `AddStravaConnectionStatus`: aggiunge la colonna `status` (text, NOT NULL, default `'active'`) a `identity.strava_connections`. Nessun indice, nessun DROP, nessun dato, nessuna modifica a `oidc_*`. `Down`: elimina la colonna.

**Test cycle:**
1. Test (Testcontainers + finto Strava): rinnovo riuscito salva entrambi i token; due chiamate concorrenti → un solo rinnovo (contatore nel finto); 400 → `reauth_required` e nessun nuovo tentativo; 429/5xx → stato invariato; ricollegamento dopo `reauth_required` pubblica `ConnectionLinked` una sola volta; i token non compaiono nei log.
2. `dotnet test src/services/identity/tests/Metrica.Identity.Tests --filter Category=StravaTokens`; atteso rosso.
3. Implementare; atteso verde; `dotnet ef migrations has-pending-model-changes` pulito.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/identity/tests/Metrica.Identity.Tests; dotnet test tests/Metrica.TestInfrastructure.Tests`
- Expected: tutti verdi (le 517 esistenti più i nuovi); nessuna differenza dal modello.

**Done when:**
- Il servizio rinnova in modo atomico e concorrente, segna «da ricollegare» e lo stato si vede in `/account/me`; il finto Strava sa rinnovare.

**Suggested commit:**
`feat(identity): rinnova i token Strava e registra lo stato del collegamento`

### T03: identity: client_credentials e endpoint interni

**Status:** pending
**Covers:** REQ-001, REQ-003, REQ-004, REQ-005, REQ-026, REQ-027; AC-007, AC-008; DEC-001, DEC-002, DEC-004, DEC-019
**Depends on:** T02
**Tier:** strong — confine di sicurezza tra servizi, token in chiaro, nuovo client OIDC.

**Action:**
- OpenIddict: abilitare `client_credentials`; in `OidcEndpoints.TokenAsync` aggiungere il ramo `client_credentials` che costruisce il principal del client con scope `identity-internal` e risorsa `metrica-identity` (`SetResources`); lo scope va registrato in `RegisterScopes` e **non** nel dizionario `ScopeResources` condiviso con il client del gateway (il gateway non deve ottenere il permesso); registrare il client riservato `metrica-ingestion` come si fa per `metrica-gateway` (hash del segreto, `GatewayClientRegistration` analogo, health check analogo) **solo se il suo segreto è configurato** (`Identity:Clients:Ingestion:ClientSecret`): senza segreto il client non esiste e l'avvio non fallisce, così gli host di test e di sviluppo esistenti (che non lo configurano, `EndToEndSystem` compreso fino a T14) restano validi; se configurato, fuori da Development deve avere ≥ 32 caratteri; `ApiAudiences.Identity`; segreto da user-secrets/ambiente, `dev_only_ingestion_client_secret` solo negli `appsettings.Development.json`, fuori da Development segreto ≥ 32 caratteri; limite di frequenza per client sull'endpoint dei token.
- Schema di autenticazione `ServiceCaller` (JwtBearer nel servizio, con `OidcKeys.Signing` e l'issuer di `OidcSettings`; `AddServiceAuthentication` non si usa in identity): richiede audience `metrica-identity`, `typ at+jwt`, `client_id` = `metrica-ingestion` e **respinge i token utente**; usato con schema esplicito per evitare conflitti con il cookie predefinito.
- Endpoint solo interni con `RequireAuthorization` sullo schema `ServiceCaller`: `POST /internal/strava/tokens` (corpo `{ userId }`) → `200 { accessToken, athleteId, scope, expiresAt }` tramite `StravaTokenService`, `404 not-linked`, `409 reauth-required`, `503 temporarily-unavailable`; `GET /internal/strava/athletes/{athleteId}` → `200 { userId }` o `404`; `POST /internal/strava/deauthorized` (`{ athleteId }`) → segna la connessione `reauth_required` e cancella i token cifrati (idempotente, DEC-019). `ProblemDetails` con `type` `urn:metrica:problem:<codice>`; `Cache-Control: no-store`; nessun log del corpo o del token; rate limit proprio per chiamante.
- `TestTokenIssuer`: metodo per token di servizio (client, audience, difetti).
- Adeguare le asserzioni esistenti che dipendono dai grant: `OidcFlowTests` (~396-409: oggi si aspetta `unsupported_grant_type` o `invalid_request` per `client_credentials`: riscriverlo sui grant davvero non supportati e, per il client del gateway, aspettarsi `unauthorized_client`) e (~430-432: `grant_types_supported` ora include `client_credentials`); `OidcConfigurationTests` (~278-283, 315: il client del gateway con `client_credentials` ora riceve `unauthorized_client` e non `unsupported_grant_type`); `HostTests` (~138-158 e ~190-209: elenco esatto delle rotte di identity in Development e Production, ora con `/internal/strava/*`). Gli host di test di identity che vogliono il client `metrica-ingestion` lo configurano esplicitamente.
- README di identity: canale interno, client ed emendamento a REQ-012.

**Test cycle:**
1. Test: senza credenziali 401; token utente rifiutato; client o audience sbagliati rifiutati; il client del gateway non può chiedere lo scope interno; token valido dà `accessToken` e `athleteId`; utente senza Strava 404; `reauth_required` 409; `deauthorized` cancella i token e una nuova richiesta dà 409; privacy dei log (Trace) senza token; configurazione fuori da Development rifiuta i valori deboli.
2. `dotnet test src/services/identity/tests/Metrica.Identity.Tests --filter Category=Internal`; atteso rosso.
3. Implementare; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/identity/tests/Metrica.Identity.Tests; dotnet test tests/Metrica.TestInfrastructure.Tests; dotnet test tests/Metrica.IntegrationTests`
- Expected: tutti verdi; i flussi utente e del gateway invariati.

**Done when:**
- Solo il client `metrica-ingestion` ottiene token Strava, id utente e può segnalare la revoca; token utente e anonimi sono rifiutati e nulla di sensibile è nei log.

**Suggested commit:**
`feat(identity): aggiunge il client di servizio e gli endpoint interni per i token Strava`

### T04: gateway: rotta pubblica del webhook, blocco dei percorsi interni e tracce

**Status:** pending
**Covers:** REQ-003, REQ-006, REQ-008, REQ-026; AC-005, AC-006, AC-008; DEC-003, DEC-012, DEC-016
**Depends on:** T03
**Tier:** strong — confine di sicurezza pubblico, eccezione motivata alla regola CSRF, segreto nel percorso.

**Action:**
- `appsettings.json`: rotta `strava-webhook` (`/webhooks/strava/{**remainder}`, `AuthorizationPolicy: anonymous`) verso il cluster `ingestion` **senza** rimuovere il prefisso.
- `CredentialBoundary`: modalità «pubblica» per la rotta `strava-webhook` (DEC-016): scarta `Authorization`, `Proxy-Authorization`, `Cookie` e `Cookie2`, non aggiunge Bearer e non richiede la sessione (oggi ogni rotta diversa da `identity` la richiede e senza token risponde 401); verificare la politica `anonymous` registrata da `AddBff`.
- Middleware di blocco dopo `CsrfMiddleware` e prima di YARP (DEC-016): 404 per i percorsi normalizzati sotto `/internal/` e per `/connect/token`, `/connect/revocation`, `/connect/introspect` (dopo la rimozione del prefisso di rotta), senza distinzione di maiuscole, con slash finale, barre duplicate, `.`/`..` e percent-encoding risolti (il blocco vale per le richieste verso `identity`).
- `tests/Metrica.IntegrationTests/Support/ManualOidc.cs` (~78-83) chiama oggi `POST /api/identity/connect/token` attraverso il gateway: spostarlo sull'indirizzo interno di identity (il back-channel del gateway già non passa dal gateway) e adeguare `IdentitySessionTests`.
- Middleware del webhook: limite di corpo dedicato (`Gateway:Webhook:MaxBodyBytes`, default 65536): controllo di `Content-Length` con 413 e `Connection: close` come in `RequestBodyLimitMiddleware` (così il backend non è contattato) più `IHttpMaxRequestBodySizeFeature` per i corpi chunked e limite di frequenza (`RateLimiter` partizionato per indirizzo del client, `Gateway:Webhook:PermitPerMinute` → 429); le opzioni sono una sottosezione `Webhook` di `GatewayOptions`, con `IsValid` esteso (il bind rifiuta le chiavi sconosciute). Limite noto da dichiarare: dietro un tunnel l'indirizzo remoto è quasi sempre loopback, quindi la partizione è di fatto globale e un flood può togliere permessi anche a Strava.
- Nessun log di percorso o query della rotta (il segreto sta nel percorso: `Yarp.ReverseProxy` resta a Warning); `ServiceDefaults`: mascherare `url.path` negli span ASP.NET Core per i percorsi `/webhooks/strava/*`.
- `CsrfMiddleware` **invariato**; test che provano che i POST su `/api/*` senza intestazione restano 403 e che il POST su `/webhooks/strava/...` non è soggetto a CSRF.
- README del gateway: sezione sul webhook, sul blocco e sul limite noto.

**Test cycle:**
1. Test (`Category=Webhook`): GET e POST senza sessione né CSRF arrivano al backend finto con percorso e query intatti, senza `Authorization` né cookie; con un cookie di sessione valido non arriva il Bearer; corpo oltre il limite → 413 e backend non contattato; frequenza oltre il limite → 429; `/api/identity/internal/strava/tokens`, `/API/Identity/Internal/x`, `/api/identity//internal/x`, `/api/identity/%69nternal/x`, `/api/identity/connect/token` → 404 e nessun backend contattato; i flussi di accesso esistenti (`/connect/authorize`, `external`, `account`) restano raggiungibili; POST `/api/*` senza `X-Metrica-Csrf` → 403; il segreto del percorso non compare nei log a livello Trace né negli span.
2. `dotnet test src/services/gateway/tests/Metrica.Gateway.Tests --filter Category=Webhook`; atteso rosso.
3. Implementare; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/gateway/tests/Metrica.Gateway.Tests; dotnet test src/shared/ServiceDefaults/tests/Metrica.ServiceDefaults.Tests; dotnet test tests/Metrica.IntegrationTests`
- Expected: verde (423 esistenti più i nuovi); `ConfigurationFileTests` aggiornati per le quattro rotte.

**Done when:**
- Il webhook è raggiungibile in modo anonimo con i soli limiti previsti, i percorsi interni e l'endpoint dei token OIDC sono irraggiungibili dal pubblico e il CSRF di `/api/*` è intatto.

**Suggested commit:**
`feat(gateway): espone la rotta pubblica del webhook Strava e blocca i percorsi interni`

### T05: activities: aggiornamento, cancellazione, purga e segmenti

**Status:** pending
**Covers:** REQ-017, REQ-018, REQ-019, REQ-020, REQ-021, REQ-025; AC-003, AC-004, AC-011, AC-014; DEC-005, DEC-014, DEC-017
**Depends on:** T01
**Tier:** strong — migrazione, integrità dei dati, ordine degli eventi e ipertabella.

**Action:**
- **Gate di migrazione:** mostrare l'elenco e ottenere l'approvazione prima di applicare.
- Migrazione `AddActivityUpdateAndSegments` (vedi «Schema changes»).
- `ActivityImportedValidation`: validare anche `SourceUpdatedAt` e i segmenti (limiti di T01, numeri finiti, nomi senza caratteri di controllo); un valore non valido manda il messaggio in DLQ come per gli altri campi.
- `ActivityImportedHandler`: se la chiave `(user_id, source, external_id)` non esiste → inserisce come oggi (con `source_updated_at` e segmenti), **salvo** che esista una lapide con `deleted_at` ≥ `SourceUpdatedAt` o un marcatore di revoca `(user_id, source)` con `revoked_at` ≥ `SourceUpdatedAt` (ignora; vale anche per l'aggiornamento); se esiste e il messaggio ha `SourceUpdatedAt` **più recente** di quello memorizzato (o l'esistente è `NULL`) → in un'unica transazione aggiorna il riepilogo e sostituisce giri, stream (cancella i punti dell'attività e li ricarica con COPY) e segmenti; se esiste e il messaggio non è più recente o manca `SourceUpdatedAt` → ignora (comportamento attuale).
- Nuovi consumatori con inbox e DLQ come `ActivityImportedConsumer`: `activities-activity-deleted` (subject `ingestion.activity.deleted`; cancella attività con giri, stream e segmenti e scrive/aggiorna la lapide `(user_id, source, external_id, deleted_at = OccurredAt dell'envelope)`; idempotente; la cancellazione di un'attività inesistente scrive solo la lapide) e `activities-activity-source-revoked` (subject `ingestion.activity-source.revoked`; cancella le attività dell'utente con quella fonte con `source_updated_at` nullo o ≤ `revoked_at` (giri, stream e segmenti compresi; un import più recente della revoca non si tocca) e scrive/aggiorna il marcatore `activity_source_revocations(user_id, source, revoked_at = OccurredAt dell'envelope)`; idempotente); stessa forma delle opzioni `Consumers:*` (chiavi sconosciute rifiutate).
- Il `user_id` viene sempre dall'envelope; la cancellazione non tocca altre fonti.
- Test di compatibilità: un messaggio v1 prodotto dai file continua a funzionare; i campi sconosciuti sono ignorati.
- Adeguare le asserzioni esistenti sul numero di tabelle e colonne dello schema `activities`: `HostBehaviorTests` (~223, 239, 250, 296, 323: da 5 a 8 tabelle) e `SchemaTests` di activities.

**Schema changes:**
- Migration `AddActivityUpdateAndSegments`: aggiunge `source_updated_at` (timestamptz, NULL) a `activities`; crea `activity_segment_efforts` (`id` uuid PK, `activity_id` uuid NOT NULL FK → `activities.id` ON DELETE CASCADE, `external_segment_id` varchar(64) NOT NULL, `name` varchar(200) NOT NULL, `distance_meters` double precision NOT NULL, `elapsed_seconds` double precision NOT NULL, `start_offset_seconds` double precision NOT NULL, `end_offset_seconds` double precision NOT NULL, `pr_rank` smallint NULL, `kom_rank` smallint NULL) con indice su `activity_id`; crea `activity_tombstones` (`user_id` uuid NOT NULL, `source` varchar(32) NOT NULL, `external_id` varchar(256) NOT NULL, `deleted_at` timestamptz NOT NULL, PK `(user_id, source, external_id)`); crea `activity_source_revocations` (`user_id` uuid NOT NULL, `source` varchar(32) NOT NULL, `revoked_at` timestamptz NOT NULL, PK `(user_id, source)`). Nessun DROP, nessuna modifica alle tabelle esistenti oltre alla colonna, nessun dato. `Down`: elimina le tre tabelle e la colonna.

**Test cycle:**
1. Test (Testcontainers TimescaleDB): inserimento con segmenti; aggiornamento sostituisce riepilogo, giri, stream e segmenti senza doppioni; messaggio più vecchio non fa regredire; stesso messaggio due volte; `ActivityDeleted` rimuove tutto e due volte non dà errore; `delete` prima di `create` con `SourceUpdatedAt` ≤ `deleted_at` → import ignorato; `ActivitySourceRevoked` cancella solo la fonte indicata e solo dell'utente; con un backlog di `ActivityImported` ancora da consumare dopo la purga, gli import con `SourceUpdatedAt` ≤ `revoked_at` sono ignorati e uno successivo è accettato; ordine inverso (import più recente consumato prima della purga in ritardo) → l'import sopravvive; messaggi v1 esistenti invariati; validazione dei segmenti.
2. `dotnet test src/services/activities/tests/Metrica.Activities.Tests`; atteso rosso nei nuovi.
3. Implementare; atteso verde; `has-pending-model-changes` pulito.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/activities/tests/Metrica.Activities.Tests`
- Expected: tutti verdi (389 esistenti più i nuovi); nessuna differenza dal modello.

**Done when:**
- `activities` aggiorna, cancella e purga in modo idempotente e commutativo, e conserva i segmenti.

**Suggested commit:**
`feat(activities): aggiorna, cancella e purga le attività per fonte e conserva i segmenti`

### T06: activities: fonte e segmenti nell'API

**Status:** pending
**Covers:** REQ-022; AC-012, AC-019
**Depends on:** T05
**Tier:** standard — estensione di API di lettura con contratto OpenAPI.

**Action:**
- Aggiungere `source` all'elemento della lista e al dettaglio e l'elenco `segments` (id esterno, nome, distanza, tempo, intervallo, `prRank`, `komRank`) al dettaglio; filtro `source` opzionale nella lista; segmenti ordinati per posizione nell'attività.
- Nessun dato di altri utenti: tutte le query filtrate per `user_id`; un'attività di un altro utente resta 404 identico a un id inesistente.
- Aggiornare l'OpenAPI (`/openapi/v1.json`) e il README.

**Test cycle:**
1. Test (`Category=Api`): fonte presente per file e per Strava; segmenti nel dettaglio; isolamento tra utenti; filtro per fonte; nessuna regressione.
2. `dotnet test src/services/activities/tests/Metrica.Activities.Tests --filter Category=Api`; atteso rosso, poi verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/activities/tests/Metrica.Activities.Tests`
- Expected: verde.

**Done when:**
- L'API espone fonte e segmenti con isolamento per utente.

**Suggested commit:**
`feat(activities): espone fonte e segmenti nelle API di lettura`

### T07: ingestion: schema di sincronizzazione, coda dei lavori e limitatore

**Status:** pending
**Covers:** REQ-012, REQ-025; AC-009, AC-016; DEC-006, DEC-008, DEC-018
**Depends on:** T01
**Tier:** strong — migrazione, concorrenza (lease), coda durevole, limiti di richieste.

**Action:**
- **Gate di migrazione:** mostrare l'elenco e ottenere l'approvazione prima di applicare.
- Migrazione `AddStravaSyncSchema` (vedi «Schema changes»).
- `Jobs/`: `SyncJob` e `SyncJobQueue` (accodamento con chiave di deduplica **solo tra i lavori `queued`**, prenotazione con lease `FOR UPDATE SKIP LOCKED`, rinnovo, completamento, fallimento con backoff esponenziale e massimo di tentativi con stato `failed`, annullamento per utente che ignora i lavori senza utente), priorità (alta per gli eventi del webhook, bassa per il recupero storico), `JobWorker` (`BackgroundService`, concorrenza 1, un handler per tipo di lavoro registrato, arresto pulito) disattivabile con `Sync:Enabled=false`; gli handler restituiscono `JobResult(JobOutcome Outcome, string? Detail)` con `JobOutcome` ∈ `Succeeded | Cancelled` e `Detail` ∈ `published | skipped` per i lavori di importazione (un'eccezione non gestita è un tentativo fallito); interfaccia **`IJobLifecycle.OnFinishedAsync(SyncJob job, JobFinish finish, CancellationToken ct)`** (`JobFinish` ∈ `Succeeded(detail) | FailedPermanently | Cancelled`) chiamata dal worker nella stessa transazione della chiusura del lavoro **solo alla chiusura definitiva** (non a ogni tentativo), con implementazione vuota di default (la usa T10); eccezione `StravaRateLimitedException(resetAt)` con cui i client segnalano al worker la pausa.
- `StravaRateLimiter` basato su `strava_rate_usage` (riga unica creata alla prima scrittura): aggiornamento da `X-RateLimit-Limit`/`X-RateLimit-Usage`, valori di ripiego configurabili (`Strava:RateLimit:Per15Minutes` 100, `PerDay` 1000), pausa fino al reset su 429 o a limite raggiunto senza consumare tentativi del lavoro, orologio iniettabile per i test.
- Opzioni `Strava:*` e `Sync:*` validate con intervalli (storico 12 mesi, dimensione pagina, tentativi, backoff); chiavi sconosciute rifiutate.
- `IngestionDbContext` implementa anche l'inbox (`IInboxDbContext`/`ApplyInbox()`), per T11; la retention di `webhook_events` e dell'inbox resta un residuo dichiarato.
- Adeguare le asserzioni esistenti sullo schema `ingestion`: `HostBehaviorTests` (~204, 229: da 3 a 9 tabelle) e `SchemaTests` (~55: elenco esatto delle tabelle).
- README di ingestion: sezioni su coda, limiti e stato.

**Schema changes:**
- Migration `AddStravaSyncSchema` (schema `ingestion`): crea `strava_sync_state` (`user_id` uuid PK, `sync_id` uuid NULL, `status` varchar(20) NOT NULL, `error_code` varchar(64) NULL, `window_start` timestamptz NOT NULL, `window_end` timestamptz NOT NULL, `next_page` int NOT NULL default 1, `found_count` int NOT NULL default 0, `imported_count` int NOT NULL default 0, `failed_count` int NOT NULL default 0, `last_connection_event_at` timestamptz NOT NULL, `last_synced_at` timestamptz NULL, `updated_at` timestamptz NOT NULL); `sync_jobs` (`id` uuid PK, `user_id` uuid NULL, `sync_id` uuid NULL, `kind` varchar(32) NOT NULL, `payload` text NOT NULL, `priority` smallint NOT NULL, `state` varchar(16) NOT NULL, `attempts` int NOT NULL default 0, `next_attempt_at` timestamptz NOT NULL, `locked_until` timestamptz NULL, `dedup_key` varchar(256) NULL, `last_error_code` varchar(64) NULL, `created_at` timestamptz NOT NULL) con indice `(state, priority, next_attempt_at)`, indice univoco parziale su `dedup_key` per lo stato `queued` e indici su `user_id` e su `sync_id`; `webhook_events` (`id` uuid PK, `dedup_key` varchar(128) NOT NULL UNIQUE, `owner_id` bigint NOT NULL, `object_type` varchar(16) NOT NULL, `object_id` bigint NOT NULL, `aspect_type` varchar(16) NOT NULL, `event_time` bigint NOT NULL, `received_at` timestamptz NOT NULL, `processed_at` timestamptz NULL); `strava_activity_state` (`user_id` uuid NOT NULL, `external_id` varchar(256) NOT NULL, `content_hash` varchar(64) NOT NULL, `published_at` timestamptz NOT NULL, PK `(user_id, external_id)`); `strava_rate_usage` (`id` smallint PK, `window_start` timestamptz NOT NULL, `usage_15min` int NOT NULL, `limit_15min` int NOT NULL, `usage_day` int NOT NULL, `limit_day` int NOT NULL, `paused_until` timestamptz NULL, `updated_at` timestamptz NOT NULL); `inbox` (struttura standard di `ApplyInbox`). Nessun DROP, nessuna modifica a `outbox` e `uploads`, nessun dato (la riga di `strava_rate_usage` si crea a runtime). `Down`: elimina le sei tabelle. L'implementatore riporta ogni operazione generata e ogni differenza dal presente elenco prima di applicare.

**Test cycle:**
1. Test (Testcontainers): due worker concorrenti non prendono lo stesso lavoro; un lavoro prenotato e non completato torna disponibile alla scadenza del lease; backoff e massimo di tentativi; la chiave di deduplica impedisce doppioni in coda ma non blocca un nuovo lavoro mentre uno uguale è `running`; priorità; annullamento per utente; il limitatore sospende e riprende con orologio finto; 429 non consuma tentativi; lo stato sopravvive a un riavvio simulato; con `Sync:Enabled=false` nulla parte.
2. `dotnet test src/services/ingestion/tests/Metrica.Ingestion.Tests --filter "Category=Jobs|Category=RateLimit"`; atteso rosso.
3. Implementare; atteso verde; `has-pending-model-changes` pulito.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/ingestion/tests/Metrica.Ingestion.Tests`
- Expected: verde (315 esistenti più i nuovi; il flake noto va riportato se compare).

**Done when:**
- Esiste una coda durevole con lease, priorità e limitatore, lo schema è applicato con approvazione e gli host di test esistenti non avviano i nuovi servizi.

**Suggested commit:**
`feat(ingestion): aggiunge la coda dei lavori, lo stato di sincronizzazione e il limitatore di richieste`

### T08: ingestion: client di identity e di Strava, finti di test

**Status:** pending
**Covers:** REQ-005, REQ-026, REQ-027, REQ-028; AC-002, AC-007, AC-015; DEC-001, DEC-011, DEC-013
**Depends on:** T03, T07
**Tier:** strong — provider esterno, token, privacy dei client HTTP, nuovi finti di test.

**Action:**
- `Strava/IdentityTokenClient`: ottiene il token di servizio con `client_credentials` (cache fino a poco prima della scadenza) e chiama `POST /internal/strava/tokens`, `GET /internal/strava/athletes/{id}` e `POST /internal/strava/deauthorized`; opzioni `Identity:InternalAddress`, `Identity:ClientId`, `Identity:ClientSecret` (segreto solo da user-secrets/ambiente; `UserSecretsId` aggiunto a `Metrica.Ingestion.csproj`); fuori da Development, indirizzo http solo su loopback con `X-Forwarded-Proto: https` come DEC-022 di identity, altrimenti https; `HttpClient` a mano (DEC-011), timeout, tetto sulla dimensione delle risposte, nessun redirect, nessun log di URL, token o corpo.
- `Strava/StravaApiClient`: `GET /athlete/activities` (`before` fisso e `page=N` crescente, `per_page`), `GET /activities/{id}?include_all_efforts=true`, `GET /activities/{id}/streams` (chiavi `time,latlng,altitude,heartrate,watts,cadence,velocity_smooth`, `key_by_type=true`); legge le intestazioni di utilizzo per il limitatore; mappa gli errori (401 → un nuovo token una sola volta, 404 stream → attività senza stream, 429 → pausa, 5xx/rete → riprova) senza propagare corpi o URL; `Strava:ApiBaseUrl` configurabile (default `https://www.strava.com/api/v3`).
- `tests/Metrica.TestInfrastructure`: `TestStravaServer` esteso (elenco con paginazione, dettaglio con segmenti, stream, 404 degli stream, intestazioni di utilizzo, risposta 429, contatori delle richieste, invio di eventi webhook); nuovo `TestIdentityServer` (endpoint dei token di servizio, `/internal/strava/*` con risposte impostabili e contatori); stesse garanzie di privacy.
- Privacy: test a livello Trace sui client (nessun token, URL con query, intestazioni o segmenti nei log) e controllo che la strumentazione HTTP di OpenTelemetry non registri `url.full` con query né intestazioni di autorizzazione (filtro/arricchimento in `ServiceDefaults` se serve).

**Test cycle:**
1. Test (`Category=Sync`, client): token di servizio in cache e rinnovato alla scadenza; tutte le chiamate ai finti con i parametri giusti; 401, 404 stream, 429 e 5xx gestiti; privacy dei log; configurazione fuori da Development (segreto debole rifiutato).
2. `dotnet test src/services/ingestion/tests/Metrica.Ingestion.Tests --filter Category=Sync`; atteso rosso.
3. Implementare; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/ingestion/tests/Metrica.Ingestion.Tests; dotnet test tests/Metrica.TestInfrastructure.Tests`
- Expected: verde.

**Done when:**
- `ingestion` parla con i finti di identity e di Strava con i parametri e i limiti previsti, senza perdite nei log.

**Suggested commit:**
`feat(ingestion): aggiunge i client di identity e di Strava e i finti di test`

### T09: ingestion: traduzione nel modello comune e lavori di importazione

**Status:** pending
**Covers:** REQ-009, REQ-015, REQ-016, REQ-017, REQ-026; AC-002, AC-003, AC-004, AC-018; DEC-009, DEC-010, DEC-013, DEC-017
**Depends on:** T01, T08
**Tier:** strong — traduzione di dati esterni, riduzione dei dati, idempotenza dell'outbox.

**Action:**
- `Strava/ActivityMapper`: dettaglio e stream → `ActivityImported` (source `strava`, `externalId` = id, `SourceUpdatedAt` = istante di recupero, mappa degli sport su `run|ride|swim|other`, riepilogo, giri, colonne dello stream con gli arrotondamenti dei file, riduzione uniforme oltre 100.000 punti con primo e ultimo punto (DEC-010), segmenti dalle `segment_efforts` con i soli campi del contratto e nomi/id **troncati** ai limiti invece di mandare l'attività in DLQ, attività senza stream con il solo riepilogo, valori non finiti scartati) e `contentHash` (T01).
- Handler dei lavori `activity_fetch` e `activity_delete`: `activity_fetch` fissa `SourceUpdatedAt` **prima della prima chiamata HTTP**, scarica dettaglio e stream (404 del dettaglio = attività cancellata su Strava: si comporta come `activity_delete`), traduce, calcola `ContentHash`, ricontrolla lo stato dell'utente con lock di riga su `strava_sync_state` (DEC-018: se `revoked` o annullato non pubblica; se manca la riga la crea `not_started`) e, **solo se manca la riga in `strava_activity_state` o l'hash è diverso**, pubblica `ActivityImported` con `AddIfAbsent` (DEC-017) e aggiorna `strava_activity_state` nella stessa transazione; restituisce `JobResult(Succeeded, "published"|"skipped")` (il conteggio `imported_count` lo aggiorna l'hook di T10, T09 non dipende da T10); per i lavori con `sync_id` confronta il `sync_id` del lavoro con quello dello stato e, se differisce (revoca e ricollegamento a cavallo), non scrive `strava_activity_state` né pubblica; `activity_delete` pubblica `ActivityDeleted` con `ForDeletion(user, source, id, occurredAt)` dove `occurredAt` è fissato nel payload del lavoro alla creazione (così un retry dopo il commit produce lo stesso id) e cancella la riga di `strava_activity_state` (idempotente).
- `AddIfAbsent` per l'outbox (helper in `ingestion`): se l'id esiste già non crea una seconda riga.
- Privacy: nessun nome di attività o di segmento nei log.

**Test cycle:**
1. Test (`Category=Sync`): mappatura completa e dei casi anomali (senza stream, sport sconosciuto, stream oltre il tetto, segmenti assenti, nomi troppo lunghi, valori non finiti); `activity_fetch` due volte con stesso contenuto → una sola riga di outbox; contenuto cambiato → nuovo evento con `SourceUpdatedAt` più recente; ritorno a un contenuto già pubblicato (A→B→A) → pubblica di nuovo con un id nuovo; 404 del dettaglio → cancellazione; `activity_delete` due volte → una riga; fetch con utente `revoked` non pubblica; privacy dei log.
2. `dotnet test src/services/ingestion/tests/Metrica.Ingestion.Tests --filter Category=Sync`; atteso rosso.
3. Implementare; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/ingestion/tests/Metrica.Ingestion.Tests`
- Expected: verde.

**Done when:**
- Un lavoro `activity_fetch` produce un `ActivityImported` corretto e idempotente dal finto Strava, senza perdite nei log.

**Suggested commit:**
`feat(ingestion): traduce le attività Strava nel modello comune e aggiunge i lavori di importazione`

### T10: ingestion: recupero storico, stato e risincronizzazione

**Status:** pending
**Covers:** REQ-011, REQ-012, REQ-013, REQ-014; AC-001, AC-009, AC-010, AC-013; DEC-006, DEC-008, DEC-013, DEC-015, DEC-018
**Depends on:** T07, T08, T09
**Tier:** strong — flusso durevole, riavvio, pause per i limiti, stato per utente.

**Action:**
- Lavoro `backfill_page`: chiede una pagina dell'elenco con `before` = `window_end` fisso e `page` = `next_page`, accoda un `activity_fetch` (priorità bassa, chiave di deduplica `activity:<id>`) per ogni attività con data ≥ `window_start`, aggiorna `found_count` e `next_page`, accoda la pagina successiva; a pagina vuota o a fine finestra la paginazione è finita; `status` diventa `completed` solo quando non resta **alcun lavoro** della sincronizzazione (`backfill_page` compreso, quindi mai tra una pagina e l'altra) `queued` o `running` (DEC-018); i lavori `failed` aumentano `failed_count`. Ripresa dopo un riavvio dalla pagina salvata; idempotente.
- Implementazione di `IJobLifecycle` (T07), attiva solo se lo stato è `running` e il `sync_id` del lavoro coincide con quello corrente: aggiorna `imported_count` (`Succeeded` con `published`), `failed_count` (`FailedPermanently`) e, a ogni chiusura definitiva, controlla (escludendo il lavoro corrente) se restano lavori della sincronizzazione `queued` o `running`; se nessuno e la paginazione è finita imposta `completed`; i lavori del webhook (senza `sync_id`) non entrano nei conteggi.
- Avvio di una sincronizzazione (funzione condivisa con T11): crea/azzera lo stato dell'utente con un nuovo `sync_id` e la finestra (oggi − 12 mesi) e accoda `backfill_page`; un secondo avvio mentre `running` non ne crea un altro.
- Errori: `reauth-required` dall'endpoint dei token → `error` con codice `reauth-required` e lavori dell'utente annullati; permesso `activity:read_all` mancante (confronto sui token dello scope separati da spazio o virgola, contro quelli richiesti) → `error` con `missing-scope`; limiti → nessun cambio di stato salvato (la pausa si calcola in lettura).
- `GET /strava/sync` (stato per l'utente della sessione: `status`, `foundCount`, `importedCount`, `failedCount`, `errorCode`, `lastSyncedAt`, `pausedUntil` calcolato) e `POST /strava/sync` (risincronizzazione: 202; 409 `sync-in-progress` se `running`; 404 `not-linked` se lo stato è `revoked` oppure se `identity` risponde `not-linked` alla richiesta del token (verifica per utenti senza riga di stato o `not_started`, compresi quelli collegati prima della feature)) con `ProblemDetails`; nessun token, scope o id atleta nelle risposte; l'OpenAPI di `ingestion` è aggiornata.

**Test cycle:**
1. Test (`Category=Backfill`): 30 attività con 5 fuori finestra → solo 25, dalla più recente; `completed` solo a fine importazione; riavvio a metà → riprende senza doppioni; 429 a metà → pausa calcolata e ripresa; risincronizzazione manuale e 409/404; `reauth-required` e `missing-scope`; lavori `failed` contati; stato leggibile solo dal proprietario.
2. `dotnet test src/services/ingestion/tests/Metrica.Ingestion.Tests --filter Category=Backfill`; atteso rosso.
3. Implementare; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/ingestion/tests/Metrica.Ingestion.Tests`
- Expected: verde.

**Done when:**
- Il recupero dei 12 mesi parte, resiste a riavvii e limiti ed espone lo stato e la risincronizzazione.

**Suggested commit:**
`feat(ingestion): aggiunge il recupero storico di 12 mesi, lo stato e la risincronizzazione`

### T11: ingestion: collegamento, scollegamento e revoca

**Status:** pending
**Covers:** REQ-011, REQ-020; AC-001, AC-011; DEC-014, DEC-018, DEC-019
**Depends on:** T07, T08, T10
**Tier:** strong — eventi su consumatori separati, ordine, cancellazione dei dati.

**Action:**
- Consumatore durevole di `ConnectionLinked` (provider `strava`) con inbox e DLQ: se l'evento è più recente di `last_connection_event_at` (DEC-018) aggiorna l'istante e avvia la sincronizzazione (funzione di T10); evento ripetuto o più vecchio → nessun effetto.
- Consumatore durevole di `ConnectionRevoked` (provider `strava`): se più recente, annulla i lavori dell'utente, imposta lo stato a `revoked` (creando la riga con `last_connection_event_at` valorizzato se manca), cancella `strava_activity_state` dell'utente e pubblica `ActivitySourceRevoked` con `EnvelopeIds.ForRevocation(userId, source, <id dell'envelope di ConnectionRevoked>)` e `AddIfAbsent` (idempotente).
- Funzione condivisa di revoca (usata anche dal webhook in T12): lock di riga su `strava_sync_state`, annullamento dei lavori, stato `revoked`, evento di purga.
- Un nuovo `ConnectionLinked` dopo la revoca riparte da zero (nuovo recupero).
- Nomi dei durevoli senza punti (`ingestion-connection-linked`, `ingestion-connection-revoked`), opzioni `Consumers:*` con chiavi sconosciute rifiutate, disattivabili con `Sync:Enabled=false`.

**Test cycle:**
1. Test (`Category=Backfill`): `ConnectionLinked` ripetuto → un solo recupero; scollega e ricollega in ordine inverso di arrivo → vince l'evento più recente; revoca durante un recupero in corso → lavori annullati, nessun `ActivityImported` pubblicato dopo, un solo `ActivitySourceRevoked`; ricollegamento dopo la revoca riparte con gli stessi dati di prima e le attività tornano (nuovi id, nuovo `SourceUpdatedAt`); `ActivitySourceRevoked` ripetuto dopo un ricollegamento non viene scartato.
2. `dotnet test src/services/ingestion/tests/Metrica.Ingestion.Tests --filter Category=Backfill`; atteso rosso.
3. Implementare; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/ingestion/tests/Metrica.Ingestion.Tests`
- Expected: verde.

**Done when:**
- Collegare, scollegare e ricollegare producono lo stato e le cancellazioni corrette in qualunque ordine di arrivo.

**Suggested commit:**
`feat(ingestion): avvia e revoca la sincronizzazione sugli eventi di collegamento`

### T12: ingestion: endpoint del webhook di Strava

**Status:** pending
**Covers:** REQ-005, REQ-006, REQ-007, REQ-008, REQ-009, REQ-020, REQ-026, REQ-027; AC-002, AC-005, AC-006, AC-011; DEC-004, DEC-012, DEC-019
**Depends on:** T04, T09, T11
**Tier:** strong — endpoint pubblico non autenticato, segreti, abuso e idempotenza.

**Action:**
- Opzioni `Strava:Webhook` (`PathSecret` ≥ 32 caratteri, `VerifyToken`, `SubscriptionId`; solo da user-secrets/ambiente; se non configurate il webhook risponde 404 e il resto funziona; fuori da Development l'avvio fallisce se il webhook è abilitato e manca un valore).
- `GET /webhooks/strava/{segreto}`: con segreto e `hub.verify_token` corretti e `hub.mode=subscribe` → `200 {"hub.challenge": <valore>}`; altrimenti 404 uniforme; confronti a tempo costante; nessun log dei valori.
- `POST /webhooks/strava/{segreto}`: valida segreto, `subscription_id`, forma del JSON (limite di dimensione e campi attesi), salva in `webhook_events` con chiave di deduplica e accoda un lavoro `webhook_event` (priorità alta, `user_id` NULL) e risponde `200` subito (nessuna chiamata esterna nel gestore); i duplicati rispondono `200` senza effetti.
- Lavoro `webhook_event`: risolve l'atleta con `IdentityTokenClient` (DEC-004); atleta non collegato → evento scartato (marcato elaborato); `activity` `create`/`update` → `activity_fetch` ad alta priorità; `activity` `delete` → `activity_delete`; `athlete` con `updates.authorized=false` → funzione di revoca di T11 e `POST /internal/strava/deauthorized` (DEC-019).

**Test cycle:**
1. Test (`Category=Webhook`): sfida corretta/errata; segreto errato 404; subscription id errato, atleta non collegato, JSON malformato, corpo troppo grande → nessun lavoro né attività; stesso evento due volte → un solo lavoro; create/update/delete producono i lavori giusti; `authorized=false` revoca e chiama `deauthorized`; risposta entro 2 secondi anche con `identity` irraggiungibile; privacy dei log (segreto, token di verifica, corpo non presenti); configurazione fuori da Development senza segreti.
2. `dotnet test src/services/ingestion/tests/Metrica.Ingestion.Tests --filter Category=Webhook`; atteso rosso.
3. Implementare; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/ingestion/tests/Metrica.Ingestion.Tests`
- Expected: verde.

**Done when:**
- Il webhook riceve, verifica, deduplica e smista gli eventi nei lavori, inclusa la revoca.

**Suggested commit:**
`feat(ingestion): aggiunge il webhook di Strava con verifica, deduplica e smistamento`

### T13: script della sottoscrizione e guida di sviluppo

**Status:** pending
**Covers:** REQ-010, REQ-027; AC-017
**Depends on:** T12
**Tier:** standard — script e documentazione con prova diretta contro il finto Strava.

**Action:**
- `scripts/strava-webhook.ps1` e `strava-webhook.sh`: creare, vedere ed eliminare la sottoscrizione (`POST/GET/DELETE https://www.strava.com/api/v3/push_subscriptions`; indirizzo di Strava configurabile per la prova contro il finto); leggono `client_id`/`client_secret`/`verify_token`/segreto del percorso da user-secrets o variabili d'ambiente, l'indirizzo pubblico da parametro o variabile; non stampano mai segreti; messaggi chiari quando manca un valore.
- `docs/getting-started.md`: sezione sul tunnel verso il gateway (porta 5080, non Vite), sui segreti nuovi (`Strava:Webhook:*`, `Identity:Client*` di ingestion), sulla creazione della sottoscrizione con gli script e sul limite di una sottoscrizione per app.
- `scripts/dev.ps1` e `dev.sh`: nessuna modifica attesa (nessun nuovo processo); verificare che i nuovi `appsettings` di sviluppo bastino.

**Test cycle:**
1. Prova diretta degli script contro il finto Strava (creazione, lista, eliminazione) e controllo che non stampino segreti.
2. Verifica che l'avvio con `dev.ps1`/`dev.sh` resti sano con la configurazione di sviluppo.

**Verification:**
- Run: prova degli script con il finto; `scripts/dev.ps1` e `-Stop -StopInfra`
- Expected: creazione/lista/eliminazione riuscite, quattro servizi `live`, arresto pulito.

**Done when:**
- Uno sviluppatore può creare e vedere la sottoscrizione con gli script e la guida spiega il tunnel e i segreti.

**Suggested commit:**
`docs(dev): aggiunge gli script della sottoscrizione Strava e la guida del tunnel`

### T14: integrazione: sincronizzazione Strava con i servizi veri

**Status:** pending
**Covers:** REQ-028; AC-001, AC-002, AC-003, AC-004, AC-005, AC-006, AC-007, AC-008, AC-009, AC-010, AC-011, AC-014, AC-018, AC-019; DEC-001…DEC-019
**Depends on:** T04, T06, T11, T12
**Tier:** strong — quattro servizi veri, coda, webhook pubblico, revoca, riavvio.

**Action:**
- `EndToEndSystem`: opzione `SystemOptions.StravaSync` che configura identity (finto Strava), il client `metrica-ingestion`, la configurazione del webhook (segreto, token di verifica, sottoscrizione), il gateway (rotta del webhook) e ingestion con `Sync:Enabled=true`; il webhook è raggiunto attraverso il gateway.
- Scenari (`Category=StravaSync`): AC-001 (30 attività con 5 oltre 12 mesi: 25 con stream e segmenti, stato `completed`); AC-002 (evento `create` via gateway: risposta entro 2 secondi, l'attività compare); AC-003 (`update`, ritorno al contenuto precedente A→B→A e messaggio più vecchio dopo); AC-004 (`delete`, ripetuto e prima della create); AC-005 (sfida attraverso il gateway senza sessione né CSRF e POST `/api/*` senza intestazione ancora 403); AC-006 (id sbagliato, atleta non collegato, malformato, percorso errato, corpo grande, duplicato); AC-007 (rinnovo concorrente: un solo rinnovo; `reauth_required`); AC-008 (endpoint interno e `/connect/token` non raggiungibili dal gateway, token utente rifiutato); AC-009 (429 a metà e ripresa, priorità del webhook); AC-010 (riavvio di ingestion a metà); AC-011 (scollegamento e `authorized=false`: attività Strava cancellate anche con un backlog di import in corso, quelle da file restano, `identity` segna «da ricollegare»; ricollegamento con gli stessi dati: le attività tornano); AC-014 (file FIT/GPX e Strava insieme); AC-018 (casi anomali); AC-019 (stessa attività da file e da Strava: due righe con fonte distinta).
- Suite esistenti verdi.

**Test cycle:**
1. Scrivere gli scenari; `dotnet test tests/Metrica.IntegrationTests --filter Category=StravaSync`; atteso rosso.
2. Sistemare il cablaggio (un difetto in un servizio si corregge nel task che lo ha introdotto, con un test, o si dichiara se minimo e ovvio).
3. Rilanciare l'intera suite di integrazione.

**Verification:**
- Run: `dotnet test tests/Metrica.IntegrationTests`
- Expected: verde (63 esistenti più i nuovi), nessuna perdita nei log.

**Done when:**
- Gli AC lato servizi sono provati con i quattro servizi veri.

**Suggested commit:**
`test(integration): prova la sincronizzazione Strava con identity, ingestion, activities e gateway`

### T15: integrazione: privacy dei log e isolamento dei ruoli

**Status:** pending
**Covers:** REQ-004, REQ-025, REQ-026; AC-015, AC-016
**Depends on:** T14
**Tier:** standard — estensione di strumenti di prova esistenti.

**Action:**
- `PrivacyProbes`/`LogLeakLedger`: registrare i nuovi valori sensibili degli scenari (token Strava dei finti atleti, token di servizio, segreto del percorso, token di verifica, corpi dei webhook, nomi di attività e segmenti) e controllare i log dei quattro servizi dopo tutti gli scenari `StravaSync`; test del rilevatore per i nuovi pattern.
- `Category=Privacy` per i log dei client HTTP, del gateway sulla rotta del webhook e per le tracce (`url.path` mascherato).
- Test dei ruoli di database: `ingestion_svc` non legge `identity.*` né `activities.*` (e gli altri ruoli non leggono lo schema `ingestion`); controllo che le tre migrazioni della feature siano esattamente quelle approvate.

**Test cycle:**
1. Scrivere i test; atteso rosso dove il rilevatore non copre ancora i valori; poi verde.
2. `dotnet test tests/Metrica.IntegrationTests`.

**Verification:**
- Run: `dotnet test tests/Metrica.IntegrationTests; dotnet test src/services/ingestion/tests/Metrica.Ingestion.Tests`
- Expected: verde; il rilevatore segnala una perdita iniettata e poi rimossa.

**Done when:**
- AC-015 e AC-016 hanno una verifica eseguita.

**Suggested commit:**
`test(integration): estende il rilevatore di perdite e i test dei ruoli alla sincronizzazione Strava`

### T16: web: stato della sincronizzazione, segmenti e fonte

**Status:** pending
**Covers:** REQ-013, REQ-014, REQ-023, REQ-024; AC-012, AC-013, AC-019
**Depends on:** T06, T11, T12
**Tier:** standard — interfaccia su API già definite, con test e traduzioni.

**Action:**
- `pnpm -C src/web gen:api` per `ingestion`, `activities` e `identity` (servizi avviati); i tipi generati si committano.
- Profilo → Strava: stato della sincronizzazione (non avviata, in corso con avanzamento, completata con data e con il numero di errori, in pausa con data di ripresa, `revoked`/`reauth_required` → «Ricollega Strava», `missing-scope` con istruzioni), pulsante «Sincronizza ora» (disabilitato se in corso; gestisce 409 e 404), polling ragionevole mentre è in corso; usa `stravaStatus` di `/account/me`; testi it/en, nessun testo del server (solo codici `type`), 375 e 1280 px, `scrollWidth <= innerWidth`.
- Attività: la lista e il dettaglio mostrano la fonte (file/Strava); il dettaglio mostra i segmenti (nome, distanza, tempo, PR/KOM) con stato vuoto accessibile; filtro per fonte nella lista se economico.
- Test Vitest (stati, errori, accessibilità di base, nessun segreto) e Playwright con API intercettate.

**Test cycle:**
1. Scrivere i test; `pnpm -C src/web test`; atteso rosso.
2. Implementare.
3. `pnpm -C src/web lint; test; build; test:e2e`; atteso verde.

**Verification:**
- Run: `pnpm -C src/web lint; pnpm -C src/web test; pnpm -C src/web build; pnpm -C src/web test:e2e`
- Expected: verde, nessuno scorrimento orizzontale.

**Done when:**
- Il Profilo mostra lo stato e consente la risincronizzazione, e le attività mostrano fonte e segmenti.

**Suggested commit:**
`feat(web): mostra lo stato della sincronizzazione Strava, la fonte e i segmenti delle attività`

### T17: verifica finale, documentazione e prova con Strava vera

**Status:** pending
**Covers:** REQ-004, REQ-010, REQ-027, REQ-029; AC-017, AC-020
**Depends on:** T13, T14, T15, T16
**Tier:** standard — verifica complessiva e allineamento documentale.

**Action:**
- `ARCHITECTURE/adr/0010-sincronizzazione-strava.md` (Accettata: DEC-001…DEC-019, problemi incontrati, limiti: coda in tabella senza reinvio, limiti di richieste per applicazione, app non approvata = un solo atleta, cancellazione degli stream che visita tutti i chunk, emendamento a REQ-012 di `identity`, retention di `webhook_events` e inbox), `ARCHITECTURE/01-services`, `02-communication`, `03-data`, `05-infrastructure` (tunnel), `06-security` (canale interno, token in chiaro, rotta pubblica, difese del webhook, tracce), `07-integrations`, `docs/getting-started.md`, README di identity, gateway, ingestion e activities, `README.md` radice (stato, roadmap).
- Verifica completa (vedi *Final verification*), `coverage.md` (REQ/AC → verifica eseguita) e prova manuale con Strava vera (azione umana): collegamento, recupero storico, nuova attività, modifica e cancellazione, scollegamento; annotare il formato reale delle risposte, i limiti reali dichiarati nelle intestazioni, quanto dura il recupero e il comportamento reale di `before`/`page`.
- Annotare in `context.md` ogni deviazione e le azioni umane compiute.

**Verification:**
- Run: vedi *Final verification*.
- Expected: tutto verde, CI verde, prova manuale riuscita.

**Done when:**
- La documentazione descrive ciò che esiste e ogni `REQ-*` e `AC-*` ha una verifica eseguita.

**Suggested commit:**
`docs(architecture): documenta la sincronizzazione Strava`

## Final verification

1. `dotnet build Metrica.slnx -warnaserror`
2. `dotnet test Metrica.slnx` (comprese `Metrica.Identity.Tests`, `Metrica.Ingestion.Tests`, `Metrica.Activities.Tests`, `Metrica.Gateway.Tests` e `Metrica.IntegrationTests`).
3. `pnpm -C src/web install --frozen-lockfile; pnpm -C src/web lint; pnpm -C src/web test; pnpm -C src/web test:e2e; pnpm -C src/web build`
4. Con i servizi avviati da `scripts/dev.ps1`: `pnpm -C src/web gen:api; git diff --exit-code src/web/src/shared/api` (attenzione ai fine riga) e `E2E_REAL=1 pnpm -C src/web exec playwright test real-stack`.
5. Prova manuale con Strava vera: tunnel verso il gateway, `scripts/strava-webhook.*` per la sottoscrizione, collegamento, recupero storico, evento di creazione, modifica e cancellazione, scollegamento (azione umana).
6. Copertura: ogni `REQ-*` e `AC-*` ha un esito verificato; CI di GitHub Actions verde.

## Risks and rollback

- **Limiti di Strava per applicazione:** il recupero storico è lento (2-3 richieste per attività) e condiviso tra gli utenti; i valori reali vanno confermati (T17). Mitigazione: limitatore da intestazioni, priorità al webhook.
- **Formato delle risposte di Strava e dei segmenti non verificato con l'app vera** (finora solo documentazione e finto): `before`/`page`, campi dei segmenti e assenza di un «ultimo aggiornamento» (DEC-017) vanno confermati in T17; la prova può richiedere aggiustamenti del mapper.
- **Token in chiaro sul canale interno (DEC-002):** canale solo loopback/rete interna, client autenticato, niente log; è una deroga consapevole a REQ-012 di `identity`.
- **Rotta pubblica del webhook:** segreto nel percorso, nessuna firma dei POST: la protezione è la non-fiducia nel corpo; verificare che il segreto non finisca in log, tracce, proxy o tunnel; una partizione del limite di frequenza può essere saturata da un singolo indirizzo (limite noto).
- **Cancellazione per fonte su ipertabella senza chiave primaria:** visita tutti i chunk dell'utente; accettabile per l'uso previsto, da rivalutare con molti dati.
- **Tre migrazioni:** ognuna con approvazione e `Down`; il rollback è `dotnet ef migrations remove` solo su richiesta e prima di applicazioni in ambienti condivisi; i volumi locali si ricreano.
- **Portata:** 17 task, 13 `strong` con revisione indipendente per task; si può rallentare fermandosi dopo T06 (activities pronta), dopo T12 (webhook completo) o dopo T14 (backend provato) per rivalutare.
- **Rollback generale:** il lavoro è su `feature/strava-sync`; tornare a `master` annulla tutto senza effetti sull'infrastruttura.

## Review record

- 2026-11-30 — primo passaggio del revisore indipendente: **Issues found** (11 bloccanti): rotta del webhook respinta con 401 da `CredentialBoundary`; finto Strava senza rinnovo e troppo tardi; collisione dell'id deterministico con la chiave primaria dell'outbox; sorgente di `SourceUpdatedAt` e base dei tempi della lapide; `sync_jobs.user_id` non nullabile; semantica di `completed`/`paused`; ordine di collegamento e revoca; revoca da webhook senza effetto in `identity`; T08/T09/T10 troppo grandi; `client_credentials` raggiungibile dal gateway; blocco di `/internal` da definire sul percorso normalizzato. Accolti e corretti: DEC-016…DEC-019, modifica di DEC-009, T02 estende il finto Strava, T03 con `deauthorized`, T04 con `CredentialBoundary`/blocco/mascheramento delle tracce, T08–T12 divisi, osservazioni non bloccanti recepite (wiring di OpenIddict, `X-Forwarded-Proto`, `UserSecretsId`, finto identity, nomi dei durevoli, validazione e troncamento, dedup solo per `queued`, `Sync:Enabled`, cursore con `page`).
- 2026-11-30 — seconda passata (stesso revisore indipendente): **Issues found** (4 bloccanti): l'id dipendente solo dal contenuto perdeva A→B→A e il ricollegamento dopo la revoca; corsa tra la purga e un backlog di `ActivityImported`; asserzioni esistenti rotte da T03/T04 non dichiarate (`ManualOidc`, `OidcFlowTests`); transizione a `completed` e `failed_count` senza proprietario. Accolti e corretti: DEC-017 riscritta (istante di recupero come versione, id per revisione, `strava_activity_state`, `ForRevocation`), marcatore `activity_source_revocations` (DEC-014, T05), `sync_id` e hook `IJobLifecycle` (DEC-018, T07/T10), adeguamento esplicito delle asserzioni e verifica di integrazione in T03/T04, osservazioni non bloccanti recepite.
- 2026-11-30 — terza passata mirata: **Issues found** (2 bloccanti dichiarativi): asserzioni esistenti rotte non elencate (`OidcConfigurationTests`, `HostTests`, `SchemaTests` di identity/activities/ingestion, `HostBehaviorTests`, segreto del client `metrica-ingestion` in `EndToEndSystem`) e purga per fonte non commutativa con un import più recente. Accolti e corretti: client `metrica-ingestion` registrato solo se il segreto è configurato, asserzioni elencate in T02/T03/T05/T07, purga limitata a `source_updated_at` ≤ `revoked_at` con test dell'ordine inverso, `JobResult`/`JobFinish` e hook solo alla chiusura definitiva, `occurredAt` di `ForDeletion` nel payload del lavoro, controllo del `sync_id` in T09, `completed` che conta ogni lavoro. Resta come residuo dichiarato lo stato per attività non riallineato se un evento pubblicato è scartato in `activities`.
