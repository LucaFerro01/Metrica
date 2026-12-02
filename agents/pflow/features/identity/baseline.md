# Baseline: sistema esistente rilevante per identity

Rilevato dal codice il 2026-11-21 (ramo `feature/identity`, partenza `8fba29d`). Da consultare dai task; non descrive il disegno nuovo (vedi `decisions.md`).

## Autenticazione dei servizi (`Metrica.ServiceDefaults`)

- `DevelopmentIdentityExtensions.AddDevelopmentIdentity(builder)`: registra `AddAuthorization()` e, in `Development`, lo schema `DevelopmentIdentity` (utente fisso da `Dev:UserId`, UUID formato "D", non vuoto; altrimenti l'avvio fallisce); fuori da `Development` lo schema predefinito è `Deny` (`DenyAuthenticationHandler`, sempre 401). Chiave di configurazione: `Dev:UserId`.
- `ClaimsPrincipalExtensions.GetUserId()`: legge solo il claim `sub`, rifiuta duplicati, non-UUID e `Guid.Empty`.
- `ServiceDefaultsExtensions.AddServiceDefaults()`: log JSON, OpenTelemetry, health `live`/`ready`, correlationId (`IStartupFilter` davanti all'autenticazione). Filtri di log: `Microsoft.AspNetCore.Hosting.Diagnostics` a Warning, poi a None con strava-sync REQ-026 (REQ-034 della feature precedente: nessun path/query nei log).
- Usi di `AddDevelopmentIdentity`/`Dev:UserId`: `Program.cs` e `appsettings.Development.json` di ingestion e activities; i loro test (`*Host.cs`, `ConfigurationFileTests`, `HostBehaviorTests`, `UploadTests`), `Metrica.ServiceDefaults.Tests` (`DevelopmentIdentityTests`, `TestApp`), `tests/Metrica.IntegrationTests` (`ServiceHost`, `EndToEndSystem`, `HostingTests`), `scripts/dev.ps1` (`$DevUserId`).

## Gateway (`Metrica.Gateway`)

- `Program.cs`: `AddServiceDefaults`, `GatewayOptions` (chiavi sconosciute rifiutate), `AddReverseProxy().LoadFromConfig("ReverseProxy").AddTransforms(IdentityBoundary.AddTransforms)`; pipeline: `RequestBodyLimitMiddleware`, middleware che toglie `userId` dalla query, `MapServiceDefaults`, `MapReverseProxy`. Kestrel solo su `localhost:5080` (configurazione, `ASPNETCORE_URLS` ignorata), content root = cartella dell'assembly.
- Rotte (`appsettings.json`): `/api/ingestion/{**remainder}` → `http://127.0.0.1:5081` con `PathRemovePrefix /api/ingestion`; `/api/activities/{**remainder}` → `http://127.0.0.1:5082` con `PathRemovePrefix /api`. `ActivityTimeout` 100 s.
- `IdentityBoundary`: toglie `X-User*`, `X-Auth*`, `X-Identity*`, `X-Claim*`, `X-Principal*`, `X-Authenticated*`, alcune `X-Forwarded-*`/`Remote-User` e il parametro `userId`; **non tocca `Authorization`**; imposta `X-Correlation-Id`.
- `AllowedHosts: "*"`; nessun cookie, sessione, CSRF o CORS.
- Test del gateway che vincolano le dipendenze: `IsolationTests` asserisce che i pacchetti siano **solo** `Yarp.ReverseProxy` e i progetti **solo** `Metrica.ServiceDefaults` (REQ-020 della feature precedente) e che le dipendenze risolte non contengano EF, Npgsql, NATS, Messaging, Contracts, Ingestion, Activities. Aggiungere pacchetti di autenticazione richiede di aggiornare questi due test (e il README del gateway) con motivazione.
- `ConfigurationFileTests` del gateway legge i file reali; la suite del gateway non usa Docker.

## Ingestion e activities

- `Program.cs`: `AddServiceDefaults()`, `AddDevelopmentIdentity()`, NATS, DbContext, outbox/consumatori, endpoint con `RequireAuthorization()`; migrazioni all'avvio solo in Development; OpenAPI solo in Development; Kestrel su `127.0.0.1:5081` / `5082`; `UseSetting` nei test per `Dev:UserId` e override (un `ConfigureAppConfiguration` viene ignorato per le chiavi lette alla costruzione).
- L'utente viene solo da `GetUserId()`; `user_id` nei dati. Un'attività altrui risponde 404.

## Messaggistica e contratti

- `Metrica.Messaging`: `AddNatsMessaging`, outbox (`OutboxMessage`, `ApplyOutbox`, `IOutbox.Add(...)` con validazione del subject sui prefissi di `EVENTS`, `AddOutbox<TDbContext>`, `AddOutboxRelay<TDbContext>`), consumatore con inbox/DLQ.
- `Metrica.Contracts`: `EventEnvelope<T>(Id, Type, Version, OccurredAt, UserId, CorrelationId, Data)`, `EventNames` (`ActivityImported`, subject `ingestion.activity.imported`, stream `EVENTS` con prefissi `identity.>`, `ingestion.>`, `activities.>`, `analytics.>`, `training-plan.>`), `ContractJson.Options`.
- Pacchetti centralizzati in `Directory.Packages.props` (EF Core 10.0.15, Npgsql 10.0.3, EFCore.NamingConventions 10.0.1, Yarp 2.3.0, OpenTelemetry 1.21.0, xunit 2.9.3, Testcontainers 4.16.0); `ManagePackageVersionsCentrally`, avvisi come errori, SDK 11.0.100 con target `net10.0`.

## Database

- `deploy/postgres/init/01-schemas.sql` crea per `identity` il ruolo `identity_svc` (password di sviluppo `dev_only_identity`), lo schema `identity` di sua proprietà, `GRANT USAGE ON SCHEMA public`, `search_path = identity, public`. Nessuna tabella ancora.
- Convenzioni dei DbContext esistenti: `snake_case` (EFCore.NamingConventions), tabella della cronologia delle migrazioni nello schema del servizio, `IDesignTimeDbContextFactory`, migrazioni create sotto la policy `migrations: approval`, applicate solo all'avvio in Development e nei test.

## Test

- `tests/Metrica.TestInfrastructure` (`TimescaleFixture` con ruoli e schemi dello script di init, `NatsFixture`, `FreePortAllocator`, `RepositoryRoot`); `tests/Metrica.IntegrationTests` ospita i tre servizi in processo su Kestrel con porta effimera (`ServiceHost<TProgram>`, `ServiceConfiguration.Load` appiattisce gli appsettings reali, gli override passano da `UseSetting`), con un utente di sviluppo nuovo per scenario e un rilevatore di segreti nei log (`PrivacyProbes`, `LogCapture`).

## Web (`src/web`)

- React 19, TanStack Router a codice (`src/app/router.tsx`, radice `AppShell`, `/` → `/activities`), TanStack Query, openapi-fetch (due client in `src/shared/api/client.ts`, base `/api` da `VITE_API_BASE_URL`), upload con `XMLHttpRequest` (`uploadFile.ts`), i18next italiano/inglese (`src/shared/i18n/locales`), tema chiaro/scuro, Tailwind, `src/shared/ui`. Vite inoltra `/api` al gateway (`http://127.0.0.1:5080`); `gen:api` genera `ingestion.d.ts` e `activities.d.ts` dagli OpenAPI dei servizi in Development.
- Test: Vitest + Testing Library (`src/test/*`, fake API), Playwright (`tests/e2e`: chiamate `/api/*` intercettate; `real-stack.spec.ts` con `E2E_REAL=1` e stack vero), progetti `telefono-375` e `desktop-1280`.

## Avvio locale

- `scripts/dev.ps1` / `dev.sh`: elenco servizi con csproj e URL di salute, porte `5080–5082` e `5173`, infrastruttura da `deploy/compose.yaml` (progetto `metrica`, volumi `metrica_*`), `-Stop`, `-StopInfra`, `-NoInfra`; log in `.dev-logs`. Guida in `docs/getting-started.md`.

## CI

- `.github/workflows/ci.yml`: job `backend` (build `-warnaserror`, `dotnet test` su `Metrica.slnx`) e job `web` (lint, build, Vitest, Playwright con chiamate intercettate); non esegue `gen:api` né `real-stack`.
