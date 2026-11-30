---
schema_version: 1
status: ready
tracking_ref: null
updated_at: 2026-11-21
---

# Implementation Plan: Identity: registrazione, login e token al posto dell'identità di sviluppo fissa

## Goal

Un utente si registra e accede dal web (email e password o Strava); il gateway tiene la sessione e passa ai servizi un token firmato da `identity`; `ingestion` e `activities` lo validano da sé e ogni utente vede solo i propri dati. L'utente fisso resta solo se `Dev:UserId` è configurato esplicitamente.

## Global constraints

- Decisioni vincolanti: `decisions.md` (DEC-001…DEC-019). Sistema esistente: `baseline.md`.
- `commit_policy: manual`: nessun commit automatico, ogni task chiude con una proposta di commit. `migrations: approval`: l'utente ha dato in chat (2026-11-21) l'approvazione per la migrazione di `identity`; vale per le operazioni elencate in «Schema changes» di T04 e per le sole tabelle `oidc_*` generate da OpenIddict.EntityFrameworkCore 7.9.0 (elenco riportato in `context.md` prima di applicare); ogni operazione in più blocca il task. Nessuna migrazione applicata a mano.
- `dotnet build Metrica.slnx -warnaserror` a 0 warning; SDK 11.0.100, target `net10.0`; versioni centralizzate in `Directory.Packages.props`, verificate su NuGet il 2026-11-21: `OpenIddict.AspNetCore` e `OpenIddict.EntityFrameworkCore` 7.9.0; `Microsoft.AspNetCore.Identity.EntityFrameworkCore`, `Microsoft.AspNetCore.Authentication.JwtBearer`, `Microsoft.AspNetCore.Authentication.OpenIdConnect` 10.0.15; per i test `Microsoft.IdentityModel.Tokens` e `System.IdentityModel.Tokens.Jwt` (o `Microsoft.IdentityModel.JsonWebTokens`) alla versione richiesta da JwtBearer 10.0.15.
- Nessun segreto nel repository: chiavi di firma e di cifratura, client secret di Strava; il secret del client `metrica-gateway` ha un valore di sola sviluppo `dev_only_gateway_secret` negli `appsettings.Development.json` (come le password `dev_only_*` del database).
- Nei log mai password, token (nostri e Strava), codici, `state`, secret né email; nessun `EnableSensitiveDataLogging`.
- Interfaccia e documentazione in italiano; web usabile a 375 px e a 1280 px; origine pubblica unica (nessun CORS).
- Stati HTTP e codici di errore degli endpoint di `identity` (`ProblemDetails`, `type` `urn:metrica:problem:<codice>`): 400 `invalid-email`, `invalid-display-name`, `weak-password`, `invalid-credentials`, `current-password-wrong`, `invalid-return-url`, `malformed-request`; 401 `unauthenticated` (nessuna sessione di `identity`); 404 `strava-unavailable`; 409 `email-in-use`, `already-has-password`, `strava-already-linked`, `strava-last-login`; 429 `rate-limited`. `invalid-credentials` non è 401 di proposito: il web non lo confonde con una sessione scaduta.
- Il web gestisce il 401 che riporta all'accesso solo per `/api/activities`, `/api/ingestion` e `GET /api/bff/session`; il 401 `unauthenticated` degli endpoint di `identity` lo gestisce ogni pagina.
- Azioni umane: registrare l'app Strava (fatta) e fornire client id/secret come segreti locali (`dotnet user-secrets` per `Metrica.Identity`); provare l'accesso con Strava vera (T15).
- Intervallo dichiarato: dopo T09 la suite `tests/Metrica.IntegrationTests` è rossa negli scenari che passano dal gateway (serve la sessione) fino alla fine di T10; i commit di T09 e T10 vanno fatti uno dopo l'altro e integrati insieme.

## Requirements coverage

| Requirement | Acceptance | Tasks | Verification |
|---|---|---|---|
| REQ-001 | AC-015 | T04, T14 | `dotnet test src/services/identity/tests/Metrica.Identity.Tests --filter Category=Host` |
| REQ-002, REQ-003, REQ-004 | AC-001, AC-002 | T05 | `--filter Category=Accounts` |
| REQ-005 | AC-011 | T05, T08, T13 | test dell'uscita in `Accounts` e `Bff`; Vitest; integrazione T10 |
| REQ-006 | AC-010 | T05, T06, T13 | `--filter "Category=Accounts\|Category=Oidc"`; integrazione T10 |
| REQ-007, REQ-008 | AC-001 | T05, T13 | `--filter Category=Accounts`; Vitest del profilo |
| REQ-009, REQ-010, REQ-011 | AC-008, AC-009 | T07, T11 | `--filter Category=Strava`; integrazione T11 |
| REQ-012 | AC-008 | T04, T07, T11 | test di `TokenProtector`; controllo sul database |
| REQ-013 | AC-015 | T07, T14 | `--filter Category=Strava`; prova da zero in T15 |
| REQ-014 | AC-005, AC-010 | T06, T10 | `--filter Category=Oidc` |
| REQ-015 | AC-006, AC-012 | T02, T03, T10 | `--filter Category=Auth` in tre progetti; T10 |
| REQ-016 | AC-012 | T02, T03, T14 | `--filter Category=Auth`; `ConfigurationFileTests` |
| REQ-017 | AC-015 | T06, T14 | `--filter Category=Oidc`; file di chiavi fuori dal repository |
| REQ-018, REQ-019 | AC-003, AC-011 | T08, T10 | `dotnet test src/services/gateway/tests/Metrica.Gateway.Tests --filter Category=Bff`; T10 |
| REQ-020 | AC-003, AC-005 | T08, T09, T10 | `--filter Category=Bff`; T10 |
| REQ-021 | AC-007 | T09, T10, T12 | `--filter Category=Csrf`; Vitest del client; T10 |
| REQ-022 | AC-001, AC-002, AC-009, AC-010 | T13 | `pnpm -C src/web test` e `test:e2e` a 375 e 1280 px |
| REQ-023 | AC-003 | T12, T13 | `pnpm -C src/web test` (guardia in T12; ritorno alla pagina richiesta in T13) |
| REQ-024 | AC-013 | T01, T05, T07, T11 | test dei contratti; eventi in `Accounts` e `Strava`; sonda NATS in T11 |
| REQ-025 | AC-002 | T05, T10 | `--filter Category=RateLimit`; scenario con limite basso in T10 |
| REQ-026 | AC-014 | T05, T07, T08, T11 | rilevatore di segreti in ogni suite; T11 su tutti gli scenari |
| REQ-027 | AC-002 | T05, T07 | test dei `ProblemDetails` |
| REQ-028 | AC-015 | T04 | `SchemaTests` e confronto con «Schema changes» |
| REQ-029 | AC-015 | T14, T15 | prova di `scripts/dev.ps1` e `dev.sh`; guida |
| REQ-030 | AC-004, AC-005, AC-006, AC-007, AC-008, AC-009, AC-013, AC-014 | T10, T11 | `dotnet test tests/Metrica.IntegrationTests` |
| REQ-031 | AC-016 | T15 | revisione dei documenti; CI verde |
| (tutti) | AC-001, AC-003 | T15 | `real-stack` con registrazione e accesso veri |
| (tutti) | AC-016 | T15 | build, test .NET, test web, CI |

## Technical decisions

Registrate in `decisions.md`; i task citano i `DEC-*` da cui dipendono.

## Implementation structure

### Files
- Create: `src/shared/contracts/Metrica.Contracts/IdentityEvents.cs`, `ApiAudiences.cs` (T01)
- Create: `src/shared/ServiceDefaults/Metrica.ServiceDefaults/ServiceAuthenticationExtensions.cs`, `AuthOptions.cs`, `JwksConfigurationManager.cs` (T02); Create: `tests/Metrica.TestInfrastructure/TestTokenIssuer.cs` (T02)
- Modify: `Program.cs` e `appsettings.Development.json` di ingestion e activities, relativi test e `tests/Metrica.IntegrationTests/Scenarios/HostingTests.cs` (T03)
- Create: `src/services/identity/src/Metrica.Identity/**`, `src/services/identity/tests/Metrica.Identity.Tests/**`; Modify: `Metrica.slnx`, `Directory.Packages.props` (T04–T07)
- Modify: `src/services/gateway/src/Metrica.Gateway/**` (+ nuovo `appsettings.Development.json`), `src/services/gateway/tests/Metrica.Gateway.Tests/**` (T08, T09)
- Modify: `tests/Metrica.IntegrationTests/**` (T10, T11)
- Create/Modify: `src/web/src/**`, `src/web/tests/e2e/**` (T12, T13, T15)
- Modify: `scripts/dev.ps1`, `scripts/dev.sh`, `docs/getting-started.md`, README di ingestion e activities per `Dev:UserId` (T14)
- Modify: `ARCHITECTURE/**`, `src/services/*/README.md`, `README.md`; Create: `ARCHITECTURE/adr/0009-autenticazione-identity-openiddict.md` (T15)

### Interfaces
- Existing: `ClaimsPrincipalExtensions.GetUserId()` (claim `sub`, UUID); `EventEnvelope<T>`; `IOutbox.Add(...)`; `AddOutbox<TDbContext>()`, `AddOutboxRelay<TDbContext>()`; `ServiceHost<TProgram>` e `ServiceConfiguration.Load` dei test di integrazione; `FreePortAllocator` di `TestInfrastructure`.
- Produced:
  - `Metrica.Contracts`: `record UserRegistered(string Method)`, `record ConnectionLinked(string Provider)`, `record ConnectionRevoked(string Provider)`; `EventNames.UserRegistered|ConnectionLinked|ConnectionRevoked` e `...Subject` (`identity.user.registered`, `identity.connection.linked`, `identity.connection.revoked`); `ApiAudiences.Ingestion = "metrica-ingestion"`, `ApiAudiences.Activities = "metrica-activities"`.
  - `ServiceDefaults`: `IHostApplicationBuilder.AddServiceAuthentication(string audience)`; `AuthOptions` (sezione `Auth`: `Issuer`, `BackchannelAddress`, `ClockSkewSeconds` predefinito 30); `JwksConfigurationManager`.
  - `TestInfrastructure`: `TestTokenIssuer` (`Create(Guid userId, string audience, TimeSpan? lifetime, ...)`, token difettosi, `JwksJson`, `PrivateKeyPem` e costruttore da PEM per usare una chiave scelta dal test, server JWKS in processo).
  - `Metrica.Identity` (radice del servizio): `POST /account/register`, `POST /account/login`, `POST /account/logout`, `GET /account/me`, `PUT /account/profile`, `POST /account/password`, `POST /account/credentials`, `GET /external/providers`, `GET /external/strava/start?returnUrl=`, `GET /external/strava/link?returnUrl=`, `GET /external/strava/callback`, `DELETE /external/strava`, `GET|POST /connect/authorize`, `POST /connect/token`, `POST /connect/revocation`, `GET|POST /connect/logout`, `GET /.well-known/openid-configuration`, `GET /.well-known/jwks`; `ITokenRevocation { Task RevokeAllAsync(Guid userId, CancellationToken ct); }`; cookie `metrica.identity` e `metrica.external`.
  - Gateway: `GET /api/bff/login?next=`, `GET /api/bff/signin-oidc`, `POST /api/bff/logout`, `GET /api/bff/session` → `{ userId, displayName }` o 401; cookie `metrica.session`; intestazione `X-Metrica-Csrf: 1` sui metodi non sicuri verso `/api/*`; `ISessionTokenProvider { Task<string?> GetAccessTokenAsync(HttpContext, CancellationToken) }`.
- Configurazione: `Auth:{Issuer,BackchannelAddress,ClockSkewSeconds}` (ingestion, activities, gateway, identity usa `Auth:Issuer`); `Bff:{PublicOrigin,ClientId,ClientSecret,Session:{AbsoluteDays,RefreshLeadSeconds,MaxSessions}}` (gateway); `Identity:{TrustedProxies,TokenEncryption,SigningKeyPem,EncryptionKeyPem,Gateway:{ClientSecret,RedirectUris,PostLogoutRedirectUris},Tokens:{AccessTokenSeconds (minimo 1),RefreshTokenDays,ReuseLeewaySeconds},RateLimit:PermitPerMinute,Lockout:{MaxFailedAttempts,Minutes}}`; `Strava:{ClientId,ClientSecret,AuthorizationEndpoint,TokenEndpoint}`.

## Tasks

### T01: Contratti degli eventi di identity e audience delle API

**Status:** pending
**Covers:** REQ-024; DEC-014
**Depends on:** none
**Tier:** strong — contratto condiviso tra servizi (eventi e audience), come `Metrica.Contracts` della feature precedente.

**Action:**
- `IdentityEvents.cs` con `UserRegistered(string Method)`, `ConnectionLinked(string Provider)`, `ConnectionRevoked(string Provider)` e costanti `RegistrationMethods` (`password`, `strava`) e `ConnectionProviders` (`strava`).
- Nomi e subject in `EventNames` (DEC-014), dentro il prefisso riservato `identity.>`.
- `ApiAudiences` con le due audience.
- Test in `Metrica.Contracts.Tests`: serializzazione con `ContractJson.Options` (camelCase, nessun campo in più), subject validi per `IOutbox` e dentro `EventsStreamSubjects`, audience costanti.

**Test cycle:**
1. Scrivere i test; `dotnet test src/shared/contracts/tests/Metrica.Contracts.Tests`; atteso: non compila.
2. Implementare; stesso comando; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/shared/contracts/tests/Metrica.Contracts.Tests`
- Expected: 0 warning, test verdi.

**Done when:**
- Eventi, subject e audience esistono e i test li fissano.

**Suggested commit:**
`feat(contracts): aggiunge gli eventi di identity e le audience delle API`

### T02: Autenticazione JWT comune in `ServiceDefaults` e token di prova

**Status:** pending
**Covers:** REQ-015, REQ-016; AC-006, AC-012; DEC-006, DEC-007, DEC-008
**Depends on:** none
**Tier:** strong — confine di sicurezza (validazione dei token), gestione delle chiavi e dell'ambiente.

**Action:**
- Pacchetto `Microsoft.AspNetCore.Authentication.JwtBearer` in `Directory.Packages.props` e in `Metrica.ServiceDefaults`; per `Metrica.TestInfrastructure`: `FrameworkReference Microsoft.AspNetCore.App` (server JWKS di prova) e i pacchetti `Microsoft.IdentityModel`/`System.IdentityModel.Tokens.Jwt` per firmare i token.
- `AuthOptions` (sezione `Auth`, chiavi sconosciute rifiutate): `Issuer` (URI assoluto), `BackchannelAddress` (URI assoluto http/https), `ClockSkewSeconds` (0–120, predefinito 30). Convalidate all'avvio quando usate.
- `JwksConfigurationManager : IConfigurationManager<OpenIdConnectConfiguration>`: scarica `<BackchannelAddress>/.well-known/jwks`, costruisce una configurazione con `Issuer` fisso e le chiavi; cache di 5 minuti; ricarica **una** volta alla comparsa di un `kid` sconosciuto con almeno 30 s tra due ricariche (la richiesta che ha portato un `kid` sconosciuto può dare 401, quelle successive riescono); se il download fallisce usa le chiavi in cache, senza chiavi → 401, mai accesso. Il timeout del download è breve (5 s) e non registra l'URL con eventuali credenziali.
- `AddServiceAuthentication(this IHostApplicationBuilder builder, string audience)` secondo DEC-008: in Development con `Dev:UserId` valido → schema `DevelopmentIdentity` (invariato); altrimenti, con `Auth` valida → JwtBearer (`MapInboundClaims=false`, `ValidAlgorithms=[RS256]`, `ValidIssuer`, `ValidAudience=audience`, `ClockSkew` da `AuthOptions`, `RequireExpirationTime`, `RequireSignedTokens`, `ValidTypes=["at+jwt"]`; l'indirizzo `Auth:BackchannelAddress` fuori da Development deve essere https o loopback, DEC-020); fuori da Development senza `Auth` → `Deny`; in Development senza `Dev:UserId` e senza `Auth` → `InvalidOperationException` con messaggio che nomina le due chiavi. `AddDevelopmentIdentity` resta fino a T03.
- `ServiceDefaultsExtensions.AddLogging`: aggiungere filtri di codice a Warning per `OpenIddict`, `Microsoft.AspNetCore.Authentication` e `Microsoft.IdentityModel` (a Information/Debug registrano richieste con `state`, `code` e frammenti di token; REQ-026), con un test in `LogPrivacyTests` che verifica che le categorie siano filtrate anche con `LogLevel.Trace` di configurazione.
- `Metrica.TestInfrastructure/TestTokenIssuer`: chiave RSA effimera (o fornita come PEM dal test, con `PrivateKeyPem` per passarla a identity); `Create(...)` per token validi o difettosi (scaduto, issuer o audience errati, firma di un'altra chiave, `alg: none`, `sub` non UUID, `sub` duplicato); `JwksJson`; server HTTP in processo che serve `/.well-known/jwks` con contatore delle richieste e cambio di chiave.
- Test in `Metrica.ServiceDefaults.Tests` (`Category=Auth`): token valido → `GetUserId()` = `sub`; ogni token difettoso → 401; assente → 401; rotazione (nuovo `kid` → una sola ricarica, la prima richiesta può dare 401, la seconda riesce); JWKS non raggiungibile con cache → continua, senza cache → 401; `Dev:UserId` in Development → utente fisso; fuori da Development con `Dev:UserId` configurato → **ignorato** (401 senza token); fuori da Development senza `Auth` → 401 sempre; Development senza `Dev:UserId` né `Auth` → avvio fallito con messaggio; scadenza di 1 s con `ClockSkewSeconds=0` → 401 dopo 2 s; nessun valore del token nei log.

**Test cycle:**
1. Scrivere `TestTokenIssuer` e i test; `dotnet test src/shared/ServiceDefaults/tests/Metrica.ServiceDefaults.Tests --filter Category=Auth`; atteso: non compila.
2. Implementare opzioni, gestore delle chiavi, estensione.
3. Rilanciare; atteso verde.
4. Mutazioni a mano: togliere `ValidAudience`, `ValidAlgorithms`, la verifica della firma, l'ignorare `Dev:UserId` fuori da Development; ciascuna fa fallire almeno un test.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/shared/ServiceDefaults/tests/Metrica.ServiceDefaults.Tests`
- Expected: 0 warning; suite verde (comprese le esistenti).

**Done when:**
- `AddServiceAuthentication` è usabile e tutti i casi di AC-006 e AC-012 sono provati a livello di libreria.

**Suggested commit:**
`feat(servicedefaults): aggiunge la validazione dei token JWT con identità fissa solo esplicita`

### T03: `ingestion` e `activities` validano i token

**Status:** pending
**Covers:** REQ-015, REQ-016; AC-006, AC-012; DEC-007, DEC-008
**Depends on:** T01, T02
**Tier:** strong — confine di sicurezza dei due servizi esistenti e configurazione di ambiente.

**Action:**
- `Program.cs` di ingestion e activities: sostituire `AddDevelopmentIdentity()` con `AddServiceAuthentication(ApiAudiences.Ingestion)` e `AddServiceAuthentication(ApiAudiences.Activities)`.
- `appsettings.Development.json` dei due servizi: togliere `Dev:UserId`; aggiungere `Auth:Issuer` = `http://localhost:5173/api/identity` e `Auth:BackchannelAddress` = `http://127.0.0.1:5083`.
- Rimuovere `AddDevelopmentIdentity` da `ServiceDefaults` (adeguare `DevelopmentIdentityTests` e `TestApp`), tenendo `DevelopmentIdentityHandler` e `DenyAuthenticationHandler`.
- Adeguare test e host di test: dove si contava su `Dev:UserId` dell'appsettings lo si imposta con `UseSetting` (`IngestionHost`, `ActivitiesHost`, `ConfigurationFileTests`: l'asserzione diventa «`Dev:UserId` assente, `Auth` presente e coerente tra i servizi»). In `tests/Metrica.IntegrationTests`: `HostingTests` (legge `Dev:UserId` dai file reali), `ServiceHost` e `EndToEndSystem` impostano `Dev:UserId` per scenario con `UseSetting`; `RealAppSettings_AreAlignedAcrossServices` verifica `Auth:Issuer` e `Auth:BackchannelAddress` uguali tra ingestion, activities (e più avanti gateway e identity).
- Nuovi test (`Category=Auth`) in entrambi i progetti: con `TestTokenIssuer` e senza `Dev:UserId`: token valido → utente giusto (isolamento tra due token); scaduto, firma errata, audience errata (anche quella dell'altro servizio), issuer errato, `alg: none`, assente → 401 anche con `X-User-Id`/`userId` presenti; con `Dev:UserId` → utente fisso come oggi; in Production senza `Auth` → 401.

**Test cycle:**
1. Scrivere i test `Auth`; `--filter Category=Auth`; atteso rosso (il servizio usa ancora l'identità fissa).
2. Cambiare `Program.cs`, appsettings, rimozione, test esistenti e integrazione.
3. Lanciare le suite dei due servizi, di `ServiceDefaults` e di integrazione; atteso verde.
4. Mutazione: audience sbagliata accettata → un test rosso.

**Verification:**
- Run: `dotnet test src/services/ingestion/tests/Metrica.Ingestion.Tests; dotnet test src/services/activities/tests/Metrica.Activities.Tests; dotnet test src/shared/ServiceDefaults/tests/Metrica.ServiceDefaults.Tests; dotnet test tests/Metrica.IntegrationTests`
- Expected: tutto verde (suite esistenti adeguate, più i nuovi test).

**Done when:**
- Senza `Dev:UserId` i due servizi accettano solo token validi del proprio audience; con `Dev:UserId` si comportano come prima; l'integrazione resta verde.

**Suggested commit:**
`feat(auth): ingestion e activities validano i token JWT`

### T04: Servizio `identity`: host, modello dati, migrazione, cifratura dei token

**Status:** pending
**Covers:** REQ-001, REQ-012, REQ-028; AC-015; DEC-001, DEC-004, DEC-013, DEC-015, DEC-017
**Depends on:** T01
**Tier:** strong — nuovo servizio, migrazione di schema, cifratura e confine di fiducia sugli IP.

**Action:**
- Progetti `Metrica.Identity` (`Microsoft.NET.Sdk.Web`, `net10.0`, `UserSecretsId`) e `Metrica.Identity.Tests`, aggiunti a `Metrica.slnx` a mano nelle cartelle logiche piatte; pacchetti: `Microsoft.AspNetCore.Identity.EntityFrameworkCore`, `OpenIddict.AspNetCore`, `OpenIddict.EntityFrameworkCore`; riferimenti a `Metrica.ServiceDefaults`, `Metrica.Messaging`, `Metrica.Contracts`.
- Host come ingestion: content root = cartella dell'assembly, Kestrel solo su `127.0.0.1:5083`, `AddServiceDefaults`, `AddNatsMessaging`, `AddOutbox<IdentityDbContext>`, `AddOutboxRelay<IdentityDbContext>`, `/health/ready` con solo il database, OpenAPI e migrazioni all'avvio solo in Development, `public partial class Program`. `UseForwardedHeaders` con `XForwardedFor` e `XForwardedProto`, `KnownProxies` da `Identity:TrustedProxies` (predefinito `127.0.0.1`, `::1`) e `KnownNetworks` svuotato (DEC-015).
- `AppUser : IdentityUser<Guid>` con `DisplayName` (1–60) e `CreatedAt`; `user_name` = id utente "D" (DEC-013); `IdentityDbContext : IdentityUserContext<AppUser, Guid>` con schema `identity`, `snake_case`, `ToTable` espliciti (`users`, `user_claims`, `user_logins`, `user_tokens`, `oidc_applications`, `oidc_authorizations`, `oidc_scopes`, `oidc_tokens`, `strava_connections`, `outbox`), `UseOpenIddict<Guid>()`, `ApplyOutbox`, `StravaConnection`, `IDesignTimeDbContextFactory`, cronologia delle migrazioni nello schema.
- `TokenProtector` (DEC-004): `Protect(string plaintext, string context)` → `(byte[] ciphertext, string keyId)` e `Unprotect(byte[] ciphertext, string keyId, string context)`; AES-256-GCM, nonce da 12 byte, dati associati = contesto; opzioni `Identity:TokenEncryption` validate all'avvio (almeno una chiave da 32 byte in base64, `CurrentKeyId` presente); in Development chiave generata una volta nella cartella fuori dal repository di DEC-004 (`DevelopmentKeyStore`, usato anche da T06); nei test chiave effimera.
- Classe unica di opzioni `Identity` (chiavi sconosciute rifiutate, valori validati all'avvio) con sotto-oggetti per le soglie di DEC-010.
- Migrazione `InitialIdentitySchema` (gate di approvazione, vedi «Schema changes»).
- Test: `SchemaTests` (tabelle, colonne, indici, chiave estera, ruolo `identity_svc` senza accesso agli schemi altrui, `42501` verso `ingestion`), `TokenProtectorTests` (cifratura/decifratura, due cifrature dello stesso testo diverse, manomissione di un byte → errore, contesto diverso → errore, chiave sconosciuta → errore, nessun testo in chiaro nell'errore), `HostTests` (`Category=Host`: ascolto solo su `127.0.0.1:5083` anche con `ASPNETCORE_URLS` ostile, `live`/`ready`, configurazione errata → avvio fallito, un `X-Forwarded-For` da un mittente non fidato (con `TrustedProxies` impostato a un indirizzo diverso da loopback) è ignorato).

**Test cycle:**
1. Scrivere `TokenProtectorTests` e `HostTests`; `dotnet test src/services/identity/tests/Metrica.Identity.Tests`; atteso: non compila.
2. Implementare progetto, contesto e protettore; generare la migrazione (`dotnet tool run dotnet-ef migrations add InitialIdentitySchema ...`), ricavarne l'elenco completo delle operazioni delle tabelle `oidc_*` e riportarlo in `context.md`; confrontare tutto con «Schema changes».
3. Rilanciare; atteso verde.
4. `dotnet tool run dotnet-ef migrations has-pending-model-changes ...` → nessuna modifica.

**Schema changes:**
- Migrazione `InitialIdentitySchema` (schema `identity`): `EnsureSchema identity`; `CreateTable users` (`id uuid` PK, `user_name`, `normalized_user_name`, `email` nullable, `normalized_email` nullable, `email_confirmed`, `password_hash` nullable, `security_stamp`, `concurrency_stamp`, `phone_number`, `phone_number_confirmed`, `two_factor_enabled`, `lockout_end`, `lockout_enabled`, `access_failed_count`, `display_name` text non nullo, `created_at timestamptz`); indice univoco su `normalized_user_name` e indice univoco su `normalized_email` (più valori nulli ammessi); `CreateTable user_claims` (PK `id`, FK `user_id` → `users` ON DELETE CASCADE, indice su `user_id`); `CreateTable user_logins` (PK composta `login_provider`+`provider_key`, FK `user_id` → `users` CASCADE, indice su `user_id`); `CreateTable user_tokens` (PK composta `user_id`,`login_provider`,`name`, FK → `users` CASCADE); `CreateTable oidc_applications`, `oidc_authorizations`, `oidc_scopes`, `oidc_tokens`: esattamente le colonne, le chiavi estere e gli indici che genera `OpenIddict.EntityFrameworkCore` 7.9.0 con chiave `Guid`, senza colonne personalizzate (l'elenco completo, con ON DELETE, si riporta in `context.md` dalla migrazione generata e si mostra all'utente prima di applicare); `CreateTable strava_connections` (`user_id uuid` PK e FK → `users` CASCADE, `athlete_id bigint` non nullo con indice univoco, `access_token_enc bytea`, `refresh_token_enc bytea`, `key_id text`, `expires_at timestamptz`, `scope text`, `linked_at timestamptz`); `CreateTable outbox` (8 colonne come in ingestion) con indice parziale `ix_outbox_unpublished`. Nessun DROP, RENAME o passo sui dati. `Down`: `DropTable` di ciascuna tabella nell'ordine delle dipendenze.
- Controllo: la migrazione generata si confronta operazione per operazione con questo elenco e con quello di `oidc_*` riportato in `context.md`; ogni operazione non elencata blocca il task. Nessuna applicazione manuale: solo all'avvio in Development e nei test.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/identity/tests/Metrica.Identity.Tests`
- Expected: 0 warning; test verdi; migrazione = elenco.

**Done when:**
- `identity` si avvia in Development su `127.0.0.1:5083`, applica la migrazione, risponde `live`/`ready` e il protettore dei token è provato.

**Suggested commit:**
`feat(identity): aggiunge il servizio con modello dati, migrazione e cifratura dei token`

### T05: API degli account: registrazione, accesso, profilo, password

**Status:** pending
**Covers:** REQ-002, REQ-003, REQ-004, REQ-005, REQ-006, REQ-007, REQ-008, REQ-024, REQ-025, REQ-026, REQ-027; AC-001, AC-002, AC-010, AC-013; DEC-003, DEC-010, DEC-013, DEC-014, DEC-015, DEC-018
**Depends on:** T04
**Tier:** strong — credenziali, blocco dei tentativi, limitazione, enumerazione degli account e privacy.

**Action:**
- ASP.NET Core Identity: `AddIdentityCore<AppUser>` con password 12–128 senza regole di composizione (`RequiredLength=12`, tutti i `Require*` falsi, lunghezza massima 128 controllata prima dell'hash), **`RequireUniqueEmail=false`** con unicità garantita da controllo applicativo e dall'indice (DEC-013), `UserName` = id utente, `MaxFailedAccessAttempts`/blocco da `Identity:Lockout` (5 e 15 minuti), hasher predefinito; cookie di `identity` `metrica.identity` (`SameSite=Lax`, `HttpOnly`, scorrevole 14 giorni, `Secure` secondo la richiesta); nessun invio di email.
- `ITokenRevocation` (`RevokeAllAsync(Guid userId, ct)`) con implementazione vuota registrata di default (la reale arriva in T06).
- Endpoint minimali (percorsi in «Interfaces»): `register` (email, password, nome → crea utente, accede, pubblica `UserRegistered(password)` con l'outbox nella stessa transazione); `login` (stesso errore per email sconosciuta e password errata, anche per account bloccato, nessun indizio sul blocco; per email sconosciuta si esegue un hash fittizio per livellare i tempi); `logout` (cancella solo il cookie, DEC-018); `me` (id, `displayName`, `email`, `hasPassword`, `stravaLinked`); `profile` (nome 1–60); `password` (richiede la password attuale, applica le regole, aggiorna lo `security_stamp` e chiama `RevokeAllAsync`); `credentials` (solo per account senza password: aggiunge email e password con le regole di registrazione).
- Stati e codici come nei vincoli globali; nessun testo che dica se l'email esiste durante l'accesso; l'email già in uso in registrazione è un errore esplicito (409).
- `AddRateLimiter` a finestra fissa **per IP e per endpoint** (limiti separati per `register` e per `login`), `Identity:RateLimit:PermitPerMinute` predefinito 10 (429 con `Retry-After`, `rate-limited`), partizione dall'IP dopo `UseForwardedHeaders`.
- Email normalizzata (taglio degli spazi, confronto senza maiuscole); nome con taglio degli spazi; registrazione concorrente con la stessa email → una sola riesce.
- OpenAPI di sviluppo con schemi e `operationId` stabili per il web (T12).
- Nessun log di password, email, `Authorization`; gli errori non riportano l'input.
- Test (`Category=Accounts` e `Category=RateLimit`, PostgreSQL vero): registrazione e primo accesso; email duplicata (anche con maiuscole diverse e spazi) e concorrente; password sotto 12, sopra 128 e esattamente 12/128; login con email sconosciuta e con password errata → risposte identiche (stato, corpo, intestazioni); 5 fallimenti → sesto con la password giusta rifiutato con la stessa risposta; sblocco dopo 15 minuti con `TimeProvider` finto; cambio password (attuale errata, nuova debole, riuscito → vecchia non funziona, nuova sì, `RevokeAllAsync` chiamato); `credentials` su account con password → 409; nome invalido; `UserRegistered` nell'outbox con solo i campi previsti e nessuna email; 11ª richiesta al minuto → 429, limiti separati per endpoint, IP diversi con `X-Forwarded-For` da proxy fidato non condividono il limite; cookie `metrica.identity` con `HttpOnly`/`SameSite=Lax` (e `Secure` se la richiesta è HTTPS); log catturati senza password né email né hash.

**Test cycle:**
1. Scrivere i test; `dotnet test src/services/identity/tests/Metrica.Identity.Tests --filter "Category=Accounts|Category=RateLimit"`; atteso rosso.
2. Implementare endpoint e configurazione.
3. Rilanciare; atteso verde; mutazioni: lockout disattivato, messaggi diversi per email sconosciuta, limite per IP tolto → test rossi.

**Verification:**
- Run: `dotnet test src/services/identity/tests/Metrica.Identity.Tests`
- Expected: tutto verde, build `-warnaserror` pulita.

**Done when:**
- Un utente si registra, accede, cambia nome e password e il servizio rispetta limiti, blocco e privacy.

**Suggested commit:**
`feat(identity): aggiunge registrazione, accesso, profilo e cambio password`

### T06: Server OpenIddict: codice con PKCE, refresh token e chiavi

**Status:** pending
**Covers:** REQ-005, REQ-006, REQ-014, REQ-017; AC-005, AC-010, AC-011; DEC-001, DEC-006, DEC-007, DEC-009, DEC-010, DEC-012, DEC-017, DEC-018
**Depends on:** T02, T05
**Tier:** strong — emissione dei token, chiavi, rotazione e revoca.

**Action:**
- OpenIddict server con `UseEntityFrameworkCore().UseDbContext<IdentityDbContext>()` e ASP.NET Core: endpoint `/connect/authorize`, `/connect/token`, `/connect/revocation`, `/connect/logout`, `/.well-known/openid-configuration`, `/.well-known/jwks`; flussi `AllowAuthorizationCodeFlow` (PKCE obbligatorio) e `AllowRefreshTokenFlow`; scope `openid`, `profile`, `offline_access`, `activities`, `ingestion` con risorse `ApiAudiences.Activities` e `ApiAudiences.Ingestion`; `DisableAccessTokenEncryption` (DEC-007); durate da `Identity:Tokens` (predefiniti 10 minuti e 14 giorni: l'access token breve serve ai test), rotazione dei refresh token con riuso rifiutato e tolleranza di riuso da `Identity:Tokens:ReuseLeewaySeconds` (30, esposta per i test); issuer da `Auth:Issuer`; `UseAspNetCore()` con passthrough di authorize e logout; nessun consenso; HTTP ammesso solo in Development.
- Chiavi (DEC-009): firma RSA 2048 da `Identity:SigningKeyPem` (Production: obbligatoria, avvio fallito se manca) o dal `DevelopmentKeyStore` di T04 (Development), chiave effimera nei test; cifratura per codici e token di riferimento da `Identity:EncryptionKeyPem` o dallo stesso archivio di sviluppo.
- Client `metrica-gateway` (riservato, secret da `Identity:Gateway:ClientSecret`; `dev_only_gateway_secret` in `appsettings.Development.json`), redirect URI e post-logout da `Identity:Gateway:RedirectUris` e `PostLogoutRedirectUris` (Development: `http://localhost:5173/api/bff/signin-oidc` e `http://localhost:5080/api/bff/signin-oidc`), registrazione idempotente all'avvio, permessi minimi.
- Endpoint di autorizzazione: senza cookie `metrica.identity` → redirect a `/accedi?returnUrl=<percorso>` dove il percorso è **solo la parte path** dell'issuer più `/connect/authorize` con la query originale (es. `/api/identity/connect/authorize?client_id=...`), mai un URL assoluto né esterno; con il cookie → rilascia il codice con `sub` (id utente "D"), `name` (nome visualizzato); id_token con `sub` e `name`, access token con `sub` e `name`; nessuna email.
- Endpoint token: scambio del codice e rinnovo; rifiuta il rinnovo per utente inesistente o bloccato e per token/autorizzazioni revocati, senza confrontare lo `security_stamp` (DEC-021). `ITokenRevocation` reale (registrata con `Replace` al posto di `NoOpTokenRevocation`, con un test che lo verifica): `RevokeAllAsync(userId)` revoca tutte le autorizzazioni e i token dell'utente; la revoca del singolo refresh token usa l'endpoint `/connect/revocation` chiamato dal gateway (DEC-018).
- Test (`Category=Oidc`, PostgreSQL vero, `HttpClient` con cookie e redirect manuali, `TimeProvider`/tolleranza configurabile): il `returnUrl` del redirect a `/accedi` inizia con `/api/identity/connect/authorize` ed è esattamente il formato che T13 accetta; flusso completo codice+PKCE (senza PKCE rifiutato; redirect URI non registrato rifiutato; `state` restituito); access token: `RS256`, `sub` UUID, `aud` con le due risorse, `exp` ≤ 15 minuti, nessuna email, non cifrato, con intestazione `typ` = `at+jwt` (verificata da un test), validabile con `AddServiceAuthentication` di T02 (stesso `JwksConfigurationManager`) e dal finto issuer di T02; rinnovo con rotazione (vecchio refresh respinto); riuso fuori dalla tolleranza → autorizzazione revocata e il nuovo refresh non funziona; cambio password → refresh non più utilizzabile; `POST /account/credentials` non invalida il refresh (DEC-021); revoca di un singolo refresh lascia valide le altre autorizzazioni; in Production senza chiavi l'avvio fallisce; i file delle chiavi di sviluppo stanno fuori dal repository (`RepositoryRoot`); log senza codici, token, secret.

**Test cycle:**
1. Scrivere i test `Oidc`; atteso rosso.
2. Configurare OpenIddict, il client, i gestori degli endpoint e `ITokenRevocation`.
3. Rilanciare tutta la suite di `identity`; atteso verde.
4. Mutazioni: PKCE non obbligatorio, rotazione disattivata, redirect URI non verificato → test rossi.

**Verification:**
- Run: `dotnet test src/services/identity/tests/Metrica.Identity.Tests`
- Expected: verde.

**Done when:**
- Il flusso codice+PKCE e il refresh con rotazione funzionano e i token emessi sono validabili dai servizi.

**Suggested commit:**
`feat(identity): aggiunge il server OpenIddict con codice, PKCE e rotazione dei refresh token`

### T07: Accesso con Strava, collegamento e token cifrati

**Status:** pending
**Covers:** REQ-009, REQ-010, REQ-011, REQ-012, REQ-013, REQ-024, REQ-026, REQ-027; AC-008, AC-009, AC-013; DEC-004, DEC-005, DEC-013, DEC-014, DEC-017
**Depends on:** T01, T05, T06
**Tier:** strong — OAuth con provider esterno, token sensibili, cifratura, account senza email.

**Action:**
- Opzioni `Strava` (validate: `ClientId`/`ClientSecret` assenti → funzione non disponibile e nessun errore; `AuthorizationEndpoint` e `TokenEndpoint` predefiniti sui valori di Strava, sostituibili per i test; `Scope` = `read,activity:read_all` come unica voce).
- `StravaOAuthHandler : OAuthHandler<OAuthOptions>` con `BuildRedirectUri` che usa `Auth:Issuer` (DEC-017); `AddOAuth<OAuthOptions, StravaOAuthHandler>("Strava", ...)` con `UsePkce=false` e `state` (DEC-005), `SaveTokens=false`, `CallbackPath` `/external/strava/callback`, cookie di correlazione `SameSite=Lax` e `SecurePolicy=SameAsRequest`, `SignInScheme` = cookie esterno `metrica.external` (10 minuti, `HttpOnly`, `SameSite=Lax`); `OnCreatingTicket` legge `athlete` (`id`, `firstname`, `lastname`) e i token (`access_token`, `refresh_token`, `expires_at`, `scope`) senza scriverli nei log.
- Endpoint: `GET /external/providers` → `{ strava: true|false }`; `GET /external/strava/start?returnUrl=` (accesso/registrazione) e `GET /external/strava/link?returnUrl=` (richiede sessione); `returnUrl` accettato solo se è un percorso locale che inizia con `/` e non con `//` o `/\` (altrimenti 400 `invalid-return-url`); callback: se l'atleta è già in `user_logins` → quell'utente (aggiorna i token cifrati); se non c'è e si è in modalità accesso → crea un utente senza email né password (`user_name` = id, nome = `firstname lastname` tagliato a 60, di ripiego `Atleta Strava`), aggiunge il login, salva i token cifrati con `TokenProtector` (contesto `strava:<userId>:access|refresh`), pubblica `UserRegistered(strava)` e `ConnectionLinked(strava)`; in modalità collegamento → atleta già di un altro utente → 409 `strava-already-linked` senza modifiche, altrimenti collega e pubblica `ConnectionLinked`; poi accede (cookie `metrica.identity`) e reindirizza a `returnUrl`; consenso negato, `state` errato, Strava che risponde 429 o irraggiungibile → nessun utente, nessuna sessione, redirect a `/accedi?error=strava-denied` o `strava-unavailable`.
- `DELETE /external/strava` (richiede sessione): solo se l'utente ha una password (altrimenti 409 `strava-last-login`); cancella `user_logins` e `strava_connections`, pubblica `ConnectionRevoked`.
- I token non escono mai: nessun endpoint li restituisce, nessun log, nessun evento.
- Finto Strava in test: server in processo con `/oauth/authorize` (reindirizza subito con `code` e `state`; modalità «nega»), `/oauth/token` (JSON con `athlete`, token e `expires_at`; modalità 429 e irraggiungibile; contatori e registrazione dei parametri ricevuti).
- Test (`Category=Strava`, PostgreSQL vero): il `redirect_uri` inviato al finto Strava è `<Auth:Issuer>/external/strava/callback` e lo `scope` è esattamente `read,activity:read_all`; primo accesso crea l'utente (senza email né password, nome da Strava, `UserRegistered(strava)` e `ConnectionLinked`); nome vuoto → `Atleta Strava`; secondo accesso stesso utente; i valori in `strava_connections` non contengono i token in chiaro, si decifrano al valore atteso con il `key_id` corrente; consenso negato, `state` manomesso, 429 e irraggiungibile → nulla creato; `returnUrl` esterno (`https://evil`, `//evil`, `/\evil`) rifiutato; collegamento da account con password; atleta già collegato → 409 senza modifiche; scollegamento con password riuscito (token cancellati, `ConnectionRevoked`); scollegamento di un account nato da Strava senza password → 409; account nato da Strava può aggiungere email e password (`credentials`) e poi scollegare; senza `ClientId`/`ClientSecret` → `providers.strava=false`, `start` risponde 404 `strava-unavailable`; cookie di correlazione e `metrica.external` con `SameSite=Lax` e senza `SameSite=None`; log senza token, `code`, `state`, secret.

**Test cycle:**
1. Scrivere finto Strava e test; atteso rosso.
2. Implementare opzioni, gestore, endpoint, salvataggio cifrato, eventi.
3. Rilanciare l'intera suite di `identity`; atteso verde.
4. Mutazioni: token salvati in chiaro, `returnUrl` non validato, scollegamento senza controllo della password, `redirect_uri` dalla richiesta → test rossi.

**Verification:**
- Run: `dotnet test src/services/identity/tests/Metrica.Identity.Tests`
- Expected: verde.

**Done when:**
- Accesso, collegamento e scollegamento di Strava funzionano contro il finto provider con token cifrati ed eventi corretti.

**Suggested commit:**
`feat(identity): aggiunge l'accesso con Strava con token cifrati`

### T08: Gateway BFF: client OIDC, sessione in memoria e rinnovo

**Status:** pending
**Covers:** REQ-005, REQ-018, REQ-019, REQ-020, REQ-026; AC-003, AC-005, AC-011; DEC-002, DEC-006, DEC-010, DEC-012, DEC-016, DEC-017, DEC-019
**Depends on:** T02, T06
**Tier:** strong — sessioni, token sul server, rinnovo concorrente e isolamento del gateway.

**Action:**
- Pacchetto `Microsoft.AspNetCore.Authentication.OpenIdConnect` nel gateway. Aggiornare `IsolationTests`: pacchetti ammessi `Yarp.ReverseProxy` e `Microsoft.AspNetCore.Authentication.OpenIdConnect`; le dipendenze vietate restano; aggiornare il test che confronta le stringhe nei sorgenti se serve (le parole `NATS`/`Metrica.Contracts` restano vietate), il README del gateway e `ConfigurationFileTests`.
- Configurazione (DEC-019): sezioni `Auth` e `Bff` con classi di opzioni validate (chiavi sconosciute rifiutate, `Gateway:*` invariata); nuovo `appsettings.Development.json` del gateway con `Auth:Issuer`, `Auth:BackchannelAddress`, `Bff:PublicOrigin` (`http://localhost:5173`), `Bff:ClientId` (`metrica-gateway`), `Bff:ClientSecret` (`dev_only_gateway_secret`), `Bff:Session` (14 giorni, anticipo 60 s, massimo 10.000 sessioni). Estendere `RealAppSettings_AreAlignedAcrossServices` di integrazione.
- Autenticazione: cookie `metrica.session` (`HttpOnly`, `SameSite=Lax`, `Secure` secondo la richiesta, valore = identificativo casuale di 256 bit) con `ITicketStore` in memoria (DEC-002; oltre il massimo si espellono le sessioni più vecchie); OpenIdConnect come client riservato (codice + PKCE, `ResponseType=code`, `ResponseMode=query`, cookie di correlazione e nonce `SameSite=Lax` `SecurePolicy=SameAsRequest`, `SaveTokens` verso lo store), configurazione manuale senza discovery tramite `BffOidcConfigurationManager` (wrapper, DEC-019: issuer, endpoint di autorizzazione pubblico `Auth:Issuer` + `/connect/authorize`, token e revoca interni `Auth:BackchannelAddress`, chiavi dal `JwksConfigurationManager`); `redirect_uri` = `Bff:PublicOrigin` + `/api/bff/signin-oidc` (DEC-017); scope `openid profile offline_access activities ingestion`.
- Endpoint: `GET /api/bff/login?next=` (challenge; `next` solo percorso locale: inizia con `/`, non con `//` né `/\`; predefinito `/`), ritorno (reindirizza a `next`), `POST /api/bff/logout` (revoca il refresh token della sessione su `identity` con chiamata back-channel, errore tollerato e registrato senza dati; rimuove la sessione e il cookie; 204), `GET /api/bff/session` (200 `{ userId, displayName }` dai claim `sub` e `name` dell'id_token, oppure 401).
- `SessionTokenProvider : ISessionTokenProvider`: restituisce l'access token valido; se scade entro `RefreshLeadSeconds` lo rinnova con il refresh token con una sola richiesta per sessione alla volta (`SemaphoreSlim` per sessione); se il provider rifiuta rimuove la sessione e restituisce `null`.
- Test in `Metrica.Gateway.Tests` con `FakeOidcProvider` in processo (authorize che reindirizza con un codice, token con rotazione e rifiuto del riuso, revoca, jwks; token firmati da `TestTokenIssuer`) (`Category=Bff`): login completo (cookie di sessione `HttpOnly`/`SameSite=Lax`, e `Secure` quando la richiesta è HTTPS; nessun token in nessuna risposta, `Set-Cookie` senza valori sensibili); `redirect_uri` ricevuto dal finto provider = `Bff:PublicOrigin` + `/api/bff/signin-oidc` anche se la richiesta arriva con un altro `Host`; `next` esterno (`https://evil`, `//evil`, `/\evil`) rifiutato; cookie di correlazione/nonce con `SameSite=Lax`; `session` con e senza cookie; rinnovo alla scadenza con 20 richieste concorrenti → un solo scambio; rinnovo rifiutato → 401 e sessione rimossa; `logout` → 401 successivo e revoca ricevuta dal provider; scadenza assoluta; limite di sessioni; log senza token, codice, `state`, secret.

**Test cycle:**
1. Scrivere finto provider e test; `dotnet test src/services/gateway/tests/Metrica.Gateway.Tests --filter Category=Bff`; atteso rosso.
2. Implementare opzioni, autenticazione, store, endpoint e provider dei token.
3. Rilanciare l'intera suite del gateway (le esistenti, adeguate; le rotte esistenti non richiedono ancora la sessione fino a T09); atteso verde.
4. Mutazioni: rinnovo senza serializzazione, token in `session`, `next` non validato → test rossi.

**Verification:**
- Run: `dotnet test src/services/gateway/tests/Metrica.Gateway.Tests`
- Expected: verde; il gateway non referenzia database, NATS, EF, Messaging, Contracts.

**Done when:**
- Il gateway completa il login OIDC contro il provider finto, tiene la sessione sul server e la rinnova.

**Suggested commit:**
`feat(gateway): aggiunge la sessione BFF con login OIDC e rinnovo dei token`

### T09: Gateway: rotte protette, token ai servizi, intestazione CSRF

**Status:** done
**Covers:** REQ-020, REQ-021, REQ-026; AC-003, AC-005, AC-007; DEC-011, DEC-012, DEC-015, DEC-018
**Depends on:** T08
**Tier:** strong — confine di sicurezza del gateway, CSRF e scarto delle credenziali del client.

**Action:**
- Rotte (`appsettings.json`): aggiungere `identity` (`/api/identity/{**remainder}` → `http://127.0.0.1:5083`, `PathRemovePrefix /api/identity`, `AuthorizationPolicy: anonymous`, cluster con `ActivityTimeout`); `ingestion` e `activities` con `AuthorizationPolicy: session` (senza sessione 401 con corpo vuoto, mai un redirect).
- Trasformazioni di codice per tutte le rotte: per `ingestion` e `activities` scartare `Authorization` e **tutti** i cookie del client (compreso `metrica.session`) e aggiungere `Authorization: Bearer <access token>` da `ISessionTokenProvider`; per `identity` scartare `Authorization` e inoltrare solo i cookie `metrica.identity`, `metrica.external` e `.AspNetCore.Correlation.Strava.*` (i cookie di correlazione e di nonce del client OIDC del gateway e `metrica.session` non vanno mai a `identity`); restano scartate le intestazioni e il parametro `userId` già previsti; `X-Forwarded-For` impostato dal gateway (YARP in modalità `Set`) con l'IP del client, mai quello del client.
- Middleware CSRF (DEC-011): per POST, PUT, PATCH, DELETE su `/api/*` senza `X-Metrica-Csrf: 1` → 403 `ProblemDetails` `csrf-required` prima di ogni altra elaborazione (compresi `/api/bff/logout` e `/api/identity/*`); GET/HEAD/OPTIONS no.
- CORS: nessuno (invariato).
- Adeguare i test esistenti del gateway, con elenco esplicito: `IdentityBoundaryTests` (le asserzioni «`Authorization` passa invariata», righe ~98–109 e ~147, diventano «scartata; arriva solo quella del gateway»), `ConfigurationFileTests` (`Clusters_PointToTheServices…` e `Routes_AreExactlyTheTwoDeclaredOnes` → tre rotte e tre cluster, con le politiche), e tutti i test di instradamento, corpo, streaming, timeout e privacy (`RoutingTests`, `BodyTests`, `StreamingTests`, `TimeoutTests`, `ResponseTests`, `PrivacyTests`, `BindingTests`, `OptionsTests`): il seam è un helper condiviso in `Scenario`/`GatewayHost` (escluse le classi che non passano dalle rotte protette, come `BindingTests` e `OptionsTests`) che, per le richieste a `/api/ingestion` e `/api/activities`, ottengono una sessione con un login vero contro `FakeOidcProvider` (helper `SignInAsync()` che restituisce il cookie) e inviano l'intestazione CSRF sui metodi non sicuri.
- `ConfigurationFileTests`: nuovo controllo che nei file del gateway non compaiano segreti diversi dai valori `dev_only_*`.
- Test nuovi (`Category=Csrf` e `Category=Bff`): senza sessione `/api/activities` e `/api/ingestion/uploads` → 401; con sessione il backend finto riceve `Authorization: Bearer` corretto e né `Cookie` né l'`Authorization` del client; `X-User-Id` e `userId` ostili non arrivano; POST senza intestazione → 403 anche con cookie valido e il backend non è contattato (anche su `/api/bff/logout` e `/api/identity/*`); con intestazione passa (anche multipart grande con il limite esistente); `identity` raggiungibile senza sessione, riceve solo i cookie ammessi e mai `metrica.session` né `Authorization`; un `X-Forwarded-For` del client non arriva a `identity`; sessione scaduta durante un upload già avviato: l'upload in corso termina, quello successivo riceve 401.

**Test cycle:**
1. Scrivere i test e adeguare gli esistenti; atteso rosso.
2. Implementare rotte, trasformazioni e middleware.
3. Rilanciare la suite del gateway; atteso verde.
4. Mutazioni: `Cookie` inoltrato ai servizi, CSRF non applicato a `identity`, `Authorization` del client non scartato → test rossi.

**Verification:**
- Run: `dotnet test src/services/gateway/tests/Metrica.Gateway.Tests`
- Expected: verde. (La suite di integrazione è rossa negli scenari che passano dal gateway fino a T10: dichiarato nei vincoli globali.)

**Done when:**
- `/api/*` richiede la sessione, i servizi ricevono solo il token del gateway e il CSRF è chiuso.

**Suggested commit:**
`feat(gateway): protegge le rotte con la sessione, inoltra il token e richiede l'intestazione anti-CSRF`

### T10: Integrazione con identity: infrastruttura, scenari esistenti e AC lato accesso

**Status:** done
**Covers:** REQ-015, REQ-018, REQ-019, REQ-020, REQ-021, REQ-025, REQ-030; AC-001…AC-007, AC-010, AC-011; DEC-016, DEC-017
**Depends on:** T03, T06, T09
**Tier:** strong — quattro servizi veri, flussi con cookie e redirect, confine di sicurezza.

**Action:**
- In `tests/Metrica.IntegrationTests` ospitare anche `identity` (`IdentityService : ServiceHost<IdentityApp::Program>`) con configurazione reale e override: stringa di connessione `identity_svc`, chiave di firma **scelta dal test**: un `TestTokenIssuer` il cui `PrivateKeyPem` è passato a `Identity:SigningKeyPem`, così i token di prova sono validi anche per ingestion e activities (che leggono le chiavi dal JWKS di identity), access token breve (`Identity:Tokens:AccessTokenSeconds` = 5), `Identity:RateLimit:PermitPerMinute` alto, `Auth:ClockSkewSeconds` = 0, `Bff:Session:RefreshLeadSeconds` = 1. Ordine d'avvio: si preallocano le porte con `FreePortAllocator`, poi `identity` e infine il gateway; issuer e `Bff:PublicOrigin` contengono la porta del gateway; i redirect URI registrati dal seed del client usano la stessa porta.
- `BrowserSession`: client con cookie e redirect manuali; `RegisterAsync`/`SignInAsync` via `/api/identity/account/*` con intestazione CSRF, poi `GET /api/bff/login`, seguendo i redirect fino al ritorno; espone le chiamate `/api/*` della sessione (con CSRF sui metodi non sicuri). Ogni scenario usa email uniche casuali (lo schema `identity` non si azzera tra scenari).
- Adeguare gli scenari esistenti (36): non usano più `Dev:UserId` per le chiamate attraverso il gateway ma un utente reale registrato per scenario e l'id da `BrowserSession`; i controlli diretti su `ingestion` e `activities` (`UploadValidationTests`, `UserIsolationTests` e simili, via `IngestionClient`/`ActivitiesClient`) usano token creati da quel `TestTokenIssuer` con l'audience giusta (nello stack non c'è più `Dev:UserId`: con `Dev:UserId` lo schema JWT non esisterebbe); `GatewayApi` invia sessione e intestazione CSRF.
- Scenari nuovi (`Category=Identity`): AC-001 (registrazione, elenco vuoto, hash ≠ password nel database); AC-002 (risposte identiche, blocco e sblocco con attesa breve configurata, limitazione per IP con un test dedicato a limite basso); AC-003 (senza sessione 401; cookie `HttpOnly`; nessun token nelle risposte); AC-004 (utenti A e B reali: A carica un GPX, B non lo vede, header/parametri ostili inutili); AC-005 (access token scaduto → rinnovo riuscito; riuso del refresh ruotato fuori tolleranza → sessione revocata); AC-006 (token scaduto, firma di un'altra chiave, audience errata **firmato con la chiave vera**, `alg none`, assente, direttamente su ingestion e activities); AC-007 (POST con cookie senza intestazione → 403; con intestazione → 202); AC-010 (cambio password con due sessioni); AC-011 (uscita: cookie eliminato, `/api/*` 401, refresh revocato).

**Test cycle:**
1. Scrivere `IdentityService`, `BrowserSession` e gli scenari; `dotnet test tests/Metrica.IntegrationTests --filter Category=Identity`; atteso rosso.
2. Sistemare il cablaggio (nessuna modifica ai servizi attesa: un difetto trovato si corregge nel task che lo ha introdotto, con un test).
3. Adeguare gli scenari esistenti e rilanciare l'intera suite di integrazione; atteso verde (36 esistenti + nuovi).

**Verification:**
- Run: `dotnet test tests/Metrica.IntegrationTests`
- Expected: verde, nessuna perdita nei log.

**Done when:**
- Gli scenari esistenti passano con login vero e gli AC lato accesso sono provati con i servizi veri. Se il contesto dell'esecutore non basta, il task si divide in infrastruttura con adeguamento degli scenari esistenti e scenari nuovi, senza cambiare dipendenze.

**Suggested commit:**
`test(integration): ospita identity e prova accesso, sessione e isolamento con token veri`

### T11: Integrazione con identity: Strava, eventi, privacy

**Status:** done
**Covers:** REQ-009, REQ-010, REQ-011, REQ-012, REQ-024, REQ-026, REQ-030; AC-008, AC-009, AC-013, AC-014; DEC-016
**Depends on:** T07, T10
**Tier:** strong — provider esterno finto, token sensibili, sonde NATS e rilevatore di segreti.

**Action:**
- Collegare il finto Strava (riuso di quello di T07, estratto in `TestInfrastructure` se serve) a `identity` nell'host di integrazione (`Strava:AuthorizationEndpoint`/`TokenEndpoint` del finto, `ClientId`/`ClientSecret` di prova, `Auth:Issuer` con la porta del gateway).
- Scenari (`Category=Identity`): AC-008 (accesso Strava dal `BrowserSession` attraverso gateway e identity: utente creato, secondo accesso stesso utente, token non in chiaro nel database, consenso negato → nessuna sessione); AC-009 (collegamento 409, collegamento libero, scollegamento con password, account nato da Strava senza password non scollegabile); AC-013 (un `UserRegistered` e un `ConnectionLinked` su `EVENTS` letti dal server NATS, payload senza dati personali; NATS fermo → i messaggi restano nell'outbox e partono al ritorno); limitazione per IP e blocco già in T10, qui solo la sonda con gli eventi di registrazione.
- `LogLeakDetector` (`PrivacyProbes`): aggiungere i pattern di JWT (`eyJ...`), indirizzi email e i valori generati dal test (password, token Strava, codici, `state`, secret); AC-014: controllo finale sui log dei quattro servizi dopo **tutti** gli scenari `Identity`.

**Test cycle:**
1. Scrivere gli scenari e il rilevatore ampliato; atteso rosso.
2. Sistemare il cablaggio; rilanciare l'intera suite di integrazione.

**Verification:**
- Run: `dotnet test tests/Metrica.IntegrationTests`
- Expected: verde, nessuna perdita nei log, `LogLeakDetectorTests` ampliati verdi.

**Done when:**
- AC-008, AC-009, AC-013 e AC-014 sono provati con i servizi veri.

**Suggested commit:**
`test(integration): prova Strava, eventi e privacy dei log di identity`

### T12: Web: sessione, guardia delle rotte, intestazione CSRF

**Status:** done
**Covers:** REQ-021, REQ-023; AC-003; DEC-003, DEC-011, DEC-012, DEC-018
**Depends on:** T05, T09
**Tier:** strong — sicurezza lato client (CSRF, gestione del 401, pulizia della cache tra utenti).

**Action:**
- `gen:api:identity` (`http://127.0.0.1:5083/openapi/v1.json` → `src/shared/api/identity.d.ts`, generato con identity avviata dagli endpoint di T05) aggiunto anche all'aggregato `gen:api` e `createIdentityClient(apiBase)` (base `<API_BASE>/identity`).
- Intestazione `X-Metrica-Csrf: 1` su ogni richiesta con metodo non sicuro: nei tre client openapi-fetch (middleware) e in `uploadFile.ts` (`xhr.setRequestHeader`).
- `src/features/auth`: `useSession()` (TanStack Query su `GET /api/bff/session`, 401 = non autenticato, nessun nuovo tentativo), `authApi.ts` (login/registrazione e uscita: `POST /api/bff/logout`, poi `POST /api/identity/account/logout` (DEC-018: l'errore della seconda mostra un avviso e non blocca), poi pulizia della cache e ritorno all'accesso), `sessionGuard` come `beforeLoad` di una rotta di layout che avvolge tutte le pagine esistenti: senza sessione → `/accedi?next=<percorso>`; il 401 su `/api/activities`, `/api/ingestion` e `session` invalida la sessione e riporta all'accesso svuotando la cache delle query; il 401 degli endpoint di `identity` non attiva la guardia (vincoli globali).
- Rotta segnaposto `/accedi` (pagina vuota con titolo, sostituita in T13) così che la navigazione tipizzata compili.
- `AppShell`: nome dell'utente e comando «Esci»; la voce «Profilo» arriva in T13.
- Aggiornare gli e2e esistenti (`smoke`, `activities`, `upload`) perché intercettino anche `/api/bff/session`; `real-stack.spec.ts` resta in attesa di T15 (dichiarato).
- Test Vitest: l'intestazione c'è su POST/PUT/PATCH/DELETE e non su GET (client e XHR); guardia: senza sessione redirect con `next`, con sessione mostra la pagina; 401 a metà → redirect e cache svuotata; 401 dell'endpoint di `identity` non fa redirect; Esci chiama le due uscite nell'ordine e svuota anche se la seconda fallisce; Playwright con `/api/*` intercettato per il redirect a 375 e 1280 px.

**Test cycle:**
1. Scrivere i test; `pnpm -C src/web test`; atteso rosso.
2. Implementare.
3. `pnpm -C src/web lint; test; build; test:e2e`; atteso verde.

**Verification:**
- Run: `pnpm -C src/web lint; pnpm -C src/web test; pnpm -C src/web build; pnpm -C src/web test:e2e`
- Expected: tutto verde (i render di test usano una sessione finta).

**Done when:**
- Il web non mostra nulla senza sessione e invia l'intestazione anti-CSRF ovunque.

**Suggested commit:**
`feat(web): aggiunge sessione, guardia delle rotte e intestazione anti-CSRF`

### T13: Web: pagine Accedi, Registrati e Profilo

**Status:** done
**Covers:** REQ-005, REQ-007, REQ-008, REQ-022, REQ-023; AC-001, AC-002, AC-003, AC-009, AC-010; DEC-003, DEC-018
**Depends on:** T07, T12
**Tier:** strong — gestione di `returnUrl` e dei redirect con `window.location.assign`, credenziali nei form.

**Action:**
- Rigenerare `identity.d.ts` (endpoint di T05 e `/external/*` di T07) e sostituire il segnaposto `/accedi`; rotte pubbliche `/accedi` e `/registrati` (fuori dalla guardia, senza barra di navigazione dell'app) e protetta `/profilo`; voce «Profilo» nella navigazione.
- Accedi: email e password; errori `invalid-credentials` e `rate-limited` tradotti con testo generico; pulsante «Accedi con Strava» solo se `GET /api/identity/external/providers` dà `strava: true` (navigazione a pagina intera verso `/api/identity/external/strava/start?returnUrl=<url del login BFF>`); gestione di `?error=strava-denied|strava-unavailable`; `?returnUrl=` ricevuto da `identity` (formato di T06: percorso che inizia con `/api/identity/connect/authorize`): dopo l'accesso si va lì con `window.location.assign` **solo** se è un percorso locale (inizia con `/`, non con `//` né `/\`) e inizia con `/api/identity/`, altrimenti `GET /api/bff/login?next=...`; dopo un accesso senza `returnUrl` si passa da `GET /api/bff/login?next=` (navigazione a pagina intera).
- Registrati: email, nome, password con indicazione della lunghezza minima; errori per campo (`email-in-use`, `weak-password`, `invalid-display-name`, `invalid-email`), associati con `aria-describedby`.
- Profilo: un 401 `unauthenticated` da un endpoint di `identity` (cookie `metrica.identity` scaduto mentre la sessione del gateway è ancora valida) porta a `/accedi?next=<pagina corrente>`; nome visualizzato; cambio password (attuale, nuova) → a successo esegue l'uscita e riporta a `/accedi` con un messaggio (DEC-018); per account senza password «Aggiungi email e password»; Strava: stato, «Collega» (navigazione a `link`) e «Scollega» (errore chiaro `strava-last-login`); usabili a 375 e 1280 px, tema chiaro/scuro.
- Stringhe in `it.json` e `en.json`; nessun testo del server mostrato (solo i codici `type`).
- Test Vitest per ogni pagina (stati, errori, accessibilità di base, redirect sicuro con `returnUrl` ostili) e Playwright con API intercettate a 375/1280 px (registrazione, accesso, errore generico, profilo con cambio password, Strava mostrato/nascosto), `scrollWidth <= innerWidth`.

**Test cycle:**
1. Scrivere i test; atteso rosso.
2. Implementare pagine, hook e traduzioni.
3. `pnpm -C src/web lint; test; build; test:e2e`; atteso verde.

**Verification:**
- Run: `pnpm -C src/web lint; pnpm -C src/web test; pnpm -C src/web build; pnpm -C src/web test:e2e`
- Expected: verde, nessuno scorrimento orizzontale.

**Done when:**
- Registrazione, accesso, uscita e profilo funzionano nel web contro API finte.

**Suggested commit:**
`feat(web): aggiunge le pagine di accesso, registrazione e profilo`

### T14: Avvio locale con identity e guida

**Status:** done
**Covers:** REQ-001, REQ-013, REQ-016, REQ-017, REQ-029; AC-015; DEC-004, DEC-008, DEC-009
**Depends on:** T03, T06, T07, T09
**Tier:** standard — script e documentazione con prova diretta.

**Action:**
- `scripts/dev.ps1` e `dev.sh`: aggiungere `identity` (csproj, `http://127.0.0.1:5083/health/live`) prima del gateway, porta 5083 tra quelle controllate, log in `.dev-logs`; togliere `$DevUserId` (`dev.ps1` ~514, `dev.sh` ~435); avvio e arresto come per gli altri.
- Segreti: nessun valore nel repository; `docs/getting-started.md` spiega come registrare l'app Strava (dominio di callback `localhost`, redirect `http://localhost:5173/api/identity/external/strava/callback`), come impostare `Strava:ClientId` e `Strava:ClientSecret` con `dotnet user-secrets` su `Metrica.Identity`, il primo accesso, dove stanno le chiavi di sviluppo (cartella fuori dal repository) e come azzerarle, e l'uso opzionale di `Dev:UserId` per lavorare senza login.
- Aggiornare elenco servizi, porte e risoluzione dei problemi (accesso con Strava non compare = segreti mancanti; cookie e `localhost`; sessioni perse al riavvio del gateway) in `docs/getting-started.md`; i README di ingestion e activities dove citano `Dev:UserId` nell'appsettings.
- Prova: avvio da zero con `scripts/dev.ps1` e, in Git Bash, `dev.sh`: quattro servizi e web in salute, Strava assente senza segreti.

**Test cycle:**
1. Eseguire `powershell -File scripts/dev.ps1` su un albero senza `bin`/`obj`; atteso: identity avviata.
2. Verificare salute dei quattro servizi, `http://localhost:5173/api/bff/session` = 401 e `…/api/identity/external/providers` = `strava:false`.
3. `-Stop -StopInfra`; atteso nessun processo né porta residui.

**Verification:**
- Run: `powershell -NoProfile -ExecutionPolicy Bypass -File scripts/dev.ps1`, richieste di salute, poi `scripts/dev.ps1 -Stop -StopInfra`
- Expected: quattro servizi `live`, web raggiungibile, arresto pulito.

**Done when:**
- Un clone pulito parte con `identity` e la guida spiega Strava e le chiavi.

**Suggested commit:**
`docs(dev): avvia identity con gli script locali e documenta Strava`

### T15: Verifica finale, test con lo stack vero e architettura

**Status:** done (restano la prova con Strava vera e la CI)
**Covers:** REQ-029, REQ-031; AC-001, AC-003, AC-015, AC-016
**Depends on:** T11, T13, T14
**Tier:** standard — verifica complessiva e allineamento documentale.

**Action:**
- Aggiornare `real-stack.spec.ts` (con `E2E_REAL=1`) alla nuova autenticazione e estenderlo: registrazione e accesso con email dal browser, upload di un GPX, elenco e dettaglio, uscita, secondo utente che non vede i dati del primo; verificare nel browser che `document.cookie`, `localStorage` e `sessionStorage` non contengano token.
- Verifica completa (vedi *Final verification*) e prova manuale: registrazione, accesso, upload, profilo, cambio password e, con le credenziali dell'utente (azione umana), accesso e collegamento con Strava vera; annotare l'esito, il formato reale della risposta di Strava e se Strava accetta PKCE (assunzioni di DEC-005).
- Documenti: `ARCHITECTURE/adr/0009-autenticazione-identity-openiddict.md` (Accettata, con DEC-001…DEC-019 riassunte, problemi incontrati, limiti: sessioni in memoria, token non revocabili fino a 10 minuti, nessun ruolo allenatore, Strava limitata agli atleti dell'app), `ARCHITECTURE/01-services`, `02-communication`, `03-data`, `04-frontend`, `05-infrastructure`, `06-security` (CSRF chiuso, `AllowedHosts` ancora aperto, limiti), README di identity, gateway, ingestion e activities, `README.md` radice (stato, albero, stack).
- Annotare in `context.md` ogni deviazione dal piano e le azioni umane compiute.

**Verification:**
- Run: vedi *Final verification*.
- Expected: tutto verde, CI verde, prova manuale riuscita.

**Done when:**
- La documentazione descrive ciò che esiste e ogni `REQ-*` e `AC-*` ha una verifica eseguita.

**Suggested commit:**
`docs(architecture): documenta identity, OpenIddict e la sessione BFF`

## Final verification

1. `docker compose -f deploy/compose.yaml up -d` (lo script di inizializzazione non cambia: nessun `down -v`).
2. `dotnet build Metrica.slnx -warnaserror`
3. `dotnet test Metrica.slnx` (comprese `Metrica.Identity.Tests` e `Metrica.IntegrationTests`).
4. `pnpm -C src/web install --frozen-lockfile; pnpm -C src/web lint; pnpm -C src/web test; pnpm -C src/web test:e2e; pnpm -C src/web build`
5. Con i servizi avviati da `scripts/dev.ps1`: `pnpm -C src/web gen:api; git diff --exit-code src/web/src/shared/api` (il generatore scrive LF: attenzione ai fine riga) e `E2E_REAL=1 pnpm -C src/web exec playwright test real-stack`.
6. Prova manuale: registrazione, accesso, upload, doppio caricamento, profilo con cambio password, uscita; accesso e collegamento con Strava vera; viste a 375 e 1280 px.
7. Copertura: ogni `REQ-*` e `AC-*` ha un esito verificato; CI di GitHub Actions verde.

## Risks and rollback

- **OpenIddict 7.9 su .NET 10/SDK 11:** nessuna prova ancora; T04–T06 lo scoprono presto. Se emergono incompatibilità, fissare una versione precedente o riesaminare DEC-001.
- **Gestori di chiavi e di configurazione nostri (`JwksConfigurationManager`, `BffOidcConfigurationManager`):** codice di sicurezza nuovo, coperto da test di rotazione e di guasto; ripiego: discovery con indirizzi pubblici (DEC-006 da superare).
- **Redirect e cookie in sviluppo:** il browser è sempre su `http://localhost:5173` (proxy di Vite); `redirect_uri` e `Location` vengono da configurazione (DEC-017), non dalla richiesta; chi usa `http://localhost:5080` direttamente ha i redirect URI registrati ma l'issuer resta quello pubblico.
- **Strava:** formato della risposta, PKCE e limite di atleti per le app non approvate da verificare con l'app vera (T15); l'apertura a più utenti richiede l'approvazione di Strava.
- **Sessioni in memoria:** un riavvio del gateway disconnette gli utenti; con più istanze serve uno store condiviso (fuori ambito).
- **Gateway con dipendenza di autenticazione:** i test di isolamento si aggiornano con motivazione (T08); resta senza database, NATS, EF e contratti.
- **Test esistenti:** T03 cambia la configurazione di sviluppo dei due servizi e T09 rende necessaria la sessione sul gateway; la suite di integrazione è rossa tra T09 e T10 (dichiarato).
- **Migrazione:** `identity` è un nuovo schema: il rollback è `dotnet ef migrations remove` solo su richiesta esplicita e prima di qualsiasi applicazione; il volume locale si può ricreare.
- **Portata:** 15 task, 13 `strong` con revisione indipendente per task e 2 `standard`; il costo è alto e si può rallentare fermandosi dopo T03 (servizi che validano i token) o dopo T07 (identity completo) per rivalutare.
- **Rollback generale:** il lavoro è su `feature/identity`; tornare a `master` annulla tutto senza effetti sull'infrastruttura.

## Review record

- 2026-11-21 — primo passaggio del revisore indipendente: **Issues found** (12 bloccanti): `redirect_uri` pubblico e cookie `SameSite` dei gestori OAuth/OIDC, utenti Strava senza email in Identity, opzioni del gateway a chiavi rigide, test esistenti del gateway e dell'integrazione che si rompono, task d'integrazione troppo grande, dipendenze tra task, elenco completo di «Schema changes», stati HTTP e 401 del web, cookie verso `identity`, semantica dell'uscita, tier, test mancanti. Accolti e corretti: DEC-017, DEC-018, DEC-019 e modifiche a DEC-005 e DEC-013, T10 diviso in T10 e T11, tier portati a `strong` dove c'è sicurezza, nuovi test, dipendenze corrette, `ApiAudiences` spostato in T01, vincoli globali con stati HTTP e intervallo di integrazione dichiarato.
- 2026-11-21 — secondo passaggio (stesso revisore indipendente): 4 bloccanti, tutti corretti (chiave di firma scelta dal test, copertura REQ-023/REQ-025, `Bff:Session` in DEC-010, `returnUrl` come solo percorso) e osservazioni recepite; decisioni DEC-001…019 confermate dall'utente il 2026-11-21; piano marcato `ready`.
